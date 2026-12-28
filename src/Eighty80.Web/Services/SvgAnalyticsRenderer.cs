using System.Globalization;
using System.Text;
using Eighty80.Domain.Entities;

namespace Eighty80.Web.Services;

public sealed record AnalyticsSummary(
    int TotalIn,
    int Forwarded,
    int Review,
    int Quarantined,
    int Unscored,
    int FailedDeliveries,
    int FeedbackFp,
    int FeedbackFn,
    int[] ScoreBuckets,
    long DecisionMsSum,
    int ScoredCnt)
{
    public double NoiseReductionPercent =>
        TotalIn > 0 ? Math.Round((double)Quarantined / TotalIn * 100.0, 1) : 0.0;

    public double AvgDecisionMs =>
        ScoredCnt > 0 ? Math.Round((double)DecisionMsSum / ScoredCnt, 1) : 0.0;
}

/// <summary>
/// Pure server-rendered inline SVG generators for analytics & score meters.
/// Zero JavaScript chart libraries and zero inline style attributes (strict CSP compliant).
/// </summary>
public static class SvgAnalyticsRenderer
{
    public static AnalyticsSummary ComputeSummary(IReadOnlyList<AnalyticsHourly> rows)
    {
        var buckets = new int[10];
        var totalIn = 0;
        var forwarded = 0;
        var review = 0;
        var quarantined = 0;
        var unscored = 0;
        var failed = 0;
        var fp = 0;
        var fn = 0;
        var msSum = 0L;
        var scored = 0;

        foreach (var row in rows)
        {
            totalIn += row.TotalIn;
            forwarded += row.ForwardedCnt;
            review += row.ReviewCnt;
            quarantined += row.QuarantinedCnt;
            unscored += row.UnscoredCnt;
            failed += row.FailedDeliveries;
            fp += row.FeedbackFp;
            fn += row.FeedbackFn;
            msSum += row.DecisionMsSum;
            scored += row.ScoredCnt;

            if (row.ScoreBuckets is { Length: > 0 })
            {
                var len = Math.Min(10, row.ScoreBuckets.Length);
                for (var i = 0; i < len; i++)
                {
                    buckets[i] += row.ScoreBuckets[i];
                }
            }
        }

        return new AnalyticsSummary(totalIn, forwarded, review, quarantined, unscored, failed, fp, fn, buckets, msSum, scored);
    }

    public static string RenderScoreHistogramSvg(int[] buckets, float reviewFloor, float threshold)
    {
        const int width = 560;
        const int height = 190;
        const int padLeft = 36;
        const int padRight = 12;
        const int padTop = 18;
        const int padBottom = 34;

        var plotW = width - padLeft - padRight;
        var plotH = height - padTop - padBottom;
        var maxVal = Math.Max(1, buckets.Length > 0 ? buckets.Max() : 1);
        var barSlot = (double)plotW / 10.0;
        var barW = barSlot * 0.72;
        var barOffset = (barSlot - barW) / 2.0;

        var sb = new StringBuilder();
        sb.Append(CultureInfo.InvariantCulture,
            $"<svg viewBox=\"0 0 {width} {height}\" class=\"w-full h-auto\" role=\"img\" aria-label=\"10-bucket score distribution histogram\">");

        // Horizontal grid lines (0%, 50%, 100%)
        sb.Append(CultureInfo.InvariantCulture, $"<line x1=\"{padLeft}\" y1=\"{padTop}\" x2=\"{width - padRight}\" y2=\"{padTop}\" class=\"svg-grid\" />");
        sb.Append(CultureInfo.InvariantCulture, $"<line x1=\"{padLeft}\" y1=\"{padTop + plotH / 2}\" x2=\"{width - padRight}\" y2=\"{padTop + plotH / 2}\" class=\"svg-grid\" />");
        sb.Append(CultureInfo.InvariantCulture, $"<line x1=\"{padLeft}\" y1=\"{padTop + plotH}\" x2=\"{width - padRight}\" y2=\"{padTop + plotH}\" class=\"svg-axis\" />");

        sb.Append(CultureInfo.InvariantCulture, $"<text x=\"{padLeft - 6}\" y=\"{padTop + 4}\" text-anchor=\"end\" class=\"svg-label\">{maxVal}</text>");
        sb.Append(CultureInfo.InvariantCulture, $"<text x=\"{padLeft - 6}\" y=\"{padTop + plotH + 3}\" text-anchor=\"end\" class=\"svg-label\">0</text>");

        for (var i = 0; i < 10; i++)
        {
            var count = i < buckets.Length ? Math.Max(0, buckets[i]) : 0;
            var barH = (double)count / maxVal * plotH;
            var x = padLeft + i * barSlot + barOffset;
            var y = padTop + plotH - barH;
            var bucketMid = (i + 0.5f) / 10f;
            var cls = bucketMid >= threshold
                ? "svg-bar-forwarded"
                : bucketMid >= reviewFloor
                    ? "svg-bar-review"
                    : "svg-bar-quarantined";

            sb.Append(CultureInfo.InvariantCulture,
                $"<rect x=\"{x:F1}\" y=\"{y:F1}\" width=\"{barW:F1}\" height=\"{barH:F1}\" rx=\"2\" class=\"{cls}\"><title>{i / 10.0:0.0}–{(i + 1) / 10.0:0.0}: {count}</title></rect>");

            var labelX = padLeft + i * barSlot + barSlot / 2.0;
            sb.Append(CultureInfo.InvariantCulture,
                $"<text x=\"{labelX:F1}\" y=\"{height - 14}\" text-anchor=\"middle\" class=\"svg-label\">{i / 10.0:0.0}</text>");
        }

        // Review floor & threshold vertical markers
        var floorX = padLeft + Math.Clamp(reviewFloor, 0f, 1f) * plotW;
        var threshX = padLeft + Math.Clamp(threshold, 0f, 1f) * plotW;

        sb.Append(CultureInfo.InvariantCulture,
            $"<line x1=\"{floorX:F1}\" y1=\"{padTop - 4}\" x2=\"{floorX:F1}\" y2=\"{padTop + plotH}\" class=\"svg-tick-floor\" />");
        sb.Append(CultureInfo.InvariantCulture,
            $"<text x=\"{floorX:F1}\" y=\"{padTop - 7}\" text-anchor=\"middle\" class=\"svg-label\">F {reviewFloor:0.00}</text>");

        sb.Append(CultureInfo.InvariantCulture,
            $"<line x1=\"{threshX:F1}\" y1=\"{padTop - 4}\" x2=\"{threshX:F1}\" y2=\"{padTop + plotH}\" class=\"svg-tick-threshold\" />");
        sb.Append(CultureInfo.InvariantCulture,
            $"<text x=\"{threshX:F1}\" y=\"{padTop - 7}\" text-anchor=\"middle\" class=\"svg-label\">T {threshold:0.00}</text>");

        sb.Append("</svg>");
        return sb.ToString();
    }

