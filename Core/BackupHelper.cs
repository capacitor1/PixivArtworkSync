using System.IO.Compression;

namespace PixivArtworkSync.Core;

/// <summary>内容变化时把旧 JSON 归档进同目录的 .backup.zip（保留历史版本）。</summary>
public static class BackupHelper
{
    public static void ArchiveAndDelete(string jsonPath)
    {
        if (!File.Exists(jsonPath)) return;

        var zipPath = jsonPath + ".backup.zip";
        var isUpdate = File.Exists(zipPath);

        try
        {
            using var fs = new FileStream(zipPath, isUpdate ? FileMode.Open : FileMode.Create,
                FileAccess.ReadWrite, FileShare.None);
            using var archive = new ZipArchive(fs, isUpdate ? ZipArchiveMode.Update : ZipArchiveMode.Create,
                leaveOpen: true);

            var entryName = $"{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}.json";
            // Create 模式不允许读取条目；Update 模式下同名条目直接覆盖。
            if (isUpdate) archive.GetEntry(entryName)?.Delete();

            var entry = archive.CreateEntry(entryName, CompressionLevel.Fastest);
            using var entryStream = entry.Open();
            using var source = File.OpenRead(jsonPath);
            source.CopyTo(entryStream);
        }
        catch (Exception ex)
        {
            // 归档失败不能阻塞主流程：改为重命名保留
            try
            {
                File.Move(jsonPath, jsonPath + $".{DateTimeOffset.UtcNow.ToUnixTimeSeconds()}.bak", true);
                return;
            }
            catch
            {
                _ = ex;
            }
        }

        File.Delete(jsonPath);
    }

    public static string Sha256Hex(byte[] data) => Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(data));
    public static string Sha256Hex(string filePath)
    {
        using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.SequentialScan);
        return Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(fs));
    }
}
