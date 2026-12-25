using PixivArtworkSync.Config;
using PixivArtworkSync.Model;

namespace PixivArtworkSync.Core;

public sealed record DueTask(uint UserId, string Lane, long DueAtMs, bool Manual);

/// <summary>
/// 全自动同步循环：每个作者的每条通道按 SyncDatabase 中的 nextDueAtMs 独立到期，
/// 循环只挑选“现在已到期”的任务执行。
/// </summary>
public sealed class Orchestrator
{
    private readonly SettingsService _settings;
    private readonly AppData _data;
    private readonly SyncEngine _engine;
    private readonly Scheduler _scheduler;
    private readonly StatsService _stats;
    private readonly LogService _log;

    private readonly object _signalGate = new();
    private TaskCompletionSource _wake = CreateSignal();

    private volatile bool _running;
    private volatile bool _stopping;
    private CancellationTokenSource? _currentCts;
    private DateTime _lastHeartbeat = DateTime.MinValue;
    private long _lastWorkPersistMs;
    private long _lastDailyFlushMs;

    /// <summary>自启动起已完成的备份次数（0h 立即做一次，之后每 24h 一次）。</summary>
    private long _lastBackupAtMs;

    public bool IsRunning => _running;
    public DateTime? LastCycleAt { get; private set; }
    public DateTime? NextWakeAt { get; private set; }

    public Orchestrator(SettingsService settings, AppData data, SyncEngine engine, Scheduler scheduler,
        StatsService stats, LogService log)
    {
        _settings = settings;
        _data = data;
        _engine = engine;
        _scheduler = scheduler;
        _stats = stats;
        _log = log;
    }

    private static TaskCompletionSource CreateSignal()
        => new(TaskCreationOptions.RunContinuationsAsynchronously);

    public void RequestRun()
    {
        TaskCompletionSource signal;
        lock (_signalGate)
        {
            signal = _wake;
            _wake = CreateSignal();
        }
        signal.TrySetResult();
    }

    public void Stop()
    {
        _stopping = true;
        try { _currentCts?.Cancel(); } catch { }
        RequestRun();
    }

