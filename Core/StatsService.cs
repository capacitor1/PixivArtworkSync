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
/// 运行期统计。实时数据由 Web 页面读取。
/// lifetime 计数器单调递增；run 计数器每次同步清零。
///
/// 实时速度分两层：
///   1. <b>滑动窗口平均</b>（<see cref="RateWindowMs"/> = 2 秒）：窗口内包含多次
///      真实写入事件，把 256KB 分块到达的不均匀性平摊掉。窗口远大于采样节拍，
///      因此每个采样点覆盖的是同一段历史，相邻点高度重叠 —— 这是平滑的来源。
///   2. <b>指数平滑</b>（<see cref="SmoothingAlpha"/>）：只用于压掉残余的量化抖动，
///      尤其是低速时一个分块就能让窗口平均翻倍的情况。
///
/// 采样节拍 250ms，曲线固定 240 点 ≈ 最近 60 秒。
/// </summary>
public sealed class StatsService
{
    /// <summary>
    /// 速率统计窗口。
    ///
    /// 必须明显大于单个分块的到达间隔（分块 256KB，高速时为几十毫秒），
    /// 否则窗口内的字节数是阶梯状跳变的，算出来的速率就会锯齿。
    /// </summary>
    private const long RateWindowMs = 2000;

    /// <summary>窗口内最多保留的采样点数，防御极端并发下的无限增长。</summary>
    private const int MaxSamples = 8192;

    /// <summary>曲线容量。采样 250ms → 240 点覆盖最近 60 秒。</summary>
    private const int SpeedSeriesMax = 240;

    /// <summary>
    /// 指数平滑系数（每个采样节拍应用一次）。
    ///
    /// 0.3 对应时间常数 ≈ 0.83 秒（约 3.3 个节拍）：足以吸收低速时的单块跳变，
    /// 又不会让高速变化的响应滞后到可感知。
    /// </summary>
    private const double SmoothingAlpha = 0.3;

    /// <summary>计算区间下限，避免启动瞬间用极小间隔算出天文数字。</summary>
    private const double MinRateSeconds = 0.05;

    /// <summary>
    /// 时钟回拨或节拍过密时跳过本拍，保留上一轮结果。
    /// </summary>
    private const long MinTickIntervalMs = 20;

    private readonly object _gate = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();

    /// <summary>
    /// 窗口内的累计值采样（lifetime 值），按时间升序。
    ///
    /// 采样点来自两个来源：真实写入事件（<see cref="RecordDownloadedBytes"/> 等）
    /// 与固定节拍的 <see cref="SampleTick"/>。写入事件让高速时窗口内有足够多的点，
    /// 节拍点保证空闲时窗口也能随时间滑动（速度按时归零）。
    /// </summary>
    private readonly List<Sample> _window = [];

    /// <summary>窗口之外、最近的一个采样点，作为计算区间的起点。</summary>
    private Sample? _baseline;

    /// <summary>
    /// 速度曲线：固定长度环形缓冲，未填充位置保持 0。
    /// 长度恒定，前端的时间轴才不会随数据量缩放。
    /// </summary>
    private readonly double[] _speedSeries = new double[SpeedSeriesMax];

    private int _speedCursor;
    private int _speedFilled;

    // 平滑后的实时速度（只在 SampleTick 里更新，与推送节拍解耦）
    private double _smoothBytesPerSec;
    private double _smoothFilesPerSec;
    private double _smoothWorksPerSec;
    private bool _smoothReady;

    private long _lastTickAt;

    private readonly record struct Sample(long T, long Bytes, long Files, long Works);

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

    public double RecentBytesPerSecond { get { lock (_gate) return _smoothBytesPerSec; } }
    public double RecentFilesPerSecond { get { lock (_gate) return _smoothFilesPerSec; } }
    public double RecentWorksPerSecond { get { lock (_gate) return _smoothWorksPerSec; } }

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

