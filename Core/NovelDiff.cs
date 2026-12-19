using System.Text;
using System.Text.Json.Serialization;

namespace PixivArtworkSync.Core;

/// <summary>
/// 小说正文的行级 DIFF（GitHub 风格 hunk）。
///
/// 设计：
///   - 用 Myers 差异算法求最短编辑脚本，时间 O((N+M)·D)；
///   - 只保留「变更附近 ±context 行」的片段（hunk），未变更的中间大段直接折叠，
///     所以 5 万行的小说只改一行，记录也只有十行左右；
///   - 结果只写入 noveldb，不反向写入归档目录。
/// </summary>
public static class NovelDiff
{
    /// <summary>每个改动点前后保留的上下文行数。</summary>
    private const int ContextLines = 3;

    /// <summary>相邻 hunk 之间距离小于该值时合并，避免碎片化的片段。</summary>
    private const int MergeGap = 6;

    /// <summary>
    /// 编辑脚本规模上限。超过则退化为「整体替换」，
    /// 避免两篇毫无关联的长文本把内存和时间打满。
    /// </summary>
    private const int MaxEditDistance = 4000;

    public static NovelDiffRecord Compute(string previousText, string currentText)
    {
        var a = SplitLines(previousText);
        var b = SplitLines(currentText);

        var ops = Myers(a, b);
        var hunks = BuildHunks(ops, a, b);

        return new NovelDiffRecord
        {
            OldLineCount = a.Length,
            NewLineCount = b.Length,
            AddedLines = ops.Count(o => o.Kind == DiffKind.Add),
            RemovedLines = ops.Count(o => o.Kind == DiffKind.Remove),
            Hunks = hunks,
        };
    }

    private static string[] SplitLines(string text)
        => text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');

    private enum DiffKind { Equal, Add, Remove }

    private readonly record struct Op(DiffKind Kind, int AIndex, int BIndex);

    /// <summary>
    /// Myers 差异算法：先正向找最短编辑距离，再回溯出完整编辑脚本。
    /// 编辑距离超过上限时返回「全删 + 全增」的退化结果。
    /// </summary>
    private static List<Op> Myers(string[] a, string[] b)
    {
        var n = a.Length;
        var m = b.Length;
        var max = n + m;

        if (max == 0) return [];

        var v = new int[2 * max + 1];
        var trace = new List<int[]>();

        var offset = max;
        var limit = Math.Min(max, MaxEditDistance);

        for (var d = 0; d <= limit; d++)
        {
            // 保存当前 d 的 V 快照，回溯时逐步还原。
            trace.Add((int[])v.Clone());

            for (var k = -d; k <= d; k += 2)
            {
                var x = (k == -d || (k != d && v[offset + k - 1] < v[offset + k + 1]))
                    ? v[offset + k + 1]
                    : v[offset + k - 1] + 1;
                var y = x - k;

                while (x < n && y < m && a[x] == b[y]) { x++; y++; }

                v[offset + k] = x;

                if (x >= n && y >= m) return Backtrack(trace, a, b, d);
            }
        }

        // 超过上限：整篇替换（对读者仍然是有意义的“全部变更”）。
        return Degenerate(a, b);
    }

    private static List<Op> Backtrack(List<int[]> trace, string[] a, string[] b, int d)
    {
        var ops = new List<Op>();
        var x = a.Length;
        var y = b.Length;
        var max = a.Length + b.Length;
        var offset = max;

        for (var step = d; step > 0; step--)
        {
            // trace[step] 是「进入第 step 轮之前」的 V 快照，也就是 d = step-1
            // 结束时的状态 —— 回溯第 step 步必须用它。
            var v = trace[step];
            var k = x - y;

            int prevK;
            if (k == -step || (k != step && v[offset + k - 1] < v[offset + k + 1]))
                prevK = k + 1;
            else
                prevK = k - 1;

            var prevX = v[offset + prevK];
            var prevY = prevX - prevK;

            // 先把这段对角线上的相等行收进来（顺序回溯，稍后统一反转）。
            while (x > prevX && y > prevY)
            {
                x--;
                y--;
                ops.Add(new Op(DiffKind.Equal, x, y));
            }

            if (x == prevX)
            {
                y--;
                ops.Add(new Op(DiffKind.Add, x, y));
            }
            else
            {
                x--;
                ops.Add(new Op(DiffKind.Remove, x, y));
            }
        }

        // d 减到 0 之前剩下的全是对齐行。
        while (x > 0 && y > 0)
        {
            x--;
            y--;
            ops.Add(new Op(DiffKind.Equal, x, y));
        }

        ops.Reverse();
        return ops;
    }

    private static List<Op> Degenerate(string[] a, string[] b)
    {
        var ops = new List<Op>(a.Length + b.Length);
        for (var i = 0; i < a.Length; i++) ops.Add(new Op(DiffKind.Remove, i, 0));
        for (var i = 0; i < b.Length; i++) ops.Add(new Op(DiffKind.Add, 0, i));
        return ops;
    }

