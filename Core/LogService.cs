using System.Collections.Concurrent;
using System.Text;

namespace PixivArtworkSync.Core;

public sealed record LogEntry(long AtMs, string Level, string Category, string Message);

/// <summary>
/// 内部缓存型日志：内存环形缓冲 + 按天文件。默认不向控制台输出，保证全自动静默运行。
/// </summary>
public sealed class LogService
{
    public const int MaxEntries = 4000;

    private readonly ConcurrentQueue<LogEntry> _entries = new();
    private readonly object _fileGate = new();
    private readonly string _logDir;
    private readonly bool _fileEnabled;
    private readonly bool _console;
    private readonly int _retainDays;

    public LogService(string appDir, bool fileEnabled, bool console, int retainDays)
    {
        _logDir = Path.Combine(appDir, "logs");
        _fileEnabled = fileEnabled;
        _console = console;
        _retainDays = Math.Max(1, retainDays);
        if (_fileEnabled) Directory.CreateDirectory(_logDir);
    }

    public IReadOnlyList<LogEntry> Snapshot(int take = 300)
        => _entries.Reverse().Take(take).ToArray();

    public void Info(string category, string message) => Write("INFO", category, message);
    public void Warn(string category, string message) => Write("WARN", category, message);
    public void Error(string category, string message) => Write("ERROR", category, message);

    public void Write(string level, string category, string message)
    {
        var entry = new LogEntry(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), level, category, message);
        _entries.Enqueue(entry);
        while (_entries.Count > MaxEntries) _entries.TryDequeue(out _);

        if (_console)
        {
            Console.WriteLine($"[{level}] [{category}] {message}");
        }

        if (!_fileEnabled) return;

        lock (_fileGate)
        {
            try
            {
                var today = DateTime.Now;
                var path = Path.Combine(_logDir, $"pas-{today:yyyy-MM-dd}.log");
                var line = $"{today:yyyy-MM-dd HH:mm:ss.fff} [{level}] [{category}] {message}{Environment.NewLine}";
                File.AppendAllText(path, line, new UTF8Encoding(false));
            }
            catch
            {
                // 日志失败不影响主流程
            }
        }
    }

    public void Prune()
    {
        if (!_fileEnabled || !Directory.Exists(_logDir)) return;
        try
        {
            var threshold = DateTime.Now.AddDays(-_retainDays);
            foreach (var file in Directory.EnumerateFiles(_logDir, "pas-*.log"))
            {
                if (File.GetLastWriteTime(file) < threshold) File.Delete(file);
            }
        }
        catch
        {
            // 忽略
        }
    }
}
