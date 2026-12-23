using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.API.Tests.Integration.Mcp;

/// <summary>
/// The datasets: what each scope opens, what a token without it is told, the
/// history limit, paging, the audit row and the records themselves.
/// </summary>
public partial class McpEndpointIntegrationTests
{
    private async Task PostAsync(string slug, string session, string path, object body)
    {
        using var client = AuthTestHelpers.CreateTenantBearerClient(Fixture, slug, _baseDomain, session);
        var response = await client.PostAsJsonAsync(path, body);
        response.IsSuccessStatusCode.Should().BeTrue($"{path}: {await response.Content.ReadAsStringAsync()}");
    }

    private static object Weight(double kg, TimeSpan age) =>
        new { mills = (DateTimeOffset.UtcNow - age).ToUnixTimeMilliseconds(), weightKg = kg };

    private static double[] Weights(JsonElement page) =>
        page.GetProperty("rows").EnumerateArray().Select(row => row.GetProperty("weight").GetDouble()).ToArray();

    /// <summary>The message of a tool call that answered with an error.</summary>
    private static async Task<string> ErrorAsync(HttpClient client, string tool, object arguments)
    {
        var result = await ResultAsync(client, "tools/call", new { name = tool, arguments });
        result.TryGetProperty("isError", out var isError).Should().BeTrue($"{tool} answered: {result}");
        isError.GetBoolean().Should().BeTrue();
        return result.GetProperty("content")[0].GetProperty("text").GetString()!;
    }

    private static async Task<string[]> DatasetNamesAsync(HttpClient client) =>
        (await CallAsync(client, "list_datasets")).GetProperty("datasets")
            .EnumerateArray().Select(d => d.GetProperty("name").GetString()!).ToArray();

    [Fact]
    public async Task A_token_without_therapy_read_sees_glucose_and_is_refused_the_profile_and_body_weight()
    {
        await PostGlucoseAsync(_slugA, _sessionA, 120, TimeSpan.FromMinutes(5));
        await PostAsync(_slugA, _sessionA, "/api/v4/body-weight", Weight(71.5, TimeSpan.FromDays(1)));
        using var client = On(_slugA, _glucoseOnlyTokenA);

        (await CallAsync(client, "query_dataset", new { dataset = "glucose_series" }))
            .GetProperty("rows").GetArrayLength().Should().BePositive();
        (await DatasetNamesAsync(client)).Should().Contain("glucose_series").And.NotContain("body_weight");
        (await ErrorAsync(client, "query_dataset", new { dataset = "body_weight" })).Should().Contain("therapy.read");
        (await ErrorAsync(client, "list_datasets", new { dataset = "body_weight" })).Should().Contain("therapy.read");
        var profile = await MessageAsync(await RpcAsync(client, "tools/call", new { name = "get_therapy_profile", arguments = new { } }));
        profile.GetProperty("error").GetProperty("message").GetString().Should().Contain("Unknown tool");

        using var therapy = On(_slugA, await OAuthTokenAsync(_slugA, _sessionA, "therapy.read", _resourceA));
        Weights(await CallAsync(therapy, "query_dataset", new { dataset = "body_weight" })).Should().Equal(71.5);
        (await ErrorAsync(therapy, "query_dataset", new { dataset = "glucose_series" })).Should().Contain("glucose.read");
    }

