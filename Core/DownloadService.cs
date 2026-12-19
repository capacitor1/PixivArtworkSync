using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using PixivArtworkSync.Config;

namespace PixivArtworkSync.Core;

/// <summary>
/// 单文件下载结果。
///
/// 必须区分「跳过」与「失败」：调用方据此决定是否把作品计入已下载索引。
/// 把中断的半成品当成完成，会导致该作品再也不会被重试。
/// </summary>
public readonly record struct DownloadResult(bool Ok, long Bytes)
{
    /// <summary>本地已存在完整文件，无需下载。</summary>
    public static DownloadResult Skipped => new(true, 0);

    /// <summary>被取消、404 或出错：文件不完整，下次必须重试。</summary>
    public static DownloadResult Failed => new(false, 0);

    /// <summary>本次实际写入的字节数。</summary>
    public long Length => Bytes;
}

/// <summary>
/// 文件下载器。Pixiv 不返回 ETag，断点续传用 Range + If-Range(Last-Modified)；
/// 206 时校验 Last-Modified 与 Content-Range 总长，不一致就从零重下。
///
/// 完成语义：
///   下载成功 → 删除 .down。因此「文件存在且没有 .down」就是完整的直接证据。
///   .down 只保存续传所需的校验数据（lastModified / etag / totalLength），
///   下载过程中的任何状态都不写到别处。
/// </summary>
public sealed class DownloadService
{
    private const int BufferSize = 256 * 1024;

    /// <summary>续传状态文件后缀。仅下载中存在，成功后删除。</summary>
    private const string DownSuffix = ".down";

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
            // 二进制文件必须原样落盘：一旦开启自动解压，.NET 会移除 Content-Length，
            // 既无法校验完整性，也可能改写数据本身。
            AutomaticDecompression = DecompressionMethods.None,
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

