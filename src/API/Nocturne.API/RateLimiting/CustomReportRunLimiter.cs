using System.Threading.RateLimiting;
using Nocturne.API.Extensions;

namespace Nocturne.API.RateLimiting;

/// <summary>
/// The one budget of report runs in flight per tenant host, held by
/// <see cref="ServiceRegistrationExtensions.CustomReportRunRateLimitPolicy"/> on the REST run actions
/// and by <see cref="AcquireAsync"/> where a run is not an endpoint of its own, as an MCP tool call is
/// not. Both take from the same places and wait in the same queue.
/// </summary>
public sealed class CustomReportRunLimiter : IDisposable
{
    private readonly PartitionedRateLimiter<string> _limiter = PartitionedRateLimiter.Create<string, string>(
        key => RateLimitPartition.GetConcurrencyLimiter(
            key,
            _ => new ConcurrencyLimiterOptions
            {
                PermitLimit = ServiceRegistrationExtensions.CustomReportRunConcurrency,
                QueueLimit = ServiceRegistrationExtensions.CustomReportRunQueue,
                QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
            }));

    /// <summary>
    /// A place among the runs of the request's tenant host, waiting its turn for one. The lease is not
    /// acquired when the queue is full, and is given back by disposing it.
    /// </summary>
    public ValueTask<RateLimitLease> AcquireAsync(HttpContext context, CancellationToken cancellationToken) =>
        _limiter.AcquireAsync(ServiceRegistrationExtensions.TenantHostPartitionKey(context), 1, cancellationToken);

    /// <summary>The places of <paramref name="key"/>, as the rate-limiting middleware takes a limiter.</summary>
    internal RateLimiter Partition(string key) => new Shared(_limiter, key);

    public void Dispose() => _limiter.Dispose();

    /// <summary>
    /// Owns nothing, so it always reads as idle: the middleware drops it between requests, as it does its own
    /// limiters, without touching the places.
    /// </summary>
    private sealed class Shared(PartitionedRateLimiter<string> limiter, string key) : RateLimiter
    {
        public override TimeSpan? IdleDuration => TimeSpan.MaxValue;

        public override RateLimiterStatistics? GetStatistics() => limiter.GetStatistics(key);

        protected override RateLimitLease AttemptAcquireCore(int permitCount) => limiter.AttemptAcquire(key, permitCount);

        protected override ValueTask<RateLimitLease> AcquireAsyncCore(int permitCount, CancellationToken cancellationToken) =>
            limiter.AcquireAsync(key, permitCount, cancellationToken);
    }
}
