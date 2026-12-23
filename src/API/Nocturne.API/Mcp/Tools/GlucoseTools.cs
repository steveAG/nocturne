using System.ComponentModel;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using Nocturne.API.Services.Identity;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Mcp.Tools;

/// <summary>One sensor glucose reading, in both units.</summary>
/// <param name="Time">When the sensor took it, in UTC.</param>
/// <param name="Mgdl">Glucose in mg/dL.</param>
/// <param name="Mmol">Glucose in mmol/L, to one decimal.</param>
/// <param name="Trend">The direction the sensor reported, such as <c>Flat</c> or <c>FortyFiveUp</c>; null when it reported none.</param>
public sealed record GlucoseReading(DateTimeOffset Time, double Mgdl, double Mmol, string? Trend)
{
    internal static GlucoseReading From(SensorGlucose reading) => new(
        new DateTimeOffset(DateTime.SpecifyKind(reading.Timestamp, DateTimeKind.Utc)),
        ScaledRounding.Round(reading.Mgdl, 0),
        ScaledRounding.Round(reading.Mmol, 1),
        reading.Direction is null or GlucoseDirection.None ? null : reading.Direction.ToString());
}

/// <summary>The latest sensor reading and how old it is.</summary>
/// <param name="Reading">The latest reading, or null when the site has none.</param>
/// <param name="MinutesAgo">Minutes between the reading and now.</param>
/// <param name="PreferredUnit">The unit the site shows, <c>mg/dl</c> or <c>mmol</c>.</param>
public sealed record CurrentGlucose(GlucoseReading? Reading, int? MinutesAgo, string PreferredUnit);

/// <summary>A page of sensor readings, newest first.</summary>
/// <param name="From">Start of the range, in UTC.</param>
/// <param name="To">End of the range, in UTC.</param>
/// <param name="Total">Readings in the whole range.</param>
/// <param name="Offset">Readings skipped before this page.</param>
/// <param name="HasMore">Whether another page follows.</param>
/// <param name="NextOffset">The <c>offset</c> of the next page, or null when there is none.</param>
/// <param name="Readings">The readings of this page.</param>
public sealed record GlucoseReadings(
    DateTimeOffset From,
    DateTimeOffset To,
    int Total,
    int Offset,
    bool HasMore,
    int? NextOffset,
    IReadOnlyList<GlucoseReading> Readings);

/// <summary>Tools that read sensor glucose.</summary>
[McpServerToolType]
public sealed class GlucoseTools(
    ISensorGlucoseRepository readings,
    ITenantGlucoseUnits units,
    TimeProvider clock)
{
    private const int DefaultLimit = 100;
    private const int MaxLimit = 500;
    private static readonly TimeSpan DefaultSpan = TimeSpan.FromHours(3);
    private static readonly TimeSpan MaxSpan = TimeSpan.FromDays(31);

    [McpServerTool(Name = McpToolRegistry.CurrentGlucose, Title = "Current glucose", ReadOnly = true, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("The most recent sensor glucose reading: value in mg/dL and mmol/L, the trend direction the sensor reported, and how many minutes old it is. Describes data only and gives no dosing or treatment advice.")]
    public async Task<CurrentGlucose> GetCurrentGlucose(CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        var latest = (await readings.GetTrustedAsync(
            null, now.UtcDateTime, 1, 0, descending: true, cancellationToken)).FirstOrDefault();
        var unit = await units.ResolveAsync(cancellationToken);

        if (latest is null)
        {
            return new CurrentGlucose(null, null, unit);
        }

        var reading = GlucoseReading.From(latest);
        return new CurrentGlucose(reading, (int)Math.Max(0, (now - reading.Time).TotalMinutes), unit);
    }

    [McpServerTool(Name = McpToolRegistry.GlucoseReadings, Title = "Glucose readings", ReadOnly = true, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Sensor glucose readings in a time range, newest first, each in mg/dL and mmol/L with the sensor's trend direction. The range defaults to the last 3 hours and may be up to 31 days. At most 500 readings come back per call; when hasMore is true, call again with offset set to nextOffset. Describes data only and gives no dosing or treatment advice.")]
    public async Task<GlucoseReadings> GetGlucoseReadings(
        [Description("Start of the range, ISO 8601 with offset. Defaults to 3 hours before 'to'.")] DateTimeOffset? from = null,
        [Description("End of the range, ISO 8601 with offset. Defaults to now.")] DateTimeOffset? to = null,
        [Description("Readings per page, 1 to 500. Defaults to 100.")] int limit = DefaultLimit,
        [Description("Readings to skip, for the next page. Defaults to 0.")] int offset = 0,
        CancellationToken cancellationToken = default)
    {
        if (limit is < 1 or > MaxLimit)
        {
            throw new McpException($"'limit' must be between 1 and {MaxLimit}.");
        }

        if (offset < 0)
        {
            throw new McpException("'offset' may not be negative.");
        }

        var (start, end) = McpTimeRange.Resolve(from, to, DefaultSpan, MaxSpan, clock.GetUtcNow());
        var page = (await readings.GetTrustedAsync(start.UtcDateTime, end.UtcDateTime, limit, offset, descending: true, cancellationToken))
            .Select(GlucoseReading.From);
        var fit = McpPaging.Fit(page);
        var total = await readings.CountTrustedAsync(start.UtcDateTime, end.UtcDateTime, cancellationToken);

        var next = McpPaging.Next(offset, fit.Count, total);

        return new GlucoseReadings(start, end, total, offset, next is not null, next, fit);
    }
}
