using System.Net;
using System.Security.Cryptography;
using System.Text;
using FluentAssertions;
using Nocturne.API.Extensions;
using Nocturne.API.Mcp;
using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Core.Constants;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration.Mcp;

/// <summary>
/// The MCP endpoint counts requests before it authenticates them, so a flood of refused requests
/// meets the same ceiling as a flood of accepted ones, and the refusal says when to retry.
/// </summary>
[Collection(ApiIntegrationShards.Seven)]
[Trait("Category", "Integration")]
public class McpRateLimitIntegrationTests : ApiIntegrationTestBase
{
    public McpRateLimitIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
        : base(fixture, output) { }

    [Fact]
    public async Task A_client_past_the_ceiling_is_refused_with_a_retry_time()
    {
        var permitLimit = ServiceRegistrationExtensions.FixedWindowPolicies
            .Single(p => p.Policy == ServiceRegistrationExtensions.McpRateLimitPolicy).PermitLimit;
        using var client = Fixture.CreateHttpClient(ServiceNames.NocturneApi);
        const string address = "198.51.100.77";
        client.DefaultRequestHeaders.Remove(ServiceNames.Headers.ClientIp);
        client.DefaultRequestHeaders.Remove(ServiceNames.Headers.ClientIpSignature);
        client.DefaultRequestHeaders.Add(ServiceNames.Headers.ClientIp, address);
        client.DefaultRequestHeaders.Add(ServiceNames.Headers.ClientIpSignature, Convert.ToHexStringLower(
            HMACSHA256.HashData(
                Encoding.UTF8.GetBytes(ApiIntegrationTestFixture.InstanceKey),
                Encoding.UTF8.GetBytes(address))));

        client.DefaultRequestHeaders.Accept.ParseAdd("application/json");
        client.DefaultRequestHeaders.Accept.ParseAdd("text/event-stream");

        HttpResponseMessage? last = null;
        for (var i = 0; i <= permitLimit; i++)
        {
            last?.Dispose();
            last = await client.PostAsync(McpResource.Path, new StringContent("{}", Encoding.UTF8, "application/json"));
            if (i < permitLimit)
                last.StatusCode.Should().Be(HttpStatusCode.Unauthorized, $"request {i + 1} is under the ceiling");
        }

        last!.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        last.Headers.RetryAfter.Should().NotBeNull();
    }
}
