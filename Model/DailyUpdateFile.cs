using System.Text.Json.Serialization;

namespace PixivArtworkSync.Model;

/// <summary>
/// /updates/{yyyy-MM-dd}.json —— 某一天下载器实际更新了哪些作品。
/// 作品页只读取该目录，不在访问时扫描磁盘 JSON。
/// </summary>
public sealed class DailyUpdateFile
{
    [JsonPropertyName("date")]
    public string Date { get; set; } = "";

    [JsonPropertyName("updatedAtMs")]
    public long UpdatedAtMs { get; set; }

    [JsonPropertyName("items")]
    public List<DailyUpdateItem> Items { get; set; } = [];
}

public sealed class DailyUpdateItem
{
    [JsonPropertyName("workId")]
    public string WorkId { get; set; } = "";

    /// <summary>illust / manga / ugoira / novel</summary>
    [JsonPropertyName("kind")]
    public string Kind { get; set; } = "illust";

    [JsonPropertyName("authorId")]
    public uint AuthorId { get; set; }

    [JsonPropertyName("authorName")]
    public string? AuthorName { get; set; }

    [JsonPropertyName("title")]
    public string? Title { get; set; }

    [JsonPropertyName("pageCount")]
    public int PageCount { get; set; }

    /// <summary>第一页的原始宽高，用于瀑布流占位（避免加载时抖动）。</summary>
    [JsonPropertyName("width")]
    public int Width { get; set; }

    [JsonPropertyName("height")]
    public int Height { get; set; }

    /// <summary>0 全年龄, 1 R18, 2 R18G</summary>
    [JsonPropertyName("xRestrict")]
    public int XRestrict { get; set; }

    /// <summary>相对 SaveBasePath 的预览图路径（图片第一页 / 小说封面）。</summary>
    [JsonPropertyName("previewPath")]
    public string? PreviewPath { get; set; }

    /// <summary>相对 SaveBasePath 的小说封面路径（仅小说使用）。</summary>
    [JsonPropertyName("coverPath")]
    public string? CoverPath { get; set; }

    /// <summary>作品 JSON 的相对路径。</summary>
    [JsonPropertyName("jsonPath")]
    public string? JsonPath { get; set; }

    [JsonPropertyName("bytes")]
    public long Bytes { get; set; }

    /// <summary>本次是新增还是内容更新。</summary>
    [JsonPropertyName("changed")]
    public bool Changed { get; set; }

    [JsonPropertyName("downloadedAtMs")]
    public long DownloadedAtMs { get; set; }

    [JsonPropertyName("tags")]
    public List<string>? Tags { get; set; }
}
