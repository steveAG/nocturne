using System.Text.Json;
using FluentAssertions;
using Xunit;

namespace Nocturne.API.Tests.Integration.Mcp;

/// <summary>Results stay within what a client accepts, and paging reaches every row.</summary>
public partial class McpEndpointIntegrationTests
{
    /// <summary>The largest tool result claude.ai and Claude Desktop are documented to take.</summary>
    private const int ClientLimit = 150_000;

    [Theory]
    [InlineData("get_loop_history", "cycles", 500)]
    [InlineData("get_treatments", "treatments", 200)]
    [InlineData("query_dataset", "rows", 500)]
    public async Task A_page_of_wide_rows_ends_early_and_the_next_offset_reaches_the_rest(string tool, string items, int limit)
    {
        var start = DateTimeOffset.UtcNow.AddHours(-20);
        if (tool == "get_loop_history")
        {
            await PostAsync(_slugA, _sessionA, "/api/v4/device-status/aps", Enumerable.Range(0, 500).Select(i => new
            {
                timestamp = start.AddMinutes(i), aidAlgorithm = "Loop", iob = 1.25, basalIob = 0.5, bolusIob = 0.75,
                cob = 12.5, currentBg = 120.0, eventualBg = 110.0, targetBg = 100.0, recommendedBolus = 0.15,
                sensitivityRatio = 1.05, enacted = true, closedLoop = true, enactedRate = 0.85,
                enactedDuration = 30, enactedBolusVolume = 0.1,
            }).ToArray());
        }
        else
        {
            var text = new string('"', tool == "get_treatments" ? 5_000 : 200);
            await PostAsync(_slugA, _sessionA, "/api/v4/observations/notes/bulk",
                Enumerable.Range(0, tool == "get_treatments" ? 40 : 500)
                    .Select(i => new { timestamp = start.AddMinutes(i), text }).ToArray());
        }

        using var client = On(_slugA, _tokenA);
        var seen = 0;
        int? offset = 0;
        var pages = 0;
        while (offset is not null)
        {
            var arguments = new Dictionary<string, object> { ["limit"] = limit, ["offset"] = offset, ["from"] = start.AddHours(-1) };
            if (tool == "query_dataset")
                arguments["dataset"] = "treatments";
            var result = await ResultAsync(client, "tools/call", new { name = tool, arguments });
            result.GetProperty("content")[0].GetProperty("text").GetString()!.Length.Should().BeLessThan(ClientLimit);
            var page = result.GetProperty("structuredContent");
            var returned = page.GetProperty(items).GetArrayLength();
            returned.Should().BePositive();
            seen += returned;
            pages++;
            offset = page.TryGetProperty("nextOffset", out var next) && next.ValueKind != JsonValueKind.Null
                ? next.GetInt32()
                : null;
            page.GetProperty("hasMore").GetBoolean().Should().Be(offset is not null);
            if (offset is null)
                seen.Should().Be(page.GetProperty(tool == "query_dataset" ? "totalRows" : "total").GetInt32());
            else
                offset.Should().Be(seen);
        }

        pages.Should().BeGreaterThan(1);
    }
}
