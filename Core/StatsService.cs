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
///  - lifetime：单调递增，仅用于计算流量桶的增量（重启后从 0 开始）。
///  - run：每次同步开始清零，用于“本次运行”展示。
/// 速度按“两次数据变更之间的增量 / 间隔”计算瞬时值，再做极短滑动平均，
/// 避免单个 256KB 块造成尖峰；不做 60 秒窗口平均，因此不会明显滞后于实际速度。
/// </summary>
public sealed class StatsService
{
    /// <summary>瞬时速度的滑动平均窗口：只抹平 1 秒内的抖动。</summary>
    private const long InstantWindowMs = 1000;

    private readonly object _gate = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();

    /// <summary>最近 1 秒内的采样点，用于瞬时速度。</summary>
    private readonly Queue<(long T, long Bytes, long Files, long Works)> _window = new();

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

    /// <summary>
    /// 瞬时速度：只统计最近 1 秒内的增量。
    ///
    /// 之前的实现是“最近 60 秒平均”，空闲叠加下载时会被严重稀释，
    /// 显示速度远低于实际吞吐。这里改为短窗口，接近即时读数。
    /// </summary>
    private double SpeedLocked()
    {
        var now = Now;
        var cutoff = now - InstantWindowMs;
        while (_window.Count > 0 && _window.Peek().T < cutoff) _window.Dequeue();

        if (_window.Count < 2) return 0;

        var first = _window.Peek();
        var last = _window.Last();
        var seconds = Math.Max(0.05, (last.T - first.T) / 1000.0);
        return Math.Max(0, last.Bytes - first.Bytes) / seconds;
    }

    private double RateLocked(Func<(long T, long Bytes, long Files, long Works), long> selector)
    {
        var now = Now;
        var cutoff = now - InstantWindowMs;
        while (_window.Count > 0 && _window.Peek().T < cutoff) _window.Dequeue();

        if (_window.Count < 2) return 0;

        var first = _window.Peek();
        var last = _window.Last();
        var seconds = Math.Max(0.05, (last.T - first.T) / 1000.0);
        return Math.Max(0, selector(last) - selector(first)) / seconds;
    }

    public double RecentBytesPerSecond { get { lock (_gate) return SpeedLocked(); } }
    public double RecentFilesPerSecond { get { lock (_gate) return RateLocked(x => x.Files); } }
    public double RecentWorksPerSecond { get { lock (_gate) return RateLocked(x => x.Works); } }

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
            _window.Enqueue((Now, _lifeBytes, _lifeFiles, _lifeWorks));
            _sampledBytes = _lifeBytes;
            _sampledFiles = _lifeFiles;
            _sampledWorks = _lifeWorks;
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
        }
    }

    public void RecordCompletedFile()
    {
        lock (_gate)
        {
            _runFiles++;
            _lifeFiles++;
            _lastActivityMs = Now;
        }
    }

    public void RecordCompletedWork()
    {
        lock (_gate)
        {
            _runWorks++;
            _lifeWorks++;
            _lastActivityMs = Now;
        }
    }

    /// <summary>高频调用只更新时间点，真正采样由 SampleTick 完成。</summary>
    public void NotifyProgress()
    {
        lock (_gate) _lastActivityMs = Now;
    }

    /// <summary>每 2 秒左右调用：记录速度样本，并把 lifetime 增量累加进分钟/小时桶。</summary>
    public void SampleTick(TrafficHistory history)
    {
        lock (_gate)
        {
            var now = Now;
            _window.Enqueue((now, _runBytes, _runFiles, _runWorks));
            while (_window.Count > 0 && _window.Peek().T < now - 120_000) _window.Dequeue();

            var speed = SpeedLocked();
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
                Math.Round(SpeedLocked(), 1),
                Math.Round(RateLocked(x => x.Files), 3),
                Math.Round(RateLocked(x => x.Works), 3),
                TotalIllusts,
                TotalNovels,
                UptimeMs,
                StartedAtMs,
                _lastActivityMs,
                [.. _speedSeries]);
        }
    }
}

