using ModelContextProtocol;

namespace Nocturne.API.Mcp.Tools;

/// <summary>
/// The window a tool reads: <c>to</c> defaults to now, <c>from</c> to a default span before it, and a
/// window longer than the tool's maximum is refused so no call reads without bound.
/// </summary>
internal static class McpTimeRange
{
    public static (DateTimeOffset From, DateTimeOffset To) Resolve(
        DateTimeOffset? from,
        DateTimeOffset? to,
        TimeSpan defaultSpan,
        TimeSpan maxSpan,
        DateTimeOffset now)
    {
        var end = to ?? now;
        var start = from ?? end - defaultSpan;

        if (start >= end)
        {
            throw new McpException("'from' must be earlier than 'to'.");
        }

        if (end - start > maxSpan)
        {
            throw new McpException(
                $"The range may not be longer than {maxSpan.TotalDays:0} days. Ask for a shorter range.");
        }

        return (start.ToUniversalTime(), end.ToUniversalTime());
    }
}
