using System.Diagnostics;
using PixivArtworkSync.Model;

namespace PixivArtworkSync.Core;

public enum PasActivity
{
    Idle,
    Syncing,
    Downloading,
}

/// <summary>
/// 运行期统计。控制台默认不输出，所有实时数据都由 Web 页面读取这里。
///
/// 两套计数器：
///  - lifetime：单调递增，用于速度采样与流量桶增量（重启后从 0 开始）。
///  - run：每次同步开始清零，用于“本次运行”展示。
///
/// 速度采用“瞬时值”：
///  - 采样点由真实的字节写入事件驱动（<see cref="RecordDownloadedBytes"/>），
///    而不是只由 2 秒一次的定时器驱动，因此采样密度跟随实际下载速率；
///  - 计算区间是“窗口前最后一个点 → 当前点”，即使窗口内只剩 1 个采样点也能得出正确速率；
///  - 不做 60 秒平均，因此不会明显滞后于实际速度。
/// </summary>
public sealed class StatsService
{
    /// <summary>瞬时速度的统计窗口。</summary>
    private const long InstantWindowMs = 2000;

    /// <summary>窗口内最多保留的采样点数，防止高并发下无限增长。</summary>
    private const int MaxSamples = 4096;

    private readonly object _gate = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();

    /// <summary>窗口内的累计字节采样（lifetime 值）。</summary>
    private readonly Queue<Sample> _window = new();

    /// <summary>窗口之外、最近的一个采样点，作为计算区间起点。</summary>
    private Sample? _baseline;

    private readonly List<double> _speedSeries = [];

    // lifetime（不随 run 重置）
    private long _lifeBytes;
    private long _lifeFiles;
    private long _lifeWorks;
    private long _sampledBytes;
    private long _sampledFiles;
    private long _sampledWorks;

    // per-run（每次同步清零）
    private long _runBytes;
    private long _runFiles;
    private long _runWorks;
    private long _runApiCalls;

    private long _lastActivityMs;
    private string _statusText = "idle";
    private string? _currentAuthor;
    private string? _currentLane;
    private int _totalAuthors;
    private int _doneAuthors;

    public long TotalIllusts { get; private set; }
    public long TotalNovels { get; private set; }
    public long StartedAtMs { get; } = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    public PasActivity Activity { get; private set; } = PasActivity.Idle;
    public bool IsRunning => Activity != PasActivity.Idle;

    public string StatusText { get { lock (_gate) return _statusText; } }
    public string? CurrentAuthor { get { lock (_gate) return _currentAuthor; } }
    public string? CurrentLane { get { lock (_gate) return _currentLane; } }
    public int TotalAuthors { get { lock (_gate) return _totalAuthors; } }
    public int DoneAuthors { get { lock (_gate) return _doneAuthors; } }

    public long RunBytes { get { lock (_gate) return _runBytes; } }
    public long RunFiles { get { lock (_gate) return _runFiles; } }
    public long RunWorks { get { lock (_gate) return _runWorks; } }
    public long RunApiCalls { get { lock (_gate) return _runApiCalls; } }
    public long UptimeMs => _clock.ElapsedMilliseconds;

    private static long Now => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    private readonly record struct Sample(long T, long Bytes, long Files, long Works);

    /// <summary>
    /// 记录一个速度采样点。采样只在数据真正变化时写入，
    /// 因此窗口内的点数取决于真实流量，与定时器频率无关。
    /// </summary>
    private void AddSampleLocked()
    {
        var now = Now;

        // 同一毫秒内的多次写入合并为一个点：直接更新最后一点的累计值。
        // 这能避免“时间差为 0 导致速度虚高”。
        if (_window.Count > 0)
        {
            var tail = _window.Last();
            if (tail.T == now)
            {
                _window.Dequeue();
                _window.Enqueue(tail with { Bytes = _lifeBytes, Files = _lifeFiles, Works = _lifeWorks });
                return;
            }
        }

        _window.Enqueue(new Sample(now, _lifeBytes, _lifeFiles, _lifeWorks));
        TrimWindowLocked(now);
    }

