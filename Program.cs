using System.Text.Json;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.Extensions.FileProviders;
using PixivArtworkSync.Config;
using PixivArtworkSync.Core;
using PixivArtworkSync.Web;

var appDir = AppContext.BaseDirectory;
Directory.SetCurrentDirectory(appDir);

var settings = new SettingsService(appDir);
var log = new LogService(appDir, settings.Current.Logging.Enabled, settings.Current.Logging.Console,
    settings.Current.Logging.RetainDays);
log.Prune();

var data = new AppData(settings);
var stats = new StatsService();
var scheduler = new Scheduler(settings);
var pixiv = new PixivClient(settings, log, stats);
var download = new DownloadService(settings, log, stats);
var engine = new SyncEngine(settings, data, pixiv, download, stats, log, scheduler);
var orchestrator = new Orchestrator(settings, data, engine, scheduler, stats, log);
var auth = new AdminAuth(settings);

var web = settings.Current.Web;
var basePath = WebEndpoints.NormalizeBase(web.PathBase);

var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args,
    ContentRootPath = appDir,
    WebRootPath = Path.Combine(appDir, "wwwroot"),
});

builder.Logging.ClearProviders();
if (settings.Current.Logging.Console) builder.Logging.AddSimpleConsole(o => o.SingleLine = true);

builder.WebHost.ConfigureKestrel(options =>
{
    options.AddServerHeader = false;
    options.Limits.MaxRequestBodySize = 8 * 1024 * 1024;
});

builder.Services.Configure<JsonOptions>(o =>
{
    o.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
    o.SerializerOptions.WriteIndented = false;
});

builder.Services.AddSingleton(settings);
builder.Services.AddSingleton(log);
builder.Services.AddSingleton(data);
builder.Services.AddSingleton(stats);
builder.Services.AddSingleton(scheduler);
builder.Services.AddSingleton(pixiv);
builder.Services.AddSingleton(download);
builder.Services.AddSingleton(engine);
builder.Services.AddSingleton(orchestrator);
builder.Services.AddSingleton(auth);

var app = builder.Build();

// ------------------------------------------------ pipeline
// 统一异常处理：静默控制台，只写内部日志
app.Use(async (ctx, next) =>
{
    try
    {
        await next();
    }
    catch (OperationCanceledException) when (ctx.RequestAborted.IsCancellationRequested)
    {
        // 客户端主动断开（例如多线程下载器探测后重连），属于正常流程，不记录。
    }
    catch (IOException) when (ctx.RequestAborted.IsCancellationRequested)
    {
        // 同上：连接被对端关闭。
    }
    catch (Exception ex)
    {
        log.Error("WEB", $"{ctx.Request.Method} {ctx.Request.Path}: {ex}");
        if (!ctx.Response.HasStarted)
        {
            ctx.Response.StatusCode = 500;
            await ctx.Response.WriteAsJsonAsync(new { error = "internal_error" });
        }
    }
});

var wwwroot = Path.Combine(appDir, "wwwroot");
if (!Directory.Exists(wwwroot)) wwwroot = Path.Combine(app.Environment.ContentRootPath, "wwwroot");

// "/pixiv" → "/pixiv/"，让 DefaultFiles 能命中目录首页。
if (basePath != "/")
{
    var noSlash = basePath.TrimEnd('/');
    app.Use(async (ctx, next) =>
    {
        if (ctx.Request.Path == noSlash)
        {
            ctx.Response.Redirect(basePath, permanent: false);
            return;
        }
        await next();
    });
}

// StaticFile 的 RequestPath 不能以斜杠结尾（根路径用空串）。
var requestPath = basePath == "/" ? "" : basePath.TrimEnd('/');

// 静态资源挂在配置的子目录下。
app.UseDefaultFiles(new DefaultFilesOptions
{
    FileProvider = new PhysicalFileProvider(wwwroot),
    RequestPath = requestPath,
});

// WebSocket 必须在路由之前启用。
app.UseWebSockets(new WebSocketOptions
{
    KeepAliveInterval = TimeSpan.FromSeconds(30),
});

app.UseStaticFiles(new StaticFileOptions
{
    FileProvider = new PhysicalFileProvider(wwwroot),
    RequestPath = requestPath,
    OnPrepareResponse = ctx =>
    {
        // 前端资源不缓存，避免升级后浏览器仍运行旧脚本（否则会请求已删除的旧接口）。
        ctx.Context.Response.Headers.CacheControl = "no-store, no-cache, must-revalidate";
        ctx.Context.Response.Headers.Pragma = "no-cache";
    },
});

WebEndpoints.Map(app, basePath, wwwroot);

var cts = new CancellationTokenSource();
var loopTask = Task.Run(() => orchestrator.RunLoopAsync(cts.Token));

app.Lifetime.ApplicationStarted.Register(() =>
{
    log.Info("APP", $"PixivArtworkSync started. Base={basePath} Dir={appDir}");
});

app.Lifetime.ApplicationStopping.Register(() =>
{
    log.Info("APP", "Shutting down...");

    // 关键顺序：先踢掉 WebSocket 长连接。
    // 这些连接会一直挂在 Kestrel 的活跃请求里，主机要等它们结束才会真正退出；
    // 浏览器不主动断开的话，进程就会卡在关闭阶段（命令行窗口假死）。
    //
    // 注意：这里不能用 GetAwaiter().GetResult() 阻塞 —— 回调运行在主机的关闭
    // 路径上，而 CloseOutputAsync 需要 IO 线程完成，阻塞会与完成回调互等。
    // 改为起一个独立任务并限时等待。
    var closeTask = Task.Run(() => LiveSocket.CloseAllAsync(TimeSpan.FromSeconds(3)));

    orchestrator.Stop();
    try { cts.Cancel(); } catch { }

    // 同步循环的收尾与 WebSocket 关闭并行进行，总等待上限 20 秒。
    var waitAll = Task.WhenAll(closeTask, Task.Run(() => loopTask.Wait(TimeSpan.FromSeconds(20))));
    if (!waitAll.Wait(TimeSpan.FromSeconds(25)))
    {
        log.Warn("APP", "Shutdown wait timed out; forcing exit.");
    }

    data.PersistAll();
    engine.PersistIndexes();
    log.Info("APP", "Shutdown complete.");
});

app.Lifetime.ApplicationStopped.Register(() =>
{
    log.Info("APP", "Host stopped.");
});

app.Lifetime.ApplicationStopped.Register(() =>
{
    log.Info("APP", "Host stopped.");
});

try
{
    await app.RunAsync($"http://{web.Host}:{web.Port}");
}
catch (Exception ex)
{
    log.Error("APP", $"Fatal: {ex.Message}");
    return 1;
}
finally
{
    data.PersistAll();
    engine.PersistIndexes();
    pixiv.Dispose();
}

return 0;