    [Fact]
    public async Task A_field_the_token_lacks_the_scope_of_is_left_out_and_named_with_that_scope()
    {
        await PostGlucoseAsync(_slugA, _sessionA, 120, TimeSpan.FromMinutes(5));
        using var client = On(_slugA, _glucoseOnlyTokenA);

        var page = await CallAsync(client, "query_dataset", new { dataset = "glucose_series" });
        var info = (await CallAsync(client, "list_datasets", new { dataset = "glucose_series" })).GetProperty("datasets")[0];

        var withheld = page.GetProperty("withheld").EnumerateArray()
            .ToDictionary(w => w.GetProperty("field").GetString()!, w => w.GetProperty("scope").GetString()!);
        withheld.Should().ContainKey("iob").WhoseValue.Should().Be("treatments.read");
        page.GetProperty("fields").EnumerateArray().Select(f => f.GetProperty("name").GetString())
            .Should().NotContain(withheld.Keys);
        page.GetProperty("rows")[0].TryGetProperty("iob", out _).Should().BeFalse();
        info.GetProperty("withheld").EnumerateArray().Select(w => w.GetProperty("field").GetString()).Should().Contain("iob");
    }

    [Fact]
    public async Task A_dataset_with_no_records_answers_with_no_rows_and_nothing_withheld()
    {
        using var client = On(_slugA, _tokenA);

        var page = await CallAsync(client, "query_dataset", new { dataset = "body_weight" });

        page.GetProperty("rows").GetArrayLength().Should().Be(0);
        page.GetProperty("totalRows").GetInt32().Should().Be(0);
        page.GetProperty("truncated").GetBoolean().Should().BeFalse();
        page.GetProperty("withheld").GetArrayLength().Should().Be(0);
    }

    [Fact]
    public async Task Every_listed_dataset_answers_in_every_view_it_offers()
    {
        await PostGlucoseAsync(_slugA, _sessionA, 120, TimeSpan.FromMinutes(5));
        using var client = On(_slugA, _tokenA);

        foreach (var name in await DatasetNamesAsync(client))
        {
            var info = (await CallAsync(client, "list_datasets", new { dataset = name })).GetProperty("datasets")[0];
            foreach (var view in info.GetProperty("views").EnumerateArray().Select(v => v.GetString()))
            {
                (await CallAsync(client, "query_dataset", new { dataset = name, view }))
                    .GetProperty("dataset").GetString().Should().Be(name);
            }
        }
    }

