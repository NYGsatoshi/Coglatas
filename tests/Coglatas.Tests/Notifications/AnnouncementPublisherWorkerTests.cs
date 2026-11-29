using System.Collections.Concurrent;
using Coglatas.Application.Announcements;
using Coglatas.Application.Common.Interfaces;
using Coglatas.Application.Common.Tenancy;
using Coglatas.Web.Notifications;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Coglatas.Tests.Notifications;

public sealed class AnnouncementPublisherWorkerTests
{
    [Fact]
    public async Task StopDuringTenantEnumerationCompletesWithoutRetryOrFailureLog()
    {
        var processor = new CancellationProbeProcessor();
        var logger = new RecordingLogger();
        var services = new ServiceCollection();
        services.AddScoped<ICurrentTenantAccessor, CurrentTenantService>();
        services.AddScoped<IAnnouncementPublicationProcessor>(_ => processor);
        await using var provider = services.BuildServiceProvider(validateScopes: true);
        using var worker = new AnnouncementPublisherWorker(
            provider.GetRequiredService<IServiceScopeFactory>(),
            new FixedClock(new DateTimeOffset(2026, 8, 4, 9, 0, 0, TimeSpan.Zero)),
            Options.Create(new AnnouncementPublisherWorkerOptions()),
            logger);

        await worker.StartAsync(CancellationToken.None);
        var execution = Assert.IsAssignableFrom<Task>(worker.ExecuteTask);
        try
        {
            // Do not infer entry from elapsed time. Stop only once the actual
            // hosted worker is inside the cancellable publication port.
            var stoppingToken = await processor.Entered.Task.WaitAsync(TimeSpan.FromSeconds(15));
            Assert.True(stoppingToken.CanBeCanceled);
            Assert.False(stoppingToken.IsCancellationRequested);
            Assert.False(execution.IsCompleted);
        }
        finally
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await worker.StopAsync(deadline.Token);
            await execution.WaitAsync(deadline.Token);
        }

        // StopAsync alone can mask a faulted or cancelled background task;
        // explicitly await and require successful completion of ExecuteAsync.
        Assert.True(execution.IsCompletedSuccessfully);
        Assert.True(processor.CancellationObserved.Task.IsCompletedSuccessfully);
        Assert.Equal(1, processor.ListCalls);
        Assert.Equal(0, processor.UnexpectedCalls);
        Assert.Empty(logger.Levels);
    }

    private sealed record FixedClock(DateTimeOffset UtcNow) : IClock;

    private sealed class CancellationProbeProcessor : IAnnouncementPublicationProcessor
    {
        private int _listCalls;
        private int _unexpectedCalls;

        public int ListCalls => Volatile.Read(ref _listCalls);
        public int UnexpectedCalls => Volatile.Read(ref _unexpectedCalls);
        public TaskCompletionSource<CancellationToken> Entered { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource CancellationObserved { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<IReadOnlyList<Guid>> ListActiveTenantIdsAsync(
            int page, int pageSize, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _listCalls);
            Entered.TrySetResult(cancellationToken);
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                CancellationObserved.TrySetResult();
                throw;
            }

            return [];
        }

        public Task<IReadOnlyList<AnnouncementPublicationClaim>> ClaimDueAsync(
            string claimOwner, DateTimeOffset now, int batchSize, TimeSpan claimTimeout,
            CancellationToken cancellationToken = default) =>
            Unexpected<IReadOnlyList<AnnouncementPublicationClaim>>();

        public Task ProcessAsync(
            AnnouncementPublicationClaim claim, DateTimeOffset now, TimeSpan retryDelay,
            CancellationToken cancellationToken = default) => Unexpected<object>();

        public Task RecordFailureAsync(
            AnnouncementPublicationClaim claim, DateTimeOffset now, TimeSpan retryDelay,
            CancellationToken cancellationToken = default) => Unexpected<object>();

        private Task<T> Unexpected<T>()
        {
            Interlocked.Increment(ref _unexpectedCalls);
            return Task.FromException<T>(new InvalidOperationException("Unexpected publication port call during stop."));
        }
    }

    private sealed class RecordingLogger : ILogger<AnnouncementPublisherWorker>
    {
        public ConcurrentQueue<LogLevel> Levels { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Levels.Enqueue(logLevel);
    }
}
