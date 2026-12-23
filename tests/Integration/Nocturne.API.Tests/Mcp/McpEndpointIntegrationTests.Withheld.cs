using System.Text.Json;
using FluentAssertions;
using Xunit;

namespace Nocturne.API.Tests.Integration.Mcp;

/// <summary>Rows a token's scopes keep out of a dataset are named in <c>withheld</c>, as fields are.</summary>
public partial class McpEndpointIntegrationTests
{
    private static (string?, string?)[] Withheld(JsonElement page) =>
        page.GetProperty("withheld").EnumerateArray()
            .Select(w => (w.GetProperty("field").GetString(), w.GetProperty("scope").GetString()))
            .ToArray();

    [Fact]
    public async Task State_span_kinds_the_token_may_not_read_are_named_as_withheld()
    {
        using var client = On(_slugA, await OAuthTokenAsync(_slugA, _sessionA, "treatments.read", _resourceA));

        var page = await CallAsync(client, "query_dataset", new { dataset = "state_spans" });

        Withheld(page).Should().Contain(
        [
            ("kinds.pump_mode", "devices.read"),
            ("kinds.profile", "therapy.read"),
            ("kinds.activity.sleep", "sleep.read"),
        ]);
        using var everything = On(_slugA, _tokenA);
        Withheld(await CallAsync(everything, "query_dataset", new { dataset = "state_spans" })).Should().BeEmpty();
    }

    [Fact]
    public async Task Event_groups_and_days_the_token_may_not_filter_on_are_named_as_withheld()
    {
        using var client = On(_slugA, await OAuthTokenAsync(_slugA, _sessionA, "glucose.read reports.read", _resourceA));

        var events = await CallAsync(client, "query_dataset", new
        {
            dataset = "event_response",
            parameters = new { cohorts = new object[] { new { anchor = "Meal", foodCategory = "fruit" } } },
        });
        var days = await CallAsync(client, "query_dataset", new
        {
            dataset = "daily_summary",
            parameters = new { days = new { kind = "carbs", minCarbs = 10 } },
        });

        Withheld(events).Should().Contain(("cohorts.1", "food.read"));
        Withheld(days).Should().Contain(("days", "treatments.read"));
    }
}
