using System.ComponentModel;
using ModelContextProtocol.Server;
using Nocturne.API.RateLimiting;
using Nocturne.API.Services.Analytics;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;

namespace Nocturne.API.Mcp.Tools;

/// <summary>Share of time in each glucose range, in percent of the time the sensor was read; the five sum to 100.</summary>
public sealed record TimeInRange(double VeryLow, double Low, double InRange, double High, double VeryHigh);

/// <summary>The glucose range boundaries behind <see cref="TimeInRange"/>, in mg/dL.</summary>
/// <param name="VeryLowBelow">Below this is very low.</param>
/// <param name="LowBelow">Below this, and from <paramref name="VeryLowBelow"/>, is low.</param>
/// <param name="HighAbove">Above this is high.</param>
/// <param name="VeryHighAbove">Above this is very high.</param>
public sealed record RangeBoundaries(double VeryLowBelow, double LowBelow, double HighAbove, double VeryHighAbove);

/// <summary>Glucose statistics of a time range.</summary>
public sealed record GlucoseStatistics(
    DateTimeOffset From,
    DateTimeOffset To,
    int ReadingCount,
    double? AverageMgdl,
    double? AverageMmol,
    double? StandardDeviationMgdl,
    double? CoefficientOfVariationPercent,
    double? GlucoseManagementIndicatorPercent,
    TimeInRange? TimeInRangePercent,
    RangeBoundaries? RangeBoundariesMgdl,
    double? DataCompletenessPercent);

/// <summary>Tools that summarise glucose over a range.</summary>
[McpServerToolType]
public sealed class StatisticsTools(
    RangeAnalyticsReader analytics,
    IPatientRecordRepository patientRecords,
    CustomReportRunLimiter runs,
    IHttpContextAccessor httpContext,
    TimeProvider clock)
{
    private static readonly TimeSpan DefaultSpan = TimeSpan.FromDays(14);
    private static readonly TimeSpan MaxSpan = TimeSpan.FromDays(V4ApiLimits.MaxDateSpanDays);

    [McpServerTool(Name = McpToolRegistry.GlucoseStatistics, Title = "Glucose statistics", ReadOnly = true, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Glucose statistics for a time range: reading count, average, standard deviation, coefficient of variation (percent), glucose management indicator (GMI, percent), time in range (percent of time very low, low, in range, high, very high, with the boundaries in mg/dL) and data completeness. The range defaults to the last 14 days and may be up to 366 days. Describes data only and gives no dosing or treatment advice.")]
    public async Task<GlucoseStatistics> GetGlucoseStatistics(
        [Description("Start of the range, ISO 8601 with offset. Defaults to 14 days before 'to'.")] DateTimeOffset? from = null,
        [Description("End of the range, ISO 8601 with offset. Defaults to now.")] DateTimeOffset? to = null,
        CancellationToken cancellationToken = default)
    {
        var (start, end) = McpTimeRange.Resolve(from, to, DefaultSpan, MaxSpan, clock.GetUtcNow());
        using var run = await runs.EnterAsync(httpContext.HttpContext!, cancellationToken);
        var result = await analytics.ReadAsync(
            start.UtcDateTime,
            end.UtcDateTime,
            await patientRecords.GetTargetPopulationAsync(cancellationToken),
            patientDeviceId: null,
            cancellationToken);

        var analysis = result.Analysis;
        if (analysis.BasicStats.Count == 0)
        {
            return new GlucoseStatistics(start, end, 0, null, null, null, null, null, null, null, null);
        }

        var percentages = analysis.TimeInRange.Percentages;
        var thresholds = analysis.TimeInRange.Thresholds;
        var mean = analysis.BasicStats.Mean;

        return new GlucoseStatistics(
            start,
            end,
            analysis.BasicStats.Count,
            ScaledRounding.Round(mean, 0),
            ScaledRounding.Round(mean / GlucoseConstants.MgdlPerMmol, 1),
            ScaledRounding.Round(analysis.BasicStats.StandardDeviation, 0),
            analysis.GlycemicVariability is { } variability
                ? ScaledRounding.Round(variability.CoefficientOfVariation, 1)
                : null,
            ScaledRounding.Round(analysis.GMI.Value, 1),
            new TimeInRange(
                ScaledRounding.Round(percentages.VeryLow, 1),
                ScaledRounding.Round(percentages.Low, 1),
                ScaledRounding.Round(percentages.Target, 1),
                ScaledRounding.Round(percentages.High, 1),
                ScaledRounding.Round(percentages.VeryHigh, 1)),
            thresholds is null
                ? null
                : new RangeBoundaries(thresholds.VeryLow, thresholds.Low, thresholds.High, thresholds.VeryHigh),
            ScaledRounding.Round(analysis.DataQuality.DataCompleteness, 1));
    }
}
