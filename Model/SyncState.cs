using System.Text.Json.Serialization;

namespace PixivArtworkSync.Model;

/// <summary>
/// 运行状态快照。用于进程被正常或异常终止后恢复“正在执行 / 正在等待”的任务。
/// </summary>
public sealed class SyncState
{
    [JsonPropertyName("version")]
    public int Version { get; set; } = 1;

    [JsonPropertyName("lastRunId")]
    public string? LastRunId { get; set; }

    [JsonPropertyName("lastHeartbeatAtMs")]
    public long LastHeartbeatAtMs { get; set; }

    [JsonPropertyName("lastCleanShutdown")]
    public bool LastCleanShutdown { get; set; } = true;

    /// <summary>当前正在执行的同步（若 interrupted=true 说明上次是被异常中断的）。</summary>
    [JsonPropertyName("current")]
    public CurrentRun? Current { get; set; }

    /// <summary>上次被中断的任务，重启时会优先补跑。</summary>
    [JsonPropertyName("interrupted")]
    public List<InterruptedTask> Interrupted { get; set; } = [];

    /// <summary>一次性加急任务（如手动触发）。</summary>
    [JsonPropertyName("manualQueue")]
    public List<ManualTask> ManualQueue { get; set; } = [];

    [JsonPropertyName("downloadedIllustsCount")]
    public int DownloadedIllustsCount { get; set; }

    [JsonPropertyName("downloadedNovelsCount")]
    public int DownloadedNovelsCount { get; set; }
}

public sealed class CurrentRun
{
    [JsonPropertyName("runId")]
    public string RunId { get; set; } = "";

    [JsonPropertyName("startedAtMs")]
    public long StartedAtMs { get; set; }

    [JsonPropertyName("phase")]
    public string? Phase { get; set; }

    [JsonPropertyName("userId")]
    public uint? UserId { get; set; }

    [JsonPropertyName("lane")]
    public string? Lane { get; set; }

    /// <summary>该次同步内已完成的作者 ID。</summary>
    [JsonPropertyName("completedUsers")]
    public List<uint> CompletedUsers { get; set; } = [];
}

public sealed class InterruptedTask
{
    [JsonPropertyName("userId")]
    public uint UserId { get; set; }

    [JsonPropertyName("lane")]
    public string Lane { get; set; } = "illust";

    [JsonPropertyName("dueAtMs")]
    public long DueAtMs { get; set; }
}

public sealed class ManualTask
{
    [JsonPropertyName("userId")]
    public uint UserId { get; set; }

    [JsonPropertyName("lane")]
    public string Lane { get; set; } = "illust";

    [JsonPropertyName("requestedAtMs")]
    public long RequestedAtMs { get; set; }
}
