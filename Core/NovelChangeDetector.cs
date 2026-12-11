using System.Text;

namespace PixivArtworkSync.Core;

internal enum NovelOutcome { Skipped, New, Changed }

/// <summary>
/// 小说落盘与更新判定。
/// 是否更新只看正文 TXT 的 SHA256；API JSON 的 SHA256 仅决定旧 JSON 是否归档，
/// 避免点赞/收藏/浏览数等元数据变化被当成作品更新。
/// </summary>
internal static class NovelChangeDetector
{
    public static NovelOutcome Apply(
        string indexPath,
        string textPath,
        string content,
        byte[] apiBytes,
        string apiHash,
        string contentHash,
        string? stateHash)
    {
        var hadIndex = File.Exists(indexPath);
        var hadText = File.Exists(textPath);

        // 上次内容以 TXT 为准；TXT 缺失时回退到状态哈希。
        var previousContentHash = hadText ? BackupHelper.Sha256Hex(textPath) : stateHash;

        // API JSON 仅决定旧文件是否归档。
        if (hadIndex)
        {
            if (!string.Equals(BackupHelper.Sha256Hex(indexPath), apiHash, StringComparison.Ordinal))
            {
                BackupHelper.ArchiveAndDelete(indexPath);
                File.WriteAllBytes(indexPath, apiBytes);
            }
            // 相同：字节一致，无需归档或重写。
        }
        else
        {
            File.WriteAllBytes(indexPath, apiBytes);
        }

        // 正文只在缺失或变化时写入。
        var contentChanged = previousContentHash is not null
            && !string.Equals(previousContentHash, contentHash, StringComparison.Ordinal);
        if (!hadText || contentChanged)
            File.WriteAllText(textPath, content, new UTF8Encoding(false));

        if (!hadIndex && previousContentHash is null) return NovelOutcome.New;
        return contentChanged ? NovelOutcome.Changed : NovelOutcome.Skipped;
    }
}
