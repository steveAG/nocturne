using Nocturne.API.Multitenancy;

namespace Nocturne.API.Mcp;

/// <summary>
/// Where a site serves its MCP endpoint, and which resource indicators (RFC 8707) an OAuth request
/// may name for it.
/// </summary>
public static class McpResource
{
    /// <summary>The path of the Streamable HTTP endpoint.</summary>
    public const string Path = "/mcp";

    /// <summary>The path of the RFC 9728 protected resource metadata of <see cref="Path"/>.</summary>
    public const string MetadataPath = "/.well-known/oauth-protected-resource" + Path;

    /// <summary>The identifier of the MCP resource of the site <paramref name="context"/> resolved to.</summary>
    public static string Identifier(HttpContext context) => context.PublicSiteOrigin() + Path;

    /// <summary>The address of the protected resource metadata of the site <paramref name="context"/> resolved to.</summary>
    public static string MetadataAddress(HttpContext context) =>
        context.PublicSiteOrigin() + MetadataPath;

    /// <summary>
    /// Whether <paramref name="resource"/>, the <c>resource</c> parameter of an authorization or
    /// token request, is absent or names the site or its MCP endpoint.
    /// </summary>
    /// <remarks>
    /// Access tokens are pinned to the site that issued them and carry one audience, so the resource
    /// only has to name that site. Anything else is a resource this server cannot issue a token for.
    /// </remarks>
    public static bool IsAcceptedIndicator(string? resource, HttpContext context)
    {
        if (string.IsNullOrEmpty(resource))
        {
            return true;
        }

        var origin = context.PublicSiteOrigin();
        return string.Equals(resource, origin, StringComparison.OrdinalIgnoreCase)
            || string.Equals(resource, origin + "/", StringComparison.OrdinalIgnoreCase)
            || string.Equals(resource, origin + Path, StringComparison.OrdinalIgnoreCase);
    }
}
