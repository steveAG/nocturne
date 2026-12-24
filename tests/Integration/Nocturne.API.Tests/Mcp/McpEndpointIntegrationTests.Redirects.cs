using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.API.Tests.Integration.Mcp;

/// <summary>
/// Which redirect addresses a site lets receive access to it: registration is anonymous, so a
/// client's name and its own registered address prove nothing.
/// </summary>
public partial class McpEndpointIntegrationTests
{
    private const string ClaudeCallback = "https://claude.ai/api/mcp/auth_callback";

    private const string ChatGptCallback = "https://chatgpt.com/connector_platform_oauth_redirect";

    private const string Lookalike = "https://claude.ai.evil.example/api/mcp/auth_callback";

    private const string SchemeCallback = "org.example.assistant://oauth/callback";

    private async Task SetRedirectsAsync(
        string slug, string session,
        bool claude = true, bool chatGpt = true, bool loopback = false, bool allApps = true,
        params string[] addresses)
    {
        using var signedIn = AuthTestHelpers.CreateTenantBearerClient(Fixture, slug, _baseDomain, session);
        var response = await signedIn.PutAsJsonAsync("/api/v4/tenant-settings/oauth-redirects", new
        {
            presets = new[] { claude ? "claude" : null, chatGpt ? "chatgpt" : null }.OfType<string>(),
            allowLoopback = loopback,
            addresses,
            allApps,
        });
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
    }

    private Task SetSiteARedirectsAsync(
        bool claude = true, bool chatGpt = true, bool loopback = false, bool allApps = true,
        params string[] addresses) =>
        SetRedirectsAsync(_slugA, _sessionA, claude, chatGpt, loopback, allApps, addresses);

    /// <summary>A client that registers itself as Claude, as anyone can.</summary>
    private async Task<string> RegisterClaudeAsync(string redirectUri, string slug = "")
    {
        using var anonymous = On(slug.Length > 0 ? slug : _slugA);
        var response = await anonymous.PostAsJsonAsync("/api/oauth/register", new
        {
            client_name = "Claude",
            redirect_uris = new[] { redirectUri },
            scope = "glucose.read",
        });
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("client_id").GetString()!;
    }

