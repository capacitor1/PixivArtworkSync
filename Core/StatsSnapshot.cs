namespace PixivArtworkSync.Core;

/// <summary>StatsService 的不可变快照，供 Web 层序列化。</summary>
public sealed record StatsSnapshot(
    string Activity,
    string StatusText,
    string? CurrentAuthor,
    string? CurrentLane,
    int TotalAuthors,
    int DoneAuthors,
    long RunBytes,
    long RunFiles,
    long RunWorks,
    long RunApiCalls,
    double RecentBytesPerSec,
    double RecentFilesPerSec,
    double RecentWorksPerSec,
    long TotalIllusts,
    long TotalNovels,
    long UptimeMs,
    long StartedAtMs,
    long UpdatedAtMs,
    double[] SpeedSeries);