    /// <summary>把线性编辑脚本切成带上下文的 hunk。</summary>
    private static List<NovelDiffHunk> BuildHunks(List<Op> ops, string[] a, string[] b)
    {
        // 先标出所有「需要展示」的位置：变更行及其前后 ContextLines 行。
        var keep = new bool[ops.Count];
        for (var i = 0; i < ops.Count; i++)
        {
            if (ops[i].Kind == DiffKind.Equal) continue;
            for (var j = Math.Max(0, i - ContextLines); j <= Math.Min(ops.Count - 1, i + ContextLines); j++)
                keep[j] = true;
        }

        var hunks = new List<NovelDiffHunk>();
        var idx = 0;

        while (idx < ops.Count)
        {
            if (!keep[idx]) { idx++; continue; }

            var start = idx;
            while (idx < ops.Count)
            {
                if (!keep[idx])
                {
                    // 跳过一小段未变更行后仍然是变更区 → 合并成一个 hunk。
                    var lookahead = idx;
                    while (lookahead < ops.Count && !keep[lookahead]) lookahead++;
                    if (lookahead < ops.Count && lookahead - idx <= MergeGap)
                    {
                        idx = lookahead;
                        continue;
                    }
                    break;
                }
                idx++;
            }

            hunks.Add(BuildHunk(ops, start, idx - start, a, b));
        }

        return hunks;
    }

    private static NovelDiffHunk BuildHunk(List<Op> ops, int start, int count, string[] a, string[] b)
    {
        var lines = new List<NovelDiffLine>(count);

        // 行号从 1 开始；用第一个 op 的索引反推。
        var oldStart = -1;
        var newStart = -1;

        for (var i = start; i < start + count; i++)
        {
            var op = ops[i];

            if (oldStart < 0 && op.Kind != DiffKind.Add) oldStart = op.AIndex + 1;
            if (newStart < 0 && op.Kind != DiffKind.Remove) newStart = op.BIndex + 1;

            switch (op.Kind)
            {
                case DiffKind.Equal:
                    lines.Add(new NovelDiffLine(" ", a[op.AIndex]));
                    break;
                case DiffKind.Remove:
                    lines.Add(new NovelDiffLine("-", a[op.AIndex]));
                    break;
                case DiffKind.Add:
                    lines.Add(new NovelDiffLine("+", b[op.BIndex]));
                    break;
            }
        }

        if (oldStart < 0) oldStart = 0;
        if (newStart < 0) newStart = 0;

        var oldLines = lines.Count(l => l.Type != "+");
        var newLines = lines.Count(l => l.Type != "-");

        return new NovelDiffHunk(oldStart, oldLines, newStart, newLines, lines);
    }
}

/// <summary>一段差异记录，作为独立 blob 存入 noveldb。</summary>
public sealed class NovelDiffRecord
{
    [JsonPropertyName("oldLineCount")]
    public int OldLineCount { get; set; }

    [JsonPropertyName("newLineCount")]
    public int NewLineCount { get; set; }

    [JsonPropertyName("addedLines")]
    public int AddedLines { get; set; }

    [JsonPropertyName("removedLines")]
    public int RemovedLines { get; set; }

    [JsonPropertyName("hunks")]
    public List<NovelDiffHunk> Hunks { get; set; } = [];

    public byte[] ToUtf8Bytes()
        => Encoding.UTF8.GetBytes(System.Text.Json.JsonSerializer.Serialize(this, JsonFile.Options));
}

public sealed class NovelDiffHunk
{
    public NovelDiffHunk() { }

    public NovelDiffHunk(int oldStart, int oldLines, int newStart, int newLines, List<NovelDiffLine> lines)
    {
        OldStart = oldStart;
        OldLines = oldLines;
        NewStart = newStart;
        NewLines = newLines;
        Lines = lines;
    }

    [JsonPropertyName("oldStart")]
    public int OldStart { get; set; }

    [JsonPropertyName("oldLines")]
    public int OldLines { get; set; }

    [JsonPropertyName("newStart")]
    public int NewStart { get; set; }

    [JsonPropertyName("newLines")]
    public int NewLines { get; set; }

    [JsonPropertyName("lines")]
    public List<NovelDiffLine> Lines { get; set; } = [];
}

public sealed class NovelDiffLine
{
    public NovelDiffLine() { }

    public NovelDiffLine(string type, string text)
    {
        Type = type;
        Text = text;
    }

    /// <summary>" " = 未变更，"+" = 新增，"-" = 删除。</summary>
    [JsonPropertyName("t")]
    public string Type { get; set; } = " ";

    [JsonPropertyName("x")]
    public string Text { get; set; } = "";
}
