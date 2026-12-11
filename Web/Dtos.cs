namespace PixivArtworkSync.Web;

public sealed record StatusDto(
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
    long StartedAtMs,
    long UpdatedAtMs,
    double[] SpeedSeries,
    ScheduleDto Schedule);

public sealed record ScheduleDto(List<PlanLaneDto> Lanes, int TotalLanes, int Page, int PageSize, int TotalPages);

public sealed record PlanLaneDto(
    uint UserId,
    string? Name,
    int Priority,
    double IllustIntervalMs,
    double NovelIntervalMs,
    List<PlanHitDto> Hits);

public sealed record PlanHitDto(long AtMs, string Lane, bool Past);

/// <summary>分钟流量增量：full=true 时先清空本地缓存，之后只发送新增或有变化的桶。</summary>
public sealed record TrafficDeltaDto(bool Full, List<TrafficBucketDto> Minutes);

public sealed record TrafficBucketDto(long StartMs, long Bytes, int Files, int Works);

/// <summary>日志增量：full=true 时替换本地列表，之后只发送新增条目。</summary>
public sealed record LogDeltaDto(bool Full, List<LogDto> Items);

public sealed record LogDto(long Seq, long AtMs, string Level, string Category, string Message);

public sealed record AuthorDto(
    uint UserId,
    string? Name,
    int Priority,
    bool Enabled,
    bool? NovelsEnabled,
    long AddedAtMs,
    string? Note,
    LaneDto Illust,
    LaneDto Novel,
    int Profile404Count,
    int IgnoredIllusts);

public sealed record LaneDto(
    double IntervalMs,
    double BaseIntervalMs,
    long NextDueAtMs,    long LastRunAtMs,
    long LastActivityAtMs,
    double Activity,
    int StaleCount,
    long RunCount,
    int TotalWorks,
    int DownloadedWorks);

public sealed record DaySummaryDto(string Date, int Count, int Illusts, int Novels, long Bytes);

public sealed record ArtworkCardDto(
    string WorkId,
    string Kind,
    uint AuthorId,
    string? AuthorName,
    string? Title,
    int PageCount,
    int XRestrict,
    string? PreviewUrl,
    long Bytes,
    bool Changed,
    long DownloadedAtMs,
    List<string>? Tags,
    int Width,
    int Height);

public sealed record ArtworkDetailDto(
    string WorkId,
    string Kind,
    uint AuthorId,
    string? AuthorName,
    int XRestrict,
    string? Title,
    int PageCount,
    long DownloadedAtMs,
    bool Changed,
    List<string>? Tags,
    List<ArtworkPageDto> Pages,
    string? NovelText,
    string? NovelCoverUrl,
    string? JsonUrl,
    NovelInfoDto? Novel,
    UgoiraInfoDto? Ugoira);

public sealed record ArtworkPageDto(int Index, string Url, string OriginalName);

/// <summary>小说专用的阅读信息：完整正文 + 元数据（纯文本，不做 pixiv 语法解析）。</summary>
public sealed record NovelInfoDto(
    string Text,
    int Characters,
    string? Description,
    string? SeriesTitle,
    List<string>? Tags);

/// <summary>
/// 动图播放信息。前端从 zipUrl 下载原始 zip，用 JS 解压，
/// 再按 Frames 的顺序与时长逐帧播放。
/// </summary>
public sealed record UgoiraInfoDto(
    string ZipUrl,
    List<UgoiraFrameDto> Frames,
    int Width,
    int Height,
    int TotalMs);

public sealed record UgoiraFrameDto(string File, int DelayMs);


/// <summary>作者主页信息（公网可访问，不含管理字段）。</summary>
public sealed record AuthorProfileDto(
    uint UserId,
    string? Name,
    string? Account,
    string? Comment,
    string? Website,
    string? Twitter,
    string? Region,
    int IllustCount,
    int MangaCount,
    int NovelCount,
    string? AvatarUrl,
    string? BackgroundUrl,
    bool IsPremium,
    bool IsFollowed);


