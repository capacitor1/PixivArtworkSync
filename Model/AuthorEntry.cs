using System.Text.Json.Serialization;

namespace PixivArtworkSync.Model;

/// <summary>
/// 作者记录。替代旧项目的作者 bytes 文件，使用常规 JSON 数组以支持优先级等字段。
/// </summary>
public sealed class AuthorEntry
{
    [JsonPropertyName("userId")]
    public uint UserId { get; set; }

    [JsonPropertyName("name")]
    public string? Name { get; set; }

    /// <summary>0~10，数值越大更新越频繁。</summary>
    [JsonPropertyName("priority")]
    public int Priority { get; set; }

    /// <summary>是否参与智能同步。false 时任务计划会跳过该作者。</summary>
    [JsonPropertyName("enabled")]
    public bool Enabled { get; set; } = true;

    /// <summary>小说同步开关（作者级覆盖），null 表示跟随全局设置。</summary>
    [JsonPropertyName("novelsEnabled")]
    public bool? NovelsEnabled { get; set; }

    /// <summary>加入时间（epoch ms）。</summary>
    [JsonPropertyName("addedAtMs")]
    public long AddedAtMs { get; set; }

    [JsonPropertyName("note")]
    public string? Note { get; set; }
}
