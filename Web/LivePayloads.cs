using PixivArtworkSync.Config;
using PixivArtworkSync.Core;
using PixivArtworkSync.Model;

namespace PixivArtworkSync.Web;

/// <summary>REST 与 WebSocket 共用的数据构建逻辑，避免两套 DTO 漂移。</summary>
public static class LivePayloads
{
    public static (StatusDto Status, int TotalLanes) BuildStatus(IServiceProvider sp, int page, int pageSize)
    {
        var stats = sp.GetRequiredService<StatsService>();
        var scheduler = sp.GetRequiredService<Scheduler>();
        var data = sp.GetRequiredService<AppData>();

        var authors = data.SnapshotAuthors();
        var db = data.SnapshotDatabase();

        var lanes = scheduler.BuildPlanLanes(authors.Select(a =>
            (a, db.Authors.TryGetValue(a.UserId, out var s) ? s : new AuthorSyncState { UserId = a.UserId })));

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
                l.Hits.Select(h => new PlanHitDto(h.AtMs, h.Lane, h.EndMs, h.EndMs - h.AtMs)).ToList()))
            .ToList();

        var snap = stats.Snapshot();
        var status = new StatusDto(
            snap.Activity, snap.StatusText, snap.CurrentAuthor, snap.CurrentLane,
            snap.TotalAuthors, snap.DoneAuthors, snap.RunBytes, snap.RunFiles, snap.RunWorks, snap.RunApiCalls,
            snap.RecentBytesPerSec, snap.RecentFilesPerSec, snap.RecentWorksPerSec,
            snap.TotalIllusts, snap.TotalNovels, snap.UptimeMs, snap.StartedAtMs, snap.UpdatedAtMs,
            snap.SpeedSeries,
            new ScheduleDto(Scheduler.Now, pageLanes, lanes.Count, pageNo, size, totalPages));

        return (status, lanes.Count);
    }

    public static TrafficDto BuildTraffic(IServiceProvider sp)
    {
        var data = sp.GetRequiredService<AppData>();
        var db = data.SnapshotDatabase();
        var minutes = db.Traffic.Minutes.Select(b => new TrafficBucketDto(b.StartMs, b.Bytes, b.Files, b.Works)).ToList();
        var hours = db.Traffic.Hours.Select(b => new TrafficBucketDto(b.StartMs, b.Bytes, b.Files, b.Works)).ToList();
        return new TrafficDto(Scheduler.Now, minutes, hours);
    }

    public static List<object> BuildLogs(IServiceProvider sp, int take)
    {
        var log = sp.GetRequiredService<LogService>();
        return [.. log.Snapshot(Math.Clamp(take, 1, 1000))
            .Select(e => (object)new { atMs = e.AtMs, level = e.Level, category = e.Category, message = e.Message })];
    }

    public static List<DaySummaryDto> BuildDays(IServiceProvider sp)
    {
        var data = sp.GetRequiredService<AppData>();
        return [.. data.ListDaySummaries(180)
            .Select(s => new DaySummaryDto(s.Date, s.Count, s.Illusts, s.Novels, s.Bytes))];
    }
}
