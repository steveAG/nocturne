using Nocturne.Core.Models.Authorization;

namespace Nocturne.API.Mcp;

/// <summary>
/// The tools the MCP endpoint serves and what each needs. A dedicated tool needs one scope. The two
/// dataset tools are permitted to a token that covers at least one dataset, and each dataset then
/// needs its own scope (<see cref="McpDatasets"/>). <see cref="McpScopeFilters"/> enforces this for
/// every call, so a tool declares no check of its own.
/// </summary>
/// <remarks>
/// A tool that is not listed here is refused. <c>McpToolRegistryTests</c> keeps this list and the
/// served tools equal.
/// </remarks>
internal sealed class McpToolRegistry(McpDatasets datasets)
{
    public const string CurrentGlucose = "get_current_glucose";
    public const string GlucoseReadings = "get_glucose_readings";
    public const string GlucoseStatistics = "get_glucose_statistics";
    public const string Treatments = "get_treatments";
    public const string TherapyProfile = "get_therapy_profile";
    public const string DeviceStatus = "get_device_status";
    public const string Meals = "get_meals";
    public const string BolusCalculations = "get_bolus_calculations";
    public const string Calibrations = "get_calibrations";
    public const string LoopHistory = "get_loop_history";
    public const string TherapyHistory = "get_therapy_history";
    public const string Insulins = "get_insulins";
    public const string PatientDevices = "get_patient_devices";
    public const string ListDatasets = "list_datasets";
    public const string QueryDataset = "query_dataset";

    private static readonly IReadOnlyDictionary<string, string> ScopeOfTool =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [CurrentGlucose] = Scope.GlucoseRead,
            [GlucoseReadings] = Scope.GlucoseRead,
            [GlucoseStatistics] = Scope.ReportsRead,
            [Treatments] = Scope.TreatmentsRead,
            [TherapyProfile] = Scope.TherapyRead,
            [DeviceStatus] = Scope.DevicesRead,
            [Meals] = Scope.TreatmentsRead,
            [BolusCalculations] = Scope.TreatmentsRead,
            [Calibrations] = Scope.GlucoseRead,
            [LoopHistory] = Scope.DevicesRead,
            [TherapyHistory] = Scope.TherapyRead,
            [Insulins] = Scope.TherapyRead,
            [PatientDevices] = Scope.DevicesRead,
        };

    private static readonly string[] DatasetTools = [ListDatasets, QueryDataset];

    /// <summary>What a tool reads beyond its own scope, when the token holds these too.</summary>
    private static readonly string[] OptionalScopes = [Scope.FoodRead];

    /// <summary>Every tool name.</summary>
    public static IReadOnlyCollection<string> ToolNames { get; } = [.. ScopeOfTool.Keys, .. DatasetTools];

    /// <summary>The read scopes the tools and datasets ask for, each once, in a stable order.</summary>
    public IReadOnlyList<string> Scopes { get; } = ScopeOfTool.Values
        .Concat(OptionalScopes)
        .Concat(datasets.Scopes())
        .Where(Scope.IsReadScope)
        .Distinct(StringComparer.Ordinal)
        .Order(StringComparer.Ordinal)
        .ToArray();

    /// <summary>Whether <paramref name="granted"/> covers <paramref name="tool"/>. A tool the registry does not name is never permitted.</summary>
    public bool IsPermitted(string tool, IReadOnlySet<string> granted) =>
        DatasetTools.Contains(tool)
            ? datasets.Permitted(granted).Count > 0
            : ScopeOfTool.TryGetValue(tool, out var required) && Scope.Satisfies(granted, required);

    /// <summary>Whether <paramref name="granted"/> covers at least one tool.</summary>
    public bool AnyPermitted(IReadOnlySet<string> granted) => ToolNames.Any(tool => IsPermitted(tool, granted));
}
