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
/// 单作者同步：profile/list、图片/动图、小说。
/// 小说是否更新看正文 TXT 的 SHA256；API JSON 的 SHA256 仅决定旧 JSON 是否归档。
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

            if (ignored.Contains(workId))
            {
                knownDownloaded++;
                continue;
            }

            // 索引是「已确认完成」的唯一无条件证据：命中即跳过，不回查磁盘。
            if (_downloadedIllusts.Contains(workId))
            {
                knownDownloaded++;
                continue;
            }

            // 索引未命中时，按磁盘状态判断是否需要下载。
            if (CheckExistingFiles(saveFolder, workId) == DiskState.Complete)
            {
                _downloadedIllusts.Add(workId);
                PersistIndexes();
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

        // 排期已变化，需要落盘（即使本次没有下到新作品）。
        _data.MarkDatabaseDirty();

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

        // aiType：0 = 历史作品回填（未标注），1 = 明确非 AI，2 = 明确 AI 生成。
        // 只有 2 才算 AI 作品。
        var aiType = WorkMeta.ReadInt(body, "aiType");

        if (aiType == Constants.AiTypeGenerated && !_settings.Current.NeedAI)
        {
            ignored.Add(workId);
            return false;
        }

        // 写回原始 JSON 的规范化序列化结果（哈希兼容）。
        var jsonBytes = JsonFile.SerializePixivBytes(illust);
        if (!File.Exists(jsonPath))
            await File.WriteAllBytesAsync(jsonPath, jsonBytes, ct);

        // 作品类型以 API 的 illustType 为准：0=插画, 1=漫画, 2=动图(ugoira)。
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
            var zipResult = await _download.DownloadAsync(zipUrl, Path.Combine(saveFolder, zipName), ct);

            // 取消或失败：不写索引，下次启动继续续传。
            if (!zipResult.Ok) return false;

            bytesOnDisk = zipResult.Bytes;
            previewName = zipName;
        }
        else
        {
            var pageCount = body["pageCount"]?.GetValue<int>() ?? 1;
            if (pageCount <= 0) pageCount = 1;

            var extension = GetExtension(url);
            var prefix = url[..(url.LastIndexOf('/') + 1)];

            // 分页并发下载（由 DownloadService 的全局信号量限流），
            // 是可等待、可感知失败的真正并发。
            var pageTasks = new Task<DownloadResult>[pageCount];
            for (var page = 0; page < pageCount; page++)
            {
                var fileName = $"{workId}_p{page}.{extension}";
                pageTasks[page] = _download.DownloadAsync($"{prefix}{fileName}",
                    Path.Combine(saveFolder, fileName), ct);
            }

            var results = await Task.WhenAll(pageTasks);

            // 任何一页失败都不能把作品标记为完成 —— 否则该作品永久残留半成品。
            if (results.Any(r => !r.Ok))
            {
                _log.Warn("SYNC", $"Illust {workId} incomplete; will retry next run.");
                return false;
            }

            bytesOnDisk += results.Sum(r => r.Bytes);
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
            AuthorAccount = WorkMeta.Str(body["userAccount"]),
            Title = WorkMeta.Str(body["illustTitle"]) ?? WorkMeta.Str(body["title"]),
            Comment = WorkMeta.ReadComment(body),
            Description = WorkMeta.ReadDescription(body),
            PublishedAtMs = WorkMeta.ReadPublishedAtMs(body),
            UploadedAtMs = WorkMeta.ReadUploadedAtMs(body),
            PageCount = body["pageCount"]?.GetValue<int>() ?? 1,
            Width = body["width"]?.GetValue<int>() ?? 0,
            Height = body["height"]?.GetValue<int>() ?? 0,
            XRestrict = WorkMeta.ReadInt(body, "xRestrict"),
            IllustType = illustType,
            AiType = aiType,
            IsAi = aiType == Constants.AiTypeGenerated,
            BookmarkCount = WorkMeta.ReadInt(body, "bookmarkCount"),
            LikeCount = WorkMeta.ReadInt(body, "likeCount"),
            ViewCount = WorkMeta.ReadInt(body, "viewCount"),
            CommentCount = WorkMeta.ReadInt(body, "commentCount"),
            SeriesTitle = WorkMeta.ReadSeriesTitle(body),
            SeriesPrevId = WorkMeta.ReadSeriesPrevId(body),
            SeriesNextId = WorkMeta.ReadSeriesNextId(body),
            PreviewPath = ToRelative(Path.Combine(saveFolder, previewName)),
            JsonPath = ToRelative(jsonPath),
            Bytes = bytesOnDisk,
            Changed = false,
            Tags = WorkMeta.ReadTags(body),
            TagDetails = WorkMeta.ReadTagDetails(body),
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

        // 排期已变化，需要落盘（即使本次没有更新到新小说）。
        _data.MarkDatabaseDirty();

        PersistIndexes();
        return result;
    }

    private async Task<NovelOutcome> SyncOneNovelAsync(AuthorEntry author, string authorName, uint novelId,
        string saveFolder, AuthorSyncState state, CancellationToken ct)
    {
        var indexPath = Path.Combine(saveFolder, $"{novelId}_idx.json");
        var textPath = Path.Combine(saveFolder, $"{novelId}.txt");
        var coverPath = Path.Combine(saveFolder, $"{novelId}_cover.jpg");
        var id = novelId.ToString();

        var novel = await _pixiv.GetJsonAsync(
            $"https://www.pixiv.net/ajax/novel/{novelId}?time={Scheduler.Now}",
            $"https://www.pixiv.net/en/users/{author.UserId}", ct);

        if (novel?["body"] is null) return NovelOutcome.Skipped;

        var body = novel["body"]!;
        var content = body["content"]?.GetValue<string>() ?? string.Empty;
        var contentBytes = System.Text.Encoding.UTF8.GetBytes(content);
        var contentHash = BackupHelper.Sha256Hex(contentBytes);

        // 关键：更新前先读出上一版正文。归档目录的 txt 会被原地覆盖，
        // 覆盖之后就再也拿不到旧内容了 —— 而 diff 与历史条目都依赖它。
        var previousText = File.Exists(textPath)
            ? await File.ReadAllTextAsync(textPath, ct)
            : null;

        var bytes = JsonFile.SerializePixivBytes(novel);
        var apiHash = BackupHelper.Sha256Hex(bytes);

        state.NovelHashes.TryGetValue(id, out var stateHash);

        // 归档目录仍然按原逻辑写（本地文件保持“最新版”语义）。
        // API 哈希只决定是否归档；是否更新看正文 TXT。
        var outcome = NovelChangeDetector.Apply(indexPath, textPath, content, bytes, apiHash, contentHash, stateHash);

        state.NovelHashes[id] = contentHash;
        var firstIndex = _downloadedNovels.Add(novelId);

        // 已索引且无变化时不重复落盘，避免每轮都重写索引文件。
        if (outcome != NovelOutcome.Skipped || firstIndex) PersistIndexes();

        // 元数据变化不算更新：不写 updates，不重下封面。
        if (outcome == NovelOutcome.Skipped) return outcome;

        var coverUrl = WorkMeta.Str(body["coverUrl"]);
        if (!string.IsNullOrEmpty(coverUrl))
        {
            var coverResult = await _download.DownloadAsync(coverUrl, coverPath, ct);

            // 被取消时封面可能是半成品，不要写进 CAS 快照。
            if (!coverResult.Ok)
                _log.Warn("SYNC", $"Novel {novelId} cover incomplete; skipping snapshot.");
        }

        // ---------------------------------------------------------- CAS 快照
        // updates 里的历史条目必须能还原「当时那一版」，所以正文 / JSON / 封面
        // 都各存一份内容寻址副本；它们与归档目录的当前文件互不影响。
        var textCas = _data.NovelCas.Put(contentBytes);

        var jsonCas = _data.NovelCas.Put(bytes);

        string? coverCas = null;
        // 只有「没有 .down 标记」的封面才算完整。
        if (File.Exists(coverPath) && !File.Exists(coverPath + ".down"))
        {
            coverCas = _data.NovelCas.Put(await File.ReadAllBytesAsync(coverPath, ct));
        }

        // 只有「内容更新」且确实存在上一版、且两版不同才计算 diff。
        string? diffCas = null;
        if (outcome == NovelOutcome.Changed
            && previousText is not null
            && !string.Equals(previousText, content, StringComparison.Ordinal))
        {
            var diff = NovelDiff.Compute(previousText, content);
            diffCas = _data.NovelCas.Put(diff.ToUtf8Bytes());
        }

        _data.RecordDailyUpdate(new DailyUpdateItem
        {
            WorkId = id,
            Kind = Constants.KindNovel,
            AuthorId = author.UserId,
            AuthorName = authorName,
            AuthorAccount = WorkMeta.Str(body["userAccount"]),
            Title = WorkMeta.Str(body["title"]),
            Comment = WorkMeta.ReadComment(body),
            Description = WorkMeta.ReadDescription(body),
            PublishedAtMs = WorkMeta.ReadPublishedAtMs(body),
            UploadedAtMs = WorkMeta.ReadUploadedAtMs(body),
            PageCount = 0,
            XRestrict = WorkMeta.ReadInt(body, "xRestrict"),
            BookmarkCount = WorkMeta.ReadInt(body, "bookmarkCount"),
            LikeCount = WorkMeta.ReadInt(body, "likeCount"),
            ViewCount = WorkMeta.ReadInt(body, "viewCount"),
            CommentCount = WorkMeta.ReadInt(body, "commentCount"),
            SeriesTitle = WorkMeta.ReadSeriesTitle(body),
            SeriesPrevId = WorkMeta.ReadSeriesPrevId(body),
            SeriesNextId = WorkMeta.ReadSeriesNextId(body),
            PreviewPath = ToRelative(coverPath),
            CoverPath = ToRelative(coverPath),
            JsonPath = ToRelative(indexPath),
            // 小说体积以正文长度为准（封面图不计入）。
            Bytes = contentBytes.Length,
            Changed = outcome == NovelOutcome.Changed,
            Tags = WorkMeta.ReadTags(body),
            TagDetails = WorkMeta.ReadTagDetails(body),
            TextUrl = CasStore.ToUrl(textCas),
            JsonUrl = CasStore.ToUrl(jsonCas),
            CoverUrl = coverCas is null ? null : CasStore.ToUrl(coverCas),
            DiffUrl = diffCas is null ? null : CasStore.ToUrl(diffCas),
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

    private string ToRelative(string fullPath)
        => Path.GetRelativePath(_data.SaveBasePath, fullPath).Replace('\\', '/');

    /// <summary>作品在磁盘上的状态。</summary>
    private enum DiskState
    {
        /// <summary>文件不存在，需要下载。</summary>
        Missing,

        /// <summary>文件存在且没有 .down，视为已完成。</summary>
        Complete,

        /// <summary>存在 .down，需要续传或重下。</summary>
        Incomplete,
    }

    /// <summary>
    /// 检查作品在磁盘上的状态。只有三种判定，没有其他分支：
    ///
    ///   1. 文件存在、没有 .down            → 已完成
    ///   2. 文件不存在                       → 未下载
    ///   3. 文件与 .down 都存在              → 未完成：
    ///        · 文件长度 &lt; 记录的总长        → 下到一半
    ///        · 文件长度 == 记录的总长        → 下完了但 .down 没删
    ///        · 文件长度 &gt; 记录的总长        → 文件损坏
    ///        · .down 为空 / 字段缺失         → 文件损坏
    ///
    /// 后三种都返回 Incomplete，交给下载器决定续传还是重下。
    /// </summary>
    private static DiskState CheckExistingFiles(string saveFolder, uint workId)
    {
        try
        {
            // 插画 / 漫画：{id}_p0.* 是首屏，必然随作品一起下载。
            var page = Directory.EnumerateFiles(saveFolder, $"{workId}_p0.*").FirstOrDefault();

            // 动图：只有 zip 一个主体文件。
            if (page is null)
                page = Directory.EnumerateFiles(saveFolder, $"{workId}*.zip").FirstOrDefault();

            if (page is null) return DiskState.Missing;

            var downPath = page + DownSuffix;

            // 规则 1：文件存在且没有 .down → 已完成。
            if (!File.Exists(downPath)) return DiskState.Complete;

            // 规则 3：两者都存在 → 一律未完成（残缺 / 刚下完 / 损坏都由下载器核对）。
            return DiskState.Incomplete;
        }
        catch
        {
            return DiskState.Missing;
        }
    }

    private const string DownSuffix = ".down";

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
