using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Nocturne.API.Mcp;
using Nocturne.API.Multitenancy;
using Xunit;

namespace Nocturne.API.Tests.Mcp;

public class McpResourceTests
{
    private static DefaultHttpContext RequestTo(string host)
    {
        var services = new ServiceCollection()
            .AddSingleton<IOptions<BaseDomainOptions>>(Options.Create(new BaseDomainOptions()))
            .BuildServiceProvider();
        var context = new DefaultHttpContext { RequestServices = services };
        context.Request.Scheme = "https";
        context.Request.Host = new HostString(host);
        return context;
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("https://site.example")]
    [InlineData("https://site.example/")]
    [InlineData("https://site.example/mcp")]
    [InlineData("HTTPS://Site.Example/mcp")]
    public void Indicator_naming_the_site_or_its_mcp_endpoint_is_accepted(string? resource)
    {
        McpResource.IsAcceptedIndicator(resource, RequestTo("site.example")).Should().BeTrue();
    }

    [Theory]
    [InlineData("https://other.example/mcp")]
    [InlineData("https://site.example/mcp/extra")]
    [InlineData("https://site.example/api/v4")]
    [InlineData("http://site.example/mcp")]
    [InlineData("https://site.example/mcp,https://other.example/mcp")]
    public void Indicator_naming_anything_else_is_refused(string resource)
    {
        McpResource.IsAcceptedIndicator(resource, RequestTo("site.example")).Should().BeFalse();
    }

    [Fact]
    public void Identifier_and_metadata_address_are_those_of_the_requested_site()
    {
        var context = RequestTo("site.example");

        McpResource.Identifier(context).Should().Be("https://site.example/mcp");
        McpResource.MetadataAddress(context)
            .Should()
            .Be("https://site.example/.well-known/oauth-protected-resource/mcp");
    }
}
