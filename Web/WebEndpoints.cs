using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Mvc;
using PixivArtworkSync.Config;
using PixivArtworkSync.Core;
using PixivArtworkSync.Model;

namespace PixivArtworkSync.Web;

public static class WebEndpoints
{
    /// <summary>把配置的子目录规范化为 "/" 或 "/xxx/"。</summary>
    public static string NormalizeBase(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw) || raw == "/") return "/";
        return "/" + raw.Trim().Trim('/') + "/";
    }

    private static string JoinPath(string basePath, string relative)
        => basePath == "/" ? "/" + relative.TrimStart('/') : basePath + relative.TrimStart('/');

    public static void Map(WebApplication app, string basePath, string wwwroot)
    {
        var api = app.MapGroup(JoinPath(basePath, "api"));

        // 实时状态（status / traffic / logs / days）全部走 /ws，不再提供 REST 版本。
        // 这里仅保留“资源型”接口：作品列表、详情、本地文件、管理操作。

        api.MapGet("/artworks", (AppData data, string? date) =>
        {
            var dates = data.ListDaySummaries(180);
            if (dates.Count == 0) return Results.Ok(new { date = "", items = Array.Empty<ArtworkCardDto>() });

            var target = dates.Any(d => d.Date == date) ? date! : dates[0].Date;
            var file = data.ReadDailyUpdate(target);
            if (file is null) return Results.Ok(new { date = target, items = Array.Empty<ArtworkCardDto>() });

            var items = file.Items
                .OrderByDescending(i => i.DownloadedAtMs)
                .Select(i => new ArtworkCardDto(
                    i.WorkId, i.Kind, i.AuthorId, i.AuthorName, i.Title, i.PageCount, i.XRestrict,
                    // 动图的 PreviewPath 是 zip，不能作为 <img> 的 src，交给 Ugoira 播放器。
                    // 小说优先用 CAS 快照封面，避免历史条目显示成最新封面。
                    i.Kind == Constants.KindUgoira
                        ? null
                        : i.Kind == Constants.KindNovel
                            ? CasUrl(basePath, i.CoverUrl) ?? FileUrl(i.PreviewPath, basePath)
                            : FileUrl(i.PreviewPath, basePath),
                    i.Bytes, i.Changed, i.DownloadedAtMs, i.Tags, i.Width, i.Height,
                    i.Kind == Constants.KindUgoira ? ReadUgoiraInfo(data, i, basePath) : null,
                    i.Comment,
                    i.PublishedAtMs))
                .ToList();

            return Results.Ok(new { date = target, items });
        });

        api.MapGet("/artwork", (string? kind, string? id, AppData data) =>
        {
            if (string.IsNullOrWhiteSpace(kind) || string.IsNullOrWhiteSpace(id))
                return Results.BadRequest(new { error = "missing_params" });

            var item = data.FindWork(kind, id);
            if (item is null) return Results.NotFound(new { error = "not_found" });

            var isNovel = kind == Constants.KindNovel;
            var pages = isNovel ? [] : ReadIllustPages(data, item, basePath);
            var novel = isNovel ? ReadNovelInfo(data, item, basePath) : null;
            var ugoira = kind == Constants.KindUgoira ? ReadUgoiraInfo(data, item, basePath) : null;

            // 小说封面优先用 CAS 快照：归档目录里的封面会被同一天之后的更新覆盖，
            // 用快照才能保证「打开旧条目看到旧封面」。
            var novelCover = isNovel
                ? CasUrl(basePath, item.CoverUrl) ?? FileUrl(item.CoverPath, basePath)
                : FileUrl(item.CoverPath, basePath);

            // 原始 JSON 对小说同样优先走 CAS（历史条目需要当时的 JSON）。
            var jsonUrl = isNovel
                ? CasUrl(basePath, item.JsonUrl) ?? FileUrl(item.JsonPath, basePath)
                : FileUrl(item.JsonPath, basePath);

            return Results.Ok(new ArtworkDetailDto(
                item.WorkId, item.Kind, item.AuthorId, item.AuthorName, item.XRestrict, item.Title, item.PageCount,
                item.DownloadedAtMs, item.Changed, item.Tags, pages, novel?.Text,
                novelCover,
                jsonUrl,
                novel, ugoira,
                item.AuthorAccount,
                item.Comment,
                item.Description,
                item.PublishedAtMs,
                item.UploadedAtMs,
                item.IllustType,
                item.AiType,
                item.IsAi,
                item.BookmarkCount,
                item.LikeCount,
                item.ViewCount,
                item.CommentCount,
                item.SeriesTitle,
                item.SeriesPrevId,
                item.SeriesNextId,
                item.TagDetails));
        });

        // 作者主页（公开接口）：从本地已保存的 profile.json / list.json 读取，
        // 不含优先级、备注等管理字段，也不暴露任何管理入口。
        api.MapGet("/authors", (string? userId, AppData data) =>
        {
            if (!uint.TryParse(userId, out var uid)) return Results.BadRequest(new { error = "invalid_id" });

            var profile = ReadAuthorProfile(data, uid, basePath);
            if (profile is null) return Results.NotFound(new { error = "not_found" });

            return Results.Ok(profile);
        });

        // 下载整部作品为 ZIP（Store 模式，流式构建，支持 Range 断点续传）。
        api.MapMethods("/download", ["GET", "HEAD"],
            async Task<IResult> (string? kind, string? id, HttpContext ctx, AppData data) =>
        {
            if (string.IsNullOrWhiteSpace(kind) || string.IsNullOrWhiteSpace(id))
                return Results.BadRequest(new { error = "missing_params" });

            var item = data.FindWork(kind, id);
            if (item is null) return Results.NotFound(new { error = "not_found" });

            var builder = new ZipStreamBuilder();
            CollectWorkFiles(data, item, builder);

            var total = builder.TotalLength();
            if (total <= 0) return Results.NotFound(new { error = "no_files" });

            var fileName = $"{item.Title ?? item.WorkId}.zip";

            // HEAD 只返回头，方便下载器探测 Content-Length / Accept-Ranges。
            if (HttpMethods.IsHead(ctx.Request.Method))
                return ZipResults.Head(ctx, total, fileName);

            return await ZipResults.WriteAsync(ctx, builder, total, fileName);
        });

        // 本地文件（原图 / 原装 JSON / 动图 zip / 小说封面等）。
        // 使用查询参数避免 %2F 被路由解码导致的越界问题。
        api.MapGet("/file", (string? p, AppData data) =>
        {
            var full = SafeResolve(data.SaveBasePath, p);
            if (full is null || !File.Exists(full)) return Results.NotFound();
            return Results.File(full, ContentTypeFor(full), enableRangeProcessing: true);
        });

        // 小说数据库（CAS）：按 SHA256 哈希取回不可变内容。
        //
        // 只有一个参数 p（同时接受 h / hash 别名），既支持裸哈希也支持
        // cas://<sha256> 形式，方便前端直接拿 updates 里的值来请求。
        //
        // 内容类型由文件头嗅探，因此正文（文本）、原始 JSON、封面（图片）
        // 都能用同一个接口返回，不需要前端区分。
        api.MapGet("/noveldb", (string? p, string? h, string? hash, AppData data) =>
        {
            var sha = CasStore.ParseUrl(p) ?? CasStore.ParseUrl(h) ?? CasStore.ParseUrl(hash);
            if (sha is null) return Results.BadRequest(new { error = "invalid_hash" });

            var full = data.NovelCas.ResolvePath(sha);
            if (full is null) return Results.NotFound(new { error = "not_found" });

            // 内容不可变，允许浏览器长缓存。
            return Results.File(full, CasStore.SniffContentType(full),
                enableRangeProcessing: false,
                lastModified: new DateTimeOffset(File.GetLastWriteTimeUtc(full), TimeSpan.Zero));
        });

        // ---------------------------------------------------------------- admin auth
        api.MapPost("/admin/login", (HttpContext ctx, [FromBody(EmptyBodyBehavior = Microsoft.AspNetCore.Mvc.ModelBinding.EmptyBodyBehavior.Allow)] LoginRequest? req, AdminAuth auth,
            SettingsService settings) =>
        {
            var key = ctx.Connection.RemoteIpAddress?.ToString() ?? "local";
            if (auth.IsLocked(key)) return Results.StatusCode(429);

            if (!auth.CheckPassword(req?.Password))
            {
                auth.RegisterFailure(key);
                return Results.Json(new { ok = false, error = "bad_password" }, statusCode: 401);
            }

            auth.ResetFailures(key);
            var token = auth.CreateSession();
            ctx.Response.Cookies.Append(AdminAuth.CookieName, token, new CookieOptions
            {
                HttpOnly = true,
                SameSite = SameSiteMode.Strict,
                Path = "/",
                MaxAge = TimeSpan.FromMinutes(settings.Current.Web.SessionMinutes),
            });
            return Results.Ok(new { ok = true });
        });

        api.MapPost("/admin/logout", (HttpContext ctx, AdminAuth auth) =>
        {
            ctx.Request.Cookies.TryGetValue(AdminAuth.CookieName, out var token);
            auth.Revoke(token);
            ctx.Response.Cookies.Delete(AdminAuth.CookieName, new CookieOptions { Path = "/" });
            return Results.Ok(new { ok = true });
        });

        api.MapGet("/admin/session", (HttpContext ctx, AdminAuth auth) =>
        {
            ctx.Request.Cookies.TryGetValue(AdminAuth.CookieName, out var token);
            return Results.Ok(new { authenticated = auth.Validate(token) });
        });

        // ---------------------------------------------------------------- admin (protected)
        var admin = api.MapGroup("/admin");
        admin.AddEndpointFilter(async (context, next) =>
        {
            var ctx = context.HttpContext;
            var auth = ctx.RequestServices.GetRequiredService<AdminAuth>();
            ctx.Request.Cookies.TryGetValue(AdminAuth.CookieName, out var token);
            if (!auth.Validate(token))
                return Results.Json(new { error = "unauthorized" }, statusCode: 401);
            return await next(context);
        });

        admin.MapGet("/authors", (AppData data) =>
        {
            var db = data.SnapshotDatabase();
            var list = data.SnapshotAuthors().Select(a =>
            {
                db.Authors.TryGetValue(a.UserId, out var s);
                s ??= new AuthorSyncState { UserId = a.UserId };
                return new AuthorDto(
                    a.UserId, a.Name ?? s.Name, a.Priority, a.Enabled, a.NovelsEnabled, a.AddedAtMs, a.Note,
                    ToLane(s.Illust), ToLane(s.Novel), s.Profile404Count, s.IgnoredIllusts.Count);
            });
            return Results.Ok(list);
        });

        admin.MapPost("/authors", (AppData data, Scheduler scheduler, [FromBody] AuthorUpsertRequest req) =>
        {
            if (req.UserId <= 0 || req.UserId > uint.MaxValue) return Results.BadRequest(new { error = "invalid_id" });
            var userId = (uint)req.UserId;

            // 作者名只由作者本人决定：添加时留空，由同步首次拉取 profile 时填入。
            var entry = new AuthorEntry
            {
                UserId = userId,
                Name = null,
                Priority = Math.Clamp(req.Priority, 0, 10),
                Enabled = req.Enabled,
                NovelsEnabled = req.NovelsEnabled,
                Note = req.Note,
                AddedAtMs = Scheduler.Now,
            };

            if (!data.AddAuthor(entry)) return Results.Conflict(new { error = "exists" });

            var state = data.GetOrCreateSyncState(userId);
            state.Priority = entry.Priority;
            scheduler.EnsureInitialized(state, entry.Priority);
            data.PersistAll();
            return Results.Ok(new { ok = true });
        });

        admin.MapPatch("/authors", (string? userId, AppData data, Scheduler scheduler,
            [FromBody] AuthorPatchRequest req) =>
        {
            if (!uint.TryParse(userId, out var uid)) return Results.BadRequest(new { error = "invalid_id" });
            if (data.GetAuthor(uid) is null) return Results.NotFound(new { error = "not_found" });

            // 不接受外部改名：Name 字段只能由同步流程从 profile 写入。
            data.UpdateAuthor(uid, a =>
            {
                if (req.Priority is not null) a.Priority = Math.Clamp(req.Priority.Value, 0, 10);
                if (req.Enabled is not null) a.Enabled = req.Enabled.Value;
                if (req.NovelsEnabled is not null) a.NovelsEnabled = req.NovelsEnabled;
                if (req.Note is not null) a.Note = req.Note;
            });

            var updated = data.GetAuthor(uid)!;
            var state = data.GetOrCreateSyncState(uid);
            state.Priority = updated.Priority;
            scheduler.Recompute(state, updated.Priority);
            data.PersistAll();

            return Results.Ok(new { ok = true });
        });

        admin.MapDelete("/authors", (string? userId, AppData data) =>
        {
            if (!uint.TryParse(userId, out var uid)) return Results.BadRequest(new { error = "invalid_id" });
            if (!data.RemoveAuthor(uid)) return Results.NotFound(new { error = "not_found" });
            data.PersistAll();
            return Results.Ok(new { ok = true });
        });

        // userId 缺省时触发全局同步；指定 userId 时只排队该作者的某个通道。
        admin.MapPost("/run", (string? userId, string? lane, AppData data, Orchestrator orchestrator) =>
        {
            if (string.IsNullOrWhiteSpace(userId))
            {
                orchestrator.RequestRun();
                return Results.Ok(new { ok = true });
            }

            if (!uint.TryParse(userId, out var uid)) return Results.BadRequest(new { error = "invalid_id" });
            if (data.GetAuthor(uid) is null) return Results.NotFound(new { error = "not_found" });
            var l = lane == Constants.LaneNovel ? Constants.LaneNovel : Constants.LaneIllust;
            data.EnqueueManual(uid, l);
            orchestrator.RequestRun();
            return Results.Ok(new { ok = true });
        });

        admin.MapGet("/settings", (SettingsService settings) =>
        {
            var s = settings.Current;
            return Results.Ok(new
            {
                s.SaveBasePath,
                s.NeedAI,
                s.ApiRequestDelay,
                s.Init429Delay,
                s.DownloadConcurrency,
                s.Profile404Threshold,
                s.Illust,
                s.Novel,
                Web = new { s.Web.Enabled, s.Web.Host, s.Web.Port, s.Web.PathBase, s.Web.SessionMinutes },
                s.Logging,
            });
        });

        // ---------------------------------------------------------------- page routes
        var pages = new[] { "artworks", "admin", "artwork" };        foreach (var page in pages)
        {
            var route = JoinPath(basePath, page);
            var file = page + ".html";
            app.MapGet(route, (HttpContext ctx) => PageResult(wwwroot, ctx, file));
        }

        // 根路径（带子目录时）重定向到配置的入口。
        // 注意：不要为 "{basePath}/" 注册重定向，否则会遮蔽 DefaultFiles 的目录索引。
        if (basePath != "/")
        {
            app.MapGet("/", () => Results.Redirect(basePath));
        }

        // 实时数据通道
        LiveSocket.Map(app, basePath);
    }

    private static IResult PageResult(string wwwroot, HttpContext ctx, string file)
    {
        var physical = Path.Combine(wwwroot, file);
        if (!File.Exists(physical)) return Results.NotFound(new { error = "page_missing", file });

        ctx.Response.Headers.CacheControl = "no-cache";
        return Results.File(physical, "text/html; charset=utf-8");
    }

    private static string? FileUrl(string? relative, string basePath = "/")
        => string.IsNullOrEmpty(relative) ? null : JoinPath(basePath, "api/file") + "?p=" + Uri.EscapeDataString(relative);

    /// <summary>
    /// 把 updates 里记录的 cas://&lt;sha256&gt; 引用转成可访问的 API 地址。
    /// 无值或格式非法时返回 null，调用方会退回归档目录路径。
    /// </summary>
    private static string? CasUrl(string basePath, string? casRef)
    {
        var sha = CasStore.ParseUrl(casRef);
        return sha is null ? null : JoinPath(basePath, "api/noveldb") + "?p=" + sha;
    }

    private static LaneDto ToLane(LaneState l) => new(
        Math.Round(l.IntervalMs, 2), Math.Round(l.BaseIntervalMs, 2), l.NextDueAtMs, l.LastRunAtMs,
        l.LastActivityAtMs, Math.Round(l.Activity, 4), l.StaleCount, l.RunCount, l.TotalWorks, l.DownloadedWorks);

    /// <summary>
    /// 收集一部作品的全部本地文件，按 ZIP 内的相对路径登记。
    /// 图片/漫画：{id}_idx.json + {id}_p*.ext；动图：+ {id}_ugoira.json + zip；小说：+ {id}.txt + 封面。
    /// </summary>
    private static void CollectWorkFiles(AppData data, DailyUpdateItem item, ZipStreamBuilder builder)
    {
        if (item.JsonPath is null) return;

        var indexFull = Path.Combine(data.SaveBasePath, item.JsonPath);
        var dir = Path.GetDirectoryName(indexFull);
        if (string.IsNullOrEmpty(dir)) return;

        // 作品 JSON 本身
        builder.AddFile($"{item.WorkId}_idx.json", indexFull);

        if (item.Kind == Constants.KindNovel)
        {
            builder.AddFile($"{item.WorkId}.txt", Path.Combine(dir, $"{item.WorkId}.txt"));
            builder.AddFile($"{item.WorkId}_cover.jpg", Path.Combine(dir, $"{item.WorkId}_cover.jpg"));
            return;
        }

        if (item.Kind == Constants.KindUgoira)
        {
            builder.AddFile($"{item.WorkId}_ugoira.json", Path.Combine(dir, $"{item.WorkId}_ugoira.json"));

            // 动画 zip：名称来自 ugoira metadata，这里直接找目录下的 zip。
            if (Directory.Exists(dir))
            {
                foreach (var zip in Directory.EnumerateFiles(dir, "*.zip"))
                {
                    var name = Path.GetFileName(zip);
                    // 只取该作品的 zip（{id}.zip 或 {id}_ugoira*.zip）
                    if (name.StartsWith(item.WorkId, StringComparison.Ordinal))
                        builder.AddFile(name, zip);
                }
            }

            return;
        }

        // 图片 / 漫画：所有分页原图
        if (Directory.Exists(dir))
        {
            foreach (var file in Directory.EnumerateFiles(dir, $"{item.WorkId}_p*"))
            {
                var name = Path.GetFileName(file);
                var stem = Path.GetFileNameWithoutExtension(name);

                // 排除 * _idx.json 之类的非分页文件
                if (stem.EndsWith("_idx", StringComparison.OrdinalIgnoreCase)) continue;

                builder.AddFile(name, file);
            }
        }
    }

    /// <summary>阻止 ../ 越界访问。</summary>
    private static string? SafeResolve(string basePath, string? relative)
    {
        if (string.IsNullOrWhiteSpace(relative)) return null;
        try
        {
            var root = Path.GetFullPath(basePath);
            var full = Path.GetFullPath(Path.Combine(root, relative.Replace('\\', '/')));
            if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase)) return null;
            return full;
        }
        catch
        {
            return null;
        }
    }

    private static string ContentTypeFor(string path)
    {
        var ext = Path.GetExtension(path).ToLowerInvariant();
        return ext switch
        {
            ".png" => "image/png",
            ".jpg" or ".jpeg" => "image/jpeg",
            ".gif" => "image/gif",
            ".webp" => "image/webp",
            ".avif" => "image/avif",
            ".zip" => "application/zip",
            ".json" => "application/json; charset=utf-8",
            ".txt" => "text/plain; charset=utf-8",
            _ => "application/octet-stream",
        };
    }

    private static List<ArtworkPageDto> ReadIllustPages(AppData data, DailyUpdateItem item, string basePath)
    {
        var pages = new List<ArtworkPageDto>();
        var dir = Path.GetDirectoryName(item.PreviewPath ?? "");
        if (string.IsNullOrEmpty(dir)) return pages;

        var absoluteDir = Path.Combine(data.SaveBasePath, dir);
        if (!Directory.Exists(absoluteDir)) return pages;

        // 动图：zip 不是可展示的帧，页面用专门的播放器处理，这里不返回 pages。
        if (item.Kind == Constants.KindUgoira) return pages;

        var candidates = Directory.EnumerateFiles(absoluteDir, $"{item.WorkId}_p*")
            .Where(f => !Path.GetFileNameWithoutExtension(f).EndsWith("_idx", StringComparison.OrdinalIgnoreCase))
            .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (candidates.Count == 0)
        {
            if (!string.IsNullOrEmpty(item.PreviewPath))
            {
                var rel = item.PreviewPath.Replace('\\', '/');
                pages.Add(new ArtworkPageDto(0, FileUrl(rel, basePath)!, Path.GetFileName(rel)));
            }
            return pages;
        }

        var index = 0;
        foreach (var file in candidates)
        {
            var rel = Path.GetRelativePath(data.SaveBasePath, file).Replace('\\', '/');
            pages.Add(new ArtworkPageDto(index++, FileUrl(rel, basePath)!, Path.GetFileName(file)));
        }

        return pages;
    }

    /// <summary>
    /// 读取动图播放信息：zip 内帧顺序与每帧时长来自 {id}_ugoira.json 的 frames。
    /// 前端负责下载 zip、解压并播放。
    /// </summary>
    private static UgoiraInfoDto? ReadUgoiraInfo(AppData data, DailyUpdateItem item, string basePath)
    {
        if (item.JsonPath is null) return null;

        var dir = Path.GetDirectoryName(item.JsonPath);
        if (string.IsNullOrEmpty(dir)) return null;

        var metaPath = Path.Combine(data.SaveBasePath, dir, $"{item.WorkId}_ugoira.json");
        var zipPath = item.PreviewPath is null
            ? null
            : Path.Combine(data.SaveBasePath, item.PreviewPath);

        if (zipPath is null || !File.Exists(zipPath)) return null;

        var frames = new List<UgoiraFrameDto>();
        if (File.Exists(metaPath))
        {
            try
            {
                var meta = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(metaPath))?["body"];
                if (meta?["frames"] is System.Text.Json.Nodes.JsonArray arr)
                {
                    foreach (var node in arr)
                    {
                        var file = node?["file"]?.GetValue<string>();
                        var delay = node?["delay"]?.GetValue<int>() ?? 100;
                        if (!string.IsNullOrEmpty(file))
                            frames.Add(new UgoiraFrameDto(file, delay));
                    }
                }
            }
            catch
            {
                // metadata 损坏时不阻塞页面，返回空帧让前端提示
            }
        }

        var zipRel = Path.GetRelativePath(data.SaveBasePath, zipPath).Replace('\\', '/');
        return new UgoiraInfoDto(
            FileUrl(zipRel, basePath)!,
            frames,
            item.Width,
            item.Height,
            frames.Sum(f => f.DelayMs));
    }

    /// <summary>读取小说正文。优先 {id}.txt；缺失时从原始 JSON 的 content 回退。</summary>
    private static string? Str(System.Text.Json.Nodes.JsonNode? node)
    {
        if (node is null) return null;
        try { return node.GetValue<string>(); }
        catch { return null; }
    }

    private static bool Bool(System.Text.Json.Nodes.JsonNode? node)
    {
        if (node is null) return false;
        try { return node.GetValue<bool>(); }
        catch { return false; }
    }

    /// <summary>
    /// 读取作者主页信息。优先读取作品目录下的 profile.json（Pixiv 原装数据），
    /// 缺失时用 Authors.json 里的名字兜底。
    /// </summary>
    private static AuthorProfileDto? ReadAuthorProfile(AppData data, uint userId, string basePath)
    {
        var entry = data.GetAuthor(userId);

        var root = data.SaveBasePath;
        string? folder = null;

        // 优先用 Authors.json 中的作者名推导目录名（{name} [{id}]），命中即用。
        if (!string.IsNullOrWhiteSpace(entry?.Name))
        {
            var expected = Path.Combine(root, FileNameHelper.AuthorFolderName(entry.Name, userId));
            if (Directory.Exists(expected)) folder = expected;
        }

        System.Text.Json.Nodes.JsonNode? body = null;

        if (folder is not null)
        {
            var profilePath = Path.Combine(folder, "profile.json");
            if (File.Exists(profilePath))
            {
                try
                {
                    body = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(profilePath))?["body"];
                }
                catch
                {
                    body = null;
                }
            }
        }
        else if (Directory.Exists(root))
        {
            // 兜底：目录名可能因作者改名而与 Authors.json 不一致，扫描所有以 [id] 结尾的目录，
            // 取 profile.json 中 userId 完全匹配的那个。
            foreach (var dir in Directory.EnumerateDirectories(root))
            {
                if (!dir.EndsWith($"[{userId}]", StringComparison.Ordinal)) continue;

                var candidate = Path.Combine(dir, "profile.json");
                if (!File.Exists(candidate)) continue;

                try
                {
                    var node = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(candidate))?["body"];
                    if (Str(node?["userId"]) == userId.ToString())
                    {
                        folder = dir;
                        body = node;
                        break;
                    }
                }
                catch
                {
                    // 跳过损坏文件
                }            }
        }

        if (body is null && entry is null) return null;

        var name = Str(body?["name"]) ?? entry?.Name ?? userId.ToString();

        int illustCount = 0, mangaCount = 0, novelCount = 0;
        if (folder is not null)
        {
            var listPath = Path.Combine(folder, "list.json");
            if (File.Exists(listPath))
            {
                try
                {
                    var listBody = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(listPath))?["body"];
                    illustCount = (listBody?["illusts"] as System.Text.Json.Nodes.JsonObject)?.Count ?? 0;
                    mangaCount = (listBody?["manga"] as System.Text.Json.Nodes.JsonObject)?.Count ?? 0;
                    novelCount = (listBody?["novels"] as System.Text.Json.Nodes.JsonObject)?.Count ?? 0;
                }
                catch
                {
                    // 统计失败不影响主页展示
                }
            }
        }

        // 头像与背景图在同步时已落盘为 avatar.png / bg.png，优先用本地文件。
        var avatarLocal = folder is not null && File.Exists(Path.Combine(folder, "avatar.png"))
            ? FileUrl(Path.GetRelativePath(root, Path.Combine(folder, "avatar.png")).Replace('\\', '/'), basePath)
            : null;

        var bgLocal = folder is not null && File.Exists(Path.Combine(folder, "bg.png"))
            ? FileUrl(Path.GetRelativePath(root, Path.Combine(folder, "bg.png")).Replace('\\', '/'), basePath)
            : null;

        return new AuthorProfileDto(
            userId,
            name,
            Str(body?["account"]),
            Str(body?["comment"]),
            Str(body?["webpage"]),
            Str(body?["twitter"]),
            Str(body?["region"]),
            illustCount,
            mangaCount,
            novelCount,
            avatarLocal,
            bgLocal,
            Bool(body?["isPremium"]),
            Bool(body?["isFollowed"]));
    }

    private static NovelInfoDto? ReadNovelInfo(AppData data, DailyUpdateItem item, string basePath)
    {
        // 优先读 CAS 快照：归档目录的 txt / json 会被后续更新原地覆盖，
        // 只有 CAS 里的那一份才是「本条 updates 记录对应」的版本。
        string? text = null;

        var textCas = data.NovelCas.ReadText(CasStore.ParseUrl(item.TextUrl));
        if (textCas is not null)
        {
            text = textCas;
        }
        else if (item.JsonPath is not null)
        {
            // 兜底：老条目没有 CAS 引用时，退回读归档目录的 txt。
            var dir = Path.GetDirectoryName(item.JsonPath);
            if (!string.IsNullOrEmpty(dir))
            {
                var textPath = Path.Combine(data.SaveBasePath, dir, item.WorkId + ".txt");
                if (File.Exists(textPath)) text = File.ReadAllText(textPath);
            }
        }

        string? description = null;
        string? seriesTitle = null;
        var tags = new List<string>();

        // JSON 同样优先取 CAS 快照。
        string? jsonText = null;
        var jsonCasPath = data.NovelCas.ResolvePath(CasStore.ParseUrl(item.JsonUrl));
        if (jsonCasPath is not null)
        {
            try { jsonText = File.ReadAllText(jsonCasPath); }
            catch { jsonText = null; }
        }

        if (jsonText is null && item.JsonPath is not null)
        {
            var jsonPath = Path.Combine(data.SaveBasePath, item.JsonPath);
            if (File.Exists(jsonPath))
            {
                try { jsonText = File.ReadAllText(jsonPath); }
                catch { jsonText = null; }
            }
        }

        if (jsonText is not null)
        {
            try
            {
                var body = System.Text.Json.Nodes.JsonNode.Parse(jsonText)?["body"];
                if (body is not null)
                {
                    text ??= WorkMeta.Str(body["content"]);
                    description = WorkMeta.ReadDescription(body);
                    seriesTitle = WorkMeta.ReadSeriesTitle(body);

                    var details = WorkMeta.ReadTagDetails(body);
                    if (details is not null) tags.AddRange(details.Select(t => t.Name));
                }
            }
            catch
            {
                // 原始 JSON 损坏时仍然返回已存在的正文
            }
        }

        if (string.IsNullOrEmpty(text)) return null;

        return new NovelInfoDto(text, text.Length, description, seriesTitle,
            tags.Count == 0 ? null : tags,
            item.TextUrl,
            CasUrl(basePath, item.TextUrl),
            CasUrl(basePath, item.DiffUrl));
    }
}

public sealed class LoginRequest
{
    public string? Password { get; set; }
}

public sealed class AuthorUpsertRequest
{
    public long UserId { get; set; }
    public int Priority { get; set; }
    public bool Enabled { get; set; } = true;
    public bool? NovelsEnabled { get; set; }
    public string? Note { get; set; }
}

public sealed class AuthorPatchRequest
{
    public int? Priority { get; set; }
    public bool? Enabled { get; set; }
    public bool? NovelsEnabled { get; set; }
    public string? Note { get; set; }
}











