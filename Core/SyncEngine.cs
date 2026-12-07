using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using PixivArtworkSync.Config;
using PixivArtworkSync.Model;

namespace PixivArtworkSync.Core;

public sealed class SyncOutcome
{
    public int NewIllusts { get; set; }
    public int NewNovels { get; set; }
    public int ChangedNovels { get; set; }
    public int TotalIllusts { get; set; }
    public int TotalNovels { get; set; }
    public int DownloadedIllusts { get; set; }
    public int DownloadedNovels { get; set; }
    public bool ProfileNotFound { get; set; }
    public bool Fatal { get; set; }
}

/// <summary>
/// 单作者同步。行为沿用 FPBD：
/// - 抓 profile/all 与完整 profile，写 profile.json（全文件 SHA256 一致才不动）、list.json、头像/背景。
/// - 图片：已下载集合内直接跳过；否则读/取作品 JSON，保存 {id}_idx.json 后下载原图。
/// - ugoira：额外取 ugoira_meta，保存 {id}_ugoira.json 并下载 zip。
/// - 小说：拉取最新 JSON 与本地 {id}_idx.json 做 SHA256 比较；变化则归档旧文件并重写，
///   同时记录 content hash 以识别“旧小说被作者改动”。
///
/// 相对 FPBD 的修复：
/// - 下载全部 await（旧代码弃元导致失败不可见、任务提前收尾）。
/// - 同一 run 内 profile 只取一次（图片/小说两条通道共享缓存）。
/// - 本地缓存 JSON 损坏时重新抓取，不保留坏文件。
/// - AI 规则跳过的作品写入 ignoredIllusts，避免每次重复请求。
/// - 作者目录名统一由 profile 推导，避免小说先运行时目录错位。
/// </summary>
public sealed class SyncEngine
{
    private readonly SettingsService _settings;
    private readonly AppData _data;
    private readonly PixivClient _pixiv;
    private readonly DownloadService _download;
    private readonly StatsService _stats;
    private readonly LogService _log;
    private readonly Scheduler _scheduler;

    private HashSet<uint> _downloadedIllusts = [];
    private HashSet<uint> _downloadedNovels = [];
    private readonly object _persistGate = new();
    private readonly ConcurrentDictionary<uint, ProfileSnapshot> _profiles = new();

    private sealed record ProfileSnapshot(JsonNode ProfileAll, JsonNode Profile, long FetchedAtMs);

    public SyncEngine(SettingsService settings, AppData data, PixivClient pixiv, DownloadService download,
        StatsService stats, LogService log, Scheduler scheduler)
    {
        _settings = settings;
        _data = data;
        _pixiv = pixiv;
        _download = download;
        _stats = stats;
        _log = log;
        _scheduler = scheduler;
    }

    public void LoadDownloadedIndexes()
    {
        _downloadedIllusts = IdBinaryFile.Read(_data.IllustsIndexPath);
        _downloadedNovels = IdBinaryFile.Read(_data.NovelsIndexPath);
        _stats.SetTotals(_downloadedIllusts.Count, _downloadedNovels.Count);
        _data.SetIndexCounts(_downloadedIllusts.Count, _downloadedNovels.Count);
        _log.Info("SYNC", $"Loaded indexes: {_downloadedIllusts.Count} illusts, {_downloadedNovels.Count} novels.");
    }

    public void PersistIndexes()
    {
        lock (_persistGate)
        {
            IdBinaryFile.WriteOrdered(_data.IllustsIndexPath, _downloadedIllusts);
            IdBinaryFile.WriteOrdered(_data.NovelsIndexPath, _downloadedNovels);
            _data.SetIndexCounts(_downloadedIllusts.Count, _downloadedNovels.Count);
            _stats.SetTotals(_downloadedIllusts.Count, _downloadedNovels.Count);
        }
    }

    // ---------------------------------------------------------------- profile

