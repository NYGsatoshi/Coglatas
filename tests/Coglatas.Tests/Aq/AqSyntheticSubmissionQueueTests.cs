using Coglatas.Web.Testing;

namespace Coglatas.Tests.Aq;

public sealed class AqSyntheticSubmissionQueueTests
{
    private static readonly Guid Campaign = Guid.Parse("00000001-0000-0000-0000-000000000000");
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task SameCampaignWaitersAcquireInOrderAndCancelledWaiterDoesNotBlock()
    {
        using var queue = new AqSyntheticSubmissionQueue();
        using var cancellation = new CancellationTokenSource();
        Task<IDisposable?> first;
        Task<IDisposable?> last;
        using (var current = await queue.AcquireAsync(Campaign, CancellationToken.None))
        {
            Assert.NotNull(current);
            first = queue.AcquireAsync(Campaign, CancellationToken.None).AsTask();
            var cancelled = queue.AcquireAsync(Campaign, cancellation.Token).AsTask();
            last = queue.AcquireAsync(Campaign, CancellationToken.None).AsTask();
            Assert.False(first.IsCompleted);
            Assert.False(last.IsCompleted);

            await cancellation.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            {
                using var unexpected = await cancelled.WaitAsync(TestTimeout);
            });
        }

        using (var firstPermit = await first.WaitAsync(TestTimeout))
        {
            Assert.NotNull(firstPermit);
            Assert.False(last.IsCompleted);
        }
        using var lastPermit = await last.WaitAsync(TestTimeout);
        Assert.NotNull(lastPermit);
    }

    [Fact]
    public async Task OverflowRejectsWithoutEvictingWaitersAndOneHostDoesNotGateAnother()
    {
        using var queue = new AqSyntheticSubmissionQueue();
        using var otherHost = new AqSyntheticSubmissionQueue();
        using var cancellation = new CancellationTokenSource();
        using var held = await queue.AcquireAsync(Campaign, CancellationToken.None);
        Assert.NotNull(held);
        var pending = Enumerable.Range(0, 128).Select(_ => queue.AcquireAsync(Campaign, cancellation.Token).AsTask()).ToArray();
        Assert.All(pending, task => Assert.False(task.IsCompleted));

        using var overflow = await queue.AcquireAsync(Campaign, CancellationToken.None).AsTask().WaitAsync(TestTimeout);
        Assert.Null(overflow);
        using var parallel = await otherHost.AcquireAsync(Campaign, CancellationToken.None).AsTask().WaitAsync(TestTimeout);
        Assert.NotNull(parallel);
        Assert.All(pending, task => Assert.False(task.IsCompleted));

        await cancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Task.WhenAll(pending).WaitAsync(TestTimeout));
        Assert.All(pending, task => Assert.True(task.IsCanceled));
    }
}
