using Nocturne.API.Services.Docs;
using Nocturne.Core.Contracts.Multitenancy;
using Nocturne.Core.Models.Authorization;
using Nocturne.Infrastructure.Data.Repositories;

namespace Nocturne.API.Services.Auth;

/// <summary>Whether the resolved site lets a redirect address receive access to it.</summary>
public interface IOAuthRedirectPolicy
{
    /// <param name="client">The client asking, whose registration of the address is checked separately.</param>
    /// <param name="redirectUri">The address the request presents.</param>
    /// <param name="forMcp">Whether the request is for the site's MCP resource.</param>
    /// <param name="siteOrigin">The public origin of the resolved site.</param>
    /// <param name="ct">Cancels the operation.</param>
    Task<bool> AllowsAsync(
        OAuthClientInfo client, string redirectUri, bool forMcp, string siteOrigin, CancellationToken ct);
}

/// <summary>
/// Applies the site's <see cref="OAuthRedirectRules"/>. Addresses are compared byte for byte, with
/// no prefix, wildcard or normalization.
/// </summary>
/// <remarks>
/// A request for the MCP resource is always checked: the address is listed, or is a loopback address
/// and the site allows those. Another request is checked only when the site says all apps are, and
/// then only for a web address, so an app's own scheme and a loopback address pass.
/// </remarks>
public class OAuthRedirectPolicy(
    ITenantRepository tenants,
    ITenantAccessor tenantAccessor,
    RedirectUriValidator validator) : IOAuthRedirectPolicy
{
    public async Task<bool> AllowsAsync(
        OAuthClientInfo client, string redirectUri, bool forMcp, string siteOrigin, CancellationToken ct)
    {
        var tenant = await tenants.GetAsync(tenantAccessor.TenantId, ct);
        if (tenant is null)
            return false;

        var rules = tenant.OAuthRedirects;
        if (forMcp)
            return rules.Lists(redirectUri) || (rules.AllowLoopback && validator.IsLoopback(redirectUri));

        return !rules.AllApps
            || validator.IsNativeApp(redirectUri)
            || IsApiReference(client, redirectUri, siteOrigin)
            || rules.Lists(redirectUri);
    }

    /// <summary>
    /// The site's own API reference returning to itself. Registration refuses its software id, and
    /// an address it registered under an earlier subdomain is not this site's.
    /// </summary>
    private static bool IsApiReference(OAuthClientInfo client, string redirectUri, string siteOrigin) =>
        client.SoftwareId == ScalarAuthProvider.ScalarSoftwareId
        && string.Equals(redirectUri, ScalarAuthProvider.RedirectUriFor(siteOrigin), StringComparison.Ordinal);
}
