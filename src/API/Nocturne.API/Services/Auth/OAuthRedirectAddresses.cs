using Nocturne.API.Helpers;

namespace Nocturne.API.Services.Auth;

/// <summary>
/// Checks the redirect addresses a site's administrator lists. A listed address is compared byte for
/// byte with what a client presents, so what passes here is stored as written, apart from the space
/// around it, and anything that reads as more or other than one web address is refused.
/// </summary>
public static class OAuthRedirectAddresses
{
    public const int MaxCount = 20;

    public const int MaxLength = 2048;

    private const string Scheme = "https://";

    /// <summary>
    /// The addresses to store, trimmed and without repeats, or the reason the first unacceptable
    /// entry was refused.
    /// </summary>
    public static (IReadOnlyList<string> Addresses, string? Problem) Normalize(
        IEnumerable<string?> entries, RedirectUriValidator validator)
    {
        var addresses = new List<string>();
        foreach (var entry in entries)
        {
            var address = entry?.Trim() ?? "";
            if (Problem(address, validator) is { } problem)
                return ([], problem);

            if (!addresses.Contains(address, StringComparer.Ordinal))
                addresses.Add(address);
        }

        return addresses.Count > MaxCount
            ? ([], $"A site can list {MaxCount} addresses at most.")
            : (addresses, null);
    }

    private static string? Problem(string address, RedirectUriValidator validator)
    {
        if (address.Length == 0)
            return "An address must not be blank.";
        if (address.Length > MaxLength)
            return $"An address must not be longer than {MaxLength} characters.";

        var quoted = $"'{LogText.Quote(address)}'";
        if (address.Any(c => char.IsWhiteSpace(c) || char.IsControl(c) || c == '\\'))
            return $"{quoted} must not contain spaces, control characters or backslashes.";
        if (address.Contains('*'))
            return $"{quoted} must be one exact address. Wildcards are not supported.";
        if (address.Contains('#'))
            return $"{quoted} must not contain a fragment (#).";
        if (!address.StartsWith(Scheme, StringComparison.OrdinalIgnoreCase)
            || address.Length == Scheme.Length
            || address[Scheme.Length] is '/' or '?'
            || !validator.IsClaimedHttps(address))
            return $"{quoted} must be a full https address of a public host.";

        var authority = address[Scheme.Length..].Split('/', '?')[0];
        return authority.Contains('@')
            ? $"{quoted} must not contain a user name or password."
            : null;
    }
}
