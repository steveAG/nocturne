using System.ComponentModel;
using ModelContextProtocol.Server;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Mcp.Tools;

/// <summary>A value that starts at a time of day.</summary>
/// <param name="Time">Start of the period, <c>HH:mm</c> in the profile's time zone.</param>
/// <param name="Value">The value from then until the next entry.</param>
public sealed record ScheduleStep(string Time, double Value);

/// <summary>A target glucose range that starts at a time of day, in mg/dL.</summary>
public sealed record TargetStep(string Time, double LowMgdl, double HighMgdl);

/// <summary>A percentage or timeshift a profile switch applies to a profile's schedules.</summary>
/// <param name="Percentage">The percentage, where 100 changes nothing; null when the switch sets none.</param>
/// <param name="TimeshiftHours">The timeshift in hours; null when the switch sets none.</param>
/// <param name="AlreadyInSchedules">
/// Whether the schedules listed already include the adjustment. When false they are the profile's
/// base values and the adjustment is in force on top of them.
/// </param>
public sealed record ProfileAdjustment(double? Percentage, double? TimeshiftHours, bool AlreadyInSchedules);

/// <summary>The settings of a profile that was in use.</summary>
/// <param name="Name">The profile's name.</param>
/// <param name="ShareOfWindow">Fraction, 0 to 1, of the last 24 hours the profile was in use.</param>
/// <param name="BasalUnitsPerHour">Basal rate schedule.</param>
/// <param name="CarbRatioGramsPerUnit">Grams of carbohydrate covered by one unit of insulin.</param>
/// <param name="SensitivityMgdlPerUnit">Glucose drop, in mg/dL, per unit of insulin.</param>
/// <param name="TargetRanges">Target glucose ranges.</param>
/// <param name="Adjustment">The percentage or timeshift in force during the window, or null when the schedules are used as listed.</param>
public sealed record ProfileSettings(
    string Name,
    double ShareOfWindow,
    IReadOnlyList<ScheduleStep> BasalUnitsPerHour,
    IReadOnlyList<ScheduleStep> CarbRatioGramsPerUnit,
    IReadOnlyList<ScheduleStep> SensitivityMgdlPerUnit,
    IReadOnlyList<TargetStep> TargetRanges,
    ProfileAdjustment? Adjustment);

/// <summary>Tools that read therapy settings.</summary>
[McpServerToolType]
public sealed class ProfileTools(IActiveProfileSchedulesService schedules, TimeProvider clock)
{
    private static readonly TimeSpan Window = TimeSpan.FromHours(24);

    [McpServerTool(Name = McpToolRegistry.TherapyProfile, Title = "Therapy profile", ReadOnly = true, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("The therapy profile settings in use over the last 24 hours, longest-used first: basal rates (units per hour), carbohydrate ratios (grams per unit), insulin sensitivity (mg/dL per unit) and target glucose ranges (mg/dL), each by time of day. A profile switch can scale a profile by a percentage or shift it in time: the adjustment field names it, and says whether the schedules listed already include it (alreadyInSchedules true) or are the base values it applies to. Reports the configured settings only and gives no dosing or treatment advice, and cannot change them.")]
    public async Task<IReadOnlyList<ProfileSettings>> GetTherapyProfile(CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        var active = await schedules.GetForRangeAsync(
            (now - Window).ToUnixTimeMilliseconds(),
            now.ToUnixTimeMilliseconds(),
            cancellationToken);

        return active.Select(Settings).ToList();
    }

    private static ProfileSettings Settings(ActiveProfileSchedules profile) => new(
        profile.ProfileName,
        profile.Share,
        Steps(profile.Basal),
        Steps(profile.CarbRatio),
        Steps(profile.Sensitivity),
        profile.Targets.Select(target => new TargetStep(target.Time, target.Low, target.High)).ToList(),
        AdjustmentOf(profile));

    /// <summary>
    /// The adjustment the profile ran under. The schedules carry it only when
    /// <see cref="ActiveProfileSchedules.AdjustmentApplied"/>; otherwise they are the base values, so the
    /// adjustment is named beside them rather than left out, which would report base settings as the
    /// ones in use during a percentage profile switch.
    /// </summary>
    internal static ProfileAdjustment? AdjustmentOf(ActiveProfileSchedules profile) =>
        profile.Percentage is null && profile.TimeshiftHours is null
            ? null
            : new ProfileAdjustment(profile.Percentage, profile.TimeshiftHours, profile.AdjustmentApplied);

    private static List<ScheduleStep> Steps(IEnumerable<ScheduleEntry> entries) =>
        entries.Select(entry => new ScheduleStep(entry.Time, entry.Value)).ToList();
}
