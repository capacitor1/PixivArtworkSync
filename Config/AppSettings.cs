using System.Text.Json.Serialization;

namespace PixivArtworkSync.Config;

public sealed class AppSettings
{
    [JsonPropertyName("cookie")]
    public string? Cookie { get; set; }

    [JsonPropertyName("saveBasePath")]
    public string? SaveBasePath { get; set; }

    [JsonPropertyName("needAI")]
    public bool NeedAI { get; set; } = true;

    /// <summary>作者列表文件（JSON 数组，UTF-8）。相对路径基于程序目录。</summary>
    [JsonPropertyName("authorListPath")]
    public string AuthorListPath { get; set; } = "Authors.json";

    [JsonPropertyName("apiRequestDelay")]
    public int ApiRequestDelay { get; set; } = 1000;

    [JsonPropertyName("init429Delay")]
    public int Init429Delay { get; set; } = 30_000;

    /// <summary>同时进行的文件下载数。</summary>
    [JsonPropertyName("downloadConcurrency")]
    public int DownloadConcurrency { get; set; } = 32;

    /// <summary>连续多少次 profile 404 后自动移除作者。</summary>
    [JsonPropertyName("profile404Threshold")]
    public int Profile404Threshold { get; set; } = 3;

    /// <summary>
    /// 任务合并窗口（毫秒）。
    ///
    /// 当最早的任务到期时，会顺带把该时刻之后 N 毫秒内即将到期的任务一并执行，
    /// 避免“多数任务挨得很近但不同时”导致频繁启动一两个任务的碎片化运行。
    /// 0 表示不合并。
    /// </summary>
    [JsonPropertyName("taskMergeWindowMs")]
    public int TaskMergeWindowMs { get; set; } = 600_000;

    /// <summary>
    /// 同步失败（404 / 异常）后的重试间隔（毫秒）。
    /// 需要足够短，才能让连续 404 在合理时间内凑满删除阈值。
    /// </summary>
    [JsonPropertyName("failureRetryMs")]
    public int FailureRetryMs { get; set; } = 10 * 60 * 1000;

    /// <summary>精确统计流量保留小时数（写入 SyncDatabase，供折线图长期展示）。</summary>
    [JsonPropertyName("trafficHistoryHours")]
    public int TrafficHistoryHours { get; set; } = 72;

    [JsonPropertyName("illust")]
    public IllustPolicy Illust { get; set; } = new();

    [JsonPropertyName("novel")]
    public NovelPolicy Novel { get; set; } = new();

    [JsonPropertyName("web")]
    public WebPolicy Web { get; set; } = new();

    [JsonPropertyName("logging")]
    public LoggingPolicy Logging { get; set; } = new();

    /// <summary>补齐 null 值并夹紧到合理范围。</summary>
    public AppSettings Normalize()
    {
        Illust ??= new();
        Novel ??= new();
        Web ??= new();
        Logging ??= new();

        if (DownloadConcurrency <= 0) DownloadConcurrency = 32;
        if (ApiRequestDelay < 0) ApiRequestDelay = 0;
        if (Init429Delay <= 0) Init429Delay = 30_000;
        if (Profile404Threshold <= 0) Profile404Threshold = 3;
        FailureRetryMs = Math.Clamp(FailureRetryMs, 60_000, 24 * 3600 * 1000);
        TaskMergeWindowMs = Math.Clamp(TaskMergeWindowMs, 0, 6 * 3600 * 1000);
        if (TrafficHistoryHours < 72) TrafficHistoryHours = 72;

        Illust.Normalize();
        Novel.Normalize();
        Web.Normalize();
        return this;
    }

    /// <summary>返回落盘绝对路径。</summary>
    public string ResolveSaveBasePath(string appDir)
    {
        var raw = string.IsNullOrWhiteSpace(SaveBasePath) ? appDir : SaveBasePath!;
        return Path.GetFullPath(Path.IsPathRooted(raw) ? raw : Path.Combine(appDir, raw));
    }

    public string ResolveAuthorListPath(string appDir)
    {
        var raw = string.IsNullOrWhiteSpace(AuthorListPath) ? "Authors.json" : AuthorListPath;
        return Path.GetFullPath(Path.IsPathRooted(raw) ? raw : Path.Combine(appDir, raw));
    }
}

public sealed class IllustPolicy
{
    [JsonPropertyName("initialIntervalMs")]
    public long InitialIntervalMs { get; set; } = 2L * 24 * 3600 * 1000;

    [JsonPropertyName("minIntervalMs")]
    public long MinIntervalMs { get; set; } = 6L * 3600 * 1000;

    [JsonPropertyName("maxIntervalMs")]
    public long MaxIntervalMs { get; set; } = 30L * 24 * 3600 * 1000;

    /// <summary>优先级 10 相对 0 的间隔缩短比例（0~0.9）。</summary>
    [JsonPropertyName("priorityInfluence")]
    public double PriorityInfluence { get; set; } = 0.6;

    /// <summary>“作品更新很活跃”的参考速率（件/天），用于饱和映射。</summary>
    [JsonPropertyName("activityReferencePerDay")]
    public double ActivityReferencePerDay { get; set; } = 2.0;

