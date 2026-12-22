using System.Text.Json;
using FluentAssertions;
using Nocturne.API.Mcp;
using Nocturne.API.Reports;
using Xunit;

namespace Nocturne.API.Tests.Mcp;

public class McpReadAuditTests
{
    [Fact]
    public void Arguments_that_fit_are_kept_as_they_are()
    {
        var json = McpReadAudit.Fit(new() { ["from"] = "2026-12-01T00:00:00Z", ["limit"] = "3" });

        JsonSerializer.Deserialize<Dictionary<string, string>>(json)
            .Should().Equal(new Dictionary<string, string> { ["from"] = "2026-12-01T00:00:00Z", ["limit"] = "3" });
    }

    [Fact]
    public void The_largest_values_give_way_to_a_marker_until_the_json_fits_and_stays_valid()
    {
        var values = new Dictionary<string, string>
        {
            ["small"] = "1",
            ["big"] = new string('x', ReportReadAudit.MaxArgumentsLength * 2),
            ["medium"] = new string('y', ReportReadAudit.MaxArgumentsLength / 2),
        };

        var json = McpReadAudit.Fit(values);

        json.Length.Should().BeLessThanOrEqualTo(ReportReadAudit.MaxArgumentsLength);
        var kept = JsonSerializer.Deserialize<Dictionary<string, string>>(json)!;
        kept["big"].Should().Be(ReportReadAudit.Filtered);
        kept["small"].Should().Be("1");
        kept["medium"].Should().HaveLength(ReportReadAudit.MaxArgumentsLength / 2);
    }

    [Fact]
    public void A_value_that_is_not_the_largest_is_left_alone_while_the_json_fits()
    {
        var values = new Dictionary<string, string> { ["a"] = new string('x', 6000), ["b"] = new string('y', 3000) };

        var kept = JsonSerializer.Deserialize<Dictionary<string, string>>(McpReadAudit.Fit(values))!;

        kept["a"].Should().Be(ReportReadAudit.Filtered);
        kept["b"].Should().HaveLength(3000);
    }
}
