using System.Text.Json;
using FluentAssertions;
using Xunit;

namespace Nocturne.API.Tests.Integration.Mcp;

/// <summary>Statistics, summaries and figure views need <c>reports.read</c>; rows need only their data's scope.</summary>
public partial class McpEndpointIntegrationTests
{
    [Fact]
    public async Task A_token_without_reports_read_reads_records_and_no_figures()
    {
        await PostGlucoseAsync(_slugA, _sessionA, 120, TimeSpan.FromMinutes(5));
        var scopes = AllToolScopes.Replace("reports.read ", string.Empty);
        using var client = On(_slugA, await OAuthTokenAsync(_slugA, _sessionA, scopes, _resourceA));

        (await DatasetNamesAsync(client)).Should().Contain(["glucose_series", "heart_rate"])
            .And.NotContain(["glucose_statistics", "daily_summary", "ehba1c", "goals"]);
        foreach (var tool in new[] { "query_dataset", "list_datasets" })
            (await ErrorAsync(client, tool, new { dataset = "glucose_statistics" })).Should().Contain("reports.read");

        var readings = await CallAsync(client, "query_dataset", new { dataset = "glucose_series" });
        readings.GetProperty("rows").GetArrayLength().Should().BePositive();
        readings.GetProperty("summary").ValueKind.Should().Be(JsonValueKind.Null);
        readings.GetProperty("withheld").EnumerateArray()
            .Select(w => (w.GetProperty("field").GetString(), w.GetProperty("scope").GetString()))
            .Should().Contain(("summary", "reports.read"));

        (await CallAsync(client, "list_datasets", new { dataset = "heart_rate" })).GetProperty("datasets")[0]
            .GetProperty("views").EnumerateArray().Select(v => v.GetString()).Should().Equal("table");
        (await ErrorAsync(client, "query_dataset", new { dataset = "heart_rate", view = "stat_tiles" }))
            .Should().Contain("reports.read");

        using var everything = On(_slugA, _tokenA);
        (await CallAsync(everything, "query_dataset", new { dataset = "glucose_series" }))
            .GetProperty("summary").GetString().Should().NotBeNullOrEmpty();
        (await DatasetNamesAsync(everything)).Should().Contain(["glucose_statistics", "daily_summary"]);
    }
}
