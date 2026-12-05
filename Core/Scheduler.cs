using PixivArtworkSync.Config;
using PixivArtworkSync.Model;

namespace PixivArtworkSync.Core;

/// <summary>计划泳道：一位作者一行，图片与小说合并（前端据此绘制）。</summary>
public sealed record PlanLane(
    uint UserId,
    string? Name,
    int Priority,
    double IllustIntervalMs,
    double NovelIntervalMs,
    List<PlanHit> Hits);

/// <summary>计划图上的一个任务点。Lane 为 illust/novel；Past=true 表示真实发生过。</summary>
public sealed record PlanHit(long AtMs, string Lane, bool Past);
/// <summary>
/// 智能调度核心。
///
/// 设计：
/// 1. 每个作者的每条通道（图片 / 小说）各有独立的 intervalMs 与 nextDueAtMs。
/// 2. 首次同步只做基线记录，不调整间隔（“从设定的初始值开始”）。
/// 3. 之后按实际观测到的更新速率（EMA 平滑）修正基础间隔，并叠加作品量因子：
///    - 活跃 + 作品多 → 趋向初始值附近的更短间隔；
///    - 长期无更新 → 按 staleGrowth 逐步膨胀，直到 maxIntervalMs。
/// 4. 优先级 0~10 以乘性因子作用在基础间隔上。
/// 5. 全部使用 double 毫秒运算，存储也是 double，避免整数截断漂移。
/// </summary>
public sealed class Scheduler
{
    private readonly SettingsService _settings;

    public Scheduler(SettingsService settings) => _settings = settings;

    public static long Now => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    public static double PriorityFactor(int priority, double influence)
    {
        var p = Math.Clamp(priority, 0, 10) / 10.0;
        return 1.0 - influence * p;
    }

    /// <summary>确保某作者的两条通道都有可用的调度状态。</summary>
    public void EnsureInitialized(AuthorSyncState state, int priority)
    {
        var s = _settings.Current;
        InitLane(state.Illust, priority, s.Illust.InitialIntervalMs, s.Illust.MinIntervalMs,
            s.Illust.MaxIntervalMs, s.Illust.PriorityInfluence);
        InitLane(state.Novel, priority, s.Novel.InitialIntervalMs, s.Novel.MinIntervalMs,
            s.Novel.MaxIntervalMs, s.Novel.PriorityInfluence);
    }

    private static void InitLane(LaneState lane, int priority, double initial, double min, double max, double influence)
    {
        if (lane.IntervalMs > 0) return;

        lane.BaseIntervalMs = Math.Clamp(initial, min, max);
        lane.IntervalMs = Math.Clamp(lane.BaseIntervalMs * PriorityFactor(priority, influence), min, max);
        // 从未同步过的作者立即排队。
        lane.NextDueAtMs = lane.LastRunAtMs == 0 ? Now : Now + (long)lane.IntervalMs;
    }

    // ---------------------------------------------------------------- illust

    public void RecordIllustRun(AuthorSyncState state, int newWorks, int totalWorks, int downloadedWorks, int priority)
    {
        var p = _settings.Current.Illust;
        var lane = state.Illust;
        var now = Now;

        var isFirstRun = lane.RunCount == 0;
        var elapsedDays = elapsedDaysSince(lane.LastRunAtMs, p.InitialIntervalMs);
        var observedPerDay = newWorks / elapsedDays;

        if (isFirstRun)
        {
            // 首轮仅建立基线，避免“补全整个历史库”被误判为超高活跃度。
            lane.Activity = 0;
        }
        else
        {
            lane.Activity = lane.Activity * (1 - p.Smoothing) + observedPerDay * p.Smoothing;
        }

        var volumeFactor = VolumeFactor(totalWorks);
        var activityRatio = Math.Clamp(lane.Activity / Math.Max(0.05, p.ActivityReferencePerDay), 0, 1.5);

        if (isFirstRun)
        {
            // 间隔保持初始值
        }
        else if (newWorks > 0)
        {
            lane.StaleCount = 0;
            lane.LastActivityAtMs = now;

            var desired = p.InitialIntervalMs
                          * (1.0 - 0.7 * Math.Min(activityRatio, 1.0))
                          * (1.0 - 0.35 * volumeFactor);

            lane.BaseIntervalMs = lane.BaseIntervalMs * (1 - p.Smoothing) + desired * p.Smoothing;
        }
        else
        {
            lane.StaleCount++;
            var growth = 1.0 + p.StaleGrowth * (lane.StaleCount == 1 ? 1.0 : 0.4);
            lane.BaseIntervalMs *= growth;
        }

        lane.BaseIntervalMs = Math.Clamp(lane.BaseIntervalMs, p.MinIntervalMs, p.MaxIntervalMs);
        lane.IntervalMs = Math.Clamp(lane.BaseIntervalMs * PriorityFactor(priority, p.PriorityInfluence),
            p.MinIntervalMs, p.MaxIntervalMs);

        lane.TotalWorks = totalWorks;
        lane.DownloadedWorks = downloadedWorks;
        lane.NewWorksTotal += newWorks;
        lane.RunCount++;
        lane.LastRunAtMs = now;

        AppendSample(lane, now, newWorks);

        // 至少留 30 秒缓冲，防止极端配置造成忙轮询。
        lane.NextDueAtMs = now + (long)Math.Max(30_000, lane.IntervalMs);
    }