    public static string RenderRouteBreakdownSvg(AnalyticsSummary summary)
    {
        const int width = 560;
        const int height = 56;
        const int barY = 12;
        const int barH = 22;

        var total = Math.Max(1, summary.Forwarded + summary.Review + summary.Quarantined + summary.Unscored);
        var segments = new (string Label, int Count, string CssClass)[]
        {
            ("Forwarded", summary.Forwarded, "svg-bar-forwarded"),
            ("Review", summary.Review, "svg-bar-review"),
            ("Quarantined", summary.Quarantined, "svg-bar-quarantined"),
            ("Unscored", summary.Unscored, "svg-bar-unscored")
        };

        var sb = new StringBuilder();
        sb.Append(CultureInfo.InvariantCulture,
            $"<svg viewBox=\"0 0 {width} {height}\" class=\"w-full h-auto\" role=\"img\" aria-label=\"Route breakdown bar\">");
        sb.Append(CultureInfo.InvariantCulture,
            $"<rect x=\"0\" y=\"{barY}\" width=\"{width}\" height=\"{barH}\" rx=\"3\" class=\"svg-meter-bg\" />");

        var cursorX = 0.0;
        foreach (var (label, count, css) in segments)
        {
            if (count <= 0)
            {
                continue;
            }

            var w = (double)count / total * width;
            sb.Append(CultureInfo.InvariantCulture,
                $"<rect x=\"{cursorX:F1}\" y=\"{barY}\" width=\"{w:F1}\" height=\"{barH}\" class=\"{css}\"><title>{label}: {count}</title></rect>");
            cursorX += w;
        }

        var summaryLine = $"Fwd {summary.Forwarded} · Rev {summary.Review} · Quar {summary.Quarantined} · Unsc {summary.Unscored}";
        sb.Append(CultureInfo.InvariantCulture,
            $"<text x=\"0\" y=\"50\" class=\"svg-label-strong\">{summaryLine}</text>");
        sb.Append("</svg>");
        return sb.ToString();
    }

    public static string RenderScoreMeterSvg(float? score, float reviewFloor, float threshold)
    {
        const int width = 180;
        const int height = 16;
        const int barY = 4;
        const int barH = 8;

        var clamped = score.HasValue ? Math.Clamp(score.Value, 0f, 1f) : 0f;
        var fillW = score.HasValue ? clamped * width : 0f;
        var fillCls = !score.HasValue
            ? "svg-bar-unscored"
            : clamped >= threshold
                ? "svg-bar-forwarded"
                : clamped >= reviewFloor
                    ? "svg-bar-review"
                    : "svg-bar-quarantined";

        var floorX = Math.Clamp(reviewFloor, 0f, 1f) * width;
        var threshX = Math.Clamp(threshold, 0f, 1f) * width;
        var ariaVal = score.HasValue ? clamped.ToString("0.00", CultureInfo.InvariantCulture) : "0";
        var ariaValueText = !score.HasValue
            ? "Unscored"
            : clamped >= threshold
                ? $"Score {ariaVal} of 1.00 (forwarded)"
                : clamped >= reviewFloor
                    ? $"Score {ariaVal} of 1.00 (review)"
                    : $"Score {ariaVal} of 1.00 (quarantined)";

        return FormattableString.Invariant(
            $"<svg viewBox=\"0 0 {width} {height}\" class=\"w-full max-w-[180px] h-4\" role=\"meter\" aria-valuemin=\"0\" aria-valuemax=\"1\" aria-valuenow=\"{ariaVal}\" aria-valuetext=\"{ariaValueText}\" aria-label=\"Event score meter\"><rect x=\"0\" y=\"{barY}\" width=\"{width}\" height=\"{barH}\" rx=\"2\" class=\"svg-meter-bg\" /><rect x=\"0\" y=\"{barY}\" width=\"{fillW:F1}\" height=\"{barH}\" rx=\"2\" class=\"{fillCls}\" /><line x1=\"{floorX:F1}\" y1=\"1\" x2=\"{floorX:F1}\" y2=\"15\" class=\"svg-tick-floor\" /><line x1=\"{threshX:F1}\" y1=\"1\" x2=\"{threshX:F1}\" y2=\"15\" class=\"svg-tick-threshold\" /></svg>");
    }
}
