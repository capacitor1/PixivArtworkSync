using System.Buffers.Binary;
using System.IO.Compression;
using System.Text.Json;

namespace PixivArtworkSync.Web;

/// <summary>
/// WebSocket 数据包协议。
///
/// 帧格式（全部小端序）：
///   [PktLength: UInt32 LE][CmdId: UInt16 LE][Codec: UInt8][Payload]
///
/// - PktLength 表示 CmdId 之后的全部字节数（即 2 + 1 + payload）。
/// - Codec: 0 = 明文 JSON(UTF-8)，1 = Deflate（RFC 1951，raw deflate）压缩的 JSON。
///   Deflate 由浏览器 DecompressionStream("deflate-raw") 原生支持，兼容性最好。
///
/// 客户端 → 服务端：请求体是简单二进制明文（如 logs 请求就是 UInt16 LE 的 take），
/// 不使用 JSON。CmdId 沿用同一套编号。
/// </summary>
public static class WireProtocol
{
    public const ushort CmdStatusRequest = 0x0001;
    public const ushort CmdStatusResponse = 0x8001;
    public const ushort CmdTrafficRequest = 0x0002;
    public const ushort CmdTrafficResponse = 0x8002;
    public const ushort CmdLogsRequest = 0x0003;
    public const ushort CmdLogsResponse = 0x8003;
    public const ushort CmdArtworkDaysRequest = 0x0004;
    public const ushort CmdArtworkDaysResponse = 0x8004;
    public const ushort CmdPing = 0x0005;
    public const ushort CmdPong = 0x8005;
    public const ushort CmdError = 0x8FFF;

    /// <summary>
    /// 轻量状态帧：只含高频变化的字段（活动状态、实时速度、计数），
    /// 体积小、推送频率高；计划泳道等重数据仍走 CmdStatusResponse。
    /// </summary>
    public const ushort CmdFastStatusRequest = 0x0007;
    public const ushort CmdFastStatusResponse = 0x8007;

    /// <summary>客户端握手：第 1 字节为能力位。bit0 = 支持 deflate-raw 解压。</summary>
    public const ushort CmdHello = 0x0006;
    public const ushort CmdHelloAck = 0x8006;

    public const byte CodecPlain = 0;
    public const byte CodecDeflate = 1;

    public const byte CapDeflate = 1 << 0;

    public static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = false,
    };

    /// <summary>构造一帧。payload 会被序列化并按需压缩。</summary>
    public static byte[] BuildFrame<T>(ushort cmdId, T payload, bool allowDeflate)
    {
        var json = JsonSerializer.SerializeToUtf8Bytes(payload, JsonOptions);

        byte codec = CodecPlain;
        byte[] body = json;

        // 小于 512 字节压缩收益低，直接明文。
        if (allowDeflate && json.Length >= 512)
        {
            try
            {
                using var output = new MemoryStream();
                using (var deflate = new DeflateStream(output, CompressionLevel.Fastest, leaveOpen: true))
                {
                    deflate.Write(json);
                }
                var compressed = output.ToArray();
                if (compressed.Length < json.Length * 0.92)
                {
                    body = compressed;
                    codec = CodecDeflate;
                }
            }
            catch
            {
                // 压缩失败退回明文
            }
        }

        var frame = new byte[4 + 2 + 1 + body.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(0, 4), (uint)(frame.Length - 4));
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(4, 2), cmdId);
        frame[6] = codec;
        body.CopyTo(frame, 7);
        return frame;
    }

    public static ushort ReadUInt16(ReadOnlySpan<byte> data)
        => data.Length >= 2 ? BinaryPrimitives.ReadUInt16LittleEndian(data) : (ushort)0;

    public static uint ReadUInt32(ReadOnlySpan<byte> data)
        => data.Length >= 4 ? BinaryPrimitives.ReadUInt32LittleEndian(data) : 0;

    public static string Debug(byte[] frame)
        => frame.Length >= 7
            ? $"cmd=0x{BitConverter.ToUInt16(frame, 4):X4} codec={frame[6]}"
            : "invalid";
}
