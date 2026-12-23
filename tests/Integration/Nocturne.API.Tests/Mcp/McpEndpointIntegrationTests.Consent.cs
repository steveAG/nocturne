using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;

namespace Nocturne.API.Tests.Integration.Mcp;

/// <summary>
/// Approving a part of what an app asks for: what the token carries and reads, and what a later
/// approval that leaves a scope out takes from the grant.
/// </summary>
public partial class McpEndpointIntegrationTests
{
    private const string GlucoseAndTherapy = "glucose.read therapy.read";

    private const string CallbackUri = "http://localhost:9999/callback";

    private async Task<(HttpClient SignedIn, string ClientId)> ConsentingClientAsync(string slug, string session, string scope)
    {
        var signedIn = AuthTestHelpers.CreateTenantBearerClient(Fixture, slug, _baseDomain, session);
        return (signedIn, await AuthTestHelpers.RegisterOAuthClientAsync(signedIn, scope: scope));
    }

    private static Task<OAuthFlowResult> ApproveAsync(
        HttpClient signedIn, string clientId, string approved, string? offered, string? resource) =>
        AuthTestHelpers.ExecutePkceFlowAsync(signedIn, clientId, scope: approved, resource: resource, offeredScope: offered);

    private async Task<string[]> RefreshedScopesAsync(HttpClient client, string clientId, OAuthFlowResult flow)
    {
        var response = await RefreshAsync(client, clientId, flow.RefreshToken!);
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        return Scopes((await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("scope").GetString()!);
    }

    private static string[] Scopes(string scope) => scope.Split(' ');

    private static Task<HttpResponseMessage> ExchangeAsync(
        HttpClient client, string clientId, (string Code, string CodeVerifier) code) =>
        client.PostAsync("/api/oauth/token", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code",
            ["code"] = code.Code,
            ["code_verifier"] = code.CodeVerifier,
            ["redirect_uri"] = CallbackUri,
            ["client_id"] = clientId,
        }));

    [Fact]
    public async Task A_scope_left_unticked_is_not_in_the_token_and_its_data_is_refused_at_the_endpoint()
    {
        await PostGlucoseAsync(_slugA, _sessionA, 120, TimeSpan.FromMinutes(5));
        await PostAsync(_slugA, _sessionA, "/api/v4/body-weight", Weight(71.5, TimeSpan.FromDays(1)));
        var (signedIn, clientId) = await ConsentingClientAsync(_slugA, _sessionA, GlucoseAndTherapy);
        using var _ = signedIn;

        var flow = await ApproveAsync(signedIn, clientId, "glucose.read", GlucoseAndTherapy, _resourceA);

        Scopes(flow.Scope!).Should().Equal("glucose.read");
        using var client = On(_slugA, flow.AccessToken);
        (await CallAsync(client, "query_dataset", new { dataset = "glucose_series" }))
            .GetProperty("rows").GetArrayLength().Should().BePositive();
        (await ErrorAsync(client, "query_dataset", new { dataset = "body_weight" })).Should().Contain("therapy.read");
        var profile = await MessageAsync(await RpcAsync(client, "tools/call", new { name = "get_therapy_profile", arguments = new { } }));
        profile.GetProperty("error").GetProperty("message").GetString().Should().Contain("Unknown tool");
        (await RefreshedScopesAsync(signedIn, clientId, flow)).Should().Equal("glucose.read");
    }

    [Fact]
    public async Task A_later_approval_that_unticks_a_scope_takes_it_from_the_refresh_tokens_already_issued()
    {
        const string held = "glucose.read therapy.read treatments.read";
        var (signedIn, clientId) = await ConsentingClientAsync(_slugA, _sessionA, held);
        using var _ = signedIn;
        var first = await ApproveAsync(signedIn, clientId, held, held, _resourceA);

        // treatments.read is not offered this time, so it stays.
        var second = await ApproveAsync(signedIn, clientId, "glucose.read", GlucoseAndTherapy, _resourceA);

        Scopes(second.Scope!).Should().BeEquivalentTo("glucose.read", "treatments.read");
        (await RefreshedScopesAsync(signedIn, clientId, first)).Should().BeEquivalentTo("glucose.read", "treatments.read");
    }

    [Fact]
    public async Task A_denial_changes_nothing()
    {
        var (signedIn, clientId) = await ConsentingClientAsync(_slugA, _sessionA, GlucoseAndTherapy);
        using var _ = signedIn;
        var first = await ApproveAsync(signedIn, clientId, GlucoseAndTherapy, GlucoseAndTherapy, _resourceA);
        var pending = await AuthTestHelpers.AuthorizeAsync(signedIn, clientId, scope: GlucoseAndTherapy, resource: _resourceA);

        using var noRedirect = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { BaseAddress = signedIn.BaseAddress };
        foreach (var header in signedIn.DefaultRequestHeaders)
            noRedirect.DefaultRequestHeaders.TryAddWithoutValidation(header.Key, header.Value);
        var denied = await noRedirect.PostAsync("/api/oauth/authorize", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["client_id"] = clientId,
            ["redirect_uri"] = CallbackUri,
            ["scope"] = "glucose.read",
            ["offered_scope"] = GlucoseAndTherapy,
            ["code_challenge"] = AuthTestHelpers.GeneratePkceChallenge().CodeChallenge,
            ["approved"] = "false",
            ["resource"] = _resourceA,
        }));

        denied.Headers.Location!.Query.Should().Contain("error=access_denied");
        (await ExchangeAsync(signedIn, clientId, pending)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await RefreshedScopesAsync(signedIn, clientId, first)).Should().BeEquivalentTo("glucose.read", "therapy.read");
    }

    [Fact]
    public async Task An_approval_that_names_no_offered_scopes_only_adds()
    {
        var (signedIn, clientId) = await ConsentingClientAsync(_slugA, _sessionA, GlucoseAndTherapy);
        using var _ = signedIn;
        var first = await ApproveAsync(signedIn, clientId, GlucoseAndTherapy, offered: null, _resourceA);

        var second = await ApproveAsync(signedIn, clientId, "glucose.read", offered: null, _resourceA);

        Scopes(second.Scope!).Should().BeEquivalentTo("glucose.read", "therapy.read");
        (await RefreshedScopesAsync(signedIn, clientId, first)).Should().BeEquivalentTo("glucose.read", "therapy.read");
    }

    [Theory]
    [InlineData(GlucoseAndTherapy)]
    [InlineData("health.read")]
    public async Task A_code_issued_before_a_refusal_cannot_bring_the_refused_scope_back(string earlier)
    {
        var (signedIn, clientId) = await ConsentingClientAsync(_slugA, _sessionA, $"{GlucoseAndTherapy} health.read");
        using var _ = signedIn;
        var unredeemed = await AuthTestHelpers.AuthorizeAsync(signedIn, clientId, scope: earlier, resource: _resourceA);

        var narrowed = await ApproveAsync(signedIn, clientId, "glucose.read", GlucoseAndTherapy, _resourceA);
        var late = await ExchangeAsync(signedIn, clientId, unredeemed);

        late.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await late.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString().Should().Be("invalid_grant");
        (await RefreshedScopesAsync(signedIn, clientId, narrowed)).Should().Equal("glucose.read");
    }

    [Fact]
    public async Task Refusing_a_read_scope_takes_the_write_scope_that_includes_it()
    {
        const string held = "therapy.readwrite treatments.readwrite";
        var (signedIn, clientId) = await ConsentingClientAsync(_slugA, _sessionA, $"{held} therapy.read glucose.read");
        using var _ = signedIn;
        var first = await ApproveAsync(signedIn, clientId, held, held, resource: null);

        await ApproveAsync(signedIn, clientId, "glucose.read", "therapy.read glucose.read", resource: null);

        (await RefreshedScopesAsync(signedIn, clientId, first)).Should().BeEquivalentTo("glucose.read", "treatments.readwrite");
    }

    [Fact]
    public async Task Refusing_an_alias_takes_from_the_grant_only_when_the_grant_held_all_of_it()
    {
        var (signedIn, clientId) = await ConsentingClientAsync(_slugA, _sessionA, "glucose.read health.read reports.read");
        using var _ = signedIn;
        var first = await ApproveAsync(signedIn, clientId, "glucose.read", "glucose.read", resource: null);

        // Offered and not ticked, but never held in full: nothing was taken back.
        await ApproveAsync(signedIn, clientId, "reports.read", "health.read reports.read", resource: null);
        (await RefreshedScopesAsync(signedIn, clientId, first)).Should().BeEquivalentTo("glucose.read", "reports.read");

        var all = await ApproveAsync(signedIn, clientId, "health.read", "health.read", resource: null);
        await ApproveAsync(signedIn, clientId, "reports.read", "health.read reports.read", resource: null);
        (await RefreshedScopesAsync(signedIn, clientId, all)).Should().Equal("reports.read");
    }

    [Fact]
    public async Task A_refusal_touches_no_other_clients_persons_or_sites_grant()
    {
        await using var conn = await OpenPostgresAsync();
        var tenantAId = await AuthTestHelpers.GetTenantIdAsync(conn);
        var (other, _) = await AuthTestHelpers.SeedAuthenticatedSubjectAsync(conn, tenantAId, "MCP User A2");
        var otherSession = await AuthTestHelpers.IssueSessionTokenAsync(Fixture, other);

        var (signedIn, clientId) = await ConsentingClientAsync(_slugA, _sessionA, GlucoseAndTherapy);
        using var _ = signedIn;
        using var otherPerson = AuthTestHelpers.CreateTenantBearerClient(Fixture, _slugA, _baseDomain, otherSession);
        var (sameSubject, otherClientId) = await ConsentingClientAsync(_slugA, _sessionA, GlucoseAndTherapy);
        using var __ = sameSubject;
        var (otherSite, otherSiteClientId) = await ConsentingClientAsync(_slugB, _sessionB, GlucoseAndTherapy);
        using var ___ = otherSite;

        await ApproveAsync(signedIn, clientId, GlucoseAndTherapy, GlucoseAndTherapy, _resourceA);
        var theirs = await ApproveAsync(otherPerson, clientId, GlucoseAndTherapy, GlucoseAndTherapy, _resourceA);
        var otherApp = await ApproveAsync(sameSubject, otherClientId, GlucoseAndTherapy, GlucoseAndTherapy, _resourceA);
        var elsewhere = await ApproveAsync(
            otherSite, otherSiteClientId, GlucoseAndTherapy, GlucoseAndTherapy, await ResourceAsync(_slugB));

        await ApproveAsync(signedIn, clientId, "glucose.read", GlucoseAndTherapy, _resourceA);

        string[] both = ["glucose.read", "therapy.read"];
        (await RefreshedScopesAsync(otherPerson, clientId, theirs)).Should().BeEquivalentTo(both);
        (await RefreshedScopesAsync(sameSubject, otherClientId, otherApp)).Should().BeEquivalentTo(both);
        (await RefreshedScopesAsync(otherSite, otherSiteClientId, elsewhere)).Should().BeEquivalentTo(both);
    }
}