    /// <summary>丢弃窗口外的采样，并保留最近的丢弃项作为计算基线。</summary>
    private void TrimWindowLocked(long now)
    {
        var cutoff = now - InstantWindowMs;

        // 至少保留 1 个窗口内的点。
        while (_window.Count > 1 && _window.Peek().T < cutoff)
        {
            _baseline = _window.Dequeue();
        }

        while (_window.Count > MaxSamples)
        {
            _baseline = _window.Dequeue();
        }
    }

    /// <summary>计算某段时间内的平均速率。</summary>
    private double RateLocked()
    {
        var now = Now;
        TrimWindowLocked(now);

        if (_window.Count == 0) return 0;

        var last = _window.Peek();
        foreach (var s in _window) last = s;

        var start = _baseline ?? _window.Peek();

        // 用真实经过时间；同一毫秒内多次写入时给一个极小的下限，避免除零，
        // 但下限足够小，不会把偶发突发放大成天文数字。
        var seconds = Math.Max(0.001, (last.T - start.T) / 1000.0);

        return Math.Max(0, last.Bytes - start.Bytes) / seconds;
    }

    /// <summary>文件速率与作品速率复用同一区间，只是取不同字段。</summary>
    private double RateOfLocked(Func<Sample, long> selector)
    {
        var now = Now;
        TrimWindowLocked(now);

        if (_window.Count == 0) return 0;

        var last = _window.Peek();
        foreach (var s in _window) last = s;

        var start = _baseline ?? _window.Peek();
        var seconds = Math.Max(0.001, (last.T - start.T) / 1000.0);

        return Math.Max(0, selector(last) - selector(start)) / seconds;
    }

    public double RecentBytesPerSecond { get { lock (_gate) return RateLocked(); } }
    public double RecentFilesPerSecond { get { lock (_gate) return RateOfLocked(x => x.Files); } }
    public double RecentWorksPerSecond { get { lock (_gate) return RateOfLocked(x => x.Works); } }

    public long UpdatedAtMs { get { lock (_gate) return _lastActivityMs; } }

    public void SetTotals(long illusts, long novels)
    {
        lock (_gate)
        {
            TotalIllusts = illusts;
            TotalNovels = novels;
        }
    }

    public void BeginRun(int totalAuthors)
    {
        lock (_gate)
        {
            Activity = PasActivity.Syncing;
            _statusText = "syncing";
            _totalAuthors = totalAuthors;
            _doneAuthors = 0;
            _doneUserIds.Clear();
            _lastActivityMs = Now;

            // 重置“本次运行”统计；lifetime 继续累计。
            _runBytes = 0;
            _runFiles = 0;
            _runWorks = 0;
            _runApiCalls = 0;

            _window.Clear();
            _baseline = null;

            // 新运行的起点：立即写一个采样，避免首帧速度为 0。
            AddSampleLocked();
        }
    }

    public void EndRun()
    {
        lock (_gate)
        {
            Activity = PasActivity.Idle;
            _statusText = "idle";
            _currentAuthor = null;
            _currentLane = null;
            _lastActivityMs = Now;
        }
    }

    public void SetCurrent(string? author, string? lane)
    {
        lock (_gate)
        {
            _currentAuthor = author;
            _currentLane = lane;
            _lastActivityMs = Now;
        }
    }

    /// <summary>
    /// 标记当前任务（作者 + 通道）完成。
    ///
    /// 分母是“本次运行涉及的作者数”，分子也必须是作者数，
    /// 因此同一作者的图片 + 小说两条通道只计一次。
    /// </summary>
    public void MarkTaskDone(uint userId)
    {
        lock (_gate)
        {
            if (_doneUserIds.Add(userId)) _doneAuthors = _doneUserIds.Count;
        }
    }

    private readonly HashSet<uint> _doneUserIds = [];

