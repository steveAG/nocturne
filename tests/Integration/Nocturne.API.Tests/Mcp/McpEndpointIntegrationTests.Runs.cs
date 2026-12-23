using System.Net;
using System.Net.Http.Json;
using System.Threading.RateLimiting;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Nocturne.API.Extensions;
using Nocturne.API.RateLimiting;
using Nocturne.API.Tests.Integration.Infrastructure;
using Xunit;

namespace Nocturne.API.Tests.Integration.Mcp;

/// <summary>Tool calls that run a report share the tenant's places for report runs with REST.</summary>
public partial class McpEndpointIntegrationTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    private ValueTask<RateLimitLease> PlaceAsync(string slug, CancellationToken cancellationToken = default)
    {
        var request = new DefaultHttpContext();
        request.Request.Host = new HostString($"{slug}.{_baseDomain}".Split(':')[0]);
        return Fixture.Services.GetRequiredService<CustomReportRunLimiter>().AcquireAsync(request, cancellationToken);
    }

    private sealed class Places : List<RateLimitLease>, IDisposable
    {
        public void Dispose() => ForEach(place => place.Dispose());
    }

    /// <summary>A full queue. Disposing it leaves the queue, so a failed test strands no place.</summary>
    private sealed class Queue(List<Task<RateLimitLease>> waiting, CancellationTokenSource leave) : IDisposable
    {
        public IReadOnlyList<Task<RateLimitLease>> Waiting => waiting;

        public void Dispose()
        {
            leave.Cancel();
            foreach (var place in waiting.Where(place => place.IsCompletedSuccessfully))
                place.Result.Dispose();
            leave.Dispose();
        }
    }

    private async Task<Places> TakeEveryPlaceAsync(string slug)
    {
        using var patience = new CancellationTokenSource(Patience);
        var places = new Places();
        for (var i = 0; i < ServiceRegistrationExtensions.CustomReportRunConcurrency; i++)
            places.Add(await PlaceAsync(slug, patience.Token));
        places.Should().OnlyContain(place => place.IsAcquired);
        return places;
    }

    private Queue FillQueue(string slug)
    {
        var leave = new CancellationTokenSource(Patience);
        return new Queue(
            Enumerable.Range(0, ServiceRegistrationExtensions.CustomReportRunQueue)
                .Select(_ => PlaceAsync(slug, leave.Token).AsTask())
                .ToList(),
            leave);
    }

    [Theory]
    [InlineData("query_dataset")]
    [InlineData("get_glucose_statistics")]
    public async Task A_report_tool_waits_for_a_place_and_other_tools_do_not(string tool)
    {
        object arguments = tool == "query_dataset" ? new { dataset = "glucose_series" } : new { };
        using var client = On(_slugA, _tokenA);
        using var places = await TakeEveryPlaceAsync(_slugA);

        var call = CallAsync(client, tool, arguments);
        await CallAsync(client, "get_current_glucose").WaitAsync(Patience);
        await Task.Delay(TimeSpan.FromSeconds(1));
        call.IsCompleted.Should().BeFalse("the tenant has no place free for another run");

        places.Dispose();
        await call.WaitAsync(Patience);
    }

    [Fact]
    public async Task A_full_queue_refuses_a_report_tool_and_a_REST_run_alike()
    {
        using var client = On(_slugA, _tokenA);
        using var session = AuthTestHelpers.CreateTenantBearerClient(Fixture, _slugA, _baseDomain, _sessionA);
        using var places = await TakeEveryPlaceAsync(_slugA);
        using var queue = FillQueue(_slugA);

        (await ErrorAsync(client, "query_dataset", new { dataset = "glucose_series" })).Should().Contain("Try again shortly");
        (await ErrorAsync(client, "get_glucose_statistics", new { })).Should().Contain("Try again shortly");
        var run = await session.PostAsJsonAsync("/api/v4/reports/custom/run", new { spec = new { version = 1, panels = Array.Empty<object>() } });
        run.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
    }

    [Fact]
    public async Task A_report_tool_gives_its_place_back_when_it_ends_or_is_cancelled()
    {
        using var client = On(_slugA, _tokenA);
        for (var i = 0; i <= ServiceRegistrationExtensions.CustomReportRunConcurrency; i++)
            await CallAsync(client, "query_dataset", new { dataset = "glucose_series" }).WaitAsync(Patience);

        using var places = await TakeEveryPlaceAsync(_slugA);
        using var abandon = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var abandoned = () => client.SendAsync(
            ToolCall("query_dataset", new { dataset = "glucose_series" }), abandon.Token);
        await abandoned.Should().ThrowAsync<OperationCanceledException>();
        await Task.Delay(TimeSpan.FromSeconds(1));

        using var queue = FillQueue(_slugA);
        queue.Waiting.Should().OnlyContain(place => !place.IsCompleted, "the abandoned call no longer waits in the queue");
    }
}
