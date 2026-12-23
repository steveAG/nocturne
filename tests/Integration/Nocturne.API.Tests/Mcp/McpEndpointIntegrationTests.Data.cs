using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.API.Tests.Integration.Mcp;

/// <summary>
/// The datasets and record tools: what each scope opens, what a token without it is told, the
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
        (await CallAsync(client, "get_therapy_history")).GetProperty("limitedToLast24Hours").GetBoolean().Should().BeTrue();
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
            await CallAsync(client, "get_insulins");
            await McpAuditRowsAsync(expected: 2, since);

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
                ("CALL /mcp query_dataset", "body_weights", 1),
                ("CALL /mcp get_insulins", "get_insulins", -1));
            rows[0].Arguments.Should().Contain("body_weight");
        }
        finally
        {
            await SetReadAuditAsync(false);
        }
    }

    [Fact]
    public async Task A_call_refused_for_lack_of_a_scope_inside_query_dataset_writes_no_audit_row()
    {
        var scopes = AllToolScopes.Replace("reports.read ", string.Empty);
        using var noReports = On(_slugA, await OAuthTokenAsync(_slugA, _sessionA, scopes, _resourceA));
        using var glucoseOnly = On(_slugA, _glucoseOnlyTokenA);

        var since = DateTime.UtcNow.AddSeconds(-1);
        await SetReadAuditAsync(true);
        try
        {
            (await ErrorAsync(noReports, "query_dataset", new { dataset = "heart_rate", view = "stat_tiles" }))
                .Should().Contain("reports.read");
            (await ErrorAsync(glucoseOnly, "query_dataset", new { dataset = "glucose_series", columns = new[] { "iob" } }))
                .Should().Contain("treatments.read");
            await CallAsync(noReports, "get_current_glucose");

            (await McpAuditRowsAsync(expected: 1, since)).Select(r => r.Endpoint)
                .Should().Equal("CALL /mcp get_current_glucose");
        }
        finally
        {
            await SetReadAuditAsync(false);
        }
    }

    [Fact]
    public async Task The_next_page_read_with_the_returned_range_neither_repeats_nor_skips_a_reading()
    {
        await PostGlucoseAsync(_slugA, _sessionA, 110, TimeSpan.FromMinutes(15));
        await PostGlucoseAsync(_slugA, _sessionA, 120, TimeSpan.FromMinutes(10));
        using var client = On(_slugA, _tokenA);
        var first = await CallAsync(client, "get_glucose_readings", new { limit = 1 });

        await PostGlucoseAsync(_slugA, _sessionA, 130, TimeSpan.Zero);
        var second = await CallAsync(client, "get_glucose_readings", new
        {
            limit = 1,
            from = first.GetProperty("from").GetString(),
            to = first.GetProperty("to").GetString(),
            offset = first.GetProperty("nextOffset").GetInt32(),
        });

        first.GetProperty("readings")[0].GetProperty("mgdl").GetDouble().Should().Be(120);
        second.GetProperty("readings")[0].GetProperty("mgdl").GetDouble().Should().Be(110);
        second.GetProperty("hasMore").GetBoolean().Should().BeFalse();
    }

    [Fact]
    public async Task The_record_tools_return_the_records_the_site_holds()
    {
        var at = DateTimeOffset.UtcNow.AddHours(-1);
        await PostAsync(_slugA, _sessionA, "/api/v4/nutrition/meals", new { timestamp = at, carbs = 45.0, insulin = 4.5 });
        await PostAsync(_slugA, _sessionA, "/api/v4/insulin/calculations", new { timestamp = at, carbInput = 45.0, insulinRecommendation = 4.5 });
        await PostAsync(_slugA, _sessionA, "/api/v4/glucose/calibrations", new { timestamp = at, slope = 850.0, intercept = 30000.0, scale = 1.0 });
        await PostAsync(_slugA, _sessionA, "/api/v4/device-status/aps", new[] { new { timestamp = at, aidAlgorithm = "Loop", iob = 1.25, eventualBg = 110.0 } });
        await PostAsync(_slugA, _sessionA, "/api/v4/patient-record/insulins", new { insulinCategory = "RapidActing", name = "Test insulin" });
        await PostAsync(_slugA, _sessionA, "/api/v4/patient-record/devices", new { deviceCategory = "InsulinPump", manufacturer = "Test maker", model = "Test pump", serialNumber = "SERIAL-1" });
        using var client = On(_slugA, _tokenA);

        var meal = (await CallAsync(client, "get_meals")).GetProperty("meals")[0];
        meal.GetProperty("carbsGrams").GetDouble().Should().Be(45);
        meal.GetProperty("insulinUnits").GetDouble().Should().Be(4.5);
        (await CallAsync(client, "get_bolus_calculations")).GetProperty("calculations")[0]
            .GetProperty("recommendedUnits").GetDouble().Should().Be(4.5);
        (await CallAsync(client, "get_calibrations")).GetProperty("calibrations")[0].GetProperty("slope").GetDouble().Should().Be(850);
        (await CallAsync(client, "get_loop_history")).GetProperty("cycles")[0].GetProperty("insulinOnBoardUnits").GetDouble().Should().Be(1.25);
        (await CallAsync(client, "get_insulins")).GetProperty("insulins")[0].GetProperty("name").GetString().Should().Be("Test insulin");
        var devices = await CallAsync(client, "get_patient_devices");
        devices.GetProperty("devices")[0].GetProperty("model").GetString().Should().Be("Test pump");
        devices.ToString().Should().NotContain("SERIAL-1");
    }

    [Fact]
    public async Task Foods_are_named_only_to_a_token_that_holds_food_read()
    {
        await PostAsync(_slugA, _sessionA, "/api/v4/nutrition/meals", new { timestamp = DateTimeOffset.UtcNow.AddHours(-1), carbs = 45.0, insulin = 4.5 });
        using var session = AuthTestHelpers.CreateTenantBearerClient(Fixture, _slugA, _baseDomain, _sessionA);
        var meals = await session.GetFromJsonAsync<JsonElement>("/api/v4/nutrition/meals?from=" + Uri.EscapeDataString(DateTime.UtcNow.AddDays(-1).ToString("o")) + "&to=" + Uri.EscapeDataString(DateTime.UtcNow.ToString("o")));
        var carbs = meals[0].GetProperty("carbIntakes")[0].GetProperty("id").GetGuid();
        var created = await session.PostAsJsonAsync("/api/v4/foods", new { type = "food", name = "Test porridge", portion = 100, carbs = 45, unit = "g" });
        created.IsSuccessStatusCode.Should().BeTrue(await created.Content.ReadAsStringAsync());
        var food = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("_id").GetString();
        await PostAsync(_slugA, _sessionA, $"/api/v4/nutrition/carbs/{carbs}/foods", new { foodId = food, carbs = 45, note = "with honey" });
        using var all = On(_slugA, _tokenA);
        using var treatments = On(_slugA, await OAuthTokenAsync(_slugA, _sessionA, "treatments.read", _resourceA));

        var named = await CallAsync(all, "get_meals");
        var unnamed = await CallAsync(treatments, "get_meals");

        named.GetProperty("meals")[0].GetProperty("foods")[0].GetProperty("name").GetString().Should().Be("Test porridge");
        named.GetProperty("meals")[0].GetProperty("foods")[0].GetProperty("note").GetString().Should().Be("with honey");
        named.GetProperty("withheld").GetArrayLength().Should().Be(0);
        unnamed.ToString().Should().NotContain("Test porridge").And.NotContain("with honey");
        unnamed.GetProperty("withheld").EnumerateArray().Select(w => w.GetProperty("field").GetString()).Should().Contain("foods.note");
        unnamed.GetProperty("meals")[0].GetProperty("foods")[0].GetProperty("carbsGrams").GetDouble().Should().Be(45);
        unnamed.GetProperty("withheld").EnumerateArray().Select(w => w.GetProperty("scope").GetString()).Should().OnlyContain(s => s == "food.read");
    }

    [Fact]
    public async Task The_record_tools_answer_empty_for_a_site_with_no_records()
    {
        using var client = On(_slugB, _tokenB);

        foreach (var (tool, list) in new[]
        {
            ("get_meals", "meals"), ("get_bolus_calculations", "calculations"), ("get_calibrations", "calibrations"),
            ("get_loop_history", "cycles"), ("get_insulins", "insulins"), ("get_patient_devices", "devices"),
            ("get_therapy_history", "changes"),
        })
        {
            (await CallAsync(client, tool)).GetProperty(list).GetArrayLength().Should().Be(0, tool);
        }
    }
}
