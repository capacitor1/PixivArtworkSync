using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using PixivArtworkSync.Config;

namespace PixivArtworkSync.Core;

/// <summary>
/// 文件下载器。
///
/// 关键修复（相对 FPBD）：Pixiv 图片服务器不返回 ETag，只返回 Last-Modified。
/// 旧实现用 ETag 做断点续传一致性校验，等于永远校验失败或永远通过，
/// 既可能拼出损坏文件，也可能重复下载整份内容。这里改为：
///   1. 请求时带 Range + If-Range: Last-Modified；
///   2. 收到 206 时比对 Last-Modified 与 Content-Range 总长；
///   3. 任何不一致都丢弃半成品，从零重新下载。
/// 网络错误无限重试；404 记录日志后跳过。
/// </summary>
public sealed class DownloadService
{
    private const int BufferSize = 256 * 1024;

    private readonly HttpClient _client;
    private readonly LogService _log;
    private readonly StatsService _stats;
    private readonly SemaphoreSlim _concurrency;
    private readonly HashSet<string> _active = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _activeGate = new();
    private int _activeCount;

    public int ActiveDownloads => Volatile.Read(ref _activeCount);

    public DownloadService(SettingsService settings, LogService log, StatsService stats)
    {
        _log = log;
        _stats = stats;

        var concurrency = Math.Clamp(settings.Current.DownloadConcurrency, 1, 128);
        _concurrency = new SemaphoreSlim(concurrency, concurrency);

        _client = new HttpClient(new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            MaxConnectionsPerServer = concurrency * 2,
            ConnectTimeout = TimeSpan.FromSeconds(20),
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
        })
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };
        _client.DefaultRequestHeaders.UserAgent.ParseAdd(
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/124.0.0.0 Safari/537.36");
        _client.DefaultRequestHeaders.Referrer = new Uri("https://www.pixiv.net/");
    }

    /// <summary>下载单个文件。返回本次实际写入的字节数（跳过或 404 返回 0）。</summary>
    public async Task<long> DownloadAsync(string url, string savePath, CancellationToken ct)
    {
        if (File.Exists(savePath) && !File.Exists(savePath + ".down"))
            return 0;

        // 同一路径只允许一个写入者
        lock (_activeGate)
        {
            if (!_active.Add(savePath)) return 0;
        }

        try
        {
            await _concurrency.WaitAsync(ct);
            Interlocked.Increment(ref _activeCount);
            try
            {
                return await DownloadCoreAsync(url, savePath, ct);
            }
            finally
            {
                Interlocked.Decrement(ref _activeCount);
                _concurrency.Release();
            }
        }
        finally
        {
            lock (_activeGate) _active.Remove(savePath);
        }
    }

    private async Task<long> DownloadCoreAsync(string url, string savePath, CancellationToken ct)
    {
        var dir = Path.GetDirectoryName(savePath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        var downPath = savePath + ".down";
        var retry429 = 3000;

        while (!ct.IsCancellationRequested)
        {
            try
            {
                var meta = ResumeMetadata.Load(downPath, savePath);
                var offset = meta.Offset;

                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                if (offset > 0)
                {
                    request.Headers.Range = new RangeHeaderValue(offset, null);
                    var validator = meta.LastModified ?? meta.ETag;
                    if (!string.IsNullOrEmpty(validator))
                        request.Headers.TryAddWithoutValidation("If-Range", validator);
                }

                using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);

                switch (response.StatusCode)
                {
                    case HttpStatusCode.TooManyRequests:
                        _log.Warn("DL", $"429 downloading {Path.GetFileName(savePath)}; waiting {retry429} ms");
                        await Task.Delay(retry429, ct);
                        retry429 = Math.Min(retry429 * 2, 5 * 60 * 1000);
                        continue;

                    case HttpStatusCode.NotFound:
                        _log.Warn("DL", $"HTTP 404: {url}");
                        TryDelete(downPath);
                        return 0;

                    case HttpStatusCode.RequestedRangeNotSatisfiable:
                        TryDelete(savePath);
                        TryDelete(downPath);
                        continue;
                }

                if (response.StatusCode == HttpStatusCode.OK)
                {
                    // 服务器不支持 Range 或文件已变更：完整重下
                    var newMeta = ResumeMetadata.FromResponse(response);
                    newMeta.Save(downPath);

                    await using var fs = OpenWrite(savePath, append: false);
                    var written = await CopyToAsync(response, fs, ct);
                    TryDelete(downPath);
                    return written;
                }

                if (response.StatusCode == HttpStatusCode.PartialContent)
                {
                    if (!meta.IsConsistentWith(response))
                    {
                        _log.Warn("DL", $"Remote changed during resume, restarting: {Path.GetFileName(savePath)}");
                        TryDelete(savePath);
                        TryDelete(downPath);
                        continue;
                    }

                    await using var fs = OpenWrite(savePath, append: true);
                    var written = await CopyToAsync(response, fs, ct);
                    TryDelete(downPath);
                    return written;
                }

                throw new HttpRequestException($"HTTP {(int)response.StatusCode} {response.ReasonPhrase}");
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return 0;
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or TaskCanceledException)
            {
                _log.Warn("DL", $"`{Path.GetFileName(savePath)}` error: {ex.Message}; retrying");
                await Task.Delay(3000, ct);
            }
        }

        return 0;
    }

    private static FileStream OpenWrite(string path, bool append)
        => new(path, append ? FileMode.Append : FileMode.Create, FileAccess.Write, FileShare.Read,
            BufferSize, FileOptions.SequentialScan);

    private async Task<long> CopyToAsync(HttpResponseMessage response, FileStream fs, CancellationToken ct)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        var buffer = new byte[BufferSize];
        long written = 0;
        int read;

        while ((read = await stream.ReadAsync(buffer, ct)) > 0)
        {
            await fs.WriteAsync(buffer.AsMemory(0, read), ct);
            written += read;
            _stats.RecordDownloadedBytes(read);
            _stats.NotifyProgress();
        }

        if (written > 0) _stats.RecordCompletedFile();
        return written;
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    /// <summary>
    /// .down 元数据（JSON）：
    /// { lastModified, etag, totalLength, offset }
    /// 同时兼容 FPBD 旧的两行纯文本格式（ETag, Length）。
    /// </summary>
    private sealed class ResumeMetadata
    {
        public string? LastModified { get; set; }
        public string? ETag { get; set; }
        public long TotalLength { get; set; }
        public long Offset { get; set; }

        public static ResumeMetadata Load(string downPath, string savePath)
        {
            var meta = new ResumeMetadata();

            if (!File.Exists(downPath) || !File.Exists(savePath))
                return meta;

            try
            {
                var text = File.ReadAllText(downPath).Trim();
                if (text.StartsWith('{'))
                {
                    meta = JsonSerializer.Deserialize<ResumeMetadata>(text, JsonFile.Options) ?? new ResumeMetadata();
                }
                else
                {
                    // 旧格式：第 1 行 ETag，第 2 行总长
                    var lines = text.Split('\n', StringSplitOptions.TrimEntries);
                    if (lines.Length >= 1 && !string.IsNullOrEmpty(lines[0])) meta.ETag = lines[0].Trim('"');
                    if (lines.Length >= 2 && long.TryParse(lines[1], out var len)) meta.TotalLength = len;
                }

                meta.Offset = new FileInfo(savePath).Length;

                // 本地已完整但残留 .down：视为已完成
                if (meta.TotalLength > 0 && meta.Offset >= meta.TotalLength)
                {
                    meta.Offset = 0;
                    TryDelete(downPath);
                    return new ResumeMetadata();
                }
            }
            catch
            {
                meta = new ResumeMetadata();
            }

            return meta;
        }

        public static ResumeMetadata FromResponse(HttpResponseMessage response)
        {
            return new ResumeMetadata
            {
                LastModified = response.Content.Headers.LastModified?.ToString("R"),
                ETag = response.Headers.ETag?.Tag,
                TotalLength = response.Content.Headers.ContentLength ?? 0,
                Offset = 0,
            };
        }

        public void Save(string downPath)
        {
            try
            {
                File.WriteAllText(downPath, JsonSerializer.Serialize(this, JsonFile.Options));
            }
            catch
            {
                // 元数据落盘失败不阻塞下载
            }
        }

        /// <summary>206 响应是否与本地半成品属于同一版本。</summary>
        public bool IsConsistentWith(HttpResponseMessage response)
        {
            var serverLastModified = response.Content.Headers.LastModified?.ToString("R");
            var serverETag = response.Headers.ETag?.Tag;

            if (!string.IsNullOrEmpty(ETag) && !string.IsNullOrEmpty(serverETag))
                return string.Equals(ETag, serverETag, StringComparison.Ordinal);

            if (!string.IsNullOrEmpty(LastModified) && !string.IsNullOrEmpty(serverLastModified))
                return string.Equals(LastModified, serverLastModified, StringComparison.Ordinal);

            // 没有任何可用校验时，用 Content-Range 的总长兜底。
            var range = response.Content.Headers.ContentRange;
            if (range?.Length is long total && TotalLength > 0)
                return total == TotalLength;

            return true;
        }
    }
}
