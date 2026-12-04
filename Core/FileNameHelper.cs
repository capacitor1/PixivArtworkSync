using System.Globalization;
using System.Text;

namespace PixivArtworkSync.Core;

public static class FileNameHelper
{
    private static readonly string[] ReservedNames =
    [
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    ];

    /// <summary>把任意字符串处理成 Windows 合法文件名（不改变长度语义，仅替换非法字符）。</summary>
    public static string ToValidFileName(string input, char replaceChar = '_')
    {
        if (string.IsNullOrWhiteSpace(input)) return "Unnamed";

        var invalid = Path.GetInvalidFileNameChars();
        var builder = new StringBuilder(input.Length);
        foreach (var c in input)
        {
            builder.Append(Array.IndexOf(invalid, c) >= 0 || c < 0x20 ? replaceChar : c);
        }

        var name = builder.ToString().TrimEnd(' ', '.');
        if (string.IsNullOrWhiteSpace(name)) return "Unnamed";

        // 保留设备名处理：FPBD 旧实现会生成 "CON_.txt" 这类错误结果，这里改为 "CON_.txt"
        var baseName = Path.GetFileNameWithoutExtension(name);
        if (ReservedNames.Contains(baseName, StringComparer.OrdinalIgnoreCase))
        {
            name = baseName + "_" + Path.GetExtension(name);
        }

        // 避免整体过长（Windows 单段 255 为上限）
        if (name.Length > 180) name = name[..180].TrimEnd(' ', '.');

        return string.IsNullOrWhiteSpace(name) ? "Unnamed" : name;
    }

    /// <summary>作者目录名："作者名 [id]"，与旧项目保持一致。</summary>
    public static string AuthorFolderName(string authorName, uint userId)
        => ToValidFileName($"{authorName} [{userId}]");

    public static string DateFileName(DateTime localDate)
        => localDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
}
