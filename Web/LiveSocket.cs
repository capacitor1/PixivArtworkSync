using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;

namespace PixivArtworkSync.Web;

/// <summary>
/// 实时通道 /ws：WebSocket + 自定义二进制帧。
///
/// 帧格式（小端序）：[PktLength: UInt32][CmdId: UInt16][Codec: UInt8][Payload]
/// 客户端请求体为纯二进制明文（例如 logs 请求就是 UInt16 的 take）。
/// 状态与流量按连接做增量推送：只发送变化的节点，无变化时发送空对象/空数组。
/// </summary>
public static class LiveSocket
{
    private const int MaxMessage = 256 * 1024;
    private static int _activeConnections;

    /// <summary>
    /// 当前所有打开的连接。关闭进程时必须主动踢掉它们，否则 Kestrel 会一直等
    /// 这些长连接结束（浏览器不主动断开就永远不返回），表现为命令行窗口假死。
    /// </summary>
    private static readonly ConcurrentDictionary<WebSocket, byte> _sockets = new();

    /// <summary>
    /// 全局关闭信号。CloseAllAsync 会取消它，所有接收循环据此立刻退出，
    /// 不必等客户端回一个 Close 帧（很多客户端根本不会回）。
    /// </summary>
    private static readonly CancellationTokenSource _shutdown = new();

    /// <summary>当前活跃的实时连接数（诊断用）。</summary>
    public static int ActiveConnections => Volatile.Read(ref _activeConnections);

    public static void Map(WebApplication app, string basePath)
    {
        var route = basePath == "/" ? "/ws" : basePath.TrimEnd('/') + "/ws";

        app.Map(route, async (HttpContext ctx) =>
        {
            if (!ctx.WebSockets.IsWebSocketRequest)
            {
                ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
                return;
            }

            using var socket = await ctx.WebSockets.AcceptWebSocketAsync();
            await HandleAsync(socket, ctx.RequestServices, ctx.RequestAborted);
        });
    }

    /// <summary>
    /// 主动关闭全部连接（进程退出时调用）。
    /// 用 1001 Going Away 告知客户端这是正常下线，前端会显示「连接已断开」。
    /// </summary>
    public static async Task CloseAllAsync(TimeSpan timeout)
    {
        var sockets = _sockets.Keys.ToArray();

        if (sockets.Length == 0)
        {
            try { _shutdown.Cancel(); } catch { }
            return;
        }

        using var cts = new CancellationTokenSource(timeout);

        // 第一步：发 Close 帧，让客户端知道这是正常下线（前端会显示「连接已断开」）。
        var closing = sockets.Select(async socket =>
        {
            try
            {
                if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
                {
                    await socket.CloseOutputAsync(
                        WebSocketCloseStatus.EndpointUnavailable, "server shutting down", cts.Token);
                }
            }
            catch
            {
                // 对端已断开或超时：忽略，后面统一收尾。
            }
        });

        try { await Task.WhenAll(closing); } catch { }

        // 第二步：取消所有接收循环。必须放在发完 Close 帧之后 ——
        // 这才会让处理器从 ReceiveAsync 返回，宿主才能完成关闭。
        try { _shutdown.Cancel(); } catch { }

        // 第三步：给客户端一点时间读到关闭帧，再强制收尾。
        // 不加这一步的话 Abort 会抢先，客户端只能看到连接被重置。
        try { await Task.Delay(100, CancellationToken.None); } catch { }

        foreach (var socket in _sockets.Keys.ToArray())
        {
            try { socket.Abort(); } catch { }
            Unregister(socket);
        }
    }

    private static void Register(WebSocket socket) => _sockets.TryAdd(socket, 0);

    private static void Unregister(WebSocket socket) => _sockets.TryRemove(socket, out _);

    private static async Task HandleAsync(WebSocket socket, IServiceProvider sp, CancellationToken ct)
    {
        Interlocked.Increment(ref _activeConnections);
        Register(socket);
        try
        {
            await HandleCoreAsync(socket, sp, ct);
        }
        finally
        {
            Unregister(socket);
            Interlocked.Decrement(ref _activeConnections);
        }
    }