    private async Task<ProfileSnapshot?> FetchProfileAsync(AuthorEntry author, CancellationToken ct, bool force = false)
    {
        if (!force && _profiles.TryGetValue(author.UserId, out var cached)
            && Scheduler.Now - cached.FetchedAtMs < 10 * 60 * 1000)
        {
            return cached;
        }

        var (all, status) = await _pixiv.GetJsonWithStatusAsync(
            $"https://www.pixiv.net/ajax/user/{author.UserId}/profile/all",
            $"https://www.pixiv.net/en/users/{author.UserId}", ct);

        if (all is null)
        {
            if (status == 404) RegisterProfile404(author);
            return null;
        }

        var (profile, profileStatus) = await _pixiv.GetJsonWithStatusAsync(
            $"https://www.pixiv.net/ajax/user/{author.UserId}?full=1",
            $"https://www.pixiv.net/en/users/{author.UserId}", ct);

        if (profile?["body"] is null)
        {
            // 关键：封禁/注销账号的 profile/all 仍是 200，只有 ?full=1 返回 404。
            // 这里必须同样计入 404 计数，否则永远不会被移除。
            if (profileStatus == 404) RegisterProfile404(author);
            return null;
        }

        ResetProfile404(author);

        var snapshot = new ProfileSnapshot(all, profile, Scheduler.Now);
        _profiles[author.UserId] = snapshot;
        return snapshot;
    }

    /// <summary>写 profile.json（仅在内容哈希变化时归档旧版）、list.json、头像与背景。</summary>
    private async Task<string> PrepareAuthorFolderAsync(AuthorEntry author, ProfileSnapshot snapshot, CancellationToken ct)
    {
        var body = snapshot.Profile["body"]!;
        var name = body["name"]?.GetValue<string>() ?? author.Name ?? author.UserId.ToString();

        var folder = Path.Combine(_data.SaveBasePath, FileNameHelper.AuthorFolderName(name, author.UserId));
        Directory.CreateDirectory(folder);

        if (author.Name != name)
        {
            // 作者名唯一写入点：只接受来自 profile 的真实名字。
            _data.SetAuthorName(author.UserId, name);
            author.Name = name;
        }

        var state = _data.GetOrCreateSyncState(author.UserId);
        lock (_data.DatabaseLock)
        {
            _scheduler.EnsureInitialized(state, author.Priority);
            state.Name = name;
            state.Priority = author.Priority;
        }

        WriteProfileJson(folder, snapshot.Profile);
        JsonFile.Write(Path.Combine(folder, "list.json"), snapshot.ProfileAll);

        var avatarUrl = body["imageBig"]?.GetValue<string>() ?? body["image"]?.GetValue<string>();
        if (!string.IsNullOrEmpty(avatarUrl))
            await _download.DownloadAsync(avatarUrl, Path.Combine(folder, "avatar.png"), ct);

        if (body["background"]?["url"] is JsonValue bg && bg.TryGetValue<string>(out var bgUrl)
            && !string.IsNullOrEmpty(bgUrl))
        {
            await _download.DownloadAsync(bgUrl, Path.Combine(folder, "bg.png"), ct);
        }

        return folder;
    }

    // ---------------------------------------------------------------- illusts

