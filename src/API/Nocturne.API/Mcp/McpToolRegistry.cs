using Nocturne.Core.Models.Authorization;

namespace Nocturne.API.Mcp;

/// <summary>
/// The tools the MCP endpoint serves and the one scope each needs. A caller sees and may call a
/// tool only when its token holds that scope, which <see cref="McpScopeFilters"/> enforces for every
/// tool, so a tool declares no check of its own.
/// </summary>
/// <remarks>
/// A tool that is not listed here is refused. <c>McpToolRegistryTests</c> keeps this list and the
/// served tools equal.
/// </remarks>
public static class McpToolRegistry
{
    public const string CurrentGlucose = "get_current_glucose";
    public const string GlucoseReadings = "get_glucose_readings";
    public const string GlucoseStatistics = "get_glucose_statistics";
    public const string Treatments = "get_treatments";
    public const string TherapyProfile = "get_therapy_profile";
    public const string DeviceStatus = "get_device_status";

    private static readonly IReadOnlyDictionary<string, string> ScopeOfTool =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [CurrentGlucose] = Scope.GlucoseRead,
            [GlucoseReadings] = Scope.GlucoseRead,
            [GlucoseStatistics] = Scope.ReportsRead,
            [Treatments] = Scope.TreatmentsRead,
            [TherapyProfile] = Scope.TherapyRead,
            [DeviceStatus] = Scope.DevicesRead,
        };

    /// <summary>Every tool name.</summary>
    public static IReadOnlyCollection<string> ToolNames => ScopeOfTool.Keys.ToArray();

    /// <summary>The scopes the tools need, each once, in a stable order.</summary>
    public static IReadOnlyList<string> Scopes { get; } =
        ScopeOfTool.Values.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();

    /// <summary>The scope <paramref name="tool"/> needs, or null for a tool this registry does not name.</summary>
    public static string? ScopeOf(string tool) => ScopeOfTool.GetValueOrDefault(tool);

    /// <summary>Whether <paramref name="granted"/> covers the scope <paramref name="tool"/> needs. A tool the registry does not name is never permitted.</summary>
    public static bool IsPermitted(string tool, IReadOnlySet<string> granted) =>
        ScopeOf(tool) is { } required && Scope.Satisfies(granted, required);

    /// <summary>Whether <paramref name="granted"/> covers at least one tool.</summary>
    public static bool AnyPermitted(IReadOnlySet<string> granted) =>
        Scopes.Any(scope => Scope.Satisfies(granted, scope));
}
