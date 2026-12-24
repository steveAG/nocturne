using Nocturne.API.Authorization;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Nocturne.API.Extensions;
using Nocturne.API.Helpers;
using Nocturne.API.Mcp;
using Nocturne.API.Models.OAuth;
using Nocturne.API.Multitenancy;
using Nocturne.API.Services.Auth;
using Nocturne.API.Services.Docs;
using Nocturne.API.Services.Identity;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Authorization;
using OpenApi.Remote.Attributes;

namespace Nocturne.API.Controllers.Authentication;

/// <summary>
/// OAuth 2.0 sign-in for client apps, using the authorization code flow with PKCE or the device grant.
/// Clients are public and use no client secret. A caller can also revoke or introspect tokens, list, update
/// and delete grants, and register new clients.
/// </summary>
/// <remarks>
/// All clients are public (no client secrets); PKCE is mandatory.
///
/// The full authorization-code flow is:
/// <list type="number">
///   <item><description><c>GET /oauth/authorize</c> — initiates the flow; redirects to login if unauthenticated, then to the consent page.</description></item>
///   <item><description><c>POST /oauth/authorize</c> — accepts the consent form result and issues the authorization code.</description></item>
///   <item><description><c>POST /oauth/token</c> with <c>grant_type=authorization_code</c> — exchanges the code for an access token and refresh token.</description></item>
/// </list>
///
/// Device Authorization Grant (RFC 8628) for headless clients:
/// <list type="number">
///   <item><description><c>POST /oauth/device</c> — issues a device code and user code pair.</description></item>
///   <item><description>User visits <c>GET /oauth/device-info?user_code=...</c> on a capable device and calls <c>POST /oauth/device-approve</c>.</description></item>
///   <item><description>Client polls <c>POST /oauth/token</c> with <c>grant_type=urn:ietf:params:oauth:grant-type:device_code</c>.</description></item>
/// </list>
///
/// Additional standards implemented:
/// <list type="bullet">
///   <item><description>RFC 7009 Token Revocation via <c>POST /oauth/revoke</c>.</description></item>
///   <item><description>RFC 7662 Token Introspection via <c>POST /oauth/introspect</c>.</description></item>
///   <item><description>RFC 7591 Dynamic Client Registration via <c>POST /oauth/register</c>.</description></item>
/// </list>
///
/// Scopes are validated via <see cref="Scope.IsValid"/> and normalized via <see cref="Scope.Normalize"/>.
/// </remarks>
/// <seealso cref="IOAuthClientService"/>
/// <seealso cref="IOAuthGrantService"/>
/// <seealso cref="IOAuthTokenService"/>
/// <seealso cref="IOAuthDeviceCodeService"/>
/// <seealso cref="IJwtService"/>
[ApiController]
[Route("api/oauth")]
[System.ComponentModel.DisplayName("OAuth 2.0")]
[Tags("Authentication")]
public class OAuthController : ControllerBase
{
    private readonly IOAuthClientService _clientService;
    private readonly IOAuthGrantService _grantService;
    private readonly IOAuthTokenService _tokenService;
    private readonly IOAuthDeviceCodeService _deviceCodeService;
    private readonly ISubjectService _subjectService;
    private readonly IJwtService _jwtService;
    private readonly IOAuthTokenRevocationCache _revocationCache;
    private readonly IOAuthRedirectPolicy _redirectPolicy;
    private readonly ILogger<OAuthController> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="OAuthController"/> class.
    /// </summary>
    public OAuthController(
        IOAuthClientService clientService,
        IOAuthGrantService grantService,
        IOAuthTokenService tokenService,
        IOAuthDeviceCodeService deviceCodeService,
        ISubjectService subjectService,
        IJwtService jwtService,
        IOAuthTokenRevocationCache revocationCache,
        IOAuthRedirectPolicy redirectPolicy,
        ILogger<OAuthController> logger
    )
    {
        _clientService = clientService;
        _grantService = grantService;
        _tokenService = tokenService;
        _deviceCodeService = deviceCodeService;
        _subjectService = subjectService;
        _jwtService = jwtService;
        _revocationCache = revocationCache;
        _redirectPolicy = redirectPolicy;
        _logger = logger;
    }