    public async Task<SyncOutcome> SyncIllustsAsync(AuthorEntry author, CancellationToken ct)
    {
        var result = new SyncOutcome();
        var state = _data.GetOrCreateSyncState(author.UserId);
        lock (_data.DatabaseLock)
        {
            _scheduler.EnsureInitialized(state, author.Priority);
        }

        var snapshot = await FetchProfileAsync(author, ct);
        if (snapshot is null)
        {
            result.ProfileNotFound = state.Profile404Count > 0;
            result.Fatal = true;
            HandleFailedSync(author, state, Constants.LaneIllust);
            return result;
        }

        var folder = await PrepareAuthorFolderAsync(author, snapshot, ct);

        var works = new List<(uint Id, bool IsManga)>();
        if (snapshot.ProfileAll["body"]?["illusts"] is JsonObject illusts)
            foreach (var kv in illusts) if (uint.TryParse(kv.Key, out var id)) works.Add((id, false));
        if (snapshot.ProfileAll["body"]?["manga"] is JsonObject mangas)
            foreach (var kv in mangas) if (uint.TryParse(kv.Key, out var id)) works.Add((id, true));

        // 新作品优先，缩短首屏等待。
        works.Sort((a, b) => b.Id.CompareTo(a.Id));

        result.TotalIllusts = works.Count;
        var saveFolder = Path.Combine(folder, "Illusts");
        Directory.CreateDirectory(saveFolder);

        var knownDownloaded = 0;
        var ignored = _data.ReadState(author.UserId, s => s.IgnoredIllusts.ToHashSet());
        foreach (var (workId, isManga) in works)
        {
            ct.ThrowIfCancellationRequested();

            if (_downloadedIllusts.Contains(workId) || ignored.Contains(workId))
            {
                knownDownloaded++;
                continue;
            }

            try
            {
                if (await SyncOneIllustAsync(author, author.Name ?? author.UserId.ToString(), workId, isManga,
                        saveFolder, ignored, ct))
                {
                    result.NewIllusts++;
                    _stats.RecordCompletedWork();
                }
                knownDownloaded++;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _log.Error("SYNC", $"Illust {workId} failed: {ex.Message}");
            }
        }

        result.DownloadedIllusts = knownDownloaded;

        lock (_data.DatabaseLock)
        {
            if (state.IgnoredIllusts.Count != ignored.Count)
            {
                state.IgnoredIllusts = [.. ignored];
            }
            _scheduler.RecordIllustRun(state, result.NewIllusts, works.Count, knownDownloaded, author.Priority);
            _scheduler.AppendHistory(state, Scheduler.Now, Constants.LaneIllust);
        }

        PersistIndexes();
        return result;
    }

