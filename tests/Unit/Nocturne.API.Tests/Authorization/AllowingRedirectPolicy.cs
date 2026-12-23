using Moq;
using Nocturne.API.Services.Auth;
using Nocturne.Core.Models.Authorization;

namespace Nocturne.API.Tests.Authorization;

/// <summary>A site that allows every redirect address, for tests of the rest of the authorization endpoint.</summary>
internal static class AllowingRedirectPolicy
{
    public static IOAuthRedirectPolicy Instance { get; } = Mock.Of<IOAuthRedirectPolicy>(p =>
        p.AllowsAsync(
            It.IsAny<OAuthClientInfo>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<string>(),
            It.IsAny<CancellationToken>()) == Task.FromResult(true));
}