    [Fact]
    public async Task A_dataset_reads_only_the_tokens_own_site()
    {
        await PostAsync(_slugA, _sessionA, "/api/v4/body-weight", Weight(71.5, TimeSpan.FromDays(1)));
        using var other = On(_slugB, _tokenB);
        using var crossed = On(_slugB, _tokenA);

        Weights(await CallAsync(other, "query_dataset", new { dataset = "body_weight" })).Should().BeEmpty();
        (await RpcAsync(crossed, "tools/call", new { name = "query_dataset", arguments = new { dataset = "body_weight" } }))
            .StatusCode.Should().BeOneOf(HttpStatusCode.Unauthorized, HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task A_member_limited_to_24_hours_reads_no_older_records_through_a_dataset()
    {
        await PostAsync(_slugA, _sessionA, "/api/v4/body-weight", Weight(70, TimeSpan.FromDays(3)));
        await PostAsync(_slugA, _sessionA, "/api/v4/body-weight", Weight(71.5, TimeSpan.FromHours(2)));
        await using var conn = await OpenPostgresAsync();
        var tenantId = await AuthTestHelpers.GetTenantIdAsync(conn);
        var (subject, _) = await AuthTestHelpers.SeedAuthenticatedSubjectAsync(conn, tenantId, "MCP Follower", ["therapy.read"]);
        await conn.ExecuteAsync("UPDATE tenant_members SET limit_to_24_hours = true WHERE subject_id = @subject", ("subject", subject));
        var session = await AuthTestHelpers.IssueSessionTokenAsync(Fixture, subject);
        using var client = On(_slugA, await OAuthTokenAsync(_slugA, session, "therapy.read", _resourceA));

        var page = await CallAsync(client, "query_dataset", new { dataset = "body_weight" });

        Weights(page).Should().Equal(71.5);
        page.GetProperty("limitedToLast24Hours").GetBoolean().Should().BeTrue();
        (await ErrorAsync(client, "query_dataset", new
        {
            dataset = "body_weight",
            from = DateTimeOffset.UtcNow.AddDays(-5),
            to = DateTimeOffset.UtcNow.AddDays(-2),
        })).Should().Contain("24 hours");
    }

    [Fact]
    public async Task A_dataset_page_says_what_it_left_out()
    {
        for (var day = 1; day <= 3; day++)
            await PostAsync(_slugA, _sessionA, "/api/v4/body-weight", Weight(70 + day, TimeSpan.FromDays(day)));
        using var client = On(_slugA, _tokenA);

        var first = await CallAsync(client, "query_dataset", new { dataset = "body_weight", limit = 2 });
        var last = await CallAsync(client, "query_dataset", new { dataset = "body_weight", limit = 2, offset = 2 });

        Weights(first).Should().Equal(73, 72);
        first.GetProperty("totalRows").GetInt32().Should().Be(3);
        first.GetProperty("hasMore").GetBoolean().Should().BeTrue();
        Weights(last).Should().Equal(71);
        last.GetProperty("hasMore").GetBoolean().Should().BeFalse();
        (await ErrorAsync(client, "query_dataset", new { dataset = "body_weight", limit = 501 })).Should().Contain("500");
    }

    [Fact]
    public async Task A_dataset_the_server_cut_is_marked_truncated()
    {
        var start = DateTimeOffset.UtcNow.AddDays(-2);
        await PostAsync(_slugA, _sessionA, "/api/v4/body-weight/batch", Enumerable.Range(0, 1000)
            .Select(i => new { mills = start.AddMinutes(i).ToUnixTimeMilliseconds(), weightKg = 70.0 }).ToArray());
        await PostAsync(_slugA, _sessionA, "/api/v4/body-weight", Weight(71, TimeSpan.FromHours(1)));
        using var client = On(_slugA, _tokenA);

        var page = await CallAsync(client, "query_dataset", new { dataset = "body_weight" });

        page.GetProperty("truncated").GetBoolean().Should().BeTrue();
        page.GetProperty("totalRows").GetInt32().Should().Be(1000);
        page.GetProperty("rows").GetArrayLength().Should().Be(200);
    }

    [Fact]
    public async Task A_dataset_query_writes_one_audit_row_naming_what_it_read()
    {
        await PostAsync(_slugA, _sessionA, "/api/v4/body-weight", Weight(71.5, TimeSpan.FromDays(1)));
        using var client = On(_slugA, _tokenA);
        using var glucoseOnly = On(_slugA, _glucoseOnlyTokenA);

        var since = DateTime.UtcNow.AddSeconds(-1);
        await SetReadAuditAsync(true);
        try
        {
            await CallAsync(client, "query_dataset", new { dataset = "body_weight" });
            await ErrorAsync(glucoseOnly, "query_dataset", new { dataset = "body_weight" });
            await McpAuditRowsAsync(expected: 1, since);

            await using var conn = await OpenPostgresAsync();
            await using var command = conn.CreateCommand();
            command.CommandText = "SELECT endpoint, coalesce(entity_type, ''), coalesce(record_count, -1), query_parameters::text FROM read_access_log WHERE endpoint LIKE 'CALL /mcp %' AND created_at >= @since ORDER BY created_at;";
            command.Parameters.AddWithValue("since", since);
            var rows = new List<(string Endpoint, string Entity, int Records, string Arguments)>();
            await using (var reader = await command.ExecuteReaderAsync())
            {
                while (await reader.ReadAsync())
                    rows.Add((reader.GetString(0), reader.GetString(1), reader.GetInt32(2), reader.IsDBNull(3) ? "" : reader.GetString(3)));
            }

            rows.Select(r => (r.Endpoint, r.Entity, r.Records)).Should().Equal(
                ("CALL /mcp query_dataset", "body_weights", 1));
            rows[0].Arguments.Should().Contain("body_weight");
        }
        finally
        {
            await SetReadAuditAsync(false);
        }
    }
}
