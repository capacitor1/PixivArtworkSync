using System.Buffers.Binary;
using System.Text;

namespace PixivArtworkSync.Web;

/// <summary>
/// 流式 ZIP 构建器（仅 Store 模式，不压缩）。
///
/// 设计要点：
///  - 先登记所有条目（只读文件长度，不读内容），即可算出压缩包总长度；
///  - 支持按偏移量从指定位置开始输出，从而支持 HTTP Range 断点续传；
///  - 全程直接写入响应流，不落任何临时文件。
///
/// ZIP 结构：每个文件 = 本地头 + 数据；末尾是中央目录 + EOCD。
/// Store 模式下压缩后大小 = 原始大小，CRC32 与长度都可预先获得。
/// </summary>
public sealed class ZipStreamBuilder
{
    private const uint LocalHeaderSig = 0x04034b50;
    private const uint CentralDirSig = 0x02014b50;
    private const uint EndOfCentralDirSig = 0x06054b50;

    private const ushort VersionNeeded = 20;
    private const ushort FlagUtf8 = 0x0800;

    private sealed record Entry(string Name, string FullPath, long Length, uint Crc);

    private readonly List<Entry> _entries = [];

    /// <summary>登记一个待打包的本地文件。文件不存在时返回 false。</summary>
    public bool AddFile(string entryName, string fullPath)
    {
        if (!File.Exists(fullPath)) return false;

        var info = new FileInfo(fullPath);
        var crc = ComputeCrc32(fullPath, info.Length);
        _entries.Add(new Entry(NormalizeName(entryName), fullPath, info.Length, crc));
        return true;
    }

    /// <summary>压缩包总字节数（本地头 + 数据 + 中央目录 + EOCD）。</summary>
    public long TotalLength()
    {
        long total = 0;

        foreach (var e in _entries)
        {
            total += LocalHeaderLength(e) + e.Length;
        }

        foreach (var e in _entries)
        {
            total += CentralDirLength(e);
        }

        total += 22; // EOCD
        return total;
    }

    /// <summary>
    /// 把压缩包写入 <paramref name="output"/>，只输出 [startOffset, endOffset] 区间。
    /// 供 Range 请求使用；全量下载时 endOffset = TotalLength() - 1。
    /// </summary>
    public async Task WriteAsync(Stream output, long startOffset, long endOffset, CancellationToken ct)
    {
        var localOffset = 0L;
        var centralOffsets = new List<long>(_entries.Count);

        foreach (var e in _entries)
        {
            centralOffsets.Add(localOffset);

            var header = BuildLocalHeader(e);
            await WriteSegmentAsync(output, header, localOffset, startOffset, endOffset, ct);
            localOffset += header.Length;

            await WriteFileDataAsync(output, e, localOffset, startOffset, endOffset, ct);
            localOffset += e.Length;
        }

        var centralStart = localOffset;

        for (var i = 0; i < _entries.Count; i++)
        {
            var e = _entries[i];
            var central = BuildCentralDirectory(e, centralOffsets[i]);
            await WriteSegmentAsync(output, central, localOffset, startOffset, endOffset, ct);
            localOffset += central.Length;
        }

        var eocd = BuildEndOfCentralDirectory(centralStart, localOffset - centralStart);
        await WriteSegmentAsync(output, eocd, localOffset, startOffset, endOffset, ct);
    }

    // ---------------------------------------------------------------- headers

    private static int LocalHeaderLength(Entry e) => 30 + NameBytes(e).Length;

    private static int CentralDirLength(Entry e) => 46 + NameBytes(e).Length;

    private static byte[] NameBytes(Entry e) => Encoding.UTF8.GetBytes(e.Name);