    /// <summary>
    /// 下载单个文件。
    ///
    /// 服务器返回什么就原样写什么，不做任何解压或格式推断。
    /// 只有拿到 Content-Length 时才用它校验字节数；没有 Content-Length
    /// 只记录一条 WARN，数据流正常结束即视为完成。
    /// </summary>
    public async Task<DownloadResult> DownloadAsync(string url, string savePath, CancellationToken ct)
    {
        // 文件已存在且没有 .down：上一次下载已确认成功，无需重复下载。
        if (File.Exists(savePath) && !File.Exists(savePath + DownSuffix))
            return DownloadResult.Skipped;

        // 同一路径只允许一个写入者
        lock (_activeGate)
        {
            if (!_active.Add(savePath)) return DownloadResult.Skipped;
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

    private async Task<DownloadResult> DownloadCoreAsync(string url, string savePath, CancellationToken ct)
    {
        var dir = Path.GetDirectoryName(savePath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        var downPath = savePath + DownSuffix;
        var retry429 = 3000;

        while (!ct.IsCancellationRequested)
        {
            try
            {
                var meta = ResumeMetadata.Load(downPath, savePath);
                var offset = meta.Offset;

                // 上次请求没有 Content-Length：无法判断续传位置是否可信，彻底重下。
                if (File.Exists(downPath) && !meta.HasContentLength)
                {
                    TryDelete(savePath);
                    TryDelete(downPath);
                    offset = 0;
                    meta = new ResumeMetadata();
                }

                // 「刚下完但 .down 没来得及删」：长度与记录相符即视为完成。
                if (meta.HasContentLength && offset == meta.TotalLength)
                {
                    TryDelete(downPath);
                    return new DownloadResult(true, offset);
                }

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
                        TryDelete(savePath);
                        return DownloadResult.Failed;

                    case HttpStatusCode.RequestedRangeNotSatisfiable:
                        TryDelete(savePath);
                        TryDelete(downPath);
                        continue;
                }

                if (response.StatusCode == HttpStatusCode.OK)
                {
                    // 服务器不支持 Range 或文件已变更：完整重下
                    var newMeta = ResumeMetadata.FromResponse(response);

                    // 无 Content-Length 时同样落盘记录，用于标记「这份数据无法续传」。
                    newMeta.Save(downPath);

                    long written;
                    await using (var fs = OpenWrite(savePath, append: false))
                    {
                        written = await CopyToAsync(response, fs, ct);
                    }

                    // 只有明确给出 Content-Length 时才校验字节数。
                    if (newMeta.HasContentLength && written != newMeta.TotalLength)
                    {
                        _log.Warn("DL", $"`{Path.GetFileName(savePath)}` incomplete " +
                                        $"({written}/{newMeta.TotalLength}); keeping .down for resume");
                        return DownloadResult.Failed;
                    }

                    // 数据已原样写入磁盘，视为完成。
                    TryDelete(downPath);
                    return new DownloadResult(true, written);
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

                    // 206 的总长来自 Content-Range。
                    var expected = response.Content.Headers.ContentRange?.Length ?? 0;

                    var baseOffset = meta.Offset;
                    long written;
                    await using (var fs = OpenWrite(savePath, append: true))
                    {
                        written = await CopyToAsync(response, fs, ct);
                    }

                    if (expected > 0 && baseOffset + written != expected)
                    {
                        _log.Warn("DL", $"`{Path.GetFileName(savePath)}` resume incomplete " +
                                        $"({baseOffset}+{written}/{expected}); keeping .down");
                        return DownloadResult.Failed;
                    }

                    // 续传完成：同样删除 .down。
                    TryDelete(downPath);
                    return new DownloadResult(true, written);
                }

                throw new HttpRequestException($"HTTP {(int)response.StatusCode} {response.ReasonPhrase}");
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // 被取消：保留 .down 与半成品，下次启动继续续传。
                return DownloadResult.Failed;
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or TaskCanceledException)
            {
                _log.Warn("DL", $"`{Path.GetFileName(savePath)}` error: {ex.Message}; retrying");
                try { await Task.Delay(3000, ct); }
                catch (OperationCanceledException) { return DownloadResult.Failed; }
            }
        }

        return DownloadResult.Failed;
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

        // 必须刷到磁盘：否则随后写的完成标记会记录一个尚未真正落盘的长度，
        // 进程若在此刻退出，下次启动会看到「长度对得上但内容残缺」。
        await fs.FlushAsync(ct);

        if (written > 0) _stats.RecordCompletedFile();
        return written;
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    /// <summary>
    /// .down 元数据（JSON）：{ lastModified, etag, hasContentLength, totalLength }
    /// 只在下载过程中存在；下载完成后删除。
    /// </summary>
    private sealed class ResumeMetadata
    {
        public string? LastModified { get; set; }
        public string? ETag { get; set; }

        /// <summary>
        /// 本次请求是否拿到了 Content-Length。
        ///
        /// 没有 Content-Length 时无法信任续传位置，下次启动会彻底重下。
        /// 这是显式记录的状态，不再靠 totalLength 是否为 0 推断。
        /// </summary>
        public bool HasContentLength { get; set; }

        public long TotalLength { get; set; }

        /// <summary>本地已有字节数（读取时的实际文件长度）。</summary>
        public long Offset { get; set; }

        /// <summary>
        /// 读取续传元数据。
        ///
        /// .down 为空或不是合法 JSON 时视为损坏：清掉残留并从头下载。
        /// </summary>
        public static ResumeMetadata Load(string downPath, string savePath)
        {
            var meta = new ResumeMetadata();

            if (!File.Exists(downPath) || !File.Exists(savePath))
                return meta;

            try
            {
                var text = File.ReadAllText(downPath).Trim();

                if (text.Length == 0) return Corrupt(downPath, savePath);
                if (!text.StartsWith('{')) return Corrupt(downPath, savePath);

                meta = JsonSerializer.Deserialize<ResumeMetadata>(text, JsonFile.Options)
                       ?? Corrupt(downPath, savePath);

                meta.Offset = new FileInfo(savePath).Length;

                // 总长已知且本地已超长：文件损坏，重下。
                if (meta.HasContentLength && meta.TotalLength > 0 && meta.Offset > meta.TotalLength)
                    return Corrupt(downPath, savePath);
            }
            catch
            {
                return Corrupt(downPath, savePath);
            }

            return meta;
        }

        /// <summary>丢弃损坏的 .down，下次按完整下载处理。</summary>
        private static ResumeMetadata Corrupt(string downPath, string savePath)
        {
            TryDelete(downPath);
            TryDelete(savePath);
            return new ResumeMetadata();
        }

        public static ResumeMetadata FromResponse(HttpResponseMessage response)
        {
            var length = response.Content.Headers.ContentLength;
            var rangeTotal = response.Content.Headers.ContentRange?.Length;

            var total = length ?? rangeTotal ?? 0;

            return new ResumeMetadata
            {
                LastModified = response.Content.Headers.LastModified?.ToString("R"),
                ETag = response.Headers.ETag?.Tag,
                HasContentLength = total > 0,
                TotalLength = total,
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
