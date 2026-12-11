using System.Text.Json.Nodes;

namespace PixivArtworkSync.Web;

/// <summary>
/// JSON 增量：只保留相对上一帧发生变化的节点。
/// 对象递归比较，数组/标量整体比较；没有任何变化时返回空对象。
/// </summary>
public static class LiveDelta
{
    public static JsonObject Diff(JsonNode? previous, JsonNode current)
    {
        if (current is not JsonObject currentObject || previous is not JsonObject previousObject)
            return (JsonObject)current.DeepClone();

        var delta = new JsonObject();
        foreach (var (key, value) in currentObject)
        {
            if (!previousObject.TryGetPropertyValue(key, out var old))
            {
                delta[key] = value?.DeepClone();
            }
            else if (JsonNode.DeepEquals(old, value))
            {
                continue;
            }
            else if (old is JsonObject oldChild && value is JsonObject newChild)
            {
                var child = Diff(oldChild, newChild);
                if (child.Count > 0) delta[key] = child;
            }
            else
            {
                delta[key] = value?.DeepClone();
            }
        }
        return delta;
    }
}
