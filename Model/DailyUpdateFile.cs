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

    /// <summary>作者账号名（@ 后面的部分），部分作者没有。</summary>
    [JsonPropertyName("authorAccount")]
    public string? AuthorAccount { get; set; }

    [JsonPropertyName("title")]
    public string? Title { get; set; }

    /// <summary>作品简介（Pixiv 的 illustComment / novel description）。</summary>
    [JsonPropertyName("comment")]
    public string? Comment { get; set; }

    /// <summary>作品说明，有时与 comment 不同（小说常用 description）。</summary>
    [JsonPropertyName("description")]
    public string? Description { get; set; }

    /// <summary>发布时间（Pixiv 的 createDate）。</summary>
    [JsonPropertyName("publishedAtMs")]
    public long PublishedAtMs { get; set; }

    /// <summary>最后上传时间（Pixiv 的 uploadDate），部分作品与发布时间相同。</summary>
    [JsonPropertyName("uploadedAtMs")]
    public long UploadedAtMs { get; set; }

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

    /// <summary>插画类型：0=插画, 1=漫画, 2=动图。</summary>
    [JsonPropertyName("illustType")]
    public int IllustType { get; set; }

    /// <summary>
    /// Pixiv 的 aiType 原始值：0 = 历史作品回填、未作标注；1 = 明确标注为非 AI；
    /// 2 = 明确标注为 AI 生成。判断「是否 AI」请用 <see cref="IsAi"/>。
    /// </summary>
    [JsonPropertyName("aiType")]
    public int AiType { get; set; }

    /// <summary>
    /// 是否 AI 生成。等价于 aiType == 2 —— 注意 0 不是「非 AI」，而是
    /// Pixiv 给历史作品回填的「未标注」，不能当成 AI 也不能当成已确认非 AI。
    /// </summary>
    [JsonPropertyName("isAi")]
    public bool IsAi { get; set; }

    [JsonPropertyName("bookmarkCount")]
    public int BookmarkCount { get; set; }

    [JsonPropertyName("likeCount")]
    public int LikeCount { get; set; }

    [JsonPropertyName("viewCount")]
    public int ViewCount { get; set; }

    [JsonPropertyName("commentCount")]
    public int CommentCount { get; set; }

    /// <summary>所属系列名（小说/漫画有系列时）。</summary>
    [JsonPropertyName("seriesTitle")]
    public string? SeriesTitle { get; set; }

    /// <summary>所属系列的前后篇（Pixiv seriesNavData 的简化摘要）。</summary>
    [JsonPropertyName("seriesPrevId")]
    public string? SeriesPrevId { get; set; }

    [JsonPropertyName("seriesNextId")]
    public string? SeriesNextId { get; set; }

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

    /// <summary>
    /// 标签的完整信息（含翻译、是否锁定等）。前端只用到 name 与 translatedName，
    /// 但保留完整结构便于以后扩展，不必再改一次 updates 格式。
    /// </summary>
    [JsonPropertyName("tagDetails")]
    public List<TagDetail>? TagDetails { get; set; }

    // ---------------------------------------------------------------- novel db (CAS)

    /// <summary>
    /// 小说正文的 CAS 引用，形如 cas://ab12...（64 位 SHA256）。
    /// 归档目录里的 txt 会被后续更新原地覆盖，所以历史条目必须靠这个引用
    /// 才能取到「当时的那一版」。
    /// </summary>
    [JsonPropertyName("textUrl")]
    public string? TextUrl { get; set; }

    /// <summary>小说原始 JSON 的 CAS 引用。</summary>
    [JsonPropertyName("jsonUrl")]
    public string? JsonUrl { get; set; }

    /// <summary>小说封面图的 CAS 引用。</summary>
    [JsonPropertyName("coverUrl")]
    public string? CoverUrl { get; set; }

    /// <summary>
    /// 与「上一版正文」的行级差异记录 CAS 引用。
    /// 仅当本次是内容更新（changed = true）且存在上一版时才有值。
    /// 差异只存 CAS，不写回归档目录。
    /// </summary>
    [JsonPropertyName("diffUrl")]
    public string? DiffUrl { get; set; }
}

public sealed class TagDetail
{
    [JsonPropertyName("name")]
    public string Name { get; set; } = "";

    /// <summary>是否由作者锁定（Pixiv 的 locked）。</summary>
    [JsonPropertyName("locked")]
    public bool Locked { get; set; }

    /// <summary>标签的英文（或当前语言）翻译，没有则为空。</summary>
    [JsonPropertyName("translatedName")]
    public string? TranslatedName { get; set; }
}
