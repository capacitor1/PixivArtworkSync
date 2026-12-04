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
                    MediaUrl(i.PreviewPath, basePath),
                    i.Bytes, i.Changed, i.DownloadedAtMs, i.Tags, i.Width, i.Height))
                .ToList();

            return Results.Ok(new { date = target, items });
        });

        api.MapGet("/artworks/{kind}/{workId}", (string kind, string workId, AppData data) =>
        {
            var item = data.FindWork(kind, workId);
            if (item is null) return Results.NotFound(new { error = "not_found" });

            var isNovel = kind == Constants.KindNovel;
            var pages = isNovel ? [] : ReadIllustPages(data, item, basePath);
            var novel = isNovel ? ReadNovelInfo(data, item) : null;
            var ugoira = kind == Constants.KindUgoira ? ReadUgoiraInfo(data, item, basePath) : null;

            return Results.Ok(new ArtworkDetailDto(
                item.WorkId, item.Kind, item.AuthorId, item.AuthorName, item.XRestrict, item.Title, item.PageCount,
                item.DownloadedAtMs, item.Changed, item.Tags, pages, novel?.Text,
                MediaUrl(item.CoverPath, basePath),
                JsonUrl(item.JsonPath, basePath),
                novel, ugoira));
        });

        // 本地原图。使用查询参数避免 %2F 被路由解码导致的越界问题。
        api.MapGet("/media", (string? p, AppData data) =>
        {
            var full = SafeResolve(data.SaveBasePath, p);
            if (full is null || !File.Exists(full)) return Results.NotFound();
            return Results.File(full, ContentTypeFor(full), enableRangeProcessing: true);
        });

        // 原装 JSON（未修改），供详情页展示。
        api.MapGet("/json", (string? p, AppData data) =>
        {
            var full = SafeResolve(data.SaveBasePath, p);
            if (full is null || !File.Exists(full)) return Results.NotFound();
            return Results.File(full, "application/json; charset=utf-8", enableRangeProcessing: true);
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

            var entry = new AuthorEntry
            {
                UserId = userId,
                Name = req.Name,
                Priority = Math.Clamp(req.Priority, 0, 10),
                Enabled = req.Enabled,
                NovelsEnabled = req.NovelsEnabled,
                Note = req.Note,
                AddedAtMs = Scheduler.Now,
            };

            if (!data.AddAuthor(entry)) return Results.Conflict(new { error = "exists" });

            var state = data.GetOrCreateSyncState(userId);
            state.Name = req.Name;
            state.Priority = entry.Priority;
            scheduler.EnsureInitialized(state, entry.Priority);
            data.PersistAll();
            return Results.Ok(new { ok = true });
        });

        admin.MapPatch("/authors/{userId}", (string userId, AppData data, Scheduler scheduler,
            [FromBody] AuthorPatchRequest req) =>
        {
            if (!uint.TryParse(userId, out var uid)) return Results.BadRequest(new { error = "invalid_id" });
            if (data.GetAuthor(uid) is null) return Results.NotFound(new { error = "not_found" });

            data.UpdateAuthor(uid, a =>
            {
                if (req.Name is not null) a.Name = req.Name;
                if (req.Priority is not null) a.Priority = Math.Clamp(req.Priority.Value, 0, 10);
                if (req.Enabled is not null) a.Enabled = req.Enabled.Value;
                if (req.NovelsEnabled is not null) a.NovelsEnabled = req.NovelsEnabled;
                if (req.Note is not null) a.Note = req.Note;
            });

            var updated = data.GetAuthor(uid)!;
            var state = data.GetOrCreateSyncState(uid);
            state.Priority = updated.Priority;
            state.Name = updated.Name ?? state.Name;
            scheduler.Recompute(state, updated.Priority);
            data.PersistAll();

            return Results.Ok(new { ok = true });
        });

        admin.MapDelete("/authors/{userId}", (string userId, AppData data) =>
        {
            if (!uint.TryParse(userId, out var uid)) return Results.BadRequest(new { error = "invalid_id" });
            if (!data.RemoveAuthor(uid)) return Results.NotFound(new { error = "not_found" });
            data.PersistAll();
            return Results.Ok(new { ok = true });
        });

        admin.MapPost("/authors/{userId}/run", (string userId, string? lane, AppData data,
            Orchestrator orchestrator) =>
        {
            if (!uint.TryParse(userId, out var uid)) return Results.BadRequest(new { error = "invalid_id" });
            if (data.GetAuthor(uid) is null) return Results.NotFound(new { error = "not_found" });
            var l = lane == Constants.LaneNovel ? Constants.LaneNovel : Constants.LaneIllust;
            data.EnqueueManual(uid, l);
            orchestrator.RequestRun();
            return Results.Ok(new { ok = true });
        });

        admin.MapPost("/run", (Orchestrator orchestrator) =>
        {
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

    private static string? MediaUrl(string? relative, string basePath = "/")
        => string.IsNullOrEmpty(relative) ? null : JoinPath(basePath, "api/media") + "?p=" + Uri.EscapeDataString(relative);

    private static string? JsonUrl(string? relative, string basePath = "/")
        => string.IsNullOrEmpty(relative) ? null : JoinPath(basePath, "api/json") + "?p=" + Uri.EscapeDataString(relative);

    private static LaneDto ToLane(LaneState l) => new(
        Math.Round(l.IntervalMs, 2), Math.Round(l.BaseIntervalMs, 2), l.NextDueAtMs, l.LastRunAtMs,
        l.LastActivityAtMs, Math.Round(l.Activity, 4), l.StaleCount, l.RunCount, l.TotalWorks, l.DownloadedWorks);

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
                pages.Add(new ArtworkPageDto(0, MediaUrl(rel, basePath)!, Path.GetFileName(rel)));
            }
            return pages;
        }

        var index = 0;
        foreach (var file in candidates)
        {
            var rel = Path.GetRelativePath(data.SaveBasePath, file).Replace('\\', '/');
            pages.Add(new ArtworkPageDto(index++, MediaUrl(rel, basePath)!, Path.GetFileName(file)));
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
            MediaUrl(zipRel, basePath)!,
            frames,
            item.Width,
            item.Height,
            frames.Sum(f => f.DelayMs));
    }

    /// <summary>读取小说正文。优先 {id}.txt；缺失时从原始 JSON 的 content 回退。</summary>
    private static NovelInfoDto? ReadNovelInfo(AppData data, DailyUpdateItem item)
    {
        if (item.JsonPath is null) return null;

        var dir = Path.GetDirectoryName(item.JsonPath);
        if (string.IsNullOrEmpty(dir)) return null;

        var jsonPath = Path.Combine(data.SaveBasePath, item.JsonPath);
        var textPath = Path.Combine(data.SaveBasePath, dir, item.WorkId + ".txt");

        string? text = File.Exists(textPath) ? File.ReadAllText(textPath) : null;
        string? description = null;
        string? seriesTitle = null;
        var tags = new List<string>();

        if (File.Exists(jsonPath))
        {
            try
            {
                var body = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(jsonPath))?["body"];
                if (body is not null)
                {
                    text ??= body["content"]?.GetValue<string>();
                    description = body["description"]?.GetValue<string>();
                    seriesTitle = body["seriesNavData"]?["title"]?.GetValue<string>()
                                  ?? body["seriesTitle"]?.GetValue<string>();

                    if (body["tags"]?["tags"] is System.Text.Json.Nodes.JsonArray arr)
                    {
                        foreach (var node in arr)
                        {
                            var tag = node?["tag"]?.GetValue<string>();
                            if (!string.IsNullOrEmpty(tag)) tags.Add(tag);
                        }
                    }
                }
            }
            catch
            {
                // 原始 JSON 损坏时仍然返回已存在的 txt
            }
        }

        if (string.IsNullOrEmpty(text)) return null;

        return new NovelInfoDto(text, text.Length, description, seriesTitle,
            tags.Count == 0 ? null : tags);
    }
}

public sealed class LoginRequest
{
    public string? Password { get; set; }
}

public sealed class AuthorUpsertRequest
{
    public long UserId { get; set; }
    public string? Name { get; set; }
    public int Priority { get; set; }
    public bool Enabled { get; set; } = true;
    public bool? NovelsEnabled { get; set; }
    public string? Note { get; set; }
}

public sealed class AuthorPatchRequest
{
    public string? Name { get; set; }
    public int? Priority { get; set; }
    public bool? Enabled { get; set; }
    public bool? NovelsEnabled { get; set; }
    public string? Note { get; set; }
}









