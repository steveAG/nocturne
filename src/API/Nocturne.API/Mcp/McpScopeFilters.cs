using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Nocturne.API.Extensions;

namespace Nocturne.API.Mcp;

/// <summary>
/// Limits <c>tools/list</c> and <c>tools/call</c> to the tools the request's token covers, as
/// <see cref="McpToolRegistry"/> says, and audits the calls it lets through (<see cref="McpReadAudit"/>).
/// </summary>
public static class McpScopeFilters
{
    /// <summary>Adds the filters to <paramref name="filters"/>.</summary>
    public static IMcpRequestFilterBuilder AddToolScopeFilters(this IMcpRequestFilterBuilder filters)
    {
        filters.AddListToolsFilter(next => async (context, cancellationToken) =>
        {
            var result = await next(context, cancellationToken);
            var granted = GrantedScopes(context.Services);
            result.Tools = result.Tools
                .Where(tool => McpToolRegistry.IsPermitted(tool.Name, granted))
                .ToList();
            return result;
        });

        filters.AddCallToolFilter(next => async (context, cancellationToken) =>
        {
            var tool = context.Params?.Name ?? string.Empty;
            if (!McpToolRegistry.IsPermitted(tool, GrantedScopes(context.Services)))
            {
                throw new McpProtocolException(
                    $"Unknown tool: '{tool}'.",
                    McpErrorCode.InvalidParams);
            }

            return await McpReadAudit.RunAsync(context, next, cancellationToken);
        });

        return filters;
    }

    private static IReadOnlySet<string> GrantedScopes(IServiceProvider? services) =>
        services?.GetService<IHttpContextAccessor>()?.HttpContext?.GetGrantedScopes()
        ?? new HashSet<string>();
}
