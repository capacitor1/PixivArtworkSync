using System.Buffers.Binary;
using System.Net.WebSockets;
using Microsoft.AspNetCore.Http;

namespace PixivArtworkSync.Web;

/// <summary>
/// 实时通道 /ws：WebSocket + 自定义二进制帧。
///
/// 帧格式（小端序）：[PktLength: UInt32][CmdId: UInt16][Codec: UInt8][Payload]
/// 客户端请求体为纯二进制明文（例如 logs 请求就是 UInt16 的 take）。
/// </summary>
public static class LiveSocket
{
    private const int MaxMessage = 256 * 1024;
    private static int _activeConnections;

    /// <summary>当前活跃的实时连接数（诊断用，OpenTelemetry 风格的轻量计数）。</summary>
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

    private static async Task HandleAsync(WebSocket socket, IServiceProvider sp, CancellationToken ct)
    {
        Interlocked.Increment(ref _activeConnections);
        try
        {
            await HandleCoreAsync(socket, sp, ct);
        }
        finally
        {
            Interlocked.Decrement(ref _activeConnections);
        }
    }

    private static async Task HandleCoreAsync(WebSocket socket, IServiceProvider sp, CancellationToken ct)
    {
        var allowDeflate = true;
        var sends = new SemaphoreSlim(1, 1);
        var clientPage = 1;   // 由客户端请求决定；后台推送沿用该页与页大小
        var clientSize = 20;  // 0/超大值表示“显示所有”

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);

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

        var push = Task.Run(async () =>
        {
            var tick = 0;
            while (!linked.Token.IsCancellationRequested && socket.State == WebSocketState.Open)
            {
                try
                {
                    var (status, _) = LivePayloads.BuildStatus(sp, clientPage, clientSize);
                    await SendAsync(WireProtocol.CmdStatusResponse, status);
                    if (tick % 3 == 0)
                        await SendAsync(WireProtocol.CmdTrafficResponse, LivePayloads.BuildTraffic(sp));
                    tick++;
                }
                catch
                {
                    break;
                }

                try { await Task.Delay(1500, linked.Token); }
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

                        var (status, _) = LivePayloads.BuildStatus(sp, page, size);
                        await SendAsync(WireProtocol.CmdStatusResponse, status);
                        break;
                    }

                    case WireProtocol.CmdTrafficRequest:
                        await SendAsync(WireProtocol.CmdTrafficResponse, LivePayloads.BuildTraffic(sp));
                        break;

                    case WireProtocol.CmdLogsRequest:
                    {
                        var take = body.Length >= 2 ? BinaryPrimitives.ReadUInt16LittleEndian(body) : (ushort)150;
                        await SendAsync(WireProtocol.CmdLogsResponse, LivePayloads.BuildLogs(sp, take));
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
        }
    }
}

