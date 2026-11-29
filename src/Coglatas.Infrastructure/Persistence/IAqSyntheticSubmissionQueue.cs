namespace Coglatas.Infrastructure.Persistence;

public interface IAqSyntheticSubmissionQueue
{
    ValueTask<IDisposable?> AcquireAsync(Guid campaignId, CancellationToken cancellationToken);
}
