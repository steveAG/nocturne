using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration.Mcp;

/// <summary>
/// <c>/mcp</c> end to end: a refused request says where to sign in, the protected resource
/// document names the site, only an OAuth token issued for the site's MCP resource is admitted, the
/// tools a token covers are the tools it sees and may call, a token reads only its own site, and the
/// tools return what the site holds.
/// </summary>
[Collection(ApiIntegrationShards.Five)]
[Trait("Category", "Integration")]
public partial class McpEndpointIntegrationTests : ApiIntegrationTestBase
{
    private const string AllToolScopes =
        "alerts.read devices.read food.read glucose.read heartrate.read reports.read sleep.read stepcount.read therapy.read treatments.read";

    private string _baseDomain = null!;
    private string _slugA = null!;
    private string _slugB = null!;
    private string _sessionA = null!;
    private string _sessionB = null!;
    private string _tokenA = null!;
    private string _tokenB = null!;
    private string _glucoseOnlyTokenA = null!;
    private string _noToolScopeTokenA = null!;
    private string _apiTokenA = null!;
    private string _resourceA = null!;

    public McpEndpointIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
        : base(fixture, output) { }

    public override async Task InitializeAsync()
    {
        await base.InitializeAsync();

        using (var provision = CreateAuthenticatedClient())
            (await provision.GetAsync("/api/v1/status")).StatusCode.Should().Be(HttpStatusCode.OK);

        await using var conn = await OpenPostgresAsync();
        var tenantAId = await AuthTestHelpers.GetTenantIdAsync(conn);
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT slug FROM tenants WHERE id = @id;";
            cmd.Parameters.AddWithValue("id", tenantAId);
            _slugA = (string)(await cmd.ExecuteScalarAsync())!;
        }

        _slugB = $"mcp-b-{Guid.NewGuid():N}"[..18];
        var tenantBId = await AuthTestHelpers.SeedTenantAsync(Fixture, _slugB, "MCP Tenant B");
        _baseDomain = AuthTestHelpers.GetBaseDomain(ApiClient);

        var (subjectA, _) = await AuthTestHelpers.SeedAuthenticatedSubjectAsync(conn, tenantAId, "MCP User A");
        var (subjectB, _) = await AuthTestHelpers.SeedAuthenticatedSubjectAsync(conn, tenantBId, "MCP User B");
        _sessionA = await AuthTestHelpers.IssueSessionTokenAsync(Fixture, subjectA);
        _sessionB = await AuthTestHelpers.IssueSessionTokenAsync(Fixture, subjectB);

        // The clients here redirect to a loopback address, which a site refuses until it says otherwise.
        await SetRedirectsAsync(_slugA, _sessionA, loopback: true);
        await SetRedirectsAsync(_slugB, _sessionB, loopback: true);