            ResetSpeedLocked();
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
            ResetSpeedLocked();
        }
    }

    /// <summary>清空速率状态，下一拍从零开始计算。</summary>
    private void ResetSpeedLocked()
    {
        _window.Clear();
        _baseline = null;
        _lastTickAt = 0;

        _smoothBytesPerSec = 0;
        _smoothFilesPerSec = 0;
        _smoothWorksPerSec = 0;
        _smoothReady = false;

        // 曲线清空但长度不变，前端时间轴始终稳定。
        Array.Clear(_speedSeries);
        _speedCursor = 0;
        _speedFilled = 0;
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

    /// <summary>标记当前任务完成；同一作者的图片 + 小说只计一次。</summary>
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

            // 写入事件也是采样点：高速时窗口里因此有足够多的点，
            // 速率才不会因为「一个节拍才一个点」而变成阶梯。
            AddSampleLocked(Now);
        }
    }

    public void RecordCompletedFile()
    {
        lock (_gate)
        {
            _runFiles++;
            _lifeFiles++;
            _lastActivityMs = Now;
            AddSampleLocked(Now);
        }
    }

    public void RecordCompletedWork()
    {
        lock (_gate)
        {
            _runWorks++;
            _lifeWorks++;
            _lastActivityMs = Now;
            AddSampleLocked(Now);
        }
    }

    /// <summary>高频调用只更新时间点。</summary>
    public void NotifyProgress()
    {
        lock (_gate) _lastActivityMs = Now;
    }

    /// <summary>
    /// 记录一个采样点。同一毫秒内的多次写入合并到末尾点，
    /// 避免时间差为 0 时速度虚高。
    /// </summary>
    private void AddSampleLocked(long now)
    {
        if (_window.Count > 0)
        {
            var tail = _window[^1];
            if (tail.T == now)
            {
                _window[^1] = tail with { Bytes = _lifeBytes, Files = _lifeFiles, Works = _lifeWorks };
                return;
            }
        }

        _window.Add(new Sample(now, _lifeBytes, _lifeFiles, _lifeWorks));
        TrimWindowLocked(now);
    }

    /// <summary>
    /// 只保留「最后一个不晚于窗口起点的点」+ 窗口内的点。
    ///
    /// 保留那个窗口外的点很关键：它是计算区间的左端点。直接丢掉会让区间起点
    /// 跳到下一个采样点，区间长度突跳，速率跟着跳。
    /// </summary>
    private void TrimWindowLocked(long now)
    {
        var cutoff = now - RateWindowMs;

        var firstInside = 0;
        while (firstInside < _window.Count && _window[firstInside].T < cutoff) firstInside++;

        var drop = Math.Max(0, firstInside - 1);
        if (drop > 0)
        {
            _baseline = _window[drop - 1];
            _window.RemoveRange(0, drop);
        }

        if (_window.Count > MaxSamples)
        {
            _baseline = _window[_window.Count - MaxSamples - 1];
            _window.RemoveRange(0, _window.Count - MaxSamples);
        }
    }

    /// <summary>
    /// 用窗口内的增量算平均速率（未平滑）。
    ///
    /// 区间 = [窗口起点, 当前时刻]，两端都在采样点上取值；
    /// 窗口内采样点足够密，因此这个平均值本身已经很平缓。
    /// </summary>
    private double WindowRateLocked(long now, Func<Sample, long> selector)
    {
        TrimWindowLocked(now);

        if (_window.Count == 0) return 0;

        var last = _window[^1];
        var start = _baseline ?? _window[0];

        var seconds = Math.Max(MinRateSeconds, (last.T - start.T) / 1000.0);
        return Math.Max(0, selector(last) - selector(start)) / seconds;
    }

    /// <summary>
    /// 每 250ms 由采样循环调用一次。
    ///
    /// 先补一个节拍采样点（保证空闲时窗口也能滑动、速度按时归零），
    /// 再算窗口平均，最后做一次指数平滑写入曲线。
    /// </summary>
    public void SampleTick(TrafficHistory history, long nowMs = 0)
    {
        lock (_gate)
        {
            var now = nowMs > 0 ? nowMs : Now;

            // 节拍过密（时钟回拨或调度抖动）时跳过，避免用极小分母放大噪声。
            var elapsed = _lastTickAt == 0 ? long.MaxValue : now - _lastTickAt;
            if (elapsed < MinTickIntervalMs && _lastTickAt != 0) return;
            _lastTickAt = now;

            AddSampleLocked(now);

            var rawBytes = WindowRateLocked(now, s => s.Bytes);
            var rawFiles = WindowRateLocked(now, s => s.Files);
            var rawWorks = WindowRateLocked(now, s => s.Works);

            if (!_smoothReady)
            {
                // 首个有效读数直接采信，避免从头爬升。
                _smoothBytesPerSec = rawBytes;
                _smoothFilesPerSec = rawFiles;
                _smoothWorksPerSec = rawWorks;
                _smoothReady = true;
            }
            else
            {
                _smoothBytesPerSec += (rawBytes - _smoothBytesPerSec) * SmoothingAlpha;
                _smoothFilesPerSec += (rawFiles - _smoothFilesPerSec) * SmoothingAlpha;
                _smoothWorksPerSec += (rawWorks - _smoothWorksPerSec) * SmoothingAlpha;
            }

            // 极小残值归零，避免显示成 0.03 B/s 这种噪声。
            if (_smoothBytesPerSec < 1) _smoothBytesPerSec = 0;
            if (_smoothFilesPerSec < 0.005) _smoothFilesPerSec = 0;
            if (_smoothWorksPerSec < 0.005) _smoothWorksPerSec = 0;

            // 环形写入：始终占满整个数组，未填充的位置保持 0。
            _speedSeries[_speedCursor] = Math.Round(_smoothBytesPerSec, 1);
            _speedCursor = (_speedCursor + 1) % SpeedSeriesMax;
            if (_speedFilled < SpeedSeriesMax) _speedFilled++;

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
                Math.Round(_smoothBytesPerSec, 1),
                Math.Round(_smoothFilesPerSec, 3),
                Math.Round(_smoothWorksPerSec, 3),
                TotalIllusts,
                TotalNovels,
                UptimeMs,
                StartedAtMs,
                _lastActivityMs,
                SpeedSeriesSnapshotLocked());
        }
    }

    /// <summary>
    /// 按时间顺序展开环形缓冲（最旧→最新）。
    /// 始终返回完整长度，未填充的位置是 0，前端因此得到稳定的时间轴。
    /// </summary>
    private double[] SpeedSeriesSnapshotLocked()
    {
        var result = new double[SpeedSeriesMax];

        // 还没填满时，数据都在前 _speedCursor 个位置上，直接复制即可。
        if (_speedFilled < SpeedSeriesMax)
        {
            Array.Copy(_speedSeries, result, _speedFilled);
            return result;
        }

        // 已填满：光标处是最旧的一个点。
        var tailLength = SpeedSeriesMax - _speedCursor;
        Array.Copy(_speedSeries, _speedCursor, result, 0, tailLength);
        Array.Copy(_speedSeries, 0, result, tailLength, _speedCursor);
        return result;
    }
}