    public void RecordApiCall()
    {
        Interlocked.Increment(ref _runApiCalls);
    }

    public void RecordDownloadedBytes(long bytes)
    {
        if (bytes <= 0) return;
        lock (_gate)
        {
            _runBytes += bytes;
            _lifeBytes += bytes;
            _lastActivityMs = Now;
            if (Activity == PasActivity.Syncing)
            {
                Activity = PasActivity.Downloading;
                _statusText = "downloading";
            }

            // 关键：速度采样挂在真实写入事件上。
            AddSampleLocked();
        }
    }

    public void RecordCompletedFile()
    {
        lock (_gate)
        {
            _runFiles++;
            _lifeFiles++;
            _lastActivityMs = Now;
            AddSampleLocked();
        }
    }

    public void RecordCompletedWork()
    {
        lock (_gate)
        {
            _runWorks++;
            _lifeWorks++;
            _lastActivityMs = Now;
            AddSampleLocked();
        }
    }

    /// <summary>高频调用只更新时间点。</summary>
    public void NotifyProgress()
    {
        lock (_gate) _lastActivityMs = Now;
    }

    /// <summary>
    /// 每 2 秒左右调用：写入一个采样点（保证空闲时也有时间基准），
    /// 并把 lifetime 增量累加进分钟/小时桶。
    /// </summary>
    public void SampleTick(TrafficHistory history)
    {
        lock (_gate)
        {
            var now = Now;

            // 无论是否有流量，都打一个点，让速度计算始终有可用的区间起点。
            AddSampleLocked();

            var speed = RateLocked();
            _speedSeries.Add(Math.Round(speed, 1));
            if (_speedSeries.Count > 120) _speedSeries.RemoveRange(0, _speedSeries.Count - 120);

            // lifetime 增量：写入分钟/小时桶（桶内是“该区间内的增量”）。
            var deltaBytes = Math.Max(0, _lifeBytes - _sampledBytes);
            var deltaFiles = Math.Max(0, _lifeFiles - _sampledFiles);
            var deltaWorks = Math.Max(0, _lifeWorks - _sampledWorks);
            _sampledBytes = _lifeBytes;
            _sampledFiles = _lifeFiles;
            _sampledWorks = _lifeWorks;

            var minuteStart = now / 60_000 * 60_000;
            var minute = history.Minutes.LastOrDefault();
            if (minute is null || minute.StartMs != minuteStart)
            {
                minute = new TrafficBucket { StartMs = minuteStart };
                history.Minutes.Add(minute);
            }
            minute.Bytes += deltaBytes;
            minute.Files += (int)deltaFiles;
            minute.Works += (int)deltaWorks;

            var hourStart = now / 3_600_000 * 3_600_000;
            var hour = history.Hours.LastOrDefault();
            if (hour is null || hour.StartMs != hourStart)
            {
                hour = new TrafficBucket { StartMs = hourStart };
                history.Hours.Add(hour);
            }
            hour.Bytes += deltaBytes;
            hour.Files += (int)deltaFiles;
            hour.Works += (int)deltaWorks;

            while (history.Minutes.Count > 72 * 60) history.Minutes.RemoveAt(0);
            while (history.Hours.Count > 24 * 90) history.Hours.RemoveAt(0);
        }
    }

    public StatsSnapshot Snapshot()
    {
        lock (_gate)
        {
            return new StatsSnapshot(
                Activity.ToString().ToLowerInvariant(),
                _statusText,
                _currentAuthor,
                _currentLane,
                _totalAuthors,
                _doneAuthors,
                _runBytes,
                _runFiles,
                _runWorks,
                _runApiCalls,
                Math.Round(RateLocked(), 1),
                Math.Round(RateOfLocked(x => x.Files), 3),
                Math.Round(RateOfLocked(x => x.Works), 3),
                TotalIllusts,
                TotalNovels,
                UptimeMs,
                StartedAtMs,
                _lastActivityMs,
                [.. _speedSeries]);
        }
    }
}
