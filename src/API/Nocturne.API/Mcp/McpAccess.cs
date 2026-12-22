using Microsoft.AspNetCore.Authorization;
using Nocturne.API.Extensions;

namespace Nocturne.API.Mcp;

/// <summary>Why a request may or may not use the MCP endpoint.</summary>
public enum McpAccessDecision
{
    Allowed,

    /// <summary>The request carries no bearer token.</summary>
    NoCredential,

    /// <summary>The bearer token was not accepted: it is expired, revoked, or for another site.</summary>
    InvalidToken,

    /// <summary>The token is valid and covers none of the scopes the tools need.</summary>
    InsufficientScope,
}

/// <summary>
/// Who may use the MCP endpoint: a request whose <c>Authorization</c> bearer token Nocturne accepted
/// and whose scopes cover at least one tool (<see cref="McpToolRegistry"/>).
/// </summary>
/// <remarks>
/// A session cookie is not enough, so a page in a browser that holds one cannot drive the endpoint
/// cross-site. The tenant pin of an access token is enforced where the token is authenticated
/// (<see cref="Middleware.Handlers.OAuthAccessTokenHandler"/>), so a token for another site reads as
/// <see cref="McpAccessDecision.InvalidToken"/> here.
/// </remarks>
public static class McpAccess
{
    public const string PolicyName = "McpAccess";

    public static McpAccessDecision Evaluate(HttpContext context)
    {
        if (string.IsNullOrEmpty(context.Request.GetAuthorizationCredential()))
        {
            return McpAccessDecision.NoCredential;
        }

        if (!context.IsAuthenticated())
        {
            return McpAccessDecision.InvalidToken;
        }

        return McpToolRegistry.AnyPermitted(context.GetGrantedScopes())
            ? McpAccessDecision.Allowed
            : McpAccessDecision.InsufficientScope;
    }
}

/// <summary>Requires <see cref="McpAccessDecision.Allowed"/>.</summary>
public sealed class McpAccessRequirement : IAuthorizationRequirement;

/// <summary>Succeeds <see cref="McpAccessRequirement"/> for a request <see cref="McpAccess.Evaluate"/> allows.</summary>
public sealed class McpAccessHandler(IHttpContextAccessor httpContextAccessor)
    : AuthorizationHandler<McpAccessRequirement>
{
    protected override Task HandleRequirementAsync(
        AuthorizationHandlerContext context,
        McpAccessRequirement requirement)
    {
        if (httpContextAccessor.HttpContext is { } http
            && McpAccess.Evaluate(http) == McpAccessDecision.Allowed)
        {
            context.Succeed(requirement);
        }

        return Task.CompletedTask;
    }
}
