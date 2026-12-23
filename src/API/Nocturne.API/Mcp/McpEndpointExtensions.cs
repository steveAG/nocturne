using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Authorization;
using ModelContextProtocol.AspNetCore;
using Nocturne.API.Extensions;
using Nocturne.API.Multitenancy;

namespace Nocturne.API.Mcp;

/// <summary>
/// The RFC 9728 protected resource metadata of the MCP endpoint.
/// </summary>
/// <param name="Resource">The identifier of the endpoint: <see cref="McpResource.Identifier"/>.</param>
/// <param name="AuthorizationServers">The site itself, whose discovery document names the sign-in endpoints.</param>
/// <param name="ScopesSupported">The scopes the tools need (<see cref="McpToolRegistry.Scopes"/>).</param>
/// <param name="BearerMethodsSupported">How a token is sent: in the <c>Authorization</c> header only.</param>
public sealed record McpProtectedResourceMetadata(
    [property: JsonPropertyName("resource")] string Resource,
    [property: JsonPropertyName("authorization_servers")] IReadOnlyList<string> AuthorizationServers,
    [property: JsonPropertyName("scopes_supported")] IReadOnlyList<string> ScopesSupported,
    [property: JsonPropertyName("bearer_methods_supported")] IReadOnlyList<string> BearerMethodsSupported);

/// <summary>Registers and maps the read-only MCP endpoint.</summary>
public static class McpEndpointExtensions
{
    /// <summary>
    /// Adds the MCP server over the stateless Streamable HTTP transport, with the tools of
    /// <see cref="McpToolRegistry"/> and <see cref="McpScopeFilters"/> in front of them.
    /// </summary>
    public static IServiceCollection AddNocturneMcp(this IServiceCollection services)
    {
        services.AddSingleton<McpDatasets>();
        services.AddSingleton<McpToolRegistry>();
        services
            .AddMcpServer(options =>
            {
                options.ServerInfo = new() { Name = "Nocturne", Version = "1.0.0" };
            })
            .WithHttpTransport(options => options.SessionMode = HttpServerSessionMode.Stateless)
            .WithRequestFilters(filters => filters.AddToolScopeFilters())
            .WithToolsFromAssembly(typeof(McpToolRegistry).Assembly);

        return services;
    }

    /// <summary>
    /// Maps <see cref="McpResource.Path"/> behind <see cref="McpAccess.PolicyName"/> and serves the
    /// protected resource metadata that a refused request points to.
    /// </summary>
    public static IEndpointRouteBuilder MapNocturneMcp(this IEndpointRouteBuilder endpoints)
    {
        endpoints
            .MapMcp(McpResource.Path)
            .RequireRateLimiting(ServiceRegistrationExtensions.McpRateLimitPolicy)
            .RequireAuthorization(McpAccess.PolicyName)
            .ExcludeFromDescription();

        // The transport maps POST only; without this a client that probes with another method gets
        // no challenge to discover the sign-in from. A CORS preflight is answered before routing.
        endpoints
            .MapMethods(McpResource.Path, ["GET", "HEAD", "OPTIONS", "DELETE"], (HttpContext context) =>
            {
                context.Response.Headers.Allow = HttpMethods.Post;
                return Results.StatusCode(StatusCodes.Status405MethodNotAllowed);
            })
            .RequireRateLimiting(ServiceRegistrationExtensions.McpRateLimitPolicy)
            .RequireAuthorization(McpAccess.PolicyName)
            .ExcludeFromDescription();

        static IResult Metadata(HttpContext context) =>
            Results.Json(new McpProtectedResourceMetadata(
                McpResource.Identifier(context),
                [context.PublicSiteOrigin()],
                context.RequestServices.GetRequiredService<McpToolRegistry>().Scopes,
                ["header"]));

        foreach (var path in new[] { McpResource.MetadataPath, "/.well-known/oauth-protected-resource" })
        {
            endpoints.MapGet(path, Metadata).AllowAnonymous().ExcludeFromDescription();
        }

        return endpoints;
    }
}
