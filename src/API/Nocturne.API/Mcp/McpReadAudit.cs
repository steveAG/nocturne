using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Nocturne.API.Extensions;
using Nocturne.API.Reports;
using Nocturne.Core.Contracts.Audit;

namespace Nocturne.API.Mcp;

/// <summary>A tool refused, before reading anything, what the token holds no scope for.</summary>
internal sealed class McpScopeRefusalException(string message) : McpException(message);

/// <summary>
/// Writes one <c>read_access_log</c> row for a tool call when the tenant audits reads, as
/// <see cref="Filters.ReadAccessAuditFilter"/> does for a V4 read.
/// </summary>
/// <remarks>
/// A refusal for lack of a scope leaves no row: a refused tool or dataset never gets here, and a tool
/// refuses the rest with <see cref="McpScopeRefusalException"/>. A call that otherwise returns an error
/// result or throws is recorded as 500, and an exception is rethrown for the SDK to answer. A failure to read the audit setting or to queue the row is logged and the call goes on.
/// </remarks>
internal static class McpReadAudit
{
    internal static async ValueTask<CallToolResult> RunAsync(
        RequestContext<CallToolRequestParams> context,
        McpRequestHandler<CallToolRequestParams, CallToolResult> next,
        CancellationToken cancellationToken)
    {
        CallToolResult result;
        try
        {
            result = await next(context, cancellationToken);
        }
        catch (Exception ex) when (ex is not McpScopeRefusalException)
        {
            await RecordAsync(context, StatusCodes.Status500InternalServerError, cancellationToken);
            throw;
        }

        await RecordAsync(
            context,
            result.IsError == true ? StatusCodes.Status500InternalServerError : StatusCodes.Status200OK,
            cancellationToken);
        return result;
    }

    private static async Task RecordAsync(
        RequestContext<CallToolRequestParams> context,
        int status,
        CancellationToken cancellationToken)
    {
        var services = context.Services;
        try
        {
            var httpContext = services?.GetService<IHttpContextAccessor>()?.HttpContext;
            if (services is null || httpContext is null)
                return;

            var tool = context.Params?.Name ?? string.Empty;
            var arguments = DeclaredArguments(context.MatchedPrimitive, context.Params?.Arguments);
            var audit = services.GetRequiredService<IAuditContext>();
            // A tool that records nothing in the read log is audited under its own name, with no count.
            var readLog = services.GetRequiredService<ReportReadLog>();
            var recorded = readLog.Datasets.Count > 0;
            if (!recorded)
                readLog.Record(tool, 0);

            await ReportReadAudit.WriteAsync(
                services,
                httpContext,
                tool,
                tenantId =>
                {
                    var entry = ReportReadAudit.BuildEntry(
                        tenantId,
                        $"CALL {McpResource.Path} {tool}",
                        arguments,
                        status,
                        readLog,
                        audit,
                        httpContext,
                        DateTime.UtcNow);
                    if (!recorded)
                        entry.RecordCount = null;
                    return entry;
                },
                cancellationToken);
        }
        catch (Exception ex)
        {
            services?.GetService<ILoggerFactory>()?.CreateLogger(typeof(McpReadAudit))
                .LogWarning(ex, "Failed to write the MCP read access audit log entry");
        }
    }

    /// <summary>
    /// The arguments the tool declares, as JSON of at most <see cref="ReportReadAudit.MaxArgumentsLength"/> characters,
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
        while (json.Length > ReportReadAudit.MaxArgumentsLength)
        {
            var largest = values
                .Where(v => v.Value != ReportReadAudit.Filtered)
                .OrderByDescending(v => v.Value.Length)
                .Select(v => v.Key)
                .FirstOrDefault();
            if (largest is null)
                return "{}";

            values[largest] = ReportReadAudit.Filtered;
            json = JsonSerializer.Serialize(values);
        }

        return json;
    }
}
