using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Nocturne.API.Extensions;

namespace Nocturne.API.Mcp;

/// <summary>
/// Limits <c>tools/list</c> and <c>tools/call</c> to the tools the request's token covers, as
/// <see cref="McpToolRegistry"/> says, refuses a dataset the token's scopes do not open
/// (<see cref="McpDatasets"/>), and audits the calls it lets through (<see cref="McpReadAudit"/>).
/// </summary>
public static class McpScopeFilters
{
    /// <summary>Adds the filters to <paramref name="filters"/>.</summary>
    public static IMcpRequestFilterBuilder AddToolScopeFilters(this IMcpRequestFilterBuilder filters)
    {
        filters.AddListToolsFilter(next => async (context, cancellationToken) =>
        {
            var result = await next(context, cancellationToken);
            var registry = context.Services!.GetRequiredService<McpToolRegistry>();
            var granted = GrantedScopes(context.Services);
            result.Tools = result.Tools
                .Where(tool => registry.IsPermitted(tool.Name, granted))
                .ToList();
            return result;
        });

        filters.AddCallToolFilter(next => async (context, cancellationToken) =>
        {
            var tool = context.Params?.Name ?? string.Empty;
            var granted = GrantedScopes(context.Services);
            if (!context.Services!.GetRequiredService<McpToolRegistry>().IsPermitted(tool, granted))
            {
                throw new McpProtocolException(
                    $"Unknown tool: '{tool}'.",
                    McpErrorCode.InvalidParams);
            }

            if (RefusedDataset(context, tool, granted) is { } refusal)
            {
                return new CallToolResult { IsError = true, Content = [new TextContentBlock { Text = refusal }] };
            }

            return await McpReadAudit.RunAsync(context, next, cancellationToken);
        });

        return filters;
    }

    /// <summary>
    /// Why a dataset tool's <c>dataset</c> argument is refused, or null. It is checked here so that a
    /// refusal reads nothing and, like a refused tool, leaves no audit row.
    /// </summary>
    private static string? RefusedDataset(
        RequestContext<CallToolRequestParams> context,
        string tool,
        IReadOnlySet<string> granted)
    {
        if (tool is not (McpToolRegistry.ListDatasets or McpToolRegistry.QueryDataset)
            || context.Params?.Arguments?.TryGetValue("dataset", out var name) != true
            || name.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        var dataset = context.Services!.GetRequiredService<McpDatasets>().Find(name.GetString());
        return dataset is null || McpDatasets.IsPermitted(dataset, granted) ? null : McpDatasets.Refusal(dataset, granted);
    }

    private static IReadOnlySet<string> GrantedScopes(IServiceProvider? services) =>
        services?.GetService<IHttpContextAccessor>()?.HttpContext?.GetGrantedScopes()
        ?? new HashSet<string>();
}
