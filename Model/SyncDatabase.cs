using System.Text.Json.Serialization;

namespace PixivArtworkSync.Model;

/// <summary>
/// 智能同步数据库。以毫秒为单位存储高精度调度状态与长期压缩后的活跃度样本。
/// </summary>
public sealed class SyncDatabase
{
    [JsonPropertyName("version")]
    public int Version { get; set; } = 1;

    [JsonPropertyName("updatedAtMs")]
    public long UpdatedAtMs { get; set; }

    [JsonPropertyName("authors")]
    public Dictionary<uint, AuthorSyncState> Authors { get; set; } = [];

    [JsonPropertyName("traffic")]
    public TrafficHistory Traffic { get; set; } = new();
}

public sealed class AuthorSyncState
{
    [JsonPropertyName("userId")]
    public uint UserId { get; set; }

    [JsonPropertyName("name")]
    public string? Name { get; set; }

    [JsonPropertyName("priority")]
    public int Priority { get; set; }

    [JsonPropertyName("profile404Count")]
    public int Profile404Count { get; set; }

    [JsonPropertyName("lastProfileOkAtMs")]
    public long LastProfileOkAtMs { get; set; }

    [JsonPropertyName("illust")]
    public LaneState Illust { get; set; } = new();

    [JsonPropertyName("novel")]
    public LaneState Novel { get; set; } = new();

    /// <summary>因 AI 规则被永久跳过的作品 ID，避免反复请求 API。</summary>
    [JsonPropertyName("ignoredIllusts")]
    public List<uint> IgnoredIllusts { get; set; } = [];

    /// <summary>小说内容哈希（id -> 内容 sha256），用于检测旧小说被改动。</summary>
    [JsonPropertyName("novelHashes")]
    public Dictionary<string, string> NovelHashes { get; set; } = [];

    /// <summary>
    /// 真实发生过的同步任务（用于计划图回溯，最多保留 <c>Scheduler.MaxHistoryEntries</c> 条）。
    /// 每条的 AtMs 是任务开始时间；同一时刻的图片/小说会合并到一条记录。
    /// </summary>
    [JsonPropertyName("history")]
    public List<TaskRecord> History { get; set; } = [];
}

/// <summary>一条真实执行过的任务记录。</summary>
public sealed class TaskRecord
{
    [JsonPropertyName("t")]
    public long AtMs { get; set; }

    /// <summary>本次涉及的通道：illust / novel。</summary>
    [JsonPropertyName("l")]
    public List<string> Lanes { get; set; } = [];
}

/// <summary>一条同步通道（图片 / 小说）的调度状态。</summary>
public sealed class LaneState
{
    /// <summary>由活跃度/作品量推导出的基础间隔（不含优先级），单位毫秒。</summary>
    [JsonPropertyName("baseIntervalMs")]
    public double BaseIntervalMs { get; set; }

    /// <summary>实际生效的更新间隔（含优先级），单位毫秒（double 保证高精度）。</summary>
    [JsonPropertyName("intervalMs")]
    public double IntervalMs { get; set; }

    /// <summary>下一次计划检查时间（epoch ms）。</summary>
    [JsonPropertyName("nextDueAtMs")]
    public long NextDueAtMs { get; set; }

    [JsonPropertyName("lastRunAtMs")]
    public long LastRunAtMs { get; set; }

    [JsonPropertyName("lastActivityAtMs")]
    public long LastActivityAtMs { get; set; }

    /// <summary>平滑后的活跃度（加权作品/天）。</summary>
    [JsonPropertyName("activity")]
    public double Activity { get; set; }

    /// <summary>连续无新增/无变化的检查次数。</summary>
    [JsonPropertyName("staleCount")]
    public int StaleCount { get; set; }

    [JsonPropertyName("runCount")]
    public long RunCount { get; set; }

    [JsonPropertyName("totalWorks")]
    public int TotalWorks { get; set; }

    [JsonPropertyName("downloadedWorks")]
    public int DownloadedWorks { get; set; }

    [JsonPropertyName("newWorksTotal")]
    public long NewWorksTotal { get; set; }

    [JsonPropertyName("contentChangesTotal")]
    public long ContentChangesTotal { get; set; }

    /// <summary>最近若干次检查的紧凑样本，重启后仍可继续推算。</summary>
    [JsonPropertyName("samples")]
    public List<ActivitySample> Samples { get; set; } = [];
}

public sealed class ActivitySample
{
    [JsonPropertyName("t")]
    public long AtMs { get; set; }

    /// <summary>本次检查的新增作品数（小说通道中为新增 + 内容变化 * 权重）。</summary>
    [JsonPropertyName("n")]
    public double NewWorks { get; set; }

    [JsonPropertyName("i")]
    public double IntervalMs { get; set; }
}

public sealed class TrafficHistory
{
    /// <summary>最近若干小时的分钟桶。</summary>
    [JsonPropertyName("minutes")]
    public List<TrafficBucket> Minutes { get; set; } = [];

    /// <summary>长期小时桶。</summary>
    [JsonPropertyName("hours")]
    public List<TrafficBucket> Hours { get; set; } = [];
}

public sealed class TrafficBucket
{
    [JsonPropertyName("t")]
    public long StartMs { get; set; }

    [JsonPropertyName("b")]
    public long Bytes { get; set; }

    /// <summary>完成的图片页/小说文件数量。</summary>
    [JsonPropertyName("i")]
    public int Files { get; set; }

    /// <summary>完成的作品数量。</summary>
    [JsonPropertyName("w")]
    public int Works { get; set; }
}