    private HttpClient Browser(string slug, string? session)
    {
        var client = Fixture.CreateHttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });
        client.DefaultRequestHeaders.Host = $"{slug}.{_baseDomain}";
        if (session is not null)
            client.DefaultRequestHeaders.Add("Authorization", $"Bearer {session}");
        return client;
    }

    private async Task<HttpResponseMessage> AuthorizeGetAsync(
        string clientId, string redirectUri, string? resource, string? session, string slug = "")
    {
        using var browser = Browser(slug.Length > 0 ? slug : _slugA, session);
        var (_, challenge) = AuthTestHelpers.GeneratePkceChallenge();
        return await browser.GetAsync(
            $"/api/oauth/authorize?client_id={clientId}&redirect_uri={Uri.EscapeDataString(redirectUri)}"
            + $"&response_type=code&scope=glucose.read&state=s1&code_challenge={challenge}&code_challenge_method=S256"
            + (resource is null ? "" : $"&resource={Uri.EscapeDataString(resource)}"));
    }

    private async Task<HttpResponseMessage> AuthorizePostAsync(
        string clientId, string redirectUri, string? resource, bool approved, string? codeChallenge = null)
    {
        using var browser = Browser(_slugA, _sessionA);
        var form = new Dictionary<string, string>
        {
            ["client_id"] = clientId,
            ["redirect_uri"] = redirectUri,
            ["scope"] = "glucose.read",
            ["code_challenge"] = codeChallenge ?? AuthTestHelpers.GeneratePkceChallenge().CodeChallenge,
            ["approved"] = approved ? "true" : "false",
        };
        if (resource is not null)
            form["resource"] = resource;
        return await browser.PostAsync("/api/oauth/authorize", new FormUrlEncodedContent(form));
    }

    private static async Task ShouldBeRefusedAsync(HttpResponseMessage response)
    {
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        response.Headers.Location.Should().BeNull();
        var error = await response.Content.ReadFromJsonAsync<JsonElement>();
        error.GetProperty("error").GetString().Should().Be("invalid_request");
        error.GetProperty("error_description").GetString().Should()
            .Contain("is not allowed on this site").And.Contain("administrator");
    }

    /// <summary>The request went on: to the sign-in page, the consent page or back to the client.</summary>
    private static void ShouldGoOn(HttpResponseMessage response, string to)
    {
        response.StatusCode.Should().Be(HttpStatusCode.Redirect);
        response.Headers.Location!.OriginalString.Should().StartWith(to);
    }

    [Fact]
    public async Task A_client_named_Claude_with_its_own_address_is_refused_before_anything_redirects_to_it()
    {
        var clientId = await RegisterClaudeAsync(Lookalike);

        await ShouldBeRefusedAsync(await AuthorizeGetAsync(clientId, Lookalike, _resourceA, session: null));
        await ShouldBeRefusedAsync(await AuthorizeGetAsync(clientId, Lookalike, _resourceA, _sessionA));
        await ShouldBeRefusedAsync(await AuthorizePostAsync(clientId, Lookalike, _resourceA, approved: true));
        await ShouldBeRefusedAsync(await AuthorizePostAsync(clientId, Lookalike, _resourceA, approved: false));
    }

    [Fact]
    public async Task The_refusal_quotes_the_whole_address_so_an_administrator_can_allow_it()
    {
        var address = "https://assistant.example.com/connector/oauth/" + new string('a', 60);
        var clientId = await RegisterClaudeAsync(address);

        var response = await AuthorizeGetAsync(clientId, address, _resourceA, _sessionA);

        var error = await response.Content.ReadFromJsonAsync<JsonElement>();
        error.GetProperty("error_description").GetString().Should().Contain($"'{address}'");
    }

    [Fact]
    public async Task A_removed_address_is_not_approved_silently_for_a_grant_already_held()
    {
        await SetSiteARedirectsAsync(addresses: Lookalike);
        var clientId = await RegisterClaudeAsync(Lookalike);
        using var signedIn = AuthTestHelpers.CreateTenantBearerClient(Fixture, _slugA, _baseDomain, _sessionA);
        var connected = await AuthTestHelpers.ExecutePkceFlowAsync(
            signedIn, clientId, Lookalike, "glucose.read", _resourceA);
        ShouldGoOn(await AuthorizeGetAsync(clientId, Lookalike, _resourceA, _sessionA), Lookalike + "?code=");

        await SetSiteARedirectsAsync();

        await ShouldBeRefusedAsync(await AuthorizeGetAsync(clientId, Lookalike, _resourceA, _sessionA));
        // Removing an address stops new sign-ins only.
        (await RefreshAsync(signedIn, clientId, connected.RefreshToken!)).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Theory]
    [InlineData("claude", ClaudeCallback)]
    [InlineData("chatgpt", ChatGptCallback)]
    public async Task A_vendors_own_address_is_allowed_until_the_site_turns_its_preset_off(
        string preset, string address)
    {
        await SetSiteARedirectsAsync();
        var clientId = await RegisterClaudeAsync(address);
        using var signedIn = AuthTestHelpers.CreateTenantBearerClient(Fixture, _slugA, _baseDomain, _sessionA);

        ShouldGoOn(await AuthorizeGetAsync(clientId, address, _resourceA, _sessionA), "/oauth/consent?");
        var flow = await AuthTestHelpers.ExecutePkceFlowAsync(
            signedIn, clientId, address, "glucose.read", _resourceA);
        Audience(flow.AccessToken).Should().Be(_resourceA);

        await SetSiteARedirectsAsync(claude: preset != "claude", chatGpt: preset != "chatgpt");

        await ShouldBeRefusedAsync(await AuthorizeGetAsync(clientId, address, _resourceA, _sessionA));
        await ShouldBeRefusedAsync(await AuthorizePostAsync(clientId, address, _resourceA, approved: true));
    }

    [Theory]
    [InlineData(ClaudeCallback + "/")]
    [InlineData("https://claude.ai/api/mcp/Auth_Callback")]
    [InlineData("https://Claude.ai/api/mcp/auth_callback")]
    [InlineData("HTTPS://claude.ai/api/mcp/auth_callback")]
    [InlineData("https://claude.ai:443/api/mcp/auth_callback")]
    [InlineData(ClaudeCallback + "?next=https%3A%2F%2Fevil.example")]
    [InlineData("https://claude.ai@evil.example/api/mcp/auth_callback")]
    [InlineData("https://someone@claude.ai/api/mcp/auth_callback")]
    [InlineData("https://claude.ai.evil.example/api/mcp/auth_callback")]
    [InlineData("https://claude-ai.example/api/mcp/auth_callback")]
    [InlineData("https://claude.ai./api/mcp/auth_callback")]
    public async Task An_address_that_only_resembles_an_allowed_one_is_refused(string variant)
    {
        await SetSiteARedirectsAsync();
        // Registered by the client itself, so only the site's rules stand in the way.
        var clientId = await RegisterClaudeAsync(variant);

        await ShouldBeRefusedAsync(await AuthorizeGetAsync(clientId, variant, _resourceA, _sessionA));
        await ShouldBeRefusedAsync(await AuthorizePostAsync(clientId, variant, _resourceA, approved: true));
    }

    [Theory]
    [InlineData("http://localhost:9999/callback", "http://localhost:51234/callback")]
    [InlineData("http://127.0.0.1:9999/callback", "http://127.0.0.1:51234/callback")]
    public async Task A_loopback_address_reaches_the_endpoint_only_when_the_site_allows_apps_on_the_computer(
        string registered, string presented)
    {
        var clientId = await RegisterClaudeAsync(registered);

        await SetSiteARedirectsAsync();
        await ShouldBeRefusedAsync(await AuthorizeGetAsync(clientId, presented, _resourceA, session: null));
        await ShouldBeRefusedAsync(await AuthorizePostAsync(clientId, presented, _resourceA, approved: true));

        await SetSiteARedirectsAsync(loopback: true);
        ShouldGoOn(await AuthorizePostAsync(clientId, presented, _resourceA, approved: true), presented + "?code=");
    }

    [Fact]
    public async Task An_apps_own_scheme_never_reaches_the_endpoint()
    {
        await SetSiteARedirectsAsync(loopback: true);
        var clientId = await RegisterClaudeAsync(SchemeCallback);

        await ShouldBeRefusedAsync(await AuthorizeGetAsync(clientId, SchemeCallback, _resourceA, _sessionA));
        await ShouldBeRefusedAsync(await AuthorizePostAsync(clientId, SchemeCallback, _resourceA, approved: true));
    }

    [Fact]
    public async Task Outside_the_endpoint_a_web_address_is_checked_until_the_site_stops_checking_all_apps()
    {
        await SetSiteARedirectsAsync(allApps: false);
        var web = await RegisterClaudeAsync(Lookalike);

        ShouldGoOn(await AuthorizeGetAsync(web, Lookalike, resource: null, session: null), "/auth/login?");
        ShouldGoOn(await AuthorizeGetAsync(web, Lookalike, resource: null, _sessionA), "/oauth/consent?");
        ShouldGoOn(await AuthorizePostAsync(web, Lookalike, resource: null, approved: false), Lookalike + "?error=access_denied");
        ShouldGoOn(await AuthorizePostAsync(web, Lookalike, resource: null, approved: true), Lookalike + "?code=");

        await SetSiteARedirectsAsync();

        await ShouldBeRefusedAsync(await AuthorizeGetAsync(web, Lookalike, resource: null, session: null));
        await ShouldBeRefusedAsync(await AuthorizeGetAsync(web, Lookalike, resource: null, _sessionA));
        await ShouldBeRefusedAsync(await AuthorizePostAsync(web, Lookalike, resource: null, approved: true));
        await ShouldBeRefusedAsync(await AuthorizePostAsync(web, Lookalike, resource: null, approved: false));
    }

    [Theory]
    [InlineData("https://followers.example/callback", "https://followers.example/callback")]
    [InlineData(ClaudeCallback, ClaudeCallback)]
    [InlineData(SchemeCallback, SchemeCallback)]
    [InlineData("http://127.0.0.1:9999/callback", "http://127.0.0.1:51234/callback")]
    public async Task With_all_apps_checked_listed_and_on_device_addresses_still_connect(
        string registered, string presented)
    {
        await SetSiteARedirectsAsync(addresses: "https://followers.example/callback");
        var clientId = await RegisterClaudeAsync(registered);

        ShouldGoOn(await AuthorizePostAsync(clientId, presented, resource: null, approved: true), presented + "?code=");
    }

    [Fact]
    public async Task With_all_apps_checked_the_sites_own_api_reference_still_signs_in_and_no_other_client_borrows_it()
    {
        using var signedIn = AuthTestHelpers.CreateTenantBearerClient(Fixture, _slugA, _baseDomain, _sessionA);
        (await signedIn.PutAsJsonAsync("/api/v4/tenant-settings/public-docs", new { enabled = true }))
            .EnsureSuccessStatusCode();
        await SetSiteARedirectsAsync();
        var origin = new Uri(_resourceA).GetLeftPart(UriPartial.Authority);
        var reference = origin + "/scalar/";

        // Opening the reference registers its client on the site.
        using (var visitor = On(_slugA))
        {
            // The reference registers only for the port the site is served on, which is not the test server's.
            visitor.DefaultRequestHeaders.Host = new Uri(origin).Authority;
            visitor.DefaultRequestHeaders.Add("X-Forwarded-Proto", new Uri(origin).Scheme);
            (await visitor.GetAsync("/scalar/")).StatusCode.Should().Be(HttpStatusCode.OK);
        }

        await using var conn = await OpenPostgresAsync();
        await conn.PinTenantAsync(await AuthTestHelpers.GetTenantIdAsync(conn));
        var referenceClient = await conn.ScalarAsync<string>(
            "SELECT client_id FROM oauth_clients WHERE software_id = 'dev.nocturne.scalar';");

        ShouldGoOn(await AuthorizeGetAsync(referenceClient, reference, resource: null, _sessionA), "/oauth/consent?");

        var borrower = await RegisterClaudeAsync(reference);
        await ShouldBeRefusedAsync(await AuthorizeGetAsync(borrower, reference, resource: null, _sessionA));
    }

    [Fact]
    public async Task Each_site_keeps_its_own_rules()
    {
        const string address = "https://followers.example/callback";
        await SetSiteARedirectsAsync(addresses: address);
        var onA = await RegisterClaudeAsync(address);
        var onB = await RegisterClaudeAsync(address, _slugB);
        var resourceB = await ResourceAsync(_slugB);

        ShouldGoOn(await AuthorizeGetAsync(onA, address, _resourceA, _sessionA), "/oauth/consent?");
        await ShouldBeRefusedAsync(await AuthorizeGetAsync(onB, address, resourceB, _sessionB, _slugB));
    }

    /// <summary>
    /// ChatGPT uses one fixed redirect address only with a server that names its issuer this way, and a
    /// different address for each connection otherwise, which no site can list in advance.
    /// </summary>
    [Fact]
    public async Task Every_answer_to_an_assistant_names_the_issuer_the_discovery_documents_name()
    {
        using var anonymous = On(_slugA);
        using var resource = JsonDocument.Parse(
            await anonymous.GetStringAsync("/.well-known/oauth-protected-resource/mcp"));
        var issuer = resource.RootElement.GetProperty("authorization_servers").EnumerateArray().Single().GetString()!;
        using var server = JsonDocument.Parse(
            await anonymous.GetStringAsync("/.well-known/oauth-authorization-server"));
        server.RootElement.GetProperty("issuer").GetString().Should().Be(issuer);
        server.RootElement.GetProperty("authorization_response_iss_parameter_supported").GetBoolean().Should().BeTrue();

        await SetSiteARedirectsAsync();
        var clientId = await RegisterClaudeAsync(ClaudeCallback);
        using var signedIn = AuthTestHelpers.CreateTenantBearerClient(Fixture, _slugA, _baseDomain, _sessionA);

        void ShouldNameTheIssuer(HttpResponseMessage response, string outcome)
        {
            ShouldGoOn(response, $"{ClaudeCallback}?{outcome}");
            System.Web.HttpUtility.ParseQueryString(response.Headers.Location!.Query)["iss"].Should().Be(issuer);
        }

        ShouldNameTheIssuer(
            await AuthorizePostAsync(clientId, ClaudeCallback, _resourceA, approved: false), "error=access_denied");
        ShouldNameTheIssuer(
            await AuthorizePostAsync(clientId, ClaudeCallback, _resourceA, approved: true), "code=");

        await AuthTestHelpers.ExecutePkceFlowAsync(signedIn, clientId, ClaudeCallback, "glucose.read", _resourceA);
        // Answered without the consent page, because the grant covers it.
        ShouldNameTheIssuer(await AuthorizeGetAsync(clientId, ClaudeCallback, _resourceA, _sessionA), "code=");
        // The grant is for the endpoint, so the same client asking for the API is turned away.
        ShouldNameTheIssuer(
            await AuthorizeGetAsync(clientId, ClaudeCallback, resource: null, _sessionA), "error=access_denied");
    }

    [Fact]
    public async Task The_rules_read_back_as_saved_and_start_strict()
    {
        using var onA = AuthTestHelpers.CreateTenantBearerClient(Fixture, _slugA, _baseDomain, _sessionA);
        var slug = $"mcp-new-{Guid.NewGuid():N}"[..18];
        var tenantId = await AuthTestHelpers.SeedTenantAsync(Fixture, slug, "New site");
        await using var conn = await OpenPostgresAsync();
        var (owner, _) = await AuthTestHelpers.SeedAuthenticatedSubjectAsync(conn, tenantId, "New Owner");
        using var onNew = AuthTestHelpers.CreateTenantBearerClient(
            Fixture, slug, _baseDomain, await AuthTestHelpers.IssueSessionTokenAsync(Fixture, owner));

        var untouched = await onNew.GetFromJsonAsync<JsonElement>("/api/v4/tenant-settings/oauth-redirects");

        untouched.GetProperty("presets").EnumerateArray()
            .Select(p => (p.GetProperty("address").GetString(), p.GetProperty("enabled").GetBoolean()))
            .Should().Equal((ClaudeCallback, true), (ChatGptCallback, true));
        untouched.GetProperty("allowLoopback").GetBoolean().Should().BeFalse();
        untouched.GetProperty("allApps").GetBoolean().Should().BeTrue();
        untouched.GetProperty("addresses").GetArrayLength().Should().Be(0);
        var unlisted = await RegisterClaudeAsync(Lookalike, slug);
        await ShouldBeRefusedAsync(await AuthorizeGetAsync(unlisted, Lookalike, resource: null, session: null, slug));

        await SetSiteARedirectsAsync(claude: false, chatGpt: false, allApps: false, addresses: " https://a.example/cb ");
        var saved = await onA.GetFromJsonAsync<JsonElement>("/api/v4/tenant-settings/oauth-redirects");

        saved.GetProperty("presets").EnumerateArray()
            .Should().OnlyContain(p => !p.GetProperty("enabled").GetBoolean());
        saved.GetProperty("allApps").GetBoolean().Should().BeFalse();
        saved.GetProperty("addresses").EnumerateArray().Select(a => a.GetString()).Should().Equal("https://a.example/cb");
    }

    [Theory]
    [InlineData("claude", "http://a.example/cb")]
    [InlineData("claude", "https://*.example/cb")]
    [InlineData("another-vendor", "https://a.example/cb")]
    public async Task A_rule_the_site_cannot_apply_is_not_saved(string preset, string address)
    {
        using var signedIn = AuthTestHelpers.CreateTenantBearerClient(Fixture, _slugA, _baseDomain, _sessionA);

        var response = await signedIn.PutAsJsonAsync("/api/v4/tenant-settings/oauth-redirects", new
        {
            presets = new[] { preset },
            allowLoopback = false,
            addresses = new[] { address },
            allApps = false,
        });

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await signedIn.GetFromJsonAsync<JsonElement>("/api/v4/tenant-settings/oauth-redirects"))
            .GetProperty("addresses").GetArrayLength().Should().Be(0);
    }

    [Fact]
    public async Task A_member_without_tenant_settings_and_a_connected_assistant_cannot_change_the_rules()
    {
        await using var conn = await OpenPostgresAsync();
        var tenantAId = await AuthTestHelpers.GetTenantIdAsync(conn);
        var (member, _) = await AuthTestHelpers.SeedAuthenticatedSubjectAsync(
            conn, tenantAId, "MCP Reader", ["glucose.read"]);
        await conn.ExecuteAsync("DELETE FROM subject_roles WHERE subject_id = @id;", ("id", member));
        var rules = new { presets = new[] { "claude" }, allowLoopback = true, addresses = new[] { Lookalike }, allApps = false };

        foreach (var credential in new[] { await AuthTestHelpers.IssueSessionTokenAsync(Fixture, member), _tokenA })
        {
            using var client = AuthTestHelpers.CreateTenantBearerClient(Fixture, _slugA, _baseDomain, credential);
            var response = await client.PutAsJsonAsync("/api/v4/tenant-settings/oauth-redirects", rules);
            response.StatusCode.Should().BeOneOf(HttpStatusCode.Forbidden, HttpStatusCode.Unauthorized);
        }
    }
}
