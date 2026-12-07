using System.Globalization;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.Net.Http.Headers;

namespace PixivArtworkSync.Web;

/// <summary>
/// 把 <see cref="ZipStreamBuilder"/> 作为 HTTP 响应输出，支持单段 Range 断点续传。
///
/// 关键点：
///  - 总长度已由 builder 预先算出，因此可以设置 Content-Length 并处理 Range；
///  - 数据直接从磁盘流式读出写入响应，不落临时文件。
/// </summary>
public static class ZipResults
{
    public static async Task<IResult> WriteAsync(HttpContext ctx, ZipStreamBuilder builder, long totalLength,
        string fileName, string fallbackName)
    {
        var rangeHeader = ctx.Request.Headers.Range.ToString();

        long start = 0;
        long end = totalLength - 1;
        var isPartial = false;

        if (!string.IsNullOrWhiteSpace(rangeHeader) && rangeHeader.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase))
        {
            var spec = rangeHeader["bytes=".Length..].Split(',')[0].Trim();
            var dash = spec.IndexOf('-');

            if (dash >= 0)
            {
                var left = spec[..dash];
                var right = spec[(dash + 1)..];

                if (long.TryParse(left, NumberStyles.None, CultureInfo.InvariantCulture, out var from))
                {
                    start = from;
                    if (long.TryParse(right, NumberStyles.None, CultureInfo.InvariantCulture, out var to) && to < end)
                        end = to;
                }
                else if (long.TryParse(right, NumberStyles.None, CultureInfo.InvariantCulture, out var suffix))
                {
                    // 形如 "bytes=-500"：最后 500 字节
                    start = Math.Max(0, totalLength - suffix);
                }

                isPartial = true;
            }
        }

        if (start >= totalLength)
        {
            ctx.Response.StatusCode = StatusCodes.Status416RangeNotSatisfiable;
            ctx.Response.Headers.ContentRange = $"bytes */{totalLength}";
            return Results.Empty;
        }

        var length = end - start + 1;

        ctx.Response.StatusCode = isPartial
            ? StatusCodes.Status206PartialContent
            : StatusCodes.Status200OK;

        ctx.Response.ContentType = "application/zip";
        ctx.Response.ContentLength = length;
        ctx.Response.Headers.ContentDisposition = BuildContentDisposition(fileName);

        if (isPartial)
        {
            ctx.Response.Headers.ContentRange = $"bytes {start}-{end}/{totalLength}";
            ctx.Response.Headers.AcceptRanges = "bytes";
        }
        else
        {
            ctx.Response.Headers.AcceptRanges = "bytes";
        }

        // 让浏览器能感知下载进度，同时避免被中间层压缩。
        ctx.Response.Headers.CacheControl = "no-store";

        await builder.WriteAsync(ctx.Response.Body, start, end, ctx.RequestAborted);
        return Results.Empty;
    }

    /// <summary>
    /// 构造 Content-Disposition，同时给出 ASCII 回退名与 UTF-8 文件名。
    /// </summary>
    private static string BuildContentDisposition(string fileName)
    {
        var ascii = new StringBuilder(fileName.Length);
        foreach (var c in fileName)
        {
            ascii.Append(c is >= (char)0x20 and < (char)0x7F && c != '"' && c != '\\' ? c : '_');
        }

        var encoded = Uri.EscapeDataString(fileName);
        return $"attachment; filename=\"{ascii}\"; filename*=UTF-8''{encoded}";
    }
}
