using System.Reflection;
using Nocturne.API.Reports;
using Nocturne.Core.Models.Authorization;

namespace Nocturne.API.Mcp;

/// <summary>
/// The report datasets the MCP endpoint reads: those a table or figures panel shows. A dataset only a
/// chart draws has no rows of its own to return. Scopes are the datasets' own, as the report runner
/// checks them: <see cref="IReportDataset.RequiredScope"/> for the dataset,
/// <see cref="ReportField.Scope"/> for a field.
/// </summary>
internal sealed class McpDatasets(IReportDatasetRegistry registry)
{
    public IReadOnlyList<IReportDataset> All { get; } =
        registry.All.Where(d => d.PanelKinds.Count > 0).OrderBy(d => d.Name, StringComparer.Ordinal).ToList();

    public IReportDataset? Find(string? name) => All.FirstOrDefault(d => d.Name == name);

    public static bool IsPermitted(IReportDataset dataset, IReadOnlySet<string> granted) =>
        Scope.Satisfies(granted, dataset.RequiredScope);

    public IReadOnlyList<IReportDataset> Permitted(IReadOnlySet<string> granted) =>
        All.Where(d => IsPermitted(d, granted)).ToList();

    /// <summary>Every field a panel of <paramref name="dataset"/> may bind, whatever its kind.</summary>
    public static IReadOnlyList<ReportField> Fields(IReportDataset dataset) =>
        dataset.PanelKinds.SelectMany(dataset.FieldsFor).Where(f => !f.Companion).DistinctBy(f => f.Name).ToList();

    /// <summary>The scopes that open a dataset, a field or a parameter.</summary>
    public IEnumerable<string> Scopes() => All.SelectMany(dataset =>
        dataset.PanelKinds.SelectMany(dataset.FieldsFor).Select(f => f.Scope)
            .Concat(dataset.ParametersType.GetProperties()
                .Select(p => p.GetCustomAttribute<ReportNeedsScopeAttribute>()?.Scope))
            .Prepend(dataset.RequiredScope)
            .OfType<string>());

    public static string Refusal(IReportDataset dataset) =>
        $"Not permitted: the dataset '{dataset.Name}' needs the '{dataset.RequiredScope}' scope, which this token does not hold.";
}
