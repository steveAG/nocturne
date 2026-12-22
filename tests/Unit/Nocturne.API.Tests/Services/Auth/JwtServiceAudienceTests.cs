using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Nocturne.API.Services.Auth;
using Nocturne.Core.Contracts.Auth;
using Nocturne.Core.Models.Configuration;
using Xunit;

namespace Nocturne.API.Tests.Services.Auth;

public class JwtServiceAudienceTests
{
    private const string Resource = "https://acme.example.test/mcp";

    private readonly JwtService _jwt = new(
        Options.Create(new JwtOptions
        {
            SecretKey = "audience-test-secret-key-32+characters",
            Issuer = "nocturne",
            Audience = "nocturne-api",
        }),
        NullLogger<JwtService>.Instance,
        TimeProvider.System);

    private string Mint(string? audience) =>
        _jwt.GenerateAccessToken(
            new SubjectInfo { Id = Guid.CreateVersion7(), Name = "Member" },
            [], [], ["glucose.read"], "client", false, Guid.CreateVersion7(), null, false, Guid.CreateVersion7(), audience);

    [Fact]
    public void A_token_for_a_resource_is_refused_unless_the_caller_names_that_resource()
    {
        var token = Mint(Resource);

        _jwt.ValidateAccessToken(token).ErrorCode.Should().Be(JwtValidationError.InvalidAudience);
        _jwt.ValidateAccessToken(token, "https://other.example.test/mcp").ErrorCode.Should().Be(JwtValidationError.InvalidAudience);

        var accepted = _jwt.ValidateAccessToken(token, Resource);
        accepted.IsValid.Should().BeTrue(accepted.Error);
        accepted.Claims!.Audience.Should().Be(Resource);
    }

    [Fact]
    public void A_token_with_no_resource_carries_the_api_audience_and_passes_either_check()
    {
        var token = Mint(null);

        _jwt.ValidateAccessToken(token).Claims!.Audience.Should().Be("nocturne-api");
        _jwt.ValidateAccessToken(token, Resource).IsValid.Should().BeTrue();
    }
}
