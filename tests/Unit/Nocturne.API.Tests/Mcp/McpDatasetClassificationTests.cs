using FluentAssertions;
using Nocturne.API.Mcp;
using Nocturne.API.Tests.Reports;
using Xunit;

namespace Nocturne.API.Tests.Mcp;

[Trait("Category", "Unit")]
public class McpDatasetClassificationTests
{
    [Fact]
    public void Every_dataset_is_said_to_list_records_or_to_be_computed()
    {
        var datasets = ReportSpecValidatorTests.Registry.All;

        McpDatasets.RecordViews.Keys.Concat(McpDatasets.Computed).Should().BeEquivalentTo(
            datasets.Select(d => d.Name),
            "a new dataset has to be classified in McpDatasets: computed figures need reports.read, stored records do not");
        foreach (var (name, view) in McpDatasets.RecordViews)
        {
            var kinds = datasets.Single(d => d.Name == name).PanelKinds;
            if (kinds.Count > 0)
                kinds.Should().Contain(view, name);
        }
    }
}
