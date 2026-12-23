using System.Threading.RateLimiting;
using ModelContextProtocol;
using Nocturne.API.RateLimiting;

namespace Nocturne.API.Mcp;

/// <summary>A tool that runs a report takes one of the tenant's places for report runs.</summary>
internal static class McpReportRuns
{
    public static async Task<RateLimitLease> EnterAsync(
        this CustomReportRunLimiter runs, IHttpContextAccessor httpContext, CancellationToken cancellationToken)
    {
        var lease = await runs.AcquireAsync(httpContext.HttpContext!, cancellationToken);
        if (lease.IsAcquired)
        {
            return lease;
        }

        lease.Dispose();
        throw new McpException("Too many reports are already running for this site. Try again shortly.");
    }
}
