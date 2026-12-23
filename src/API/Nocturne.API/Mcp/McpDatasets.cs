using System.Reflection;
using Nocturne.API.Reports;
using Nocturne.Core.Models.Authorization;

namespace Nocturne.API.Mcp;

/// <summary>
/// The report datasets the MCP endpoint reads: those a table or figures panel shows. A dataset only a
/// chart draws has no rows of its own to return. Scopes are the datasets' own, as the report runner
/// checks them: <see cref="IReportDataset.RequiredScope"/> for the dataset,
/// <see cref="ReportField.Scope"/> for a field. Statistics, summaries and figure views need <c>reports.read</c>
/// besides, as <c>get_glucose_statistics</c> does; a value worked out per row needs the scope of the data it
/// comes from.
/// </summary>
internal sealed class McpDatasets(IReportDatasetRegistry registry)
{
    /// <summary>
    /// The datasets that list stored records, each with the view that lists them. Their other views, and their
    /// summaries, are figures worked out from those records.
    /// </summary>
    internal static readonly IReadOnlyDictionary<string, ReportPanelKind> RecordViews = new[]
        {
            "alert_excursions", "alert_instances", "basal_delivery", "body_weight", "compression_lows",
            "device_events", "dnd_windows", "fluid_intake", "glucose_series", "goals", "heart_rate", "lab_hba1c",
            "meter_glucose", "sensor_detail", "sleep", "sleep_biometrics", "sleep_nights", "sleep_stages",
            "state_spans", "steps", "system_events", "trackers", "treatments",
        }
        .ToDictionary(name => name, _ => ReportPanelKind.Table)
        .Append(KeyValuePair.Create("device_status", ReportPanelKind.StatTiles))
        .ToDictionary(StringComparer.Ordinal);

    /// <summary>The datasets whose rows Nocturne computes. A name in neither list is treated as one of these.</summary>
    internal static readonly IReadOnlySet<string> Computed = new HashSet<string>(StringComparer.Ordinal)
    {
        "aid_use", "current_status", "daily_profile", "daily_summary", "ehba1c", "event_occurrence",
        "event_outcome_spread", "event_outcomes", "event_response", "fluid_days", "glucose_distribution",
        "glucose_distribution_by_hour", "glucose_episodes", "glucose_statistics", "meal_habits",
        "period_comparison", "rolling_figures", "settings_evidence",
    };

    public IReadOnlyList<IReportDataset> All { get; } =
        registry.All.Where(d => d.PanelKinds.Count > 0).OrderBy(d => d.Name, StringComparer.Ordinal).ToList();

    public IReportDataset? Find(string? name) => All.FirstOrDefault(d => d.Name == name);

    public static bool ReadsFigures(IReadOnlySet<string> granted) => Scope.Satisfies(granted, Scope.ReportsRead);

    public static bool IsPermitted(IReportDataset dataset, IReadOnlySet<string> granted) =>
        Scope.Satisfies(granted, dataset.RequiredScope)
        && (RecordViews.ContainsKey(dataset.Name) || ReadsFigures(granted));

    /// <summary>The views of <paramref name="dataset"/> this token may read, the table first.</summary>
    public static IReadOnlyList<ReportPanelKind> Views(IReportDataset dataset, IReadOnlySet<string> granted) =>
        dataset.PanelKinds
            .Where(kind => ReadsFigures(granted) || (RecordViews.TryGetValue(dataset.Name, out var list) && kind == list))
            .OrderBy(kind => kind == ReportPanelKind.Table ? 0 : 1)
            .ToList();

    public IReadOnlyList<IReportDataset> Permitted(IReadOnlySet<string> granted) =>
        All.Where(d => IsPermitted(d, granted)).ToList();

    /// <summary>Every field a panel of one of <paramref name="views"/> may bind.</summary>
    public static IReadOnlyList<ReportField> Fields(IReportDataset dataset, IReadOnlyList<ReportPanelKind> views) =>
        views.SelectMany(dataset.FieldsFor).Where(f => !f.Companion).DistinctBy(f => f.Name).ToList();

    /// <summary>The scopes that open a dataset, a field or a parameter.</summary>
    public IEnumerable<string> Scopes() => All.SelectMany(dataset =>
        dataset.PanelKinds.SelectMany(dataset.FieldsFor).Select(f => f.Scope)
            .Concat(dataset.ParametersType.GetProperties()
                .Select(p => p.GetCustomAttribute<ReportNeedsScopeAttribute>()?.Scope))
            .Prepend(dataset.RequiredScope)
            .OfType<string>());

    public static string Refusal(IReportDataset dataset, IReadOnlySet<string> granted) =>
        Scope.Satisfies(granted, dataset.RequiredScope)
            ? $"Not permitted: the dataset '{dataset.Name}' is figures Nocturne computes, which need the '{Scope.ReportsRead}' scope."
            : $"Not permitted: the dataset '{dataset.Name}' needs the '{dataset.RequiredScope}' scope, which this token does not hold.";
}