        _resourceA = await ResourceAsync(_slugA);
        _tokenA = await OAuthTokenAsync(_slugA, _sessionA, AllToolScopes, await ResourceAsync(_slugA));
        _tokenB = await OAuthTokenAsync(_slugB, _sessionB, AllToolScopes, await ResourceAsync(_slugB));
        _glucoseOnlyTokenA = await OAuthTokenAsync(_slugA, _sessionA, "glucose.read", _resourceA);
        _noToolScopeTokenA = await OAuthTokenAsync(_slugA, _sessionA, "identity.read", _resourceA);
        _apiTokenA = await OAuthTokenAsync(_slugA, _sessionA, AllToolScopes, resource: null);
    }

    private async Task<string> OAuthTokenAsync(string slug, string session, string scope, string? resource)
    {
        using var signedIn = AuthTestHelpers.CreateTenantBearerClient(Fixture, slug, _baseDomain, session);
        var clientId = await AuthTestHelpers.RegisterOAuthClientAsync(signedIn, scope: scope);
        return (await AuthTestHelpers.ExecutePkceFlowAsync(signedIn, clientId, scope: scope, resource: resource)).AccessToken;
    }

    /// <summary>The identifier of the site's MCP resource, as its protected resource metadata names it.</summary>
    private async Task<string> ResourceAsync(string slug)
    {
        using var client = On(slug);
        using var document = JsonDocument.Parse(await client.GetStringAsync("/.well-known/oauth-protected-resource/mcp"));
        return document.RootElement.GetProperty("resource").GetString()!;
    }

    private static string Audience(string token) =>
        new System.IdentityModel.Tokens.Jwt.JwtSecurityTokenHandler().ReadJwtToken(token).Audiences.Single();

    private HttpClient On(string slug, string? token = null)
    {
        var client = AuthTestHelpers.CreateTenantClient(Fixture, slug, _baseDomain);
        if (token is not null)
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static async Task<HttpResponseMessage> RpcAsync(HttpClient client, string method, object? parameters = null, int id = 1) =>
        await client.SendAsync(Rpc(method, parameters, id));

    private static HttpRequestMessage ToolCall(string tool, object arguments) =>
        Rpc("tools/call", new { name = tool, arguments });

    private static HttpRequestMessage Rpc(string method, object? parameters, int id = 1)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/mcp")
        {
            Content = new StringContent(
                JsonSerializer.Serialize(new { jsonrpc = "2.0", id, method, @params = parameters ?? new { } }),
                Encoding.UTF8,
                "application/json"),
        };
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        return request;
    }

    /// <summary>The JSON-RPC message of a response, which the transport sends as JSON or as one server-sent event.</summary>
    private static async Task<JsonElement> MessageAsync(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        var json = response.Content.Headers.ContentType?.MediaType == "text/event-stream"
            ? string.Join('\n', body.Split('\n').Where(line => line.StartsWith("data:")).Select(line => line[5..].Trim()))
            : body;
        return JsonDocument.Parse(json).RootElement.Clone();
    }

    private static async Task<JsonElement> ResultAsync(HttpClient client, string method, object? parameters = null)
    {
        var message = await MessageAsync(await RpcAsync(client, method, parameters));
        message.TryGetProperty("error", out var error).Should().BeFalse(error.ToString());
        return message.GetProperty("result");
    }

    private static async Task<string[]> ToolNamesAsync(HttpClient client) =>
        (await ResultAsync(client, "tools/list")).GetProperty("tools")
            .EnumerateArray().Select(tool => tool.GetProperty("name").GetString()!).Order().ToArray();

    private static async Task<JsonElement> CallAsync(HttpClient client, string tool, object? arguments = null)
    {
        var result = await ResultAsync(client, "tools/call", new { name = tool, arguments = arguments ?? new { } });
        result.TryGetProperty("isError", out var isError).Should().BeFalse($"{tool} failed: {result}");
        return result.GetProperty("structuredContent");
    }

    private async Task PostGlucoseAsync(string slug, string session, int sgv, TimeSpan age)
    {
        using var client = AuthTestHelpers.CreateTenantBearerClient(Fixture, slug, _baseDomain, session);
        var at = DateTimeOffset.UtcNow - age;
        var response = await client.PostAsJsonAsync("/api/v1/entries", new[]
        {
            new { type = "sgv", sgv, direction = "Flat", date = at.ToUnixTimeMilliseconds(), dateString = at.UtcDateTime.ToString("o") },
        });
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task A_request_without_a_token_is_refused_with_the_address_of_the_resource_metadata()
    {
        using var client = On(_slugA);

        var response = await RpcAsync(client, "initialize");

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        var challenge = response.Headers.WwwAuthenticate.Single();
        challenge.Scheme.Should().Be("Bearer");
        challenge.Parameter.Should().Contain("resource_metadata=\"").And.Contain("/.well-known/oauth-protected-resource/mcp\"");
        challenge.Parameter.Should().Contain($"scope=\"{AllToolScopes}\"");
        challenge.Parameter.Should().NotContain("error=");
    }

    [Fact]
    public async Task A_token_the_site_does_not_accept_is_refused_as_invalid()
    {
        using var client = On(_slugA, "not-a-token");

        var response = await RpcAsync(client, "initialize");

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        response.Headers.WwwAuthenticate.Single().Parameter.Should().Contain("error=\"invalid_token\"");
    }

    [Fact]
    public async Task The_resource_metadata_names_the_site_it_is_read_from()
    {
        foreach (var slug in new[] { _slugA, _slugB })
        {
            using var client = On(slug);
            var challenge = (await RpcAsync(client, "initialize")).Headers.WwwAuthenticate.Single().Parameter!;
            var address = new Uri(challenge.Split("resource_metadata=\"")[1].Split('"')[0]);
            address.Host.Should().Be($"{slug}.{_baseDomain.Split(':')[0]}");

            using var document = JsonDocument.Parse(await client.GetStringAsync(address.PathAndQuery));
            var root = document.RootElement;
            var origin = $"{address.Scheme}://{address.Authority}";
            root.GetProperty("resource").GetString().Should().Be($"{origin}/mcp");
            root.GetProperty("authorization_servers").EnumerateArray().Select(e => e.GetString()).Should().Equal(origin);
            root.GetProperty("bearer_methods_supported").EnumerateArray().Select(e => e.GetString()).Should().Equal("header");
            root.GetProperty("scopes_supported").EnumerateArray().Select(e => e.GetString())
                .Should().BeEquivalentTo(AllToolScopes.Split(' '));

            using var server = JsonDocument.Parse(await client.GetStringAsync("/.well-known/oauth-authorization-server"));
            server.RootElement.GetProperty("issuer").GetString().Should().Be(origin, "the resource names this issuer, so a client can match them");
        }
    }

    [Fact]
    public async Task A_token_that_covers_the_tools_initializes_and_lists_them_all()
    {
        using var client = On(_slugA, _tokenA);

        var initialized = await ResultAsync(client, "initialize", new
        {
            protocolVersion = "2025-06-18",
            capabilities = new { },
            clientInfo = new { name = "integration-test", version = "1" },
        });

        initialized.GetProperty("serverInfo").GetProperty("name").GetString().Should().Be("Nocturne");
        (await ToolNamesAsync(client)).Should().Equal(
            "get_bolus_calculations",
            "get_calibrations",
            "get_current_glucose",
            "get_device_status",
            "get_glucose_readings",
            "get_glucose_statistics",
            "get_insulins",
            "get_loop_history",
            "get_meals",
            "get_patient_devices",
            "get_therapy_history",
            "get_therapy_profile",
            "get_treatments",
            "list_datasets",
            "query_dataset");
    }

    [Fact]
    public async Task Every_tool_is_declared_read_only()
    {
        using var client = On(_slugA, _tokenA);

        var tools = (await ResultAsync(client, "tools/list")).GetProperty("tools").EnumerateArray().ToList();

        tools.Should().OnlyContain(tool => tool.GetProperty("annotations").GetProperty("readOnlyHint").GetBoolean());
    }

    [Fact]
    public async Task A_token_sees_and_may_call_only_the_tools_its_scopes_cover()
    {
        using var client = On(_slugA, _glucoseOnlyTokenA);

        (await ToolNamesAsync(client)).Should().Equal(
            "get_calibrations", "get_current_glucose", "get_glucose_readings", "list_datasets", "query_dataset");

        var refused = await MessageAsync(await RpcAsync(client, "tools/call", new { name = "get_treatments", arguments = new { } }));
        refused.TryGetProperty("error", out var error).Should().BeTrue("the tool is not one this token covers");
        error.GetProperty("message").GetString().Should().Contain("Unknown tool");
        (await CallAsync(client, "get_current_glucose")).ValueKind.Should().Be(JsonValueKind.Object);
    }

    [Fact]
    public async Task A_token_that_covers_no_tool_is_refused_as_lacking_scope()
    {
        using var client = On(_slugA, _noToolScopeTokenA);

        var response = await RpcAsync(client, "tools/list");

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        response.Headers.WwwAuthenticate.Single().Parameter.Should().Contain("error=\"insufficient_scope\"");
    }

    [Fact]
    public async Task A_session_token_is_refused_with_the_resource_it_must_be_issued_for()
    {
        using var client = On(_slugA, _sessionA);

        var response = await RpcAsync(client, "tools/list");

        await AssertWrongCredentialAsync(response);
    }

    [Fact]
    public async Task An_oauth_token_issued_for_the_api_is_refused()
    {
        using var client = On(_slugA, _apiTokenA);

        var response = await RpcAsync(client, "tools/list");

        await AssertWrongCredentialAsync(response);
    }

    [Fact]
    public async Task A_session_cookie_is_refused_whether_or_not_a_bearer_comes_with_it()
    {
        foreach (var bearer in new[] { null, "junk", _tokenA })
        {
            using var client = On(_slugA, bearer);
            client.DefaultRequestHeaders.Add("Cookie", $".Nocturne.AccessToken={_sessionA}");

            var response = await RpcAsync(client, "tools/list");

            await AssertWrongCredentialAsync(response);
        }
    }

    private async Task AssertWrongCredentialAsync(HttpResponseMessage response)
    {
        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized, await response.Content.ReadAsStringAsync());
        var challenge = response.Headers.WwwAuthenticate.Single();
        challenge.Parameter.Should().Contain("error=\"invalid_token\"").And.Contain(_resourceA);
        challenge.Parameter.Should().Contain("resource_metadata=\"");
    }

    [Theory]
    [InlineData("GET")]
    [InlineData("HEAD")]
    [InlineData("OPTIONS")]
    [InlineData("DELETE")]
    public async Task Every_method_without_a_token_is_refused_with_the_address_of_the_resource_metadata(string method)
    {
        using var client = On(_slugA);

        var response = await client.SendAsync(new HttpRequestMessage(new HttpMethod(method), "/mcp"));

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        response.Headers.WwwAuthenticate.Single().Parameter.Should().Contain("/.well-known/oauth-protected-resource/mcp\"");

        using var signedIn = On(_slugA, _tokenA);
        (await signedIn.SendAsync(new HttpRequestMessage(new HttpMethod(method), "/mcp")))
            .StatusCode.Should().Be(HttpStatusCode.MethodNotAllowed);
    }

    [Fact]
    public async Task A_CORS_preflight_needs_no_token()
    {
        using var client = On(_slugA);
        var preflight = new HttpRequestMessage(HttpMethod.Options, "/mcp");
        preflight.Headers.Add("Origin", "https://app.example");
        preflight.Headers.Add("Access-Control-Request-Method", "POST");

        var response = await client.SendAsync(preflight);

        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
    }

    [Fact]
    public async Task A_token_issued_for_the_mcp_resource_carries_it_as_audience_and_is_refused_by_the_api()
    {
        Audience(_tokenA).Should().Be(_resourceA);
        Audience(_apiTokenA).Should().NotBe(_resourceA);

        using var client = On(_slugA, _tokenA);
        foreach (var path in new[] { "/api/v4/glucose", "/api/v1/entries" })
        {
            (await client.GetAsync(path)).StatusCode.Should().Be(HttpStatusCode.Unauthorized, path);
        }
    }

    [Fact]
    public async Task A_refreshed_token_keeps_the_mcp_audience_and_the_read_scopes()
    {
        using var signedIn = AuthTestHelpers.CreateTenantBearerClient(Fixture, _slugA, _baseDomain, _sessionA);
        var clientId = await AuthTestHelpers.RegisterOAuthClientAsync(signedIn, scope: AllToolScopes);
        var flow = await AuthTestHelpers.ExecutePkceFlowAsync(signedIn, clientId, scope: AllToolScopes, resource: _resourceA);

        var refreshed = await signedIn.PostAsync("/api/oauth/token", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "refresh_token",
            ["refresh_token"] = flow.RefreshToken!,
            ["client_id"] = clientId,
        }));

        refreshed.EnsureSuccessStatusCode();
        var body = await refreshed.Content.ReadFromJsonAsync<JsonElement>();
        Audience(body.GetProperty("access_token").GetString()!).Should().Be(_resourceA);
        body.GetProperty("scope").GetString()!.Split(' ').Should().BeEquivalentTo(AllToolScopes.Split(' '));
    }

    [Fact]
    public async Task A_consent_for_the_mcp_resource_is_read_only_and_a_write_only_request_is_refused()
    {
        using var signedIn = AuthTestHelpers.CreateTenantBearerClient(Fixture, _slugA, _baseDomain, _sessionA);
        var clientId = await AuthTestHelpers.RegisterOAuthClientAsync(signedIn, scope: "glucose.readwrite glucose.read");

        var mixed = await AuthTestHelpers.ExecutePkceFlowAsync(
            signedIn, clientId, scope: "glucose.readwrite glucose.read", resource: _resourceA);
        mixed.Scope!.Split(' ').Should().BeEquivalentTo("glucose.read");

        var writeOnly = await ConsentAsync(signedIn, clientId, "treatments.readwrite", _resourceA);
        writeOnly.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await writeOnly.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString().Should().Be("invalid_scope");
    }

    [Fact]
    public async Task A_consent_for_another_resource_is_refused()
    {
        using var signedIn = AuthTestHelpers.CreateTenantBearerClient(Fixture, _slugA, _baseDomain, _sessionA);
        var clientId = await AuthTestHelpers.RegisterOAuthClientAsync(signedIn, scope: "glucose.read");

        var response = await ConsentAsync(signedIn, clientId, "glucose.read", "https://evil.example");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString().Should().Be("invalid_target");
    }

    private async Task<HttpResponseMessage> RefreshAsync(HttpClient client, string clientId, string refreshToken) =>
        await client.PostAsync("/api/oauth/token", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "refresh_token",
            ["refresh_token"] = refreshToken,
            ["client_id"] = clientId,
        }));

    /// <summary>Authorizes and exchanges a code, returning the token response without requiring success.</summary>
    private static async Task<HttpResponseMessage> AuthorizeAndExchangeAsync(
        HttpClient signedIn, string clientId, string scope, string? resource)
    {
        var (code, verifier) = await AuthTestHelpers.AuthorizeAsync(signedIn, clientId, scope: scope, resource: resource);
        return await signedIn.PostAsync("/api/oauth/token", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code",
            ["code"] = code,
            ["code_verifier"] = verifier,
            ["redirect_uri"] = "http://localhost:9999/callback",
            ["client_id"] = clientId,
        }));
    }

    [Fact]
    public async Task A_later_consent_without_a_resource_does_not_rebind_the_grant_an_assistant_refreshes_through()
    {
        const string scope = "glucose.readwrite glucose.read";
        using var signedIn = AuthTestHelpers.CreateTenantBearerClient(Fixture, _slugA, _baseDomain, _sessionA);
        var clientId = await AuthTestHelpers.RegisterOAuthClientAsync(signedIn, scope: scope);
        var assistant = await AuthTestHelpers.ExecutePkceFlowAsync(signedIn, clientId, scope: scope, resource: _resourceA);

        var rebind = await AuthorizeAndExchangeAsync(signedIn, clientId, scope, resource: null);

        rebind.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await rebind.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString().Should().Be("invalid_grant");

        var refreshed = await RefreshAsync(signedIn, clientId, assistant.RefreshToken!);
        refreshed.EnsureSuccessStatusCode();
        var body = await refreshed.Content.ReadFromJsonAsync<JsonElement>();
        Audience(body.GetProperty("access_token").GetString()!).Should().Be(_resourceA);
        body.GetProperty("scope").GetString()!.Split(' ').Should().BeEquivalentTo("glucose.read");
    }

    [Fact]
    public async Task A_later_consent_for_the_mcp_resource_does_not_rebind_an_api_grant_and_leaves_its_write_scopes()
    {
        const string scope = "glucose.readwrite glucose.read";
        using var signedIn = AuthTestHelpers.CreateTenantBearerClient(Fixture, _slugA, _baseDomain, _sessionA);
        var clientId = await AuthTestHelpers.RegisterOAuthClientAsync(signedIn, scope: scope);
        var api = await AuthTestHelpers.ExecutePkceFlowAsync(signedIn, clientId, scope: scope, resource: null);

        var rebind = await AuthorizeAndExchangeAsync(signedIn, clientId, scope, resource: _resourceA);

        rebind.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await rebind.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString().Should().Be("invalid_grant");

        var refreshed = await RefreshAsync(signedIn, clientId, api.RefreshToken!);
        refreshed.EnsureSuccessStatusCode();
        var body = await refreshed.Content.ReadFromJsonAsync<JsonElement>();
        Audience(body.GetProperty("access_token").GetString()!).Should().NotBe(_resourceA);
        body.GetProperty("scope").GetString()!.Split(' ').Should().Contain("glucose.readwrite");
    }

    [Fact]
    public async Task Revoking_an_mcp_access_token_by_token_ends_its_access_to_the_endpoint()
    {
        var token = await OAuthTokenAsync(_slugA, _sessionA, AllToolScopes, _resourceA);
        using (var before = On(_slugA, token))
            (await RpcAsync(before, "tools/list")).StatusCode.Should().Be(HttpStatusCode.OK);

        using var anonymous = On(_slugA);
        (await anonymous.PostAsync("/api/oauth/revoke", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["token"] = token,
            ["token_type_hint"] = "access_token",
        }))).StatusCode.Should().Be(HttpStatusCode.OK);

        using var after = On(_slugA, token);
        (await RpcAsync(after, "tools/list")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    private static async Task<HttpResponseMessage> ConsentAsync(HttpClient signedIn, string clientId, string scope, string resource)
    {
        using var noRedirect = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { BaseAddress = signedIn.BaseAddress };
        foreach (var header in signedIn.DefaultRequestHeaders)
            noRedirect.DefaultRequestHeaders.TryAddWithoutValidation(header.Key, header.Value);

        return await noRedirect.PostAsync("/api/oauth/authorize", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["client_id"] = clientId,
            ["redirect_uri"] = "http://localhost:9999/callback",
            ["scope"] = scope,
            ["code_challenge"] = AuthTestHelpers.GeneratePkceChallenge().CodeChallenge,
            ["approved"] = "true",
            ["resource"] = resource,
        }));
    }

    [Fact]
    public async Task A_token_for_one_site_is_not_accepted_by_another()
    {
        using var onB = On(_slugB, _tokenA);

        var response = await RpcAsync(onB, "tools/list");

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task The_tools_return_what_the_site_holds_and_nothing_of_another_site()
    {
        await PostGlucoseAsync(_slugA, _sessionA, 100, TimeSpan.FromMinutes(40));
        await PostGlucoseAsync(_slugA, _sessionA, 140, TimeSpan.FromMinutes(20));
        await PostGlucoseAsync(_slugA, _sessionA, 180, TimeSpan.FromMinutes(5));
        await PostGlucoseAsync(_slugB, _sessionB, 250, TimeSpan.FromMinutes(5));

        using var a = On(_slugA, _tokenA);
        using var b = On(_slugB, _tokenB);

        var current = await CallAsync(a, "get_current_glucose");
        current.GetProperty("reading").GetProperty("mgdl").GetDouble().Should().Be(180);
        current.GetProperty("reading").GetProperty("mmol").GetDouble().Should().Be(10);
        current.GetProperty("minutesAgo").GetInt32().Should().BeInRange(4, 8);

        var readings = await CallAsync(a, "get_glucose_readings");
        readings.GetProperty("total").GetInt32().Should().Be(3);
        readings.GetProperty("readings").EnumerateArray().Select(r => r.GetProperty("mgdl").GetDouble())
            .Should().Equal(new[] { 180d, 140d, 100d }, "newest first");

        var firstPage = await CallAsync(a, "get_glucose_readings", new { limit = 2 });
        firstPage.GetProperty("hasMore").GetBoolean().Should().BeTrue();
        var secondPage = await CallAsync(a, "get_glucose_readings", new { limit = 2, offset = 2 });
        secondPage.GetProperty("readings").EnumerateArray().Select(r => r.GetProperty("mgdl").GetDouble()).Should().Equal(100);
        secondPage.GetProperty("hasMore").GetBoolean().Should().BeFalse();

        var statistics = await CallAsync(a, "get_glucose_statistics", new { from = DateTimeOffset.UtcNow.AddHours(-2) });
        statistics.GetProperty("readingCount").GetInt32().Should().Be(3);
        statistics.GetProperty("averageMgdl").GetDouble().Should().Be(140);

        (await CallAsync(b, "get_current_glucose")).GetProperty("reading").GetProperty("mgdl").GetDouble().Should().Be(250);
        (await CallAsync(b, "get_glucose_readings")).GetProperty("total").GetInt32().Should().Be(1);
    }

    [Fact]
    public async Task A_range_longer_than_a_tool_allows_is_refused_with_a_reason()
    {
        using var client = On(_slugA, _tokenA);

        var result = await ResultAsync(client, "tools/call", new
        {
            name = "get_glucose_readings",
            arguments = new { from = DateTimeOffset.UtcNow.AddDays(-90) },
        });

        result.GetProperty("isError").GetBoolean().Should().BeTrue();
        result.GetProperty("content")[0].GetProperty("text").GetString().Should().Contain("31 days");
    }

    [Fact]
    public async Task Tools_with_nothing_to_report_answer_empty_rather_than_fail()
    {
        using var client = On(_slugA, _tokenA);

        (await CallAsync(client, "get_device_status")).GetProperty("pump").ValueKind.Should().Be(JsonValueKind.Null);
        (await CallAsync(client, "get_treatments")).GetProperty("total").GetInt32().Should().BeGreaterThanOrEqualTo(0);
    }

    private async Task SetReadAuditAsync(bool enabled)
    {
        using var signedIn = AuthTestHelpers.CreateTenantBearerClient(Fixture, _slugA, _baseDomain, _sessionA);
        var response = await signedIn.PutAsJsonAsync("/api/v4/audit/config", new { readAuditEnabled = enabled, readAuditRetentionDays = 30 });
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
    }

    /// <summary>The MCP audit rows written since <paramref name="since"/>, waiting a while for <paramref name="expected"/> of them.</summary>
    private async Task<List<(string Endpoint, int Status, string? Arguments)>> McpAuditRowsAsync(int expected, DateTime since)
    {
        for (var attempt = 0; ; attempt++)
        {
            await using var conn = await OpenPostgresAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT endpoint, status_code, query_parameters::text FROM read_access_log WHERE endpoint LIKE 'CALL /mcp %' AND created_at >= @since ORDER BY created_at;";
            cmd.Parameters.AddWithValue("since", since);
            var rows = new List<(string, int, string?)>();
            await using (var reader = await cmd.ExecuteReaderAsync())
            {
                while (await reader.ReadAsync())
                    rows.Add((reader.GetString(0), reader.GetInt32(1), reader.IsDBNull(2) ? null : reader.GetString(2)));
            }
            if (rows.Count >= expected || attempt == 50)
                return rows;
            await Task.Delay(200);
        }
    }

    [Fact]
    public async Task A_tool_call_is_audited_only_when_the_tenant_audits_reads_and_leaves_no_row_for_a_refusal()
    {
        using var glucoseOnly = On(_slugA, _glucoseOnlyTokenA);
        using var client = On(_slugA, _tokenA);

        await SetReadAuditAsync(false);
        await CallAsync(client, "get_current_glucose");

        var since = DateTime.UtcNow.AddSeconds(-1);
        await SetReadAuditAsync(true);
        try
        {
            var from = DateTimeOffset.UtcNow.AddHours(-2).ToString("o");
            await CallAsync(client, "get_glucose_readings", new { from, limit = 3, secret = "do-not-record" });
            (await ResultAsync(client, "tools/call", new
            {
                name = "get_glucose_readings",
                arguments = new { from = DateTimeOffset.UtcNow.AddDays(-90) },
            })).GetProperty("isError").GetBoolean().Should().BeTrue();
            (await MessageAsync(await RpcAsync(glucoseOnly, "tools/call", new { name = "get_treatments", arguments = new { } })))
                .TryGetProperty("error", out _).Should().BeTrue();

            var rows = await McpAuditRowsAsync(expected: 2, since);

            rows.Should().HaveCount(2, "the call while auditing was off and the refused call leave no row");
            rows.Select(r => r.Endpoint).Should().OnlyContain(e => e == "CALL /mcp get_glucose_readings");
            rows[0].Status.Should().Be(200);
            rows[1].Status.Should().Be(500, "a call that answered with an error is recorded as a failure");
            using var arguments = JsonDocument.Parse(rows[0].Arguments!);
            arguments.RootElement.EnumerateObject().Select(p => p.Name).Should().BeEquivalentTo("from", "limit");
            rows[0].Arguments.Should().NotContain("do-not-record");
        }
        finally
        {
            await SetReadAuditAsync(false);
        }
    }
}