    // ---------------------------------------------------------------- novel

    /// <summary>小说通道：新增与内容改动共同构成活跃度，内容改动按权重放大。</summary>
    public void RecordNovelRun(AuthorSyncState state, int newNovels, int contentChanges, int totalNovels,
        int downloadedNovels, int priority)
    {
        var p = _settings.Current.Novel;
        var lane = state.Novel;
        var now = Now;

        var isFirstRun = lane.RunCount == 0;
        var elapsedDays = elapsedDaysSince(lane.LastRunAtMs, p.InitialIntervalMs);
        var weighted = newNovels + contentChanges * p.ContentChangeWeight;
        var observedPerDay = weighted / elapsedDays;

        if (isFirstRun)
        {
            lane.Activity = 0;
        }
        else
        {
            lane.Activity = lane.Activity * (1 - p.Smoothing) + observedPerDay * p.Smoothing;
        }

        var volumeFactor = VolumeFactor(totalNovels);
        var activityRatio = Math.Clamp(lane.Activity / Math.Max(0.05, p.ActivityReferencePerDay), 0, 1.5);

        if (isFirstRun)
        {
            // 保持初始值
        }
        else if (weighted > 0)
        {
            lane.StaleCount = 0;
            lane.LastActivityAtMs = now;

            var desired = p.InitialIntervalMs
                          * (1.0 - 0.7 * Math.Min(activityRatio, 1.0))
                          * (1.0 - 0.35 * volumeFactor);

            lane.BaseIntervalMs = lane.BaseIntervalMs * (1 - p.Smoothing) + desired * p.Smoothing;
        }
        else
        {
            lane.StaleCount++;
            var growth = 1.0 + p.StaleGrowth * (lane.StaleCount == 1 ? 1.0 : 0.4);
            lane.BaseIntervalMs *= growth;
        }

        lane.BaseIntervalMs = Math.Clamp(lane.BaseIntervalMs, p.MinIntervalMs, p.MaxIntervalMs);
        lane.IntervalMs = Math.Clamp(lane.BaseIntervalMs * PriorityFactor(priority, p.PriorityInfluence),
            p.MinIntervalMs, p.MaxIntervalMs);

        lane.TotalWorks = totalNovels;
        lane.DownloadedWorks = downloadedNovels;
        lane.NewWorksTotal += newNovels;
        lane.ContentChangesTotal += contentChanges;
        lane.RunCount++;
        lane.LastRunAtMs = now;

        AppendSample(lane, now, weighted);
        lane.NextDueAtMs = now + (long)Math.Max(30_000, lane.IntervalMs);
    }

    // ---------------------------------------------------------------- common

    private static double elapsedDaysSince(long lastRunMs, double fallbackMs)
    {
        if (lastRunMs <= 0) return Math.Max(fallbackMs / 86_400_000.0, 1.0 / 24);
        var ms = Math.Max(1000.0, Now - lastRunMs);
        return Math.Max(ms / 86_400_000.0, 1.0 / 24);
    }

    /// <summary>作品量因子：1 件≈0.15，100 件≈1.0（对数刻度）。</summary>
    private static double VolumeFactor(int totalWorks)
        => Math.Clamp(Math.Log10(Math.Max(1, totalWorks) + 1) / Math.Log10(101), 0.15, 1.0);

    private static void AppendSample(LaneState lane, long now, double value)
    {
        lane.Samples.Add(new ActivitySample { AtMs = now, NewWorks = value, IntervalMs = lane.IntervalMs });
        if (lane.Samples.Count > 64) lane.Samples.RemoveRange(0, lane.Samples.Count - 64);
    }

    /// <summary>
    /// 同步失败（如作者 404、网络异常）时调用：把到期时间顺延一小段时间。
    ///
    /// 这是调度器的安全阀：任何未能正常完成的同步都必须推进 NextDueAtMs，
    /// 否则该通道会永远处于“已到期”状态，导致无限紧循环。
    ///
    /// 两点设计取舍：
    /// 1. 失败不是“内容没更新”，不能套用 staleGrowth 膨胀逻辑；
    /// 2. 探测间隔必须远小于正常更新间隔，否则 404 作者要等好几天才凑满删除阈值。
    ///    因此失败后固定按短间隔重试（默认 10 分钟），让 3 次判定在半小时内完成。
    /// </summary>
    public void RecordFailedRun(AuthorSyncState state, string lane, int priority)
    {
        var retryMs = Math.Max(60_000, _settings.Current.FailureRetryMs);

        var target = lane == Constants.LaneNovel ? state.Novel : state.Illust;

        var now = Now;
        target.LastRunAtMs = now;
        target.NextDueAtMs = now + retryMs;
        target.StaleCount++;
    }

