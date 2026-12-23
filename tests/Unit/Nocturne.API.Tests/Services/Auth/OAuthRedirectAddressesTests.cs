using FluentAssertions;
using Nocturne.API.Services.Auth;
using Xunit;

namespace Nocturne.API.Tests.Services.Auth;

[Trait("Category", "Unit")]
[Trait("Category", "OAuth")]
public class OAuthRedirectAddressesTests
{
    private static (IReadOnlyList<string> Addresses, string? Problem) Normalize(params string?[] entries) =>
        OAuthRedirectAddresses.Normalize(entries, new RedirectUriValidator());

    [Theory]
    [InlineData("https://app.example.com/oauth/callback")]
    [InlineData("https://app.example.com:8443/cb?tenant=a%20b")]
    [InlineData("https://App.Example.com/CB/")]
    [InlineData("https://app.example.com")]
    [InlineData("https://app.example.com/users/@me")]
    public void An_https_address_is_kept_as_written(string address)
    {
        Normalize(address).Should().BeEquivalentTo((new[] { address }, (string?)null));
    }

    [Fact]
    public void Surrounding_space_is_trimmed_and_repeats_are_dropped()
    {
        var (addresses, problem) = Normalize(
            "  https://a.example/cb ", "https://b.example/cb", "https://a.example/cb", "https://a.example/CB");

        problem.Should().BeNull();
        addresses.Should().Equal("https://a.example/cb", "https://b.example/cb", "https://a.example/CB");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("app.example.com/callback")]
    [InlineData("/oauth/callback")]
    [InlineData("http://app.example.com/callback")]
    [InlineData("com.example.app://callback")]
    [InlineData("https://")]
    [InlineData("https:///callback")]
    [InlineData("https:app.example.com/callback")]
    [InlineData("https://localhost/callback")]
    [InlineData("https://127.0.0.1/callback")]
    [InlineData("https://127.0.0.2/callback")]
    [InlineData("https://[::1]/callback")]
    [InlineData("http://localhost:9999/callback")]
    [InlineData("https://app.example.com/callback#done")]
    [InlineData("https://user@app.example.com/callback")]
    [InlineData("https://user:pass@app.example.com/callback")]
    [InlineData("https://@app.example.com/callback")]
    [InlineData("https://*.example.com/callback")]
    [InlineData("https://app.example.com/*")]
    [InlineData("https://app.example.com/call back")]
    [InlineData("https://app.example.com/cb\r\nSet-Cookie: x")]
    [InlineData("https://app.example.com\\@evil.example/cb")]
    public void Anything_but_one_web_address_is_refused(string? address)
    {
        var (addresses, problem) = Normalize("https://ok.example/cb", address);

        problem.Should().NotBeNullOrEmpty();
        addresses.Should().BeEmpty();
    }

    [Fact]
    public void The_length_and_the_number_of_addresses_are_limited()
    {
        var longest = "https://a.example/".PadRight(OAuthRedirectAddresses.MaxLength, 'a');
        var most = Enumerable.Range(0, OAuthRedirectAddresses.MaxCount).Select(i => $"https://a.example/{i}").ToArray();

        Normalize(longest).Problem.Should().BeNull();
        Normalize(longest + "a").Problem.Should().NotBeNull();
        Normalize(most).Problem.Should().BeNull();
        Normalize([.. most, "https://a.example/0"]).Problem.Should().BeNull("a repeat is not another address");
        Normalize([.. most, "https://a.example/more"]).Problem.Should().NotBeNull();
    }
}