    /// <summary>
    /// Authorization endpoint (Authorization Code + PKCE flow).
    /// Redirects to login if not authenticated, then shows consent screen.
    /// </summary>
    /// <param name="client_id">The registered OAuth client identifier.</param>
    /// <param name="redirect_uri">The URI to redirect to after authorization.</param>
    /// <param name="response_type">Must be <c>code</c>.</param>
    /// <param name="scope">Space-separated list of requested scopes.</param>
    /// <param name="state">Optional state value passed back to the redirect URI.</param>
    /// <param name="code_challenge">PKCE code challenge (required).</param>
    /// <param name="code_challenge_method">Must be <c>S256</c>.</param>
    /// <param name="resource">Optional RFC 8707 resource indicator; the site or its MCP endpoint.</param>
    /// <returns>Redirect to the consent page, or directly issues an authorization code if a valid grant already covers all requested scopes.</returns>
    [HttpGet("authorize")]
    [AllowAnonymous]
    [ProducesResponseType(StatusCodes.Status302Found)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult> Authorize(
        [FromQuery] string client_id,
        [FromQuery] string redirect_uri,
        [FromQuery] string response_type,
        [FromQuery] string scope,
        [FromQuery] string? state = null,
        [FromQuery] string? code_challenge = null,
        [FromQuery] string? code_challenge_method = null,
        [FromQuery] string? resource = null
    )
    {
        // Validate response_type
        if (response_type != "code")
        {
            return BadRequest(new OAuthError
            {
                Error = "unsupported_response_type",
                ErrorDescription = "Only 'code' response type is supported.",
            });
        }

        // Validate PKCE is present (mandatory)
        if (string.IsNullOrEmpty(code_challenge) || code_challenge_method != "S256")
        {
            return BadRequest(new OAuthError
            {
                Error = "invalid_request",
                ErrorDescription = "PKCE is required. Provide code_challenge with code_challenge_method=S256.",
            });
        }

        if (!McpResource.IsAcceptedIndicator(resource, HttpContext))
        {
            return BadRequest(InvalidTarget());
        }

        // Validate scopes
        var requestedScopes = scope?.Split(' ', StringSplitOptions.RemoveEmptyEntries) ?? [];
        var invalidScopes = requestedScopes.Where(s => !Scope.IsValid(s)).ToList();
        if (invalidScopes.Count > 0)
        {
            return BadRequest(new OAuthError
            {
                Error = "invalid_scope",
                ErrorDescription = $"Invalid scope(s): {LogText.QuoteList(invalidScopes)}",
            });
        }

        if (requestedScopes.Length == 0)
        {
            return BadRequest(new OAuthError
            {
                Error = "invalid_scope",
                ErrorDescription = "At least one scope must be requested.",
            });
        }

        // A request for this site's MCP endpoint is bound to it and may ask for reads only.
        var audience = McpResource.BoundAudience(resource, HttpContext);
        if (audience is not null)
        {
            requestedScopes = [.. McpResource.ReadScopes(Scope.Normalize(requestedScopes))];
            if (requestedScopes.Length == 0)
            {
                return BadRequest(new OAuthError
                {
                    Error = "invalid_scope",
                    ErrorDescription = "The MCP endpoint is read-only: request at least one read scope.",
                });
            }
        }

        // Look up the registered client; clients must register via DCR before authorize
        var client = await _clientService.GetClientAsync(client_id);
        if (client == null)
        {
            return BadRequest(new OAuthError
            {
                Error = "invalid_client",
                ErrorDescription = "Unknown client_id. Register first via POST /oauth/register.",
            });
        }

        // Validate redirect URI
        if (!await _clientService.ValidateRedirectUriAsync(client_id, redirect_uri))
        {
            return BadRequest(new OAuthError
            {
                Error = "invalid_request",
                ErrorDescription = "Invalid redirect_uri for this client.",
            });
        }

        // Before every redirect below, the sign-in redirect included.
        if (await RefuseRedirectNotAllowedAsync(client, redirect_uri, resource) is { } refusal)
        {
            return refusal;
        }

        // Check if user is authenticated
        // The login page counts a caller with a live session as signed in and sends it straight
        // back here, so an inactive caller is answered as a refused consent rather than sent there.
        if (HttpContext.IsAuthenticated() && await HttpContext.IsCallerInactiveAsync(HttpContext.RequestAborted))
        {
            return RedirectWithError(
                redirect_uri,
                "access_denied",
                "The user denied the authorization request.",
                state
            );
        }

        if (!HttpContext.IsAuthenticated())
        {
            // Redirect to login, preserving the OAuth params to return to after login
            var returnUrl = $"/api/oauth/authorize{Request.QueryString}";
            return Redirect($"/auth/login?returnUrl={Uri.EscapeDataString(returnUrl)}");
        }

        if (!TryGetSubject(out var subjectId, out var subjectError))
        {
            return subjectError;
        }

        // Normalize the requested scopes
        var normalizedScopes = Scope.Normalize(requestedScopes);

        // Check if an active grant exists with sufficient scopes
        var existingGrant = await _grantService.GetActiveGrantAsync(client.Id, subjectId);
        // A grant keeps the resource it was created for, so a consent for another one cannot join it.
        // Refused here rather than after the user approves; the exchange enforces it under the lock.
        if (existingGrant != null && existingGrant.Resource != audience)
        {
            return RedirectWithError(
                redirect_uri,
                "access_denied",
                "This client already holds a grant for another resource. Revoke it before authorizing again.",
                state
            );
        }

        if (existingGrant != null)
        {
            var existingSet = new HashSet<string>(existingGrant.Scopes);
            var allSatisfied = normalizedScopes.All(s => Scope.Satisfies(existingSet, s));

            if (allSatisfied)
            {
                // Silent approval: existing grant covers all requested scopes. Its history limit
                // rides along, since the exchange writes the code's limit back onto the grant.
                var issued = await IssueAuthorizationCode(
                    client.Id,
                    subjectId,
                    normalizedScopes,
                    redirect_uri,
                    code_challenge,
                    state,
                    HttpContext.InheritOwnCredentialHistoryClamp(existingGrant.LimitTo24Hours),
                    audience
                );

                // A consent that declined one of these may have committed since the grant was read.
                // The code is then never sent, and the person is asked.
                if (!await _grantService.HasLostCoverageAsync(client.Id, subjectId, normalizedScopes))
                {
                    return issued;
                }

                existingGrant = await _grantService.GetActiveGrantAsync(client.Id, subjectId);
            }
        }

        // Redirect to consent page, passing existing scopes for the upgrade UI
        var existingScopeString = existingGrant != null
            ? string.Join(" ", existingGrant.Scopes)
            : null;
        var consentUrl = BuildConsentUrl(
            client_id, redirect_uri, string.Join(' ', requestedScopes), state, code_challenge, existingScopeString, audience);
        return Redirect(consentUrl);
    }

    /// <summary>
    /// Consent approval endpoint. Called by the consent page when the user approves.
    /// </summary>
    /// <param name="request">The consent form data including the approved scopes and PKCE code challenge.</param>
    /// <returns>Redirect to the client's <c>redirect_uri</c> with an authorization code, or an error redirect if the user denied access.</returns>
    [HttpPost("authorize")]
    [RequireInteractiveSession]
    [ProducesResponseType(StatusCodes.Status302Found)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult> ApproveConsent([FromForm] ConsentApprovalRequest request)
    {
        if (!TryGetSubject(out var subjectId, out var subjectError))
        {
            return subjectError;
        }

        if (await HttpContext.IsCallerInactiveAsync(HttpContext.RequestAborted))
        {
            return Challenge();
        }

        // Find the client. Resolved before the approval decision is read: every exit from this
        // action that redirects to request.RedirectUri needs the URI proven to belong to the client
        // first, or the endpoint is an open redirect off a first-party origin.
        var client = await _clientService.GetClientAsync(request.ClientId);
        if (client == null)
        {
            return BadRequest(new OAuthError
            {
                Error = "invalid_client",
                ErrorDescription = "Unknown client_id.",
            });
        }

        // Re-validate redirect URI to prevent manipulation between GET and POST
        if (!await _clientService.ValidateRedirectUriAsync(request.ClientId, request.RedirectUri))
        {
            return BadRequest(new OAuthError
            {
                Error = "invalid_request",
                ErrorDescription = "Invalid redirect_uri for this client.",
            });
        }

        if (!McpResource.IsAcceptedIndicator(request.Resource, HttpContext))
        {
            return BadRequest(InvalidTarget());
        }

        if (await RefuseRedirectNotAllowedAsync(client, request.RedirectUri, request.Resource) is { } refusal)
        {
            return refusal;
        }

        // If user denied
        if (!request.Approved)
        {
            return RedirectWithError(
                request.RedirectUri,
                "access_denied",
                "The user denied the authorization request.",
                request.State
            );
        }

        // Validate scopes
        var scopes = request.Scope?.Split(' ', StringSplitOptions.RemoveEmptyEntries) ?? [];
        var normalizedScopes = Scope.Normalize(scopes);

        var audience = McpResource.BoundAudience(request.Resource, HttpContext);
        if (audience is not null)
        {
            normalizedScopes = McpResource.ReadScopes(normalizedScopes);
        }

        if (normalizedScopes.Count == 0)
        {
            return BadRequest(new OAuthError
            {
                Error = "invalid_scope",
                ErrorDescription = "No valid scopes were approved.",
            });
        }

        // The ceiling is the approver's resolved scopes on this tenant, which MemberScopeMiddleware
        // has already narrowed to their membership.
        normalizedScopes = Scope.CapAt(normalizedScopes, HttpContext.GetGrantedScopes());
        if (normalizedScopes.Count == 0)
        {
            return BadRequest(new OAuthError
            {
                Error = "invalid_scope",
                ErrorDescription = "None of the requested scopes are available to this account.",
            });
        }

        var offered = request.OfferedScope?.Split(' ', StringSplitOptions.RemoveEmptyEntries) ?? [];
        if (offered.Length > 0)
        {
            await _grantService.NarrowGrantAsync(
                client.Id, subjectId, offered, scopes, normalizedScopes, audience, HttpContext.RequestAborted);
        }

        // Generate authorization code
        return await IssueAuthorizationCode(
            client.Id,
            subjectId,
            normalizedScopes,
            request.RedirectUri,
            request.CodeChallenge,
            request.State,
            HttpContext.InheritOwnCredentialHistoryClamp(request.LimitTo24Hours),
            audience
        );
    }

    /// <summary>
    /// Token endpoint. Handles authorization code exchange, refresh token rotation,
    /// and device code polling.
    /// </summary>
    /// <param name="request">Form-encoded token request. Supported <c>grant_type</c> values:
    /// <c>authorization_code</c>, <c>refresh_token</c>,
    /// and <c>urn:ietf:params:oauth:grant-type:device_code</c>.</param>
    /// <returns>An <see cref="OAuthTokenResponse"/> on success, or an <see cref="OAuthError"/> on failure.</returns>
    [HttpPost("token")]
    [AllowAnonymous]
    [EnableRateLimiting("oauth-token")]
    [Consumes("application/x-www-form-urlencoded")]
    [ProducesResponseType(typeof(OAuthTokenResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(OAuthError), StatusCodes.Status400BadRequest)]
    public async Task<ActionResult> Token([FromForm] OAuthTokenRequest request)
    {
        _logger.LogInformation(
            "OAuth token request: grant_type={GrantType}, client_id={ClientId}",
            request.GrantType,
            request.ClientId
        );

        if (!McpResource.IsAcceptedIndicator(request.Resource, HttpContext))
        {
            return BadRequest(InvalidTarget());
        }

        OAuthTokenResult result;

        switch (request.GrantType)
        {
            case "authorization_code":
                if (string.IsNullOrEmpty(request.Code) ||
                    string.IsNullOrEmpty(request.CodeVerifier) ||
                    string.IsNullOrEmpty(request.RedirectUri) ||
                    string.IsNullOrEmpty(request.ClientId))
                {
                    return BadRequest(new OAuthError
                    {
                        Error = "invalid_request",
                        ErrorDescription = "Missing required parameters: code, code_verifier, redirect_uri, client_id.",
                    });
                }

                result = await _tokenService.ExchangeAuthorizationCodeAsync(
                    request.Code,
                    request.CodeVerifier,
                    request.RedirectUri,
                    request.ClientId
                );
                break;

            case "refresh_token":
                if (string.IsNullOrEmpty(request.RefreshToken))
                {
                    return BadRequest(new OAuthError
                    {
                        Error = "invalid_request",
                        ErrorDescription = "Missing required parameter: refresh_token.",
                    });
                }

                result = await _tokenService.RefreshAccessTokenAsync(
                    request.RefreshToken,
                    request.ClientId
                );
                break;

            case "urn:ietf:params:oauth:grant-type:device_code":
                if (string.IsNullOrEmpty(request.DeviceCode) ||
                    string.IsNullOrEmpty(request.ClientId))
                {
                    return BadRequest(new OAuthError
                    {
                        Error = "invalid_request",
                        ErrorDescription = "Missing required parameters: device_code, client_id.",
                    });
                }

                result = await _tokenService.ExchangeDeviceCodeAsync(
                    request.DeviceCode,
                    request.ClientId
                );
                break;

            default:
                return BadRequest(new OAuthError
                {
                    Error = "unsupported_grant_type",
                    ErrorDescription = $"Unsupported grant_type: {LogText.Quote(request.GrantType)}",
                });
        }

        if (!result.Success)
        {
            return BadRequest(new OAuthError
            {
                Error = result.Error!,
                ErrorDescription = result.ErrorDescription,
            });
        }

        return Ok(new OAuthTokenResponse
        {
            AccessToken = result.AccessToken!,
            TokenType = "Bearer",
            ExpiresIn = result.ExpiresIn,
            RefreshToken = result.RefreshToken,
            Scope = result.Scope,
        });
    }

    /// <summary>
    /// Device Authorization endpoint (RFC 8628).
    /// Used by headless clients (CLI tools, scripts, IoT devices, pump rigs).
    /// </summary>
    /// <param name="client_id">The registered OAuth client identifier.</param>
    /// <param name="scope">Space-separated list of requested scopes.</param>
    /// <returns>An <see cref="OAuthDeviceAuthorizationResponse"/> containing the device code, user code, and polling interval.</returns>
    [HttpPost("device")]
    [AllowAnonymous]
    [EnableRateLimiting("oauth-device")]
    [Consumes("application/x-www-form-urlencoded")]
    [ProducesResponseType(typeof(OAuthDeviceAuthorizationResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(OAuthError), StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<OAuthDeviceAuthorizationResponse>> DeviceAuthorization(
        [FromForm] string client_id,
        [FromForm] string? scope = null
    )
    {
        var requestedScopes = scope?.Split(' ', StringSplitOptions.RemoveEmptyEntries) ?? [];
        var invalidScopes = requestedScopes.Where(s => !Scope.IsValid(s)).ToList();
        if (invalidScopes.Count > 0)
        {
            return BadRequest(new OAuthError
            {
                Error = "invalid_scope",
                ErrorDescription = $"Invalid scope(s): {LogText.QuoteList(invalidScopes)}",
            });
        }

        if (requestedScopes.Length == 0)
        {
            return BadRequest(new OAuthError
            {
                Error = "invalid_scope",
                ErrorDescription = "At least one scope must be requested.",
            });
        }

        // Validate client
        var deviceClient = await _clientService.GetClientAsync(client_id);
        if (deviceClient == null)
        {
            return BadRequest(new OAuthError
            {
                Error = "invalid_client",
                ErrorDescription = "Unknown client_id. Register first via POST /oauth/register.",
            });
        }

        // Normalize scopes
        var normalizedScopes = Scope.Normalize(requestedScopes);

        // Create device code pair
        var result = await _deviceCodeService.CreateDeviceCodeAsync(client_id, normalizedScopes);

        var verificationUri = $"{HttpContext.PublicSiteOrigin()}/oauth/device";
        var verificationUriComplete = $"{verificationUri}?user_code={Uri.EscapeDataString(result.UserCode)}";

        _logger.LogInformation(
            "Device authorization initiated for client {ClientId}, user_code={UserCode}",
            client_id,
            result.UserCode
        );

        return Ok(new OAuthDeviceAuthorizationResponse
        {
            DeviceCode = result.DeviceCode,
            UserCode = result.UserCode,
            VerificationUri = verificationUri,
            VerificationUriComplete = verificationUriComplete,
            ExpiresIn = result.ExpiresIn,
            Interval = result.Interval,
        });
    }

    /// <summary>
    /// Get device code info for the approval page.
    /// </summary>
    /// <param name="user_code">The user-facing code displayed on the headless device.</param>
    /// <returns>A <see cref="DeviceCodeInfo"/> with the associated client and requested scopes, or <c>404</c> / <c>400</c> if invalid or expired.</returns>
    [HttpGet("device-info")]
    [ProducesResponseType(typeof(DeviceCodeInfo), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<DeviceCodeInfo>> GetDeviceInfo(
        [FromQuery] string user_code
    )
    {
        if (string.IsNullOrEmpty(user_code))
        {
            return BadRequest(new OAuthError
            {
                Error = "invalid_request",
                ErrorDescription = "Missing required parameter: user_code.",
            });
        }

        var info = await _deviceCodeService.GetByUserCodeAsync(user_code);
        if (info == null)
        {
            return NotFound(new OAuthError
            {
                Error = "invalid_request",
                ErrorDescription = "Device code not found.",
            });
        }

        if (info.IsExpired)
        {
            return BadRequest(new OAuthError
            {
                Error = "expired_token",
                ErrorDescription = "Device code has expired. Please request a new one.",
            });
        }

        return Ok(info);
    }

    /// <summary>
    /// Approve or deny a device authorization request.
    /// Called by the device approval page.
    /// </summary>
    /// <param name="request">Contains the <c>user_code</c> and the user's approval decision.</param>
    /// <returns><c>200 OK</c> with <c>approved: true/false</c>, or <c>400</c> if the code is invalid or already processed.</returns>
    [HttpPost("device-approve")]
    [RequireInteractiveSession]
    [RemoteCommand]
    [EnableRateLimiting("oauth-device-approve")]
    [Consumes("application/x-www-form-urlencoded")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult> DeviceApprove(
        [FromForm] DeviceApprovalRequest request
    )
    {
        if (!TryGetSubject(out var subjectId, out var subjectError))
        {
            return subjectError;
        }

        if (await HttpContext.IsCallerInactiveAsync(HttpContext.RequestAborted))
        {
            return Challenge();
        }

        if (string.IsNullOrEmpty(request.UserCode))
        {
            return BadRequest(new OAuthError
            {
                Error = "invalid_request",
                ErrorDescription = "Missing required parameter: user_code.",
            });
        }

        var success = request.Approved
            ? await _deviceCodeService.ApproveDeviceCodeAsync(
                request.UserCode, subjectId, HttpContext.GetGrantedScopes(),
                HttpContext.IsCallerHistoryClamped())
            : await _deviceCodeService.DenyDeviceCodeAsync(request.UserCode);

        if (!success)
        {
            return BadRequest(new OAuthError
            {
                Error = "invalid_request",
                ErrorDescription = "Device code is invalid, expired, or already processed.",
            });
        }

        return Ok(new { approved = request.Approved });
    }

    /// <summary>
    /// Token revocation endpoint (RFC 7009). Per the specification, always returns <c>200 OK</c>
    /// regardless of whether the token was found or already revoked. Requires no authentication.
    /// </summary>
    /// <remarks>
    /// Anonymous, unlike the introspection endpoint below: the response carries nothing about the
    /// token, and a client whose token has already stopped working still needs to be able to
    /// retire it.
    /// </remarks>
    /// <param name="token">The access token or refresh token to revoke.</param>
    /// <param name="token_type_hint">Optional hint: <c>access_token</c> or <c>refresh_token</c>.</param>
    [HttpPost("revoke")]
    [AllowAnonymous]
    [Consumes("application/x-www-form-urlencoded")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<ActionResult> Revoke(
        [FromForm] string token,
        [FromForm] string? token_type_hint = null
    )
    {
        await _tokenService.RevokeTokenAsync(token, token_type_hint, McpResource.Identifier(HttpContext));
        return Ok();
    }

    /// <summary>
    /// Get client info for the consent page.
    /// </summary>
    /// <param name="client_id">The client identifier to look up.</param>
    /// <param name="scope">The space-delimited scopes the client is requesting.</param>
    /// <returns>An <see cref="OAuthClientInfoResponse"/> with the client's display name, whether it is a known first-party client, and what the requested scopes allow it to delete (null when no scope is sent).</returns>
    [HttpGet("client-info")]
    [AllowAnonymous]
    [ProducesResponseType(typeof(OAuthClientInfoResponse), StatusCodes.Status200OK)]
    public async Task<ActionResult<OAuthClientInfoResponse>> GetClientInfo(
        [FromQuery] string client_id,
        [FromQuery] string? scope = null
    )
    {
        var client = await _clientService.GetClientAsync(client_id);
        if (client == null)
        {
            return NotFound(new OAuthError
            {
                Error = "invalid_client",
                ErrorDescription = "Unknown client_id.",
            });
        }

        return Ok(new OAuthClientInfoResponse
        {
            ClientId = client.ClientId,
            DisplayName = client.DisplayName,
            IsKnown = client.IsKnown,
            Homepage = client.ClientUri,
            LogoUri = client.LogoUri,
            DeletionAccess = string.IsNullOrWhiteSpace(scope)
                ? null
                : Scope.DeletionAccess(scope.Split(' ', StringSplitOptions.RemoveEmptyEntries)),
        });
    }

    /// <summary>
    /// Resolves the subject the request is authenticated as.
    /// </summary>
    /// <param name="subjectId">The caller's subject, set only when this returns <c>true</c>.</param>
    /// <param name="error">The response to return in place of the action's own, set only when this returns <c>false</c>.</param>
    /// <remarks>
    /// Authentication and a subject are separate questions: a guest, instance-key or dev-auth
    /// principal is authenticated but carries no subject of its own, and the public share subject is
    /// the reverse — a subject id on an unauthenticated context. Both are refused here.
    /// </remarks>
    private bool TryGetSubject(out Guid subjectId, [NotNullWhen(false)] out ActionResult? error)
    {
        subjectId = default;

        if (!HttpContext.IsAuthenticated())
        {
            error = Unauthorized(new OAuthError
            {
                Error = "access_denied",
                ErrorDescription = "User is not authenticated.",
            });
            return false;
        }

        var authenticatedSubjectId = HttpContext.GetSubjectId();
        if (authenticatedSubjectId == null)
        {
            error = Unauthorized(new OAuthError
            {
                Error = "access_denied",
                ErrorDescription = "Could not determine authenticated user.",
            });
            return false;
        }

        subjectId = authenticatedSubjectId.Value;
        error = null;
        return true;
    }

    private async Task<ActionResult> IssueAuthorizationCode(
        Guid clientEntityId,
        Guid subjectId,
        IReadOnlySet<string> scopes,
        string redirectUri,
        string codeChallenge,
        string? state,
        bool limitTo24Hours = false,
        string? resource = null
    )
    {
        var code = await _tokenService.GenerateAuthorizationCodeAsync(
            clientEntityId,
            subjectId,
            scopes,
            redirectUri,
            codeChallenge,
            limitTo24Hours,
            resource
        );

        var separator = redirectUri.Contains('?') ? '&' : '?';
        var redirectUrl = $"{redirectUri}{separator}code={Uri.EscapeDataString(code)}";

        if (!string.IsNullOrEmpty(state))
        {
            redirectUrl += $"&state={Uri.EscapeDataString(state)}";
        }

        redirectUrl += IssuerParameter();

        return Redirect(redirectUrl);
    }

    /// <summary>
    /// The RFC 9207 <c>iss</c> parameter of an authorization response: the issuer the discovery
    /// documents name, so a client that talks to more than one server can tell whose response it holds.
    /// </summary>
    private string IssuerParameter() => $"&iss={Uri.EscapeDataString(HttpContext.PublicSiteOrigin())}";

    private static OAuthError InvalidTarget() => new()
    {
        Error = "invalid_target",
        ErrorDescription = "The resource is not one this server issues tokens for.",
    };

    /// <summary>
    /// The answer to a redirect address the site does not allow, or null when it is allowed. Such an
    /// address is never redirected to, with an error or otherwise.
    /// </summary>
    private async Task<ActionResult?> RefuseRedirectNotAllowedAsync(
        OAuthClientInfo client, string redirectUri, string? resource)
    {
        var allowed = await _redirectPolicy.AllowsAsync(
            client,
            redirectUri,
            McpResource.BoundAudience(resource, HttpContext) is not null,
            HttpContext.PublicSiteOrigin(),
            HttpContext.RequestAborted);
        if (allowed)
        {
            return null;
        }

        _logger.LogWarning(
            "Refused a redirect address the site does not allow: client {ClientId}, {RedirectUri}",
            LogText.Sanitize(client.ClientId),
            LogText.Sanitize(redirectUri));
        return BadRequest(new OAuthError
        {
            Error = "invalid_request",
            ErrorDescription =
                // Capped further out than other quoted values: an administrator copies it from here.
                $"The redirect address '{LogText.Sanitize(redirectUri)}' is not allowed on this site. "
                + "An administrator can allow it in the site's settings.",
        });
    }

    /// <summary>
    /// Redirects to the client's registered <paramref name="redirectUri"/> with an OAuth error.
    /// Performs no validation of its own: callers must have already proven the URI is registered to
    /// the client (<see cref="IOAuthClientService.ValidateRedirectUriAsync"/>), otherwise this
    /// redirects wherever the request asked.
    /// </summary>
    private ActionResult RedirectWithError(
        string redirectUri,
        string error,
        string errorDescription,
        string? state
    )
    {
        var separator = redirectUri.Contains('?') ? '&' : '?';
        var redirectUrl = $"{redirectUri}{separator}error={Uri.EscapeDataString(error)}&error_description={Uri.EscapeDataString(errorDescription)}";

        if (!string.IsNullOrEmpty(state))
        {
            redirectUrl += $"&state={Uri.EscapeDataString(state)}";
        }

        redirectUrl += IssuerParameter();

        return Redirect(redirectUrl);
    }

    private static string BuildConsentUrl(
        string clientId,
        string redirectUri,
        string scope,
        string? state,
        string codeChallenge,
        string? existingScopes = null,
        string? resource = null
    )
    {
        var qs = $"client_id={Uri.EscapeDataString(clientId)}" +
                 $"&redirect_uri={Uri.EscapeDataString(redirectUri)}" +
                 $"&scope={Uri.EscapeDataString(scope)}" +
                 $"&code_challenge={Uri.EscapeDataString(codeChallenge)}";

        if (!string.IsNullOrEmpty(state))
        {
            qs += $"&state={Uri.EscapeDataString(state)}";
        }

        if (!string.IsNullOrEmpty(existingScopes))
        {
            qs += $"&existing_scopes={Uri.EscapeDataString(existingScopes)}";
        }

        if (!string.IsNullOrEmpty(resource))
        {
            qs += $"&resource={Uri.EscapeDataString(resource)}";
        }

        return $"/oauth/consent?{qs}";
    }

    /// <inheritdoc cref="IOAuthGrantService.GetOwnAppGrantsAsync"/>
    /// <returns>An <see cref="OAuthGrantListResponse"/> of the caller's live App grants.</returns>
    [HttpGet("grants")]
    [RequireInteractiveSession]
    [ProducesResponseType(typeof(OAuthGrantListResponse), StatusCodes.Status200OK)]
    public async Task<ActionResult<OAuthGrantListResponse>> GetGrants()
    {
        if (!TryGetSubject(out var subjectId, out var subjectError))
        {
            return subjectError;
        }

        var grants = await _grantService.GetOwnAppGrantsAsync(subjectId);
        var dtos = grants.Select(MapToDto).ToList();

        return Ok(new OAuthGrantListResponse { Grants = dtos });
    }

    /// <inheritdoc cref="IOAuthGrantService.RevokeOwnAppGrantAsync"/>
    /// <param name="grantId">The ID of the grant to revoke.</param>
    /// <returns><c>204 No Content</c> on success, or <c>404 Not Found</c> for any grant the rule does not let the caller revoke.</returns>
    [HttpDelete("grants/{grantId}")]
    [RequireInteractiveSession]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult> DeleteGrant(Guid grantId)
    {
        if (!TryGetSubject(out var subjectId, out var subjectError))
        {
            return subjectError;
        }

        if (await _grantService.RevokeOwnAppGrantAsync(grantId, subjectId) is null)
        {
            return NotFound(new OAuthError
            {
                Error = "not_found",
                ErrorDescription = "Grant not found.",
            });
        }

        return NoContent();
    }

    /// <inheritdoc cref="IOAuthGrantService.UpdateOwnAppGrantAsync"/>
    /// <param name="grantId">The ID of the grant to update.</param>
    /// <param name="request">Partial update request containing the new label and/or scopes.</param>
    /// <returns>The updated <see cref="OAuthGrantDto"/>, or <c>404</c> for any grant the rule does not let the caller edit, or <c>400</c> if the scopes are invalid.</returns>
    [HttpPatch("grants/{grantId}")]
    [RequireInteractiveSession]
    [Consumes("application/json")]
    [ProducesResponseType(typeof(OAuthGrantDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(OAuthError), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<OAuthGrantDto>> UpdateGrant(
        Guid grantId,
        [FromBody] UpdateGrantRequest request
    )
    {
        if (!TryGetSubject(out var subjectId, out var subjectError))
        {
            return subjectError;
        }

        if (await HttpContext.IsCallerInactiveAsync(HttpContext.RequestAborted))
        {
            return Challenge();
        }

        try
        {
            var updated = await _grantService.UpdateOwnAppGrantAsync(
                grantId,
                subjectId,
                HttpContext.GetGrantedScopes(),
                request.Label,
                request.Scopes
            );

            if (updated == null)
            {
                return NotFound(new OAuthError
                {
                    Error = "not_found",
                    ErrorDescription = "Grant not found.",
                });
            }

            return Ok(MapToDto(updated));
        }
        catch (InputRefusedException ex)
        {
            _logger.LogWarning(ex, "Refused a change to the scopes of grant {GrantId}", grantId);
            return BadRequest(new OAuthError
            {
                Error = "invalid_scope",
                ErrorDescription = "A scope is not valid for this grant, or the grant has none.",
            });
        }
        catch (GrantCeilingViolationException ex)
        {
            return BadRequest(new OAuthError
            {
                Error = "invalid_scope",
                ErrorDescription = ex.Violation.Description,
            });
        }
    }

    /// <summary>
    /// Token introspection endpoint (RFC 7662).
    /// Returns metadata about a token including its active status, scopes, and subject.
    /// Per RFC 7662, an authenticated caller always gets 200 OK; invalid tokens get <c>active=false</c>.
    /// A request with no identity is refused. A token issued to another subject reads as inactive.
    /// </summary>
    /// <remarks>
    /// RFC 7662 section 2.1 requires the endpoint to authenticate its caller. Every client here is
    /// public (no client secrets), so the caller authenticates as a subject the same way the other
    /// credential-bearing endpoints on this controller do, and a request with no identity is
    /// refused rather than answered.
    /// <para>
    /// The response is bounded by that identity: a token issued to another subject reads as
    /// inactive, so the endpoint resolves only tokens the caller already holds an identity for.
    /// </para>
    /// </remarks>
    /// <param name="token">The token to introspect (access token or refresh token).</param>
    /// <param name="token_type_hint">Optional hint: <c>access_token</c> or <c>refresh_token</c>.</param>
    /// <returns>A <see cref="TokenIntrospectionResponse"/> with <c>active=false</c> for invalid, expired, or revoked tokens.</returns>
    [HttpPost("introspect")]
    [EnableRateLimiting("oauth-token")]
    [Consumes("application/x-www-form-urlencoded")]
    [ProducesResponseType(typeof(TokenIntrospectionResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(OAuthError), StatusCodes.Status401Unauthorized)]
    public async Task<ActionResult<TokenIntrospectionResponse>> Introspect(
        [FromForm] string token,
        [FromForm] string? token_type_hint = null)
    {
        if (!TryGetSubject(out var callerSubjectId, out var subjectError))
        {
            return subjectError;
        }

        if (string.IsNullOrEmpty(token))
        {
            return Ok(new TokenIntrospectionResponse { Active = false });
        }

        // Deliberately looser than TokenFormat.IsJwt: introspection reports on whatever it is
        // handed, so a malformed JWT is answered here rather than looked up as an opaque token.
        if (token.Contains('.'))
        {
            var validation = _jwtService.ValidateAccessToken(token);
            if (validation.IsValid && validation.Claims != null)
            {
                var claims = validation.Claims;

                // Check revocation cache
                if (!string.IsNullOrEmpty(claims.JwtId) &&
                    await _revocationCache.IsRevokedAsync(claims.JwtId))
                {
                    return Ok(new TokenIntrospectionResponse { Active = false });
                }

                // A revoked or expired grant takes its outstanding access tokens with it
                if (claims is { GrantId: not null, TenantId: not null } &&
                    !await _grantService.IsGrantLiveAsync(claims.GrantId.Value, claims.TenantId.Value))
                {
                    return Ok(new TokenIntrospectionResponse { Active = false });
                }

                // A token belonging to someone else is reported as inactive rather than resolved
                // to its subject and scopes. Subjects are global across tenants, so a tenant-pinned
                // token is bound to the caller's tenant too — the same subject in tenant A cannot
                // resolve its tenant-B token here. A non-pinned token (legacy session JWT, no
                // TenantId claim) carries no such restriction and is matched on subject alone.
                var callerTenantId = HttpContext.GetAuthContext()?.TenantId;
                if (claims.SubjectId != callerSubjectId
                    || (claims.TenantId.HasValue && claims.TenantId != callerTenantId))
                {
                    return Ok(new TokenIntrospectionResponse { Active = false });
                }

                return Ok(new TokenIntrospectionResponse
                {
                    Active = true,
                    Scope = claims.Scopes.Count > 0 ? string.Join(" ", claims.Scopes) : null,
                    ClientId = claims.ClientId,
                    Sub = claims.SubjectId.ToString(),
                    Exp = claims.ExpiresAt.ToUnixTimeSeconds(),
                    Iat = claims.IssuedAt.ToUnixTimeSeconds(),
                    Jti = claims.JwtId,
                    TokenType = "Bearer",
                });
            }
        }

        // Non-JWT tokens (e.g. refresh tokens) are not introspectable in this implementation.
        return Ok(new TokenIntrospectionResponse { Active = false });
    }

    /// <summary>
    /// RFC 7591 Dynamic Client Registration. Allows third-party native apps
    /// (Trio, xDrip+, Loop, AAPS) to obtain a tenant-scoped <c>client_id</c> without
    /// any out-of-band registration step. Every call issues a new client; see
    /// <see cref="OAuthClientService.RegisterClientAsync"/>.
    /// </summary>
    /// <param name="request">The client registration metadata including redirect URIs, scopes, and optional software ID.</param>
    /// <param name="redirectUriValidator">Injected validator that enforces RFC 8252 redirect URI policies.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A <see cref="ClientRegistrationResponse"/> with the issued <c>client_id</c>.</returns>
    [HttpPost("register")]
    [AllowAnonymous]
    [EnableRateLimiting("oauth-register")]
    [ProducesResponseType(typeof(ClientRegistrationResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(OAuthError), StatusCodes.Status400BadRequest)]
    public async Task<ActionResult> Register(
        [FromBody] ClientRegistrationRequest request,
        [FromServices] RedirectUriValidator redirectUriValidator,
        CancellationToken ct)
    {
        if (request is null)
        {
            return BadRequest(new OAuthError
            {
                Error = "invalid_client_metadata",
                ErrorDescription = "Request body is required.",
            });
        }

        if (request.SoftwareId == ScalarAuthProvider.ScalarSoftwareId)
        {
            return BadRequest(new OAuthError
            {
                Error = "invalid_client_metadata",
                ErrorDescription = "This software_id is reserved.",
            });
        }

        // redirect_uris is only needed for the authorization-code flow. Device-flow
        // (RFC 8628) and refresh-only clients register without any; a client with no
        // registered redirect URI simply cannot use the authorization-code flow, which
        // ValidateRedirectUriAsync already fails closed on. When present, every URI must
        // pass RFC 8252 validation.
        if (request.RedirectUris is { Count: > 0 })
        {
            var invalidUris = request.RedirectUris
                .Where(u => !redirectUriValidator.IsValidForRegistration(u))
                .ToList();
            if (invalidUris.Count > 0)
            {
                return BadRequest(new OAuthError
                {
                    Error = "invalid_redirect_uri",
                    ErrorDescription =
                        $"The following redirect_uris are not allowed: {LogText.QuoteList(invalidUris)}.",
                });
            }
        }

        // Strict scope validation against the canonical registry
        var unknownScopes = RegistrationScopeValidator.ValidateScopes(request.Scope);
        if (unknownScopes is not null)
        {
            return BadRequest(new OAuthError
            {
                Error = "invalid_client_metadata",
                ErrorDescription =
                    $"Unknown scopes: {LogText.QuoteList(unknownScopes)}.",
            });
        }

        var createdFromIp = HttpContext.GetClientAddress();

        var client = await _clientService.RegisterClientAsync(
            request.SoftwareId,
            request.ClientName,
            request.ClientUri,
            request.LogoUri,
            request.RedirectUris,
            request.Scope,
            createdFromIp,
            ct);

        var response = new ClientRegistrationResponse
        {
            ClientId = client.ClientId,
            ClientIdIssuedAt = new DateTimeOffset(DateTime.UtcNow).ToUnixTimeSeconds(),
            ClientName = client.DisplayName,
            RedirectUris = client.RedirectUris,
            Scope = request.Scope,
            SoftwareId = client.SoftwareId,
        };

        return Ok(response);
    }

    private static OAuthGrantDto MapToDto(OAuthGrantInfo info) => new()
    {
        Id = info.Id,
        GrantType = info.GrantType,
        ClientId = info.ClientId,
        ClientDisplayName = info.ClientDisplayName,
        ClientIdentity = info.ClientIdentity,
        Scopes = Scope.ForDisplay(info.Scopes, info.GrantType),
        Label = info.Label,
        CreatedAt = info.CreatedAt,
        LastUsedAt = info.LastUsedAt,
        LastUsedUserAgent = info.LastUsedUserAgent,
    };
}