    public async Task RunLoopAsync(CancellationToken ct)
    {
        _log.Info("ORCH", "Auto sync loop started.");

        var recovered = RecoverInterrupted();
        if (recovered > 0) _log.Info("ORCH", $"Recovered {recovered} interrupted task(s).");
        _engine.LoadDownloadedIndexes();

        // 启动即做第一次备份（对应「第 0 小时」），之后每 24 小时一次。
        // 备份是可选功能里唯一不依赖配置的固定行为，因此直接在启动时执行。
        TryBackup(force: true);

        // 独立采样循环：保证曲线在空闲时也持续采样。
        // 250ms 一次，让实时速度与曲线在高频推送下有足够的时间分辨率。
        var sampler = SamplerLoopAsync(ct);

        try
        {
            while (!ct.IsCancellationRequested && !_stopping)
            {
                try
                {
                    var tasks = BuildDueTasks();
                    if (tasks.Count > 0)
                    {
                        await ExecuteTasksAsync(tasks, ct);
                    }
                    else
                    {
                        await WaitForNextDueAsync(ct);
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
                catch (Exception ex)
                {
                    _log.Error("ORCH", $"Loop error: {ex}");
                    await SafeDelay(TimeSpan.FromSeconds(15), ct);
                }
            }
        }
        finally
        {
            try { await sampler; } catch { }
            _data.EndRun(clean: true);
            _engine.PersistIndexes();
            _data.PersistAll();
            _log.Info("ORCH", "Auto sync loop stopped.");
        }
    }

    private async Task SamplerLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                Maintain();
            }
            catch (Exception ex)
            {
                _log.Warn("ORCH", $"Sampler failed: {ex.Message}");
            }
            await SafeDelay(TimeSpan.FromMilliseconds(250), ct);
        }
    }

    private int RecoverInterrupted()
    {
        var state = _data.SnapshotState();
        var count = 0;
        foreach (var task in state.Interrupted)
        {
            _data.EnqueueManual(task.UserId, task.Lane);
            count++;
        }
        if (count > 0) _data.ClearInterrupted();
        return count;
    }

    private List<DueTask> BuildDueTasks()
    {
        var now = Scheduler.Now;
        var authors = _data.SnapshotAuthors();
        var manual = new List<DueTask>();
        var due = new List<DueTask>();
        var seen = new HashSet<(uint, string)>();

        // 手动/恢复任务优先，且永远不参与合并延迟。
        foreach (var task in _data.PeekManualQueue())
        {
            if (seen.Add((task.UserId, task.Lane)))
                manual.Add(new DueTask(task.UserId, task.Lane, 0, true));
        }

        // 先收集所有“已到期”和“即将到期”的候选。
        var candidates = new List<DueTask>();
        lock (_data.DatabaseLock)
        {
            foreach (var author in authors)
            {
                if (!author.Enabled) continue;

                var state = _data.GetOrCreateSyncState(author.UserId);
                _scheduler.EnsureInitialized(state, author.Priority);

                var novelsAllowed = _settings.Current.Novel.Enabled && author.NovelsEnabled != false;

                candidates.Add(new DueTask(author.UserId, Constants.LaneIllust, state.Illust.NextDueAtMs, false));
                if (novelsAllowed)
                    candidates.Add(new DueTask(author.UserId, Constants.LaneNovel, state.Novel.NextDueAtMs, false));
            }
        }

        var ready = candidates.Where(t => t.DueAtMs <= now).OrderBy(t => t.DueAtMs).ToList();

        // 没有到期任务：返回空，让上层继续等待。
        if (ready.Count == 0) return manual;

        // 合并窗口：以最早到期时刻为基准，把 N 毫秒内即将到期的任务一并纳入。
        var mergeWindow = Math.Max(0, _settings.Current.TaskMergeWindowMs);
        var cutoff = now + mergeWindow;

        foreach (var task in candidates)
        {
            if (task.DueAtMs > cutoff) continue;
            if (seen.Add((task.UserId, task.Lane)))
                due.Add(task);
        }

        var priorities = authors.ToDictionary(a => a.UserId, a => a.Priority);

        return [.. manual
            .Concat(due.OrderByDescending(t => priorities.GetValueOrDefault(t.UserId)).ThenBy(t => t.DueAtMs))];
    }

    private async Task ExecuteTasksAsync(List<DueTask> tasks, CancellationToken outer)
    {
        lock (_signalGate)
        {
            if (_running) return;
        }

        _running = true;
        var cts = CancellationTokenSource.CreateLinkedTokenSource(outer);
        _currentCts = cts;
        var ct = cts.Token;

        var runId = Guid.NewGuid().ToString("N");
        _data.BeginRun(runId);
        _stats.BeginRun(tasks.Select(t => t.UserId).Distinct().Count());
        _log.Info("ORCH", $"Run {runId}: {tasks.Count} task(s).");

        // 先把已取出的手动任务从队列中移除
        var handledManual = tasks.Where(t => t.Manual).Select(t => (t.UserId, t.Lane)).ToHashSet();
        _data.RemoveManualTasks(handledManual);

        var pending = new List<(uint, string)>();
        var attempted = new HashSet<(uint, string)>();

        try
        {
            foreach (var task in tasks)
            {
                if (ct.IsCancellationRequested)
                {
                    pending.Add((task.UserId, task.Lane));
                    continue;
                }

                var author = _data.GetAuthor(task.UserId);
                if (author is null) continue;

                attempted.Add((task.UserId, task.Lane));

                _data.UpdateRun(r =>
                {
                    r.Phase = "syncing";
                    r.UserId = task.UserId;
                    r.Lane = task.Lane;
                });
                _stats.SetCurrent(author.Name ?? author.UserId.ToString(), task.Lane);

                try
                {
                    if (task.Lane == Constants.LaneIllust)
                        await _engine.SyncIllustsAsync(author, ct);
                    else
                        await _engine.SyncNovelsAsync(author, ct);

                    _data.UpdateRun(r =>
                    {
                        if (!r.CompletedUsers.Contains(task.UserId)) r.CompletedUsers.Add(task.UserId);
                    });
                    _stats.MarkTaskDone(task.UserId);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    pending.Add((task.UserId, task.Lane));
                }
                catch (Exception ex)
                {
                    _log.Error("ORCH", $"Author {task.UserId} {task.Lane} failed: {ex.Message}");

                    // 安全阀：任何未预期异常也必须推进排期，避免该通道永远处于“已到期”。
                    try
                    {
                        var state = _data.GetOrCreateSyncState(task.UserId);
                        lock (_data.DatabaseLock)
                        {
                            _scheduler.RecordFailedRun(state, task.Lane, author.Priority);
                        }
                        _data.PersistDatabase();
                    }
                    catch (Exception inner)
                    {
                        _log.Error("ORCH", $"Failed to advance schedule for {task.UserId}: {inner.Message}");
                    }
                }
                finally
                {
                    // 每完成一个作者就落盘一次太频繁。
                    // 只标记为「有新工作」，由采样循环按 30 秒节流统一写盘。
                    _data.MarkDatabaseDirty();
                }
            }

            _data.EndRun(clean: !ct.IsCancellationRequested);
            LastCycleAt = DateTime.Now;
        }
        finally
        {
            // 中断/未完成的任务写入 SyncState，重启后优先补跑
            if (pending.Count > 0) _data.MarkInterrupted(pending);

            _data.PersistAll();
            _engine.PersistIndexes();
            _stats.EndRun();

            _running = false;
            _currentCts = null;
            cts.Dispose();
        }
    }

    private async Task WaitForNextDueAsync(CancellationToken ct)
    {
        var wait = ComputeNextWait();
        NextWakeAt = DateTime.Now + wait;

        Task signalTask;
        lock (_signalGate) signalTask = _wake.Task;

        var delay = Task.Delay(wait, ct);
        var completed = await Task.WhenAny(signalTask, delay);
        if (completed == delay) return;

        await signalTask;
    }

    private TimeSpan ComputeNextWait()
    {
        var now = Scheduler.Now;

        if (_data.PeekManualQueue().Count > 0) return TimeSpan.FromSeconds(1);

        var min = _data.ReadDatabase(db =>
        {
            var local = long.MaxValue;
            foreach (var state in db.Authors.Values)
            {
                if (state.Illust.NextDueAtMs > 0) local = Math.Min(local, state.Illust.NextDueAtMs);
                if (_settings.Current.Novel.Enabled && state.Novel.NextDueAtMs > 0)
                    local = Math.Min(local, state.Novel.NextDueAtMs);
            }
            return local;
        });
        if (min == long.MaxValue) return TimeSpan.FromSeconds(30);

        var ms = min - now;
        if (ms <= 0) return TimeSpan.FromSeconds(1);
        // 每 60 秒复核一次，兼容运行期设置变更
        return TimeSpan.FromMilliseconds(Math.Clamp(ms, 1000, 60_000));
    }

    private void Maintain()
    {
        try
        {
            var nowMs = Scheduler.Now;
            if (DateTime.UtcNow - _lastHeartbeat > TimeSpan.FromSeconds(30))
            {
                _data.Heartbeat();
                _lastHeartbeat = DateTime.UtcNow;
            }

            _data.ReadDatabase(db =>
            {
                _stats.SampleTick(db.Traffic, nowMs);
                TrimTraffic(db);
                return 0;
            });

            // 只有产生了新的实际工作才落盘。
            //
            // 空闲时此前会每 30 秒重写一次数据库，只是把流量桶的末尾数字改一改 ——
            // 这类无谓写入会显著提高掉电时文件损坏的概率（写入已 flush 但尚未
            // 抵达闪存颗粒），因此改为「有工作才写」，且最多每 30 秒一次。
            if (_data.HasPendingWork && nowMs - _lastWorkPersistMs > 30_000)
            {
                _lastWorkPersistMs = nowMs;
                _data.PersistAll();
            }

            // updates/{day}.json 去抖落盘：同步进行中也定期写，避免崩溃丢失。
            if (nowMs - _lastDailyFlushMs >= 1500)
            {
                _lastDailyFlushMs = nowMs;
                _data.FlushDaily();
            }

            // 每 24 小时备份一次三个核心 json。
            TryBackup(force: false);
        }
        catch (Exception ex)
        {
            _log.Warn("ORCH", $"Maintain failed: {ex.Message}");
        }
    }

    /// <summary>
    /// 24 小时备份间隔（固定，不可配置）。
    /// </summary>
    private const long BackupIntervalMs = 24 * 60 * 60 * 1000;

    /// <summary>
    /// 执行一次核心文件备份。
    ///
    /// 首次调用（force = true）总是执行，作为「第 0 小时」的备份；
    /// 之后每满 24 小时执行一次，直接覆盖旧 .bak。
    /// </summary>
    private void TryBackup(bool force)
    {
        var nowMs = Scheduler.Now;

        if (!force && _lastBackupAtMs != 0 && nowMs - _lastBackupAtMs < BackupIntervalMs) return;

        try
        {
            _data.BackupCoreFiles();
            _lastBackupAtMs = nowMs;
            _log.Info("ORCH", "Core files backed up (.bak).");
        }
        catch (Exception ex)
        {
            _log.Warn("ORCH", $"Backup failed: {ex.Message}");
        }
    }

    private void TrimTraffic(SyncDatabase db)
    {
        // 分钟桶需要覆盖速度图的 72 小时回溯窗口。
        const int minutesKeep = 72 * 60;
        if (db.Traffic.Minutes.Count > minutesKeep)
            db.Traffic.Minutes.RemoveRange(0, db.Traffic.Minutes.Count - minutesKeep);

        var hoursKeep = Math.Clamp(_settings.Current.TrafficHistoryHours, 24, 24 * 30);
        if (db.Traffic.Hours.Count > hoursKeep)
            db.Traffic.Hours.RemoveRange(0, db.Traffic.Hours.Count - hoursKeep);
    }

    private static async Task SafeDelay(TimeSpan delay, CancellationToken ct)
    {
        try { await Task.Delay(delay, ct); } catch (OperationCanceledException) { }
    }
}

