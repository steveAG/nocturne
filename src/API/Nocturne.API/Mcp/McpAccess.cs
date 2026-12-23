using Microsoft.AspNetCore.Authorization;
using Nocturne.API.Extensions;
using Nocturne.Core.Models.Authorization;

namespace Nocturne.API.Mcp;

/// <summary>Why a request may or may not use the MCP endpoint.</summary>
public enum McpAccessDecision
{
    Allowed,

    /// <summary>The request carries no bearer token.</summary>
    NoCredential,

    /// <summary>The bearer token was not accepted: it is expired, revoked, or for another site.</summary>
    InvalidToken,

    /// <summary>
    /// The request authenticated as something other than an OAuth access token addressed to this
    /// site's MCP resource: a session, an API token, a cookie, or an OAuth token issued for the API.
    /// </summary>
    WrongCredential,

    /// <summary>The token is valid and covers none of the scopes the tools need.</summary>
    InsufficientScope,
}

/// <summary>
/// Who may use the MCP endpoint: a request that authenticated as an OAuth access token addressed to
/// this site's MCP resource (<see cref="McpResource.Identifier"/>) and whose scopes cover at least one
/// tool (<see cref="McpToolRegistry"/>).
/// </summary>
/// <remarks>
/// The decision rests on what the request authenticated as, not on whether it sent an
/// <c>Authorization</c> header: a session cookie that arrives with a junk bearer is still a cookie, so
/// a page in a browser that holds one cannot drive the endpoint cross-site. Only a grant bound to this
/// resource is issued such a token (<see cref="McpResource.BoundAudience"/>), and it is read-only. The
/// tenant pin of an access token is enforced where the token is authenticated
/// (<see cref="Middleware.Handlers.OAuthAccessTokenHandler"/>), so a token for another site reads as
/// <see cref="McpAccessDecision.InvalidToken"/> here.
/// </remarks>
public static class McpAccess
{
    public const string PolicyName = "McpAccess";

    public static McpAccessDecision Evaluate(HttpContext context)
    {
        if (!context.IsAuthenticated())
        {
            return string.IsNullOrEmpty(context.Request.GetAuthorizationCredential())
                ? McpAccessDecision.NoCredential
                : McpAccessDecision.InvalidToken;
        }

        if (context.GetAuthContext() is not { AuthType: AuthType.OAuthAccessToken } auth
            || !string.Equals(auth.Audience, McpResource.Identifier(context), StringComparison.Ordinal))
        {
            return McpAccessDecision.WrongCredential;
        }

        return context.RequestServices.GetRequiredService<McpToolRegistry>().AnyPermitted(context.GetGrantedScopes())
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