    private static async Task HandleCoreAsync(WebSocket socket, IServiceProvider sp, CancellationToken ct)
    {
        var allowDeflate = true;
        var sends = new SemaphoreSlim(1, 1);
        var statusGate = new SemaphoreSlim(1, 1);
        var fastGate = new SemaphoreSlim(1, 1);
        var trafficGate = new SemaphoreSlim(1, 1);
        var logsGate = new SemaphoreSlim(1, 1);
        var clientPage = 1;   // 由客户端请求决定；后台推送沿用该页与页大小
        var clientSize = 20;  // 0 表示“显示所有”

        JsonObject? lastStatus = null;
        JsonObject? lastFastStatus = null;
        Dictionary<long, TrafficBucketDto> lastMinutes = [];
        var trafficInitialized = false;
        long lastLogSeq = 0;
        var logsInitialized = false;

        // 三路取消：请求中止（客户端断开）、连接自身关闭、进程整体关闭。
        // 第三路是关键 —— 进程关闭时仅 Abort 连接不足以让 ReceiveAsync 返回，
        // 必须显式取消它，否则宿主会一直等这个请求结束。
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _shutdown.Token);

        async Task SendAsync<T>(ushort cmd, T payload)
        {
            if (socket.State != WebSocketState.Open) return;
            await sends.WaitAsync(linked.Token);
            try
            {
                var frame = WireProtocol.BuildFrame(cmd, payload, allowDeflate);
                await socket.SendAsync(frame, WebSocketMessageType.Binary, true, linked.Token);
            }
            finally
            {
                sends.Release();
            }
        }

        async Task SendStatusAsync(int page, int size)
        {
            await statusGate.WaitAsync(linked.Token);
            try
            {
                var status = LivePayloads.BuildStatus(sp, page, size);
                var current = (JsonObject)JsonSerializer.SerializeToNode(status, WireProtocol.JsonOptions)!;
                var delta = lastStatus is null ? current : LiveDelta.Diff(lastStatus, current);
                lastStatus = current;
                if (delta.Count == 0) return;
                await SendAsync(WireProtocol.CmdStatusResponse, delta);
            }
            finally
            {
                statusGate.Release();
            }
        }

        /// <summary>
        /// 高频轻量状态：只序列化变化中的标量字段，单帧通常只有几十字节。
        /// 计划泳道不参与，因此可以远高于完整状态帧的频率推送。
        /// </summary>
        async Task SendFastStatusAsync()
        {
            await fastGate.WaitAsync(linked.Token);
            try
            {
                var fast = LivePayloads.BuildFastStatus(sp);
                var current = (JsonObject)JsonSerializer.SerializeToNode(fast, WireProtocol.JsonOptions)!;
                var delta = lastFastStatus is null ? current : LiveDelta.Diff(lastFastStatus, current);
                lastFastStatus = current;
                if (delta.Count == 0) return;
                await SendAsync(WireProtocol.CmdFastStatusResponse, delta);
            }
            finally
            {
                fastGate.Release();
            }
        }

        async Task SendTrafficAsync()
        {
            await trafficGate.WaitAsync(linked.Token);
            try
            {
                var minutes = LivePayloads.BuildTraffic(sp);
                var full = !trafficInitialized;
                if (full && minutes.Count == 0) return;

                var changed = full ? minutes : ChangedBuckets(minutes, lastMinutes);
                if (changed.Count == 0) return;

                await SendAsync(WireProtocol.CmdTrafficResponse, new TrafficDeltaDto(full, changed));

                lastMinutes = minutes.ToDictionary(b => b.StartMs);
                trafficInitialized = true;
            }
            finally
            {
                trafficGate.Release();
            }
        }

        async Task SendLogsAsync(int take)
        {
            await logsGate.WaitAsync(linked.Token);
            try
            {
                var full = !logsInitialized;
                var items = full
                    ? LivePayloads.BuildLogs(sp, take)
                    : LivePayloads.BuildLogsAfter(sp, lastLogSeq);
                if (items.Count == 0) return;

                if (full) logsInitialized = true;
                lastLogSeq = Math.Max(lastLogSeq, items[0].Seq);
                await SendAsync(WireProtocol.CmdLogsResponse, new LogDeltaDto(full, items));
            }
            finally
            {
                logsGate.Release();
            }
        }

