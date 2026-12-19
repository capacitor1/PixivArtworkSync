using System.Text;

namespace PixivArtworkSync.Core;

/// <summary>
/// 内容寻址存储（CAS）：文件路径直接由内容本身的 SHA256 决定。
///
/// 布局（两级散列，避免单目录几十万文件）：
///   {root}/ab/cd/abcd1234...ef
/// 其中 ab = 哈希前 2 位，cd = 哈希第 3–4 位，文件名是完整的 64 位哈希。
///
/// 对外引用统一写成 cas://{sha256}，updates JSON 里只存这个 URL。
///
/// 特性：
///   - 幂等：同一份内容无论写多少次，磁盘上只有一份；
///   - 不可变：路径由内容决定，写进去的内容永远不会被覆盖成别的；
///   - 内容类型靠嗅探（<see cref="SniffContentType"/>），不额外存元数据。
/// </summary>
public sealed class CasStore
{
    private readonly string _root;

    public CasStore(string root) => _root = root;

    public string Root => _root;

    public void EnsureReady() => Directory.CreateDirectory(_root);

    /// <summary>哈希 → 相对路径（ab/cd/完整哈希）。二级目录避免单目录堆积过多文件。</summary>
    private static string RelativePathFor(string sha)
        => Path.Combine(sha[..2], sha[2..4], sha);

    public string PathFor(string sha) => Path.Combine(_root, RelativePathFor(sha));

    /// <summary>哈希是否已存在于磁盘。</summary>
    public bool Contains(string sha) => ResolvePath(sha) is not null;

    /// <summary>
    /// 返回可读取的物理路径；哈希非法或文件不存在时返回 null。
    /// 用「哈希格式校验 + 实际存在」双重判断，天然杜绝路径穿越。
    /// </summary>
    public string? ResolvePath(string? sha)
    {
        if (!IsValidHash(sha)) return null;
        var path = PathFor(sha!);
        return File.Exists(path) ? path : null;
    }

    /// <summary>
    /// 写入内容，返回 SHA256。
    /// 已存在则完全不碰磁盘（连临时文件都不建）。
    /// </summary>
    public string Put(ReadOnlySpan<byte> data)
    {
        var sha = Sha256Hex(data);
        PutWithHash(sha, data);
        return sha;
    }

    public string Put(byte[] data) => Put(data.AsSpan());

    public string PutText(string text) => Put(Encoding.UTF8.GetBytes(text));

    /// <summary>写入已知哈希的内容（调用方已算过哈希，避免重复计算）。</summary>
    public void PutWithHash(string sha, ReadOnlySpan<byte> data)
    {
        if (!IsValidHash(sha)) throw new ArgumentException("无效的 SHA256", nameof(sha));

        var path = PathFor(sha);
        if (File.Exists(path)) return;

        var dir = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(dir);

        // 同目录下的临时文件 → 原子改名。同进程并发写同一哈希时，
        // 双方写的是同一份字节，谁先改名都能得到正确结果。
        var temp = Path.Combine(dir, $"{sha}.{Environment.CurrentManagedThreadId}.{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllBytes(temp, data.ToArray());
            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(temp)) File.Delete(temp); } catch { }
        }
    }

    /// <summary>读取全部字节；不存在或哈希非法时返回 null。</summary>
    public byte[]? Read(string? sha)
    {
        var path = ResolvePath(sha);
        return path is null ? null : File.ReadAllBytes(path);
    }

    /// <summary>读取为 UTF-8 文本；不存在时返回 null。</summary>
    public string? ReadText(string? sha)
    {
        var path = ResolvePath(sha);
        return path is null ? null : File.ReadAllText(path, Encoding.UTF8);
    }

    public long? Length(string? sha)
    {
        var path = ResolvePath(sha);
        return path is null ? null : new FileInfo(path).Length;
    }

    public static string Sha256Hex(ReadOnlySpan<byte> data)
        => Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(data));

    /// <summary>
    /// 是否为合法的 64 位小写十六进制哈希。
    /// 这是所有对外入口的第一道校验（防止 ../ 之类注入）。
    /// </summary>
    public static bool IsValidHash(string? sha)
    {
        if (sha is null || sha.Length != 64) return false;
        foreach (var c in sha)
        {
            if (c is >= '0' and <= '9' or >= 'a' and <= 'f') continue;
            return false;
        }
        return true;
    }

    /// <summary>
    /// 按文件头嗅探内容类型。CAS 不额外存 MIME，靠魔数判断即可，
    /// 覆盖实际会出现的类型（文本、JSON、JPEG、PNG、WebP）。
    /// </summary>
    public static string SniffContentType(string path)
    {
        Span<byte> head = stackalloc byte[16];
        int read;

        using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1))
            read = fs.Read(head);

        if (read == 0) return "text/plain; charset=utf-8";

        if (read >= 2 && head[0] == 0xFF && head[1] == 0xD8) return "image/jpeg";
        if (read >= 8 && head[0] == 0x89 && head[1] == 0x50 && head[2] == 0x4E && head[3] == 0x47)
            return "image/png";
        if (read >= 4 && head[0] == 0x47 && head[1] == 0x49 && head[2] == 0x46) return "image/gif";
        if (read >= 12 && head[0] == 'R' && head[1] == 'I' && head[2] == 'F' && head[3] == 'F'
            && head[8] == 'W' && head[9] == 'E' && head[10] == 'B' && head[11] == 'P')
            return "image/webp";

        // 二进制判定：出现 NUL 字节即视为非文本。
        for (var i = 0; i < read; i++)
        {
            if (head[i] == 0) return "application/octet-stream";
        }

        // 去掉可能的 UTF-8 BOM 后再判断首字符。
        var start = read >= 3 && head[0] == 0xEF && head[1] == 0xBB && head[2] == 0xBF ? 3 : 0;
        if (start < read && (head[start] == '{' || head[start] == '['))
            return "application/json; charset=utf-8";

        return "text/plain; charset=utf-8";
    }

    /// <summary>把哈希包装成对外引用的 URL 形式。</summary>
    public static string ToUrl(string sha) => "cas://" + sha;

    /// <summary>从 cas:// 开头（或纯哈希）的引用里取出哈希；非法时返回 null。</summary>
    public static string? ParseUrl(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;

        var raw = value.StartsWith("cas://", StringComparison.OrdinalIgnoreCase)
            ? value[6..]
            : value;

        return IsValidHash(raw) ? raw : null;
    }
}