    private static byte[] BuildLocalHeader(Entry e)
    {
        var name = NameBytes(e);
        var buf = new byte[30 + name.Length];
        var span = buf.AsSpan();

        BinaryPrimitives.WriteUInt32LittleEndian(span[0..], LocalHeaderSig);
        BinaryPrimitives.WriteUInt16LittleEndian(span[4..], VersionNeeded);
        BinaryPrimitives.WriteUInt16LittleEndian(span[6..], FlagUtf8);
        BinaryPrimitives.WriteUInt16LittleEndian(span[8..], 0);   // Store
        BinaryPrimitives.WriteUInt16LittleEndian(span[10..], 0);  // time
        BinaryPrimitives.WriteUInt16LittleEndian(span[12..], 0x21); // 1980-01-01
        BinaryPrimitives.WriteUInt32LittleEndian(span[14..], e.Crc);
        BinaryPrimitives.WriteUInt32LittleEndian(span[18..], (uint)e.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(span[22..], (uint)e.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(span[26..], (ushort)name.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(span[28..], 0);
        name.CopyTo(span[30..]);

        return buf;
    }

    private static byte[] BuildCentralDirectory(Entry e, long localOffset)
    {
        var name = NameBytes(e);
        var buf = new byte[46 + name.Length];
        var span = buf.AsSpan();

        BinaryPrimitives.WriteUInt32LittleEndian(span[0..], CentralDirSig);
        BinaryPrimitives.WriteUInt16LittleEndian(span[4..], VersionNeeded); // made by
        BinaryPrimitives.WriteUInt16LittleEndian(span[6..], VersionNeeded); // needed
        BinaryPrimitives.WriteUInt16LittleEndian(span[8..], FlagUtf8);
        BinaryPrimitives.WriteUInt16LittleEndian(span[10..], 0);  // Store
        BinaryPrimitives.WriteUInt16LittleEndian(span[12..], 0);  // time
        BinaryPrimitives.WriteUInt16LittleEndian(span[14..], 0x21);
        BinaryPrimitives.WriteUInt32LittleEndian(span[16..], e.Crc);
        BinaryPrimitives.WriteUInt32LittleEndian(span[20..], (uint)e.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(span[24..], (uint)e.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(span[28..], (ushort)name.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(span[30..], 0); // extra
        BinaryPrimitives.WriteUInt16LittleEndian(span[32..], 0); // comment
        BinaryPrimitives.WriteUInt16LittleEndian(span[34..], 0); // disk
        BinaryPrimitives.WriteUInt16LittleEndian(span[36..], 0); // internal attr
        BinaryPrimitives.WriteUInt32LittleEndian(span[38..], 0); // external attr
        BinaryPrimitives.WriteUInt32LittleEndian(span[42..], (uint)localOffset);
        name.CopyTo(span[46..]);

        return buf;
    }

    private byte[] BuildEndOfCentralDirectory(long centralStart, long centralSize)
    {
        var buf = new byte[22];
        var span = buf.AsSpan();

        BinaryPrimitives.WriteUInt32LittleEndian(span[0..], EndOfCentralDirSig);
        BinaryPrimitives.WriteUInt16LittleEndian(span[4..], 0);
        BinaryPrimitives.WriteUInt16LittleEndian(span[6..], 0);
        BinaryPrimitives.WriteUInt16LittleEndian(span[8..], (ushort)_entries.Count);
        BinaryPrimitives.WriteUInt16LittleEndian(span[10..], (ushort)_entries.Count);
        BinaryPrimitives.WriteUInt32LittleEndian(span[12..], (uint)centralSize);
        BinaryPrimitives.WriteUInt32LittleEndian(span[16..], (uint)centralStart);
        BinaryPrimitives.WriteUInt16LittleEndian(span[20..], 0);

        return buf;
    }

    // ---------------------------------------------------------------- output

    /// <summary>
    /// 写一段内存数据，取它与请求区间 [startOffset, endOffset] 的交集。
    /// </summary>
    private static async Task WriteSegmentAsync(Stream output, byte[] data, long segmentStart, long startOffset,
        long endOffset, CancellationToken ct)
    {
        var segmentEnd = segmentStart + data.Length;
        if (segmentEnd <= startOffset) return;
        if (segmentStart > endOffset) return;

        var skip = (int)Math.Max(0, startOffset - segmentStart);
        var take = (int)Math.Min(data.Length - skip, endOffset - segmentStart + 1 - skip);
        if (take <= 0) return;

        await output.WriteAsync(data.AsMemory(skip, take), ct);
    }

    private static async Task WriteFileDataAsync(Stream output, Entry e, long segmentStart, long startOffset,
        long endOffset, CancellationToken ct)
    {
        var segmentEnd = segmentStart + e.Length;
        if (segmentEnd <= startOffset) return;
        if (segmentStart > endOffset) return;

        await using var fs = new FileStream(e.FullPath, FileMode.Open, FileAccess.Read, FileShare.Read,
            256 * 1024, FileOptions.SequentialScan);

        var skip = Math.Max(0, startOffset - segmentStart);
        if (skip > 0) fs.Seek(skip, SeekOrigin.Begin);

        var buffer = new byte[256 * 1024];
        // 只读到 endOffset 为止；skip 是本段内的起始偏移。
        var remaining = Math.Min(e.Length - skip, endOffset - (segmentStart + skip) + 1);

        while (remaining > 0)
        {
            var want = (int)Math.Min(buffer.Length, remaining);
            var read = await fs.ReadAsync(buffer.AsMemory(0, want), ct);
            if (read <= 0) break;

            await output.WriteAsync(buffer.AsMemory(0, read), ct);
            remaining -= read;
        }
    }

    // ---------------------------------------------------------------- crc32

    private static readonly uint[] CrcTable = BuildCrcTable();

    private static uint[] BuildCrcTable()
    {
        var table = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            var c = i;
            for (var k = 0; k < 8; k++)
            {
                c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            }
            table[i] = c;
        }
        return table;
    }

    /// <summary>流式计算文件 CRC32，避免把大文件读进内存。</summary>
    private static uint ComputeCrc32(string path, long length)
    {
        var crc = 0xFFFFFFFFu;

        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            256 * 1024, FileOptions.SequentialScan);

        var buffer = new byte[256 * 1024];
        long remaining = length;

        while (remaining > 0)
        {
            var want = (int)Math.Min(buffer.Length, remaining);
            var read = fs.Read(buffer, 0, want);
            if (read <= 0) break;

            for (var i = 0; i < read; i++)
            {
                crc = CrcTable[(crc ^ buffer[i]) & 0xFF] ^ (crc >> 8);
            }

            remaining -= read;
        }

        return crc ^ 0xFFFFFFFFu;
    }

    private static string NormalizeName(string name) => name.Replace('\\', '/').TrimStart('/');
}
