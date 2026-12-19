using System.Globalization;
using System.Text.Json.Nodes;
using PixivArtworkSync.Model;

namespace PixivArtworkSync.Core;

/// <summary>
/// 从 Pixiv 原始 JSON 的 body 里提取 updates 需要的详细字段。
///
/// 集中在一处的原因：插画 / 漫画 / 动图 / 小说 的字段语义基本一致
/// （illustTitle vs title、createDate vs uploadDate 等），分散写会导致
/// 各处的取值规则慢慢漂移。
/// </summary>
internal static class WorkMeta
{
    /// <summary>读取所有标签名（去重、保持顺序）。</summary>
    public static List<string>? ReadTags(JsonNode body)
    {
        var details = ReadTagDetails(body);
        if (details is null || details.Count == 0) return null;
        return [.. details.Select(t => t.Name).Distinct(StringComparer.Ordinal)];
    }

    /// <summary>读取完整的标签信息（含翻译与 locked）。</summary>
    public static List<TagDetail>? ReadTagDetails(JsonNode body)
    {
        // 插画：body.tags.tags[]
        var arr = body["tags"]?["tags"] as JsonArray;
        if (arr is null)
        {
            // 小说：body.tags 直接是数组
            arr = body["tags"] as JsonArray;
        }

        if (arr is null) return null;

        var list = new List<TagDetail>(arr.Count);
        foreach (var node in arr)
        {
            var name = Str(node?["tag"]) ?? Str(node?["name"]);
            if (string.IsNullOrEmpty(name)) continue;

            list.Add(new TagDetail
            {
                Name = name,
                Locked = Bool(node?["locked"]),
                TranslatedName = Str(node?["translation"]?["en"]),
            });
        }

        return list.Count == 0 ? null : list;
    }

    /// <summary>作品简介：插画用 illustComment，小说用 description / caption。</summary>
    public static string? ReadComment(JsonNode body)
        => Str(body["illustComment"]) ?? Str(body["description"]) ?? Str(body["caption"]);

    public static string? ReadDescription(JsonNode body)
        => Str(body["description"]) ?? Str(body["illustComment"]);

    /// <summary>发布时间（ISO 8601 → Unix ms）。解析失败返回 0。</summary>
    public static long ReadPublishedAtMs(JsonNode body)
        => ParseIsoMs(Str(body["createDate"]) ?? Str(body["uploadDate"]));

    public static long ReadUploadedAtMs(JsonNode body)
        => ParseIsoMs(Str(body["uploadDate"]) ?? Str(body["createDate"]));

    public static string? ReadSeriesTitle(JsonNode body)
        => Str(body["seriesNavData"]?["title"]) ?? Str(body["seriesTitle"]);

    public static string? ReadSeriesPrevId(JsonNode body)
        => Str(body["seriesNavData"]?["prev"]?["id"]) ?? Str(body["seriesPrev"]?["id"]);

    public static string? ReadSeriesNextId(JsonNode body)
        => Str(body["seriesNavData"]?["next"]?["id"]) ?? Str(body["seriesNext"]?["id"]);

    public static int ReadInt(JsonNode body, string key, int fallback = 0)
    {
        var node = body[key];
        if (node is null) return fallback;
        try
        {
            return node.GetValue<int>();
        }
        catch
        {
            // Pixiv 偶尔把数字写成字符串（如 "0"）。
            try { return int.TryParse(node.ToString(), out var v) ? v : fallback; }
            catch { return fallback; }
        }
    }

    public static string? Str(JsonNode? node)
    {
        if (node is null) return null;
        try { return node.GetValue<string>(); }
        catch { return null; }
    }

    public static bool Bool(JsonNode? node)
    {
        if (node is null) return false;
        try { return node.GetValue<bool>(); }
        catch { return false; }
    }

    /// <summary>Pixiv 的时间形如 2024-10-31T11:44:00+00:00。</summary>
    public static long ParseIsoMs(string? iso)
    {
        if (string.IsNullOrWhiteSpace(iso)) return 0;

        if (DateTimeOffset.TryParse(iso, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var dto))
        {
            return dto.ToUnixTimeMilliseconds();
        }

        return 0;
    }
}