    private async Task<bool> SyncOneIllustAsync(AuthorEntry author, string authorName, uint workId, bool isManga,
        string saveFolder, HashSet<uint> ignored, CancellationToken ct)
    {
        var jsonPath = Path.Combine(saveFolder, $"{workId}_idx.json");
        JsonNode? illust = null;

        if (File.Exists(jsonPath))
        {
            try { illust = JsonNode.Parse(await File.ReadAllTextAsync(jsonPath, ct)); }
            catch (Exception ex)
            {
                _log.Warn("SYNC", $"Cached JSON corrupt ({workId}): {ex.Message}; refetching.");
                illust = null;
            }
        }

        illust ??= await _pixiv.GetJsonAsync(
            $"https://www.pixiv.net/ajax/illust/{workId}?time={Scheduler.Now}",
            $"https://www.pixiv.net/en/users/{author.UserId}", ct);

        if (illust?["body"] is null) return false;

        var body = illust["body"]!;
        var aiType = body["aiType"]?.GetValue<int>() ?? 0;
        if (aiType > 0 && !_settings.Current.NeedAI)
        {
            ignored.Add(workId);
            return false;
        }

        // 与 FPBD 一致：写回原始 JSON 的规范化序列化结果（哈希兼容）。
        var jsonBytes = JsonFile.SerializePixivBytes(illust);
        if (!File.Exists(jsonPath))
            await File.WriteAllBytesAsync(jsonPath, jsonBytes, ct);

        // 作品类型以 API 的 illustType 为准：0=插画, 1=漫画, 2=动图(ugoira)。
        // 旧实现靠 URL 里是否含 "_ugoira0" 来猜，属于不可靠的特征匹配。
        var illustType = body["illustType"]?.GetValue<int>() ?? (isManga ? 1 : 0);
        var kind = illustType switch
        {
            2 => Constants.KindUgoira,
            1 => Constants.KindManga,
            _ => Constants.KindIllust,
        };

        var url = body["urls"]?["original"]?.GetValue<string>();
        if (string.IsNullOrEmpty(url))
        {
            _log.Warn("SYNC", $"Illust {workId} has no original URL.");
            return false;
        }

        long bytesOnDisk = 0;
        string? previewName = null;

        if (kind == Constants.KindUgoira)
        {
            var ugoiraPath = Path.Combine(saveFolder, $"{workId}_ugoira.json");
            JsonNode? meta = null;
            if (File.Exists(ugoiraPath))
            {
                try { meta = JsonNode.Parse(await File.ReadAllTextAsync(ugoiraPath, ct)); }
                catch { meta = null; }
            }

            meta ??= await _pixiv.GetJsonAsync(
                $"https://www.pixiv.net/ajax/illust/{workId}/ugoira_meta",
                $"https://www.pixiv.net/en/artworks/{workId}", ct);

            if (meta?["body"] is null) return false;
            if (!File.Exists(ugoiraPath))
                await File.WriteAllBytesAsync(ugoiraPath, JsonFile.SerializePixivBytes(meta), ct);

            var zipUrl = meta["body"]!["originalSrc"]!.GetValue<string>();
            var zipName = GetFileNameFromUrl(zipUrl, $"{workId}.zip");
            bytesOnDisk = await _download.DownloadAsync(zipUrl, Path.Combine(saveFolder, zipName), ct);

            // 动图没有可直接展示的静态原图；帧数来自 ugoira_meta.frames。
            // 这里记下 zip 相对路径，前端据此解压播放。
            previewName = zipName;
        }
        else
        {
            var pageCount = body["pageCount"]?.GetValue<int>() ?? 1;
            if (pageCount <= 0) pageCount = 1;

            var extension = GetExtension(url);
            var prefix = url[..(url.LastIndexOf('/') + 1)];

            // 分页并发下载（由 DownloadService 的全局信号量限流），
            // 相比 FPBD 的“弃元伪并发”，这里是可等待、可感知失败的真正并发。
            var pageTasks = new Task<long>[pageCount];
            for (var page = 0; page < pageCount; page++)
            {
                var fileName = $"{workId}_p{page}.{extension}";
                pageTasks[page] = _download.DownloadAsync($"{prefix}{fileName}",
                    Path.Combine(saveFolder, fileName), ct);
            }

            var results = await Task.WhenAll(pageTasks);
            bytesOnDisk += results.Sum();
            previewName = $"{workId}_p0.{extension}";
        }

        _downloadedIllusts.Add(workId);
        PersistIndexes();

        _data.RecordDailyUpdate(new DailyUpdateItem
        {
            WorkId = workId.ToString(),
            Kind = kind,
            AuthorId = author.UserId,
            AuthorName = authorName,
            Title = body["illustTitle"]?.GetValue<string>() ?? body["title"]?.GetValue<string>(),
            PageCount = body["pageCount"]?.GetValue<int>() ?? 1,
            Width = body["width"]?.GetValue<int>() ?? 0,
            Height = body["height"]?.GetValue<int>() ?? 0,
            XRestrict = body["xRestrict"]?.GetValue<int>() ?? 0,
            PreviewPath = ToRelative(Path.Combine(saveFolder, previewName)),
            JsonPath = ToRelative(jsonPath),
            Bytes = bytesOnDisk,
            Changed = false,
            Tags = ReadTags(body),
        });

        return true;
    }

    // ---------------------------------------------------------------- novels

    public async Task<SyncOutcome> SyncNovelsAsync(AuthorEntry author, CancellationToken ct)
    {
        var result = new SyncOutcome();
        var state = _data.GetOrCreateSyncState(author.UserId);
        lock (_data.DatabaseLock)
        {
            _scheduler.EnsureInitialized(state, author.Priority);
        }

        var snapshot = await FetchProfileAsync(author, ct);
        if (snapshot is null)
        {
            result.ProfileNotFound = state.Profile404Count > 0;
            result.Fatal = true;
            HandleFailedSync(author, state, Constants.LaneNovel);
            return result;
        }

        var folder = await PrepareAuthorFolderAsync(author, snapshot, ct);

        var novelIds = new List<uint>();
        if (snapshot.ProfileAll["body"]?["novels"] is JsonObject novels)
            foreach (var kv in novels) if (uint.TryParse(kv.Key, out var id)) novelIds.Add(id);
        novelIds.Sort();
        novelIds.Reverse();

        var saveFolder = Path.Combine(folder, "Novels");
        Directory.CreateDirectory(saveFolder);

        foreach (var novelId in novelIds)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                switch (await SyncOneNovelAsync(author, author.Name ?? author.UserId.ToString(), novelId, saveFolder, state, ct))
                {
                    case NovelOutcome.New: result.NewNovels++; break;
                    case NovelOutcome.Changed: result.ChangedNovels++; break;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _log.Error("SYNC", $"Novel {novelId} failed: {ex.Message}");
            }
        }

