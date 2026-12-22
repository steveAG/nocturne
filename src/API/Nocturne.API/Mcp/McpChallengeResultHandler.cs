using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Policy;
using Nocturne.API.Authorization;

namespace Nocturne.API.Mcp;

/// <summary>
/// Answers a refused request to the MCP endpoint as the MCP authorization specification requires:
/// a <c>WWW-Authenticate</c> header that names the protected resource metadata
/// (<see cref="McpResource.MetadataPath"/>) and the scopes the tools need, so a client can discover
/// the authorization server and start the sign-in. Any other refusal is left to the handler it wraps.
/// </summary>
internal sealed class McpChallengeResultHandler(NightscoutV3ChallengeResultHandler inner)
    : IAuthorizationMiddlewareResultHandler
{
    public Task HandleAsync(
        RequestDelegate next,
        HttpContext context,
        AuthorizationPolicy policy,
        PolicyAuthorizationResult authorizeResult)
    {
        if (authorizeResult.Succeeded
            || context.Response.HasStarted
            || !policy.Requirements.OfType<McpAccessRequirement>().Any())
        {
            return inner.HandleAsync(next, context, policy, authorizeResult);
        }

        var (status, error) = Refusal(McpAccess.Evaluate(context));

        var parameters = new List<string>();
        if (error is not null)
        {
            parameters.Add($"error=\"{error}\"");
        }

        parameters.Add($"resource_metadata=\"{McpResource.MetadataAddress(context)}\"");
        parameters.Add($"scope=\"{string.Join(' ', McpToolRegistry.Scopes)}\"");

        context.Response.StatusCode = status;
        context.Response.Headers.WWWAuthenticate = $"Bearer {string.Join(", ", parameters)}";
        return Task.CompletedTask;
    }

    private static (int Status, string? Error) Refusal(McpAccessDecision decision) => decision switch
    {
        McpAccessDecision.InsufficientScope => (StatusCodes.Status403Forbidden, "insufficient_scope"),
        McpAccessDecision.InvalidToken => (StatusCodes.Status401Unauthorized, "invalid_token"),
        _ => (StatusCodes.Status401Unauthorized, null),
    };
}
