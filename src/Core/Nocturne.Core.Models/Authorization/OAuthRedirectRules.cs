namespace Nocturne.Core.Models.Authorization;

/// <summary>A vendor's published OAuth redirect address, which a site allows with one switch.</summary>
/// <param name="Id">The identifier a site stores when the preset is on.</param>
/// <param name="Name">The product name, as the vendor writes it.</param>
/// <param name="Address">The redirect address, matched byte for byte.</param>
public sealed record OAuthRedirectPreset(string Id, string Name, string Address);

/// <summary>The presets a site can turn on.</summary>
public static class OAuthRedirectPresets
{
    /// <summary>Claude on the web, on the desktop, on a phone and in Cowork.</summary>
    public static readonly OAuthRedirectPreset Claude =
        new("claude", "Claude", "https://claude.ai/api/mcp/auth_callback");

    /// <summary>
    /// ChatGPT, which uses this one address with a server that names its issuer in every
    /// authorization response (RFC 9207).
    /// </summary>
    public static readonly OAuthRedirectPreset ChatGpt =
        new("chatgpt", "ChatGPT", "https://chatgpt.com/connector_platform_oauth_redirect");

    public static IReadOnlyList<OAuthRedirectPreset> All { get; } = [Claude, ChatGpt];
}

/// <summary>
/// A site's rules for which OAuth redirect addresses may receive access to it, on top of the
/// addresses a client registered. Registration is anonymous, so the registered addresses alone say
/// nothing about who receives the code.
/// </summary>
/// <param name="Presets">The <see cref="OAuthRedirectPreset.Id"/>s that are on.</param>
/// <param name="AllowLoopback">Whether an app on the person's own computer may connect to the MCP endpoint.</param>
/// <param name="Addresses">Further allowed addresses, each matched byte for byte.</param>
/// <param name="AllApps">
/// Whether web addresses are also checked for requests that are not for the MCP endpoint, which are
/// always checked.
/// </param>
public sealed record OAuthRedirectRules(
    IReadOnlyList<string> Presets,
    bool AllowLoopback,
    IReadOnlyList<string> Addresses,
    bool AllApps)
{
    /// <summary>The rules of a site that has not changed them.</summary>
    public static OAuthRedirectRules Default { get; } =
        new([OAuthRedirectPresets.Claude.Id, OAuthRedirectPresets.ChatGpt.Id], false, [], true);

    /// <summary>Whether <paramref name="redirectUri"/> is a listed address or the address of a preset that is on.</summary>
    public bool Lists(string redirectUri) =>
        Addresses.Contains(redirectUri, StringComparer.Ordinal)
        || OAuthRedirectPresets.All.Any(p =>
            Presets.Contains(p.Id, StringComparer.Ordinal)
            && string.Equals(p.Address, redirectUri, StringComparison.Ordinal));
}
