using System.Text.Json;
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

/// <summary>Paging arguments, page sizes and instants as the tools read them.</summary>
internal static class McpPaging
{
    /// <summary>
    /// The most characters of rows one result carries. claude.ai and Claude Desktop accept about
    /// 150,000 characters of a tool result, so this leaves room for what surrounds the rows.
    /// </summary>
    public const int MaxResultCharacters = 100_000;

    /// <summary>How a tool that takes a range tells the model to read its next page.</summary>
    public const string NextPage = "When hasMore is true, call again with offset set to nextOffset, and from and to set to this result's from and to, so the range does not move.";

    /// <summary>
    /// The leading items of <paramref name="items"/> whose JSON fits <paramref name="budget"/>, and at
    /// least one, so a page always moves forward.
    /// </summary>
    public static List<T> Fit<T>(IEnumerable<T> items, int budget = MaxResultCharacters)
    {
        var fit = new List<T>();
        var size = 0;
        foreach (var item in items)
        {
            size += Size(item) + 1;
            if (fit.Count > 0 && size > budget)
            {
                break;
            }

            fit.Add(item);
        }

        return fit;
    }

    /// <summary>Where the page after this one starts, or null when this one ends the rows.</summary>
    public static int? Next(int offset, int returned, int total) =>
        returned > 0 && offset + returned < total ? offset + returned : null;

    public static int Size<T>(T value) => JsonSerializer.Serialize(value, McpJsonUtilities.DefaultOptions).Length;

    public static void Check(int limit, int maxLimit, int offset)
    {
        if (limit < 1 || limit > maxLimit)
        {
            throw new McpException($"'limit' must be between 1 and {maxLimit}.");
        }

        CheckOffset(offset);
    }

    public static void CheckOffset(int offset)
    {
        if (offset < 0)
        {
            throw new McpException("'offset' may not be negative.");
        }
    }

    public static DateTimeOffset Utc(DateTime timestamp) => new(DateTime.SpecifyKind(timestamp, DateTimeKind.Utc));
}
