using System.Text.Json;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Nocturne.API.Extensions;
using Nocturne.API.Filters;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Infrastructure.Data.Entities;

namespace Nocturne.API.Mcp;

/// <summary>
/// Writes one <c>read_access_log</c> row for a tool call when the tenant audits reads, as
/// <see cref="ReadAccessAuditFilter"/> does for a V4 read.
/// </summary>
/// <remarks>
/// A call the token's scopes do not cover never gets here, so a refusal leaves no row. A call that
/// returns an error result or throws is recorded as 500, and an exception is rethrown for the SDK to
/// answer. A failure to read the audit setting or to queue the row is logged and the call goes on.
/// </remarks>
internal static class McpReadAudit
{
    /// <summary>The longest argument JSON a row keeps; the largest values give way to <see cref="Filtered"/> first.</summary>
    internal const int MaxArgumentsLength = 8192;

    /// <summary>What replaces an argument value that would not fit.</summary>
    internal const string Filtered = "[filtered]";

    /// <summary>Runs <paramref name="next"/> and records the call.</summary>
    internal static async ValueTask<CallToolResult> RunAsync(
        RequestContext<CallToolRequestParams> context,
        McpRequestHandler<CallToolRequestParams, CallToolResult> next,
        CancellationToken cancellationToken)
    {
        var audit = await BeginAsync(context);

        CallToolResult result;
        try
        {
            result = await next(context, cancellationToken);
        }
        catch
        {
            audit?.Invoke(StatusCodes.Status500InternalServerError);
            throw;
        }

        audit?.Invoke(result.IsError == true ? StatusCodes.Status500InternalServerError : StatusCodes.Status200OK);
        return result;
    }

    /// <summary>
    /// Reads the tenant's audit setting and returns what writes the row once the status is known, or
    /// null when reads are not audited or the setting could not be read.
    /// </summary>
    private static async ValueTask<Action<int>?> BeginAsync(RequestContext<CallToolRequestParams> context)
    {
        var services = context.Services;
        var logger = services?.GetService<ILoggerFactory>()?.CreateLogger(typeof(McpReadAudit));
        try
        {
            var httpContext = services?.GetService<IHttpContextAccessor>()?.HttpContext;
            if (httpContext?.GetTenantContext() is not { } tenant)
                return null;

            var config = await services!.GetRequiredService<ITenantAuditConfigCache>().GetConfigAsync(tenant.TenantId);
            if (!config.ReadAuditEnabled)
                return null;

            var tool = context.Params?.Name ?? string.Empty;
            var auditContext = services!.GetRequiredService<IAuditContext>();
            var arguments = DeclaredArguments(context.MatchedPrimitive, context.Params?.Arguments);
            var userAgent = httpContext.Request.Headers.UserAgent.ToString();
            var writer = services!.GetRequiredService<ReadAccessLogWriter>();
            var fingerprint = httpContext.GetAuthContext()?.CredentialFingerprint;

            return status =>
            {
                try
                {
                    writer.Enqueue(new ReadAccessLogEntity
                    {
                        Id = Guid.CreateVersion7(),
                        TenantId = tenant.TenantId,
                        ActorSubjectId = auditContext.SubjectId,
                        ActorName = auditContext.SubjectName,
                        AuthType = auditContext.AuthType,
                        TokenId = auditContext.TokenId,
                        CredentialFingerprint = fingerprint,
                        IpAddress = auditContext.IpAddress,
                        UserAgent = string.IsNullOrEmpty(userAgent) ? null : userAgent,
                        Endpoint = $"CALL {McpResource.Path} {tool}",
                        EntityType = tool,
                        QueryParametersJson = arguments,
                        TraceId = auditContext.TraceId,
                        StatusCode = status,
                        CreatedAt = DateTime.UtcNow,
                    });
                }
                catch (Exception ex)
                {
                    logger?.LogWarning(ex, "Failed to queue the MCP read access audit log entry");
                }
            };
        }
        catch (Exception ex)
        {
            logger?.LogWarning(ex, "Failed to prepare the MCP read access audit log entry");
            return null;
        }
    }

    /// <summary>
    /// The arguments the tool declares, as JSON of at most <see cref="MaxArgumentsLength"/> characters,
    /// or null when the call passed none. An argument the tool does not declare is left out.
    /// </summary>
    internal static string? DeclaredArguments(
        IMcpServerPrimitive? primitive,
        IDictionary<string, JsonElement>? arguments)
    {
        if (arguments is null || primitive is not McpServerTool { ProtocolTool.InputSchema: { } schema })
            return null;

        var declared = schema.TryGetProperty("properties", out var properties)
            && properties.ValueKind == JsonValueKind.Object
                ? properties.EnumerateObject().Select(p => p.Name).ToHashSet(StringComparer.Ordinal)
                : [];

        var values = arguments
            .Where(a => declared.Contains(a.Key))
            .ToDictionary(
                a => a.Key,
                a => a.Value.ValueKind == JsonValueKind.String ? a.Value.GetString() ?? string.Empty : a.Value.GetRawText());
        if (values.Count == 0)
            return null;

        return Fit(values);
    }

    /// <summary>Serializes <paramref name="values"/>, filtering the largest value until the JSON fits.</summary>
    internal static string Fit(Dictionary<string, string> values)
    {
        var json = JsonSerializer.Serialize(values);
        while (json.Length > MaxArgumentsLength)
        {
            var largest = values
                .Where(v => v.Value != Filtered)
                .OrderByDescending(v => v.Value.Length)
                .Select(v => v.Key)
                .FirstOrDefault();
            if (largest is null)
                return "{}";

            values[largest] = Filtered;
            json = JsonSerializer.Serialize(values);
        }

        return json;
    }
}
