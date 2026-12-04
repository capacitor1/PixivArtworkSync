using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Nodes;
using PixivArtworkSync.Config;

namespace PixivArtworkSync.Core;

/// <summary>
/// Pixiv 请求客户端。沿用旧项目的核心策略：
/// 全局 API 最小间隔、429 指数退避、5xx 重试、无限网络重试、404 记录并跳过。
/// 下载端：Pixiv 不返回 ETag，断点续传改用 Last-Modified + 总长度校验。
/// </summary>
public sealed class PixivClient : IDisposable
{
    private const string UserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/124.0.0.0 Safari/537.36";

    private readonly HttpClient _apiClient;
    private readonly SemaphoreSlim _rateGate = new(1, 1);
    private readonly SettingsService _settings;
    private readonly LogService _log;
    private readonly StatsService _stats;
    private DateTime _lastCallUtc = DateTime.MinValue;

    public int ApiRequestDelay => _settings.Current.ApiRequestDelay;
    public int Initial429Delay => _settings.Current.Init429Delay;

    public PixivClient(SettingsService settings, LogService log, StatsService stats)
    {
        _settings = settings;
        _log = log;
        _stats = stats;

        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            MaxConnectionsPerServer = Math.Max(16, settings.Current.DownloadConcurrency * 2),
            ConnectTimeout = TimeSpan.FromSeconds(20),
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
        };

        _apiClient = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(100) };
        _apiClient.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgent);

        ReloadCookie();
    }

    public void ReloadCookie()
    {
        _apiClient.DefaultRequestHeaders.Remove("Cookie");
        var cookie = _settings.Current.Cookie;
        if (!string.IsNullOrWhiteSpace(cookie))
        {
            _apiClient.DefaultRequestHeaders.TryAddWithoutValidation("Cookie", cookie);
        }
    }

    /// <summary>带限速和重试的 Pixiv Ajax JSON 请求。失败时返回 null（旧项目语义）。</summary>
    public async Task<JsonNode?> GetJsonAsync(string api, string referer, CancellationToken ct = default)
        => (await GetJsonWithStatusAsync(api, referer, ct)).Json;

    /// <summary>与 GetJsonAsync 相同，但同时返回最终 HTTP 状态码，供 404 判定使用。</summary>
    public async Task<(JsonNode? Json, int Status)> GetJsonWithStatusAsync(string api, string referer, CancellationToken ct = default)
    {
        var retryDelay = Initial429Delay;

        while (!ct.IsCancellationRequested)
        {
            try
            {
                await ThrottleAsync(ct);

                using var request = new HttpRequestMessage(HttpMethod.Get, api);
                request.Headers.Referrer = new Uri(referer);
                request.Headers.TryAddWithoutValidation("Accept", "application/json, text/plain, */*");
                request.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest");

                using var response = await _apiClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);

                if (response.StatusCode == HttpStatusCode.TooManyRequests)
                {
                    _log.Warn("API", $"429 for {Short(api)}; waiting {retryDelay} ms");
                    await Task.Delay(retryDelay, ct);
                    retryDelay = Math.Min(retryDelay * 2, 10 * 60 * 1000);
                    continue;
                }

                if ((int)response.StatusCode >= 500)
                {
                    _log.Warn("API", $"{(int)response.StatusCode} for {Short(api)}; retrying");
                    await Task.Delay(1000, ct);
                    continue;
                }

                if (!response.IsSuccessStatusCode)
                {
                    _log.Error("API", $"{(int)response.StatusCode} for {api}");
                    return (null, (int)response.StatusCode);
                }

                var text = await response.Content.ReadAsStringAsync(ct);
                JsonNode? json;
                try
                {
                    json = JsonNode.Parse(text);
                }
                catch (JsonException ex)
                {
                    _log.Warn("API", $"JSON parse failed for {Short(api)}: {ex.Message}");
                    return (null, (int)response.StatusCode);
                }

                if (json is null)
                {
                    await Task.Delay(1000, ct);
                    continue;
                }

                if (json["error"] is JsonValue errValue && errValue.TryGetValue(out bool isError) && isError)
                {
                    var message = json["message"]?.GetValue<string>() ?? "Unknown";
                    _log.Warn("API", $"JSON error for {Short(api)}: {message}");
                    return (null, (int)response.StatusCode);
                }

                _stats.RecordApiCall();
                return (json, (int)response.StatusCode);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return (null, 0);
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or TaskCanceledException)
            {
                _log.Warn("API", $"{Short(api)} network error: {ex.Message}");
                await DelaySafe(3000, ct);
            }
            catch (Exception ex)
            {
                _log.Warn("API", $"{Short(api)} unexpected: {ex.Message}");
                await DelaySafe(3000, ct);
            }
        }

        return (null, 0);
    }

    private async Task ThrottleAsync(CancellationToken ct)
    {
        var delayMs = ApiRequestDelay;
        await _rateGate.WaitAsync(ct);
        try
        {
            var elapsed = (DateTime.UtcNow - _lastCallUtc).TotalMilliseconds;
            if (elapsed < delayMs)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(delayMs - elapsed), ct);
            }
            _lastCallUtc = DateTime.UtcNow;
        }
        finally
        {
            _rateGate.Release();
        }
    }

    private static async Task DelaySafe(int ms, CancellationToken ct)
    {
        try { await Task.Delay(ms, ct); } catch (OperationCanceledException) { }
    }

    private static string Short(string api)
        => api.Length > 70 ? api[..70] + "..." : api;

    public void Dispose()
    {
        _apiClient.Dispose();
        _rateGate.Dispose();
    }
}



