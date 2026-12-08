using PixivArtworkSync.Core;

namespace PixivArtworkSync.Model;

/// <summary>持久化的作者 ID 集合（替代旧的 DownloadedIllusts.bytes / DownloadedNovels.bytes 格式不变）。</summary>
public static class IdBinaryFile
{
    public static HashSet<uint> Read(string path)
    {
        if (!File.Exists(path)) return [];
        var bytes = File.ReadAllBytes(path);
        var count = bytes.Length / sizeof(uint);
        var result = new HashSet<uint>(count);
        for (var i = 0; i < count; i++)
        {
            result.Add(BitConverter.ToUInt32(bytes, i * sizeof(uint)));
        }
        return result;
    }

    public static void WriteOrdered(string path, IReadOnlyCollection<uint> ids)
    {
        var array = ids.ToArray();
        Array.Sort(array);
        Write(path, array);
    }

    public static void Write(string path, uint[] ids)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        var bytes = new byte[ids.Length * sizeof(uint)];
        Buffer.BlockCopy(ids, 0, bytes, 0, bytes.Length);

        // 与 JSON 文件一致：临时文件 + 带重试的原子替换，
        // 避免杀毒软件/索引器短暂占用目标文件导致 UnauthorizedAccessException。
        JsonFile.WriteBytes(path, bytes);
    }
}