    /// <summary>优先级/配置变更后重新推导间隔与到期时间（不改变活跃度）。</summary>
    public void Recompute(AuthorSyncState state, int priority)
    {
        var s = _settings.Current;

        RecomputeLane(state.Illust, priority, s.Illust.MinIntervalMs, s.Illust.MaxIntervalMs,
            s.Illust.InitialIntervalMs, s.Illust.PriorityInfluence);
        RecomputeLane(state.Novel, priority, s.Novel.MinIntervalMs, s.Novel.MaxIntervalMs,
            s.Novel.InitialIntervalMs, s.Novel.PriorityInfluence);
    }

    private static void RecomputeLane(LaneState lane, int priority, double min, double max, double initial,
        double influence)
    {
        if (lane.IntervalMs <= 0) return;
        if (lane.BaseIntervalMs <= 0) lane.BaseIntervalMs = initial;

        lane.BaseIntervalMs = Math.Clamp(lane.BaseIntervalMs, min, max);
        lane.IntervalMs = Math.Clamp(lane.BaseIntervalMs * PriorityFactor(priority, influence), min, max);
        lane.NextDueAtMs = Now + (long)lane.IntervalMs;
    }

    /// <summary>
    /// 计划时间轴（每作者一条泳道）。
    ///
    /// 改为“描点”而非“估算长度”：
    ///   - 未来 14 天：按 nextDueAtMs 与实际间隔推算出的任务触发点；
    ///   - 过去 14 天：来自 SyncDatabase 里真实发生过的任务记录。
    /// 图片与小说各自是一个点，由前端按颜色区分；同一时刻两者都有则合成一个点。
    /// </summary>
    public List<PlanLane> BuildPlanLanes(IEnumerable<(AuthorEntry Author, AuthorSyncState State)> authors,
        int futureDays = 14, int pastDays = 14)
    {
        var now = Now;
        var horizon = now + futureDays * 86_400_000L;
        var historyFrom = now - pastDays * 86_400_000L;
        var lanes = new List<PlanLane>();

        foreach (var (author, state) in authors)
        {
            if (!author.Enabled) continue;

            var hits = new List<PlanHit>();

            // 过去：真实执行过的任务
            foreach (var record in state.History)
            {
                if (record.AtMs < historyFrom || record.AtMs > now) continue;
                foreach (var lane in record.Lanes)
                    hits.Add(new PlanHit(record.AtMs, lane, true));
            }

            // 未来：推算的任务点
            CollectFutureHits(hits, state.Illust, Constants.LaneIllust, now, horizon);
            if (_settings.Current.Novel.Enabled && author.NovelsEnabled != false)
                CollectFutureHits(hits, state.Novel, Constants.LaneNovel, now, horizon);

            hits.Sort((a, b) => a.AtMs.CompareTo(b.AtMs));

            lanes.Add(new PlanLane(
                author.UserId,
                author.Name,
                author.Priority,
                Math.Round(state.Illust.IntervalMs, 0),
                Math.Round(state.Novel.IntervalMs, 0),
                hits));
        }

        return [.. lanes.OrderByDescending(l => l.Priority).ThenBy(l => l.Name, StringComparer.CurrentCulture)];
    }

    private static void CollectFutureHits(List<PlanHit> hits, LaneState lane, string laneName, long now, long horizon)
    {
        if (lane.IntervalMs <= 0) return;

        var interval = (long)lane.IntervalMs;
        if (interval <= 0) return;

        var next = lane.NextDueAtMs > 0 ? lane.NextDueAtMs : now + interval;
        if (next < now) next = now;

        var guard = 0;
        while (next <= horizon && guard++ < 1000)
        {
            hits.Add(new PlanHit(next, laneName, false));
            next += interval;
        }
    }

    /// <summary>
    /// 记录一次真实发生的任务（用于计划图历史与 404/失败统计）。
    /// 每个通道保留最近 <see cref="MaxHistoryEntries"/> 条。
    /// </summary>
    public void AppendHistory(AuthorSyncState state, long atMs, string lane)
    {
        var last = state.History.Count > 0 ? state.History[^1] : null;

        // 同一时刻两条通道，合并为一条记录。
        if (last is not null && Math.Abs(last.AtMs - atMs) < 60_000)
        {
            if (!last.Lanes.Contains(lane)) last.Lanes.Add(lane);
            return;
        }

        state.History.Add(new TaskRecord { AtMs = atMs, Lanes = [lane] });

        if (state.History.Count > MaxHistoryEntries)
            state.History.RemoveRange(0, state.History.Count - MaxHistoryEntries);
    }

    /// <summary>每人保留的历史任务条数（约 30 天量级，足够覆盖计划图的 14 天回溯）。</summary>
    public const int MaxHistoryEntries = 400;
}
