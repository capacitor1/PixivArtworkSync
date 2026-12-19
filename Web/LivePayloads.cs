using PixivArtworkSync.Config;
using PixivArtworkSync.Core;
using PixivArtworkSync.Model;

namespace PixivArtworkSync.Web;

/// <summary>REST 与 WebSocket 共用的数据构建逻辑，避免两套 DTO 漂移。</summary>
public static class LivePayloads
{
    private static readonly object PlanGate = new();
    private static List<PlanLane>? _planCache;
    private static long _planCacheAt;

    public static StatusDto BuildStatus(IServiceProvider sp, int page, int pageSize)
    {
        var stats = sp.GetRequiredService<StatsService>();
        var scheduler = sp.GetRequiredService<Scheduler>();
        var data = sp.GetRequiredService<AppData>();

        var lanes = CachedPlan(scheduler, data);

        // pageSize <= 0 表示“显示所有”；否则按指定大小分页。
        var showAll = pageSize <= 0;
        var size = showAll ? Math.Max(1, lanes.Count) : Math.Min(pageSize, 500);
        var totalPages = showAll ? 1 : Math.Max(1, (int)Math.Ceiling(lanes.Count / (double)size));
        var pageNo = Math.Clamp(page, 1, totalPages);
        var slice = showAll
            ? lanes
            : lanes.Skip((pageNo - 1) * size).Take(size);
        var pageLanes = slice
            .Select(l => new PlanLaneDto(l.UserId, l.Name, l.Priority, l.IllustIntervalMs, l.NovelIntervalMs,
                l.Hits.Select(h => new PlanHitDto(h.AtMs, h.Lane, h.Past)).ToList()))
            .ToList();

        var snap = stats.Snapshot();
        var status = new StatusDto(
            snap.Activity, snap.StatusText, snap.CurrentAuthor, snap.CurrentLane,
            snap.TotalAuthors, snap.DoneAuthors, snap.RunBytes, snap.RunFiles, snap.RunWorks, snap.RunApiCalls,
            snap.RecentBytesPerSec, snap.RecentFilesPerSec, snap.RecentWorksPerSec,
            snap.TotalIllusts, snap.TotalNovels, snap.StartedAtMs, snap.UpdatedAtMs,
            snap.SpeedSeries,
            new ScheduleDto(pageLanes, lanes.Count, pageNo, size, totalPages),
            snap.UptimeMs);

        return status;
    }

    /// <summary>
    /// 构建轻量状态：不触碰计划泳道（最贵的部分），只读 StatsService 快照。
    ///
    /// 速度曲线直接发送完整数组（固定 240 点 × 2Hz），不做降采样 ——
    /// 抽取会让绘图本身变粗糙，而这点体积对 2Hz 推送完全不构成压力。
    /// </summary>
    public static FastStatusDto BuildFastStatus(IServiceProvider sp)
    {
        var snap = sp.GetRequiredService<StatsService>().Snapshot();
        return new FastStatusDto(
            snap.Activity, snap.StatusText, snap.CurrentAuthor, snap.CurrentLane,
            snap.TotalAuthors, snap.DoneAuthors, snap.RunBytes, snap.RunFiles, snap.RunWorks, snap.RunApiCalls,
            snap.RecentBytesPerSec, snap.RecentFilesPerSec, snap.RecentWorksPerSec,
            snap.TotalIllusts, snap.TotalNovels, snap.StartedAtMs, snap.UpdatedAtMs,
            snap.SpeedSeries,
            snap.UptimeMs);
    }

    /// <summary>计划泳道构建较贵，多个连接/分页请求共享 1 秒缓存。</summary>
    private static List<PlanLane> CachedPlan(Scheduler scheduler, AppData data)
    {
        var now = Scheduler.Now;
        lock (PlanGate)
        {
            if (_planCache is not null && now - _planCacheAt < 1000) return _planCache;

            var authors = data.SnapshotAuthors();
            var states = data.SnapshotSyncStates();
            _planCache = scheduler.BuildPlanLanes(authors.Select(a =>
                (a, states.TryGetValue(a.UserId, out var s) ? s : new AuthorSyncState { UserId = a.UserId })));
            _planCacheAt = now;
            return _planCache;
        }
    }

    public static List<TrafficBucketDto> BuildTraffic(IServiceProvider sp)
    {
        var data = sp.GetRequiredService<AppData>();
        return data.ReadDatabase(db => db.Traffic.Minutes.Select(ToBucketDto).ToList());
    }

    private static TrafficBucketDto ToBucketDto(TrafficBucket b) => new(b.StartMs, b.Bytes, b.Files, b.Works);

    public static List<LogDto> BuildLogs(IServiceProvider sp, int take)
    {
        var log = sp.GetRequiredService<LogService>();
        return [.. log.Snapshot(Math.Clamp(take, 1, 1000)).Select(ToLogDto)];
    }

    public static List<LogDto> BuildLogsAfter(IServiceProvider sp, long cursor)
    {
        var log = sp.GetRequiredService<LogService>();
        return [.. log.SnapshotAfter(cursor).Select(ToLogDto)];
    }

    private static LogDto ToLogDto(LogEntry e) => new(e.Sequence, e.AtMs, e.Level, e.Category, e.Message);

    public static List<DaySummaryDto> BuildDays(IServiceProvider sp)
    {
        var data = sp.GetRequiredService<AppData>();
        return [.. data.ListDaySummaries(180)
            .Select(s => new DaySummaryDto(s.Date, s.Count, s.Illusts, s.Novels, s.Bytes))];
    }
}