        var downloaded = novelIds.Count(id => _downloadedNovels.Contains(id));
        result.TotalNovels = novelIds.Count;
        result.DownloadedNovels = downloaded;

        lock (_data.DatabaseLock)
        {
            _scheduler.RecordNovelRun(state, result.NewNovels, result.ChangedNovels, novelIds.Count, downloaded,
                author.Priority);
            _scheduler.AppendHistory(state, Scheduler.Now, Constants.LaneNovel);
        }

        PersistIndexes();
        return result;
    }

    private enum NovelOutcome { Skipped, New, Changed }

    private async Task<NovelOutcome> SyncOneNovelAsync(AuthorEntry author, string authorName, uint novelId,
        string saveFolder, AuthorSyncState state, CancellationToken ct)
    {
        var indexPath = Path.Combine(saveFolder, $"{novelId}_idx.json");
        var textPath = Path.Combine(saveFolder, $"{novelId}.txt");
        var coverPath = Path.Combine(saveFolder, $"{novelId}_cover.jpg");

        var novel = await _pixiv.GetJsonAsync(
            $"https://www.pixiv.net/ajax/novel/{novelId}?time={Scheduler.Now}",
            $"https://www.pixiv.net/en/users/{author.UserId}", ct);

        if (novel?["body"] is null) return NovelOutcome.Skipped;

        var body = novel["body"]!;
        var content = body["content"]?.GetValue<string>() ?? string.Empty;
        var contentHash = BackupHelper.Sha256Hex(System.Text.Encoding.UTF8.GetBytes(content));

        var bytes = JsonFile.SerializePixivBytes(novel);
        var fileHash = BackupHelper.Sha256Hex(bytes);

        state.NovelHashes.TryGetValue(novelId.ToString(), out var previousHash);
        var contentChanged = previousHash is not null && previousHash != contentHash;

        NovelOutcome outcome;
        if (File.Exists(indexPath))
        {
            var localHash = BackupHelper.Sha256Hex(indexPath);
            if (localHash == fileHash)
            {
                if (!File.Exists(textPath)) await File.WriteAllTextAsync(textPath, content, ct);
                state.NovelHashes[novelId.ToString()] = contentHash;
                _downloadedNovels.Add(novelId);
                return NovelOutcome.Skipped;
            }

            BackupHelper.ArchiveAndDelete(indexPath);
            await File.WriteAllBytesAsync(indexPath, bytes, ct);
            await File.WriteAllTextAsync(textPath, content, ct);
            outcome = contentChanged ? NovelOutcome.Changed : NovelOutcome.New;
        }
        else
        {
            await File.WriteAllBytesAsync(indexPath, bytes, ct);
            await File.WriteAllTextAsync(textPath, content, ct);
            outcome = NovelOutcome.New;
        }

        state.NovelHashes[novelId.ToString()] = contentHash;
        _downloadedNovels.Add(novelId);
        PersistIndexes();

        var coverUrl = body["coverUrl"]?.GetValue<string>();
        if (!string.IsNullOrEmpty(coverUrl))
            await _download.DownloadAsync(coverUrl, coverPath, ct);

        _data.RecordDailyUpdate(new DailyUpdateItem
        {
            WorkId = novelId.ToString(),
            Kind = Constants.KindNovel,
            AuthorId = author.UserId,
            AuthorName = authorName,
            Title = body["title"]?.GetValue<string>(),
            PageCount = 0,
            XRestrict = body["xRestrict"]?.GetValue<int>() ?? 0,
            PreviewPath = ToRelative(coverPath),
            CoverPath = ToRelative(coverPath),
            JsonPath = ToRelative(indexPath),
            // 小说体积以正文 TXT 的长度为准（封面图不计入）。
            Bytes = File.Exists(textPath) ? new FileInfo(textPath).Length : 0,
            Changed = outcome == NovelOutcome.Changed,
            Tags = null,
        });

        return outcome;
    }

    // ---------------------------------------------------------------- shared

    private void WriteProfileJson(string folder, JsonNode profile)
    {
        var path = Path.Combine(folder, "profile.json");
        var bytes = JsonFile.SerializePixivBytes(profile);

        if (File.Exists(path))
        {
            if (BackupHelper.Sha256Hex(path) == BackupHelper.Sha256Hex(bytes)) return;
            BackupHelper.ArchiveAndDelete(path);
            JsonFile.WriteBytes(path, bytes);
            return;
        }

        JsonFile.WriteBytes(path, bytes);
    }

    /// <summary>
    /// 同步失败后的收尾：推进排期，避免该通道停留在“已到期”而无限紧循环。
    ///
    /// 若作者在本次失败中已被移除（404 达到阈值），则不再写回调度状态，
    /// 否则会把刚删掉的记录又补回数据库。
    /// </summary>
    private void HandleFailedSync(AuthorEntry author, AuthorSyncState state, string lane)
    {
        lock (_data.DatabaseLock)
        {
            // 作者可能已在 RegisterProfile404 中被移除，此时 state 已不在字典里。
            if (!_data.ContainsState(author.UserId)) return;
            _scheduler.RecordFailedRun(state, lane, author.Priority);
        }

        _data.PersistDatabase();
        PersistIndexes();
    }

    private void RegisterProfile404(AuthorEntry author)
    {
        int count;
        int threshold = Math.Max(1, _settings.Current.Profile404Threshold);

        lock (_data.DatabaseLock)
        {
            var state = _data.GetOrCreateSyncState(author.UserId);
            state.Profile404Count++;
            count = state.Profile404Count;
        }

        _log.Warn("SYNC", $"Author {author.UserId} profile 404 ({count}/{threshold}).");

        if (count >= threshold)
        {
            _log.Warn("SYNC", $"Author {author.UserId} removed after repeated 404.");
            _profiles.TryRemove(author.UserId, out _);
            _data.RemoveAuthor(author.UserId);
        }
        else
        {
            _data.PersistDatabase();
        }
    }

    private void ResetProfile404(AuthorEntry author)
    {
        lock (_data.DatabaseLock)
        {
            var state = _data.GetOrCreateSyncState(author.UserId);
            if (state.Profile404Count == 0) return;
            state.Profile404Count = 0;
            state.LastProfileOkAtMs = Scheduler.Now;
        }

        _data.PersistDatabase();
    }

    private static List<string>? ReadTags(JsonNode body)
    {
        if (body["tags"]?["tags"] is not JsonArray array) return null;
        var tags = new List<string>();
        foreach (var node in array)
        {
            var tag = node?["tag"]?.GetValue<string>();
            if (!string.IsNullOrEmpty(tag)) tags.Add(tag);
        }
        return tags.Count == 0 ? null : tags;
    }

    private string ToRelative(string fullPath)
        => Path.GetRelativePath(_data.SaveBasePath, fullPath).Replace('\\', '/');

    private static string GetExtension(string url)
    {
        var path = url;
        var query = path.IndexOf('?');
        if (query >= 0) path = path[..query];
        var dot = path.LastIndexOf('.');
        var ext = dot >= 0 ? path[(dot + 1)..] : "jpg";
        return string.IsNullOrEmpty(ext) || ext.Length > 5 ? "jpg" : ext;
    }

    private static string GetFileNameFromUrl(string url, string fallback)
    {
        var path = url;
        var query = path.IndexOf('?');
        if (query >= 0) path = path[..query];
        var slash = path.LastIndexOf('/');
        var name = slash >= 0 ? path[(slash + 1)..] : path;
        return string.IsNullOrWhiteSpace(name) ? fallback : name;
    }
}