    /// <summary>智能调整的平滑系数（0~1，越大越灵敏）。</summary>
    [JsonPropertyName("smoothing")]
    public double Smoothing { get; set; } = 0.4;

    /// <summary>每次无更新时额外的间隔膨胀系数。</summary>
    [JsonPropertyName("staleGrowth")]
    public double StaleGrowth { get; set; } = 0.35;

    internal void Normalize()
    {
        if (InitialIntervalMs <= 0) InitialIntervalMs = 2L * 24 * 3600 * 1000;
        if (MinIntervalMs <= 0) MinIntervalMs = 6L * 3600 * 1000;
        if (MaxIntervalMs < MinIntervalMs) MaxIntervalMs = 30L * 24 * 3600 * 1000;
        InitialIntervalMs = Math.Clamp(InitialIntervalMs, MinIntervalMs, MaxIntervalMs);
        PriorityInfluence = Math.Clamp(PriorityInfluence, 0, 0.9);
        ActivityReferencePerDay = Math.Max(0.05, ActivityReferencePerDay);
        Smoothing = Math.Clamp(Smoothing, 0.05, 1);
        StaleGrowth = Math.Clamp(StaleGrowth, 0, 2);
    }
}

public sealed class NovelPolicy
{
    [JsonPropertyName("enabled")]
    public bool Enabled { get; set; } = true;

    [JsonPropertyName("initialIntervalMs")]
    public long InitialIntervalMs { get; set; } = 2L * 24 * 3600 * 1000;

    [JsonPropertyName("minIntervalMs")]
    public long MinIntervalMs { get; set; } = 12L * 3600 * 1000;

    [JsonPropertyName("maxIntervalMs")]
    public long MaxIntervalMs { get; set; } = 30L * 24 * 3600 * 1000;

    [JsonPropertyName("priorityInfluence")]
    public double PriorityInfluence { get; set; } = 0.6;

    [JsonPropertyName("activityReferencePerDay")]
    public double ActivityReferencePerDay { get; set; } = 1.0;

    /// <summary>已有小说内容被更新（hash 变化）在活跃度中的权重。</summary>
    [JsonPropertyName("contentChangeWeight")]
    public double ContentChangeWeight { get; set; } = 2.0;

    [JsonPropertyName("smoothing")]
    public double Smoothing { get; set; } = 0.4;

    [JsonPropertyName("staleGrowth")]
    public double StaleGrowth { get; set; } = 0.35;

    internal void Normalize()
    {
        if (InitialIntervalMs <= 0) InitialIntervalMs = 2L * 24 * 3600 * 1000;
        if (MinIntervalMs <= 0) MinIntervalMs = 12L * 3600 * 1000;
        if (MaxIntervalMs < MinIntervalMs) MaxIntervalMs = 30L * 24 * 3600 * 1000;
        InitialIntervalMs = Math.Clamp(InitialIntervalMs, MinIntervalMs, MaxIntervalMs);
        PriorityInfluence = Math.Clamp(PriorityInfluence, 0, 0.9);
        ActivityReferencePerDay = Math.Max(0.05, ActivityReferencePerDay);
        ContentChangeWeight = Math.Clamp(ContentChangeWeight, 1, 10);
        Smoothing = Math.Clamp(Smoothing, 0.05, 1);
        StaleGrowth = Math.Clamp(StaleGrowth, 0, 2);
    }
}

public sealed class WebPolicy
{
    [JsonPropertyName("enabled")]
    public bool Enabled { get; set; } = true;

    [JsonPropertyName("host")]
    public string Host { get; set; } = "localhost";

    [JsonPropertyName("port")]
    public int Port { get; set; } = 59002;

    /// <summary>站点子路径，例如 "/" 或 "/pixiv/"。必须以 / 开头和结尾。</summary>
    /// <summary>站点子路径，例如 "/pixiv/" 或 "/"。规范化后必须以 / 开头和结尾。</summary>
    [JsonPropertyName("pathBase")]
    public string PathBase { get; set; } = "/pixiv/";

    /// <summary>管理页密码。</summary>
    [JsonPropertyName("adminPassword")]
    public string AdminPassword { get; set; } = "changeme";

    [JsonPropertyName("sessionMinutes")]
    public int SessionMinutes { get; set; } = 240;

    internal void Normalize()
    {
        if (string.IsNullOrWhiteSpace(Host)) Host = "localhost";
        if (Port is <= 0 or > 65535) Port = 59002;
        if (string.IsNullOrWhiteSpace(PathBase) || PathBase == "/") PathBase = "/";
        else
        {
            PathBase = "/" + PathBase.Trim('/') + "/";
        }
        if (string.IsNullOrEmpty(AdminPassword)) AdminPassword = "changeme";
        if (SessionMinutes <= 0) SessionMinutes = 240;
    }
}

public sealed class LoggingPolicy
{
    [JsonPropertyName("enabled")]
    public bool Enabled { get; set; } = true;

    /// <summary>同时把日志写到控制台（默认关闭，保持静默运行）。</summary>
    [JsonPropertyName("console")]
    public bool Console { get; set; }

    [JsonPropertyName("retainDays")]
    public int RetainDays { get; set; } = 30;
}