        var push = Task.Run(async () =>
        {
            // 500ms 一拍：轻量状态每拍推送（2 次/秒），
            // 完整状态（含计划泳道）每 3 拍（1.5 秒），流量桶每 6 拍（3 秒）。
            const int FastIntervalMs = 500;
            var tick = 0;
            while (!linked.Token.IsCancellationRequested && socket.State == WebSocketState.Open)
            {
                try
                {
                    await SendFastStatusAsync();
                    if (tick % 3 == 0) await SendStatusAsync(clientPage, clientSize);
                    if (tick % 6 == 0) await SendTrafficAsync();
                    tick++;
                }
                catch
                {
                    break;
                }

                try { await Task.Delay(FastIntervalMs, linked.Token); }
                catch (OperationCanceledException) { break; }
            }
        }, linked.Token);

        var buffer = new byte[16 * 1024];

        try
        {
            while (!linked.Token.IsCancellationRequested && socket.State == WebSocketState.Open)
            {
                using var ms = new MemoryStream();
                WebSocketReceiveResult result;
                do
                {
                    result = await socket.ReceiveAsync(buffer, linked.Token);
                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        try { await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None); }
                        catch { }
                        return;
                    }
                    ms.Write(buffer, 0, result.Count);
                    if (ms.Length > MaxMessage) break;
                }
                while (!result.EndOfMessage);

                var frame = ms.ToArray();
                if (frame.Length < 4) continue;

                // 客户端帧同样遵循 [PktLength][CmdId][Codec][Payload]；
                // 也接受裸 [CmdId][Payload]（长度为 0 时按裸帧处理）。
                ushort cmd;
                ReadOnlySpan<byte> body;

                var declared = BinaryPrimitives.ReadUInt32LittleEndian(frame.AsSpan(0, 4));
                if (declared == frame.Length - 4 && frame.Length >= 7)
                {
                    cmd = BinaryPrimitives.ReadUInt16LittleEndian(frame.AsSpan(4, 2));
                    body = frame.AsSpan(7);
                }
                else
                {
                    cmd = BinaryPrimitives.ReadUInt16LittleEndian(frame.AsSpan(0, 2));
                    body = frame.AsSpan(2);
                }

                switch (cmd)
                {
                    case WireProtocol.CmdHello:
                    {
                        var caps = body.Length > 0 ? body[0] : (byte)0;
                        allowDeflate = (caps & WireProtocol.CapDeflate) != 0;
                        await SendAsync(WireProtocol.CmdHelloAck, new { deflate = allowDeflate });
                        break;
                    }

                    case WireProtocol.CmdPing:
                        await SendAsync(WireProtocol.CmdPong, new { atMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() });
                        break;

                    case WireProtocol.CmdStatusRequest:
                    {
                        var page = body.Length >= 2 ? BinaryPrimitives.ReadUInt16LittleEndian(body) : (ushort)1;
                        if (page == 0) page = 1;

                        // size = 0 表示“显示所有”。
                        var size = body.Length >= 4
                            ? BinaryPrimitives.ReadUInt16LittleEndian(body.Slice(2, 2))
                            : (ushort)20;
                        clientPage = page;
                        clientSize = size;

                        await SendStatusAsync(page, size);
                        break;
                    }

                    case WireProtocol.CmdFastStatusRequest:
                        await SendFastStatusAsync();
                        break;

                    case WireProtocol.CmdTrafficRequest:
                        await SendTrafficAsync();
                        break;

                    case WireProtocol.CmdLogsRequest:
                    {
                        var take = body.Length >= 2 ? BinaryPrimitives.ReadUInt16LittleEndian(body) : (ushort)150;
                        await SendLogsAsync(take);
                        break;
                    }

                    case WireProtocol.CmdArtworkDaysRequest:
                        await SendAsync(WireProtocol.CmdArtworkDaysResponse, LivePayloads.BuildDays(sp));
                        break;

                    default:
                        await SendAsync(WireProtocol.CmdError, new { error = "unknown_cmd", cmd });
                        break;
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (WebSocketException) { }
        finally
        {
            linked.Cancel();
            try { await push; } catch { }
            sends.Dispose();
            statusGate.Dispose();
            fastGate.Dispose();
            trafficGate.Dispose();
            logsGate.Dispose();
        }
    }

    private static List<TrafficBucketDto> ChangedBuckets(
        List<TrafficBucketDto> current, Dictionary<long, TrafficBucketDto> previous)
    {
        var changed = new List<TrafficBucketDto>();
        foreach (var bucket in current)
        {
            if (!previous.TryGetValue(bucket.StartMs, out var old) || old != bucket)
                changed.Add(bucket);
        }
        return changed;
    }
}
