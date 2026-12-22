namespace Nocturne.Core.Contracts.Auth;

/// <summary>
/// A consent named a resource other than the one the subject's active grant for the client is bound
/// to. A grant keeps the resource it was created for, so the tokens issued under it, refreshes
/// included, always carry the audience and the scope set it was consented to.
/// </summary>
public sealed class GrantResourceConflictException(string? grantResource, string? requestedResource)
    : InvalidOperationException("The client's active grant is bound to another resource.")
{
    /// <summary>The resource the grant is bound to; null for the API.</summary>
    public string? GrantResource { get; } = grantResource;

    /// <summary>The resource the consent named; null for the API.</summary>
    public string? RequestedResource { get; } = requestedResource;
}
