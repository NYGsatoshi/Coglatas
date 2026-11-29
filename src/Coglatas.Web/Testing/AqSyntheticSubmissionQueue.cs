using System.Threading.RateLimiting;
using Coglatas.Infrastructure.Persistence;

namespace Coglatas.Web.Testing;

public sealed class AqSyntheticSubmissionQueue : IAqSyntheticSubmissionQueue, IDisposable
{
    private const int StripeCount = 16;
    private const int QueueLimit = 128;

    private readonly ConcurrencyLimiter[] _stripes = Enumerable.Range(0, StripeCount)
        .Select(_ => new ConcurrencyLimiter(new ConcurrencyLimiterOptions
        {
            PermitLimit = 1,
            QueueLimit = QueueLimit,
            QueueProcessingOrder = QueueProcessingOrder.OldestFirst
        })).ToArray();

    public async ValueTask<IDisposable?> AcquireAsync(Guid campaignId, CancellationToken cancellationToken)
    {
        // Fixed stripes bound memory without retaining campaign identities.
        var stripe = (int)(unchecked((uint)campaignId.GetHashCode()) % StripeCount);
        var lease = await _stripes[stripe].AcquireAsync(1, cancellationToken);
        if (lease.IsAcquired)
            return lease;

        lease.Dispose();
        return null;
    }

    public void Dispose()
    {
        foreach (var stripe in _stripes)
            stripe.Dispose();
    }
}
