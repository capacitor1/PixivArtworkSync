using PixivArtworkSync.Model;

namespace PixivArtworkSync.Core;

/// <summary>
/// 计划色块的时间估算。
///
/// 前端只负责按 [StartMs, EndMs] 画矩形，不做任何业务计算：
///   - 每次同步的固定开销：60 秒头部（拉 profile / 拉元数据）；
///   - 每个图片作品：30 秒；
///   - 每个小说作品：10 秒；
///   - 单次估算作品量来自该作者历史平均（服务端计算）。
///
/// 14 天尺度下这些区间只有几像素宽，所以服务端按 <see cref="VisualGain"/>
/// 做统一放大，保证色块可见；放大系数随包一起下发，前端不需要知道它。
/// </summary>
public static class PlanEstimator
{
    public const double HeaderSeconds = 60;
    public const double IllustSecondsPerWork = 30;
    public const double NovelSecondsPerWork = 10;

    /// <summary>视觉放大：把“秒级”耗时映射到 14 天时间轴上可见的宽度。</summary>
    public const double VisualGain = 420;

    public const double HorizonDays = 14;

    public static double EstimateWorks(LaneState lane)
    {
        var runs = Math.Max(1, lane.RunCount);
        var average = lane.NewWorksTotal <= 0 ? 1.0 : (double)lane.NewWorksTotal / runs;
        return Math.Clamp(average, 0.3, 60);
    }

    public static double DurationSeconds(string laneName, double estimateWorks)
        => HeaderSeconds + Math.Max(0, estimateWorks)
           * (laneName == Config.Constants.LaneNovel ? NovelSecondsPerWork : IllustSecondsPerWork);

    /// <summary>把耗时换算成时间轴上的毫秒跨度（含视觉放大）。</summary>
    public static long DurationMs(string laneName, double estimateWorks)
        => (long)Math.Round(DurationSeconds(laneName, estimateWorks) * 1000 * VisualGain);

    /// <summary>色块跨度不超过 1.2 天，避免异常值压满整行。</summary>
    public static long ClampSpan(long spanMs)
        => Math.Clamp(spanMs, 1_000, (long)(1.2 * 86_400_000));
}
