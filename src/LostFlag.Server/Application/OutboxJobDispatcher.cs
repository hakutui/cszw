using LostFlag.Server.Storage;

namespace LostFlag.Server.Application;

/// <summary>
/// Executes one bounded batch of registered outbox job types.
/// </summary>
public sealed class OutboxJobDispatcher
{
    private static readonly TimeSpan MaxRetryDelay = TimeSpan.FromMinutes(5);
    private readonly IOutboxJobStore store;
    private readonly IReadOnlyDictionary<string, IOutboxJobHandler> handlersByType;
    private readonly TimeProvider timeProvider;

    public OutboxJobDispatcher(
        IOutboxJobStore store,
        IEnumerable<IOutboxJobHandler> handlers,
        TimeProvider timeProvider)
    {
        this.store = store ?? throw new ArgumentNullException(nameof(store));
        this.timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        ArgumentNullException.ThrowIfNull(handlers);

        handlersByType = handlers.ToDictionary(
            handler =>
            {
                ArgumentNullException.ThrowIfNull(handler);
                if (string.IsNullOrWhiteSpace(handler.JobType))
                {
                    throw new ArgumentException("An outbox job handler must declare a job type.", nameof(handlers));
                }

                return handler.JobType.Trim();
            },
            StringComparer.Ordinal);
    }

    public bool HasHandlers => handlersByType.Count > 0;

    public async Task<OutboxDispatchResult> DispatchOnceAsync(
        string workerId,
        DateTimeOffset nowUtc,
        TimeSpan leaseDuration,
        int batchSize,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var leased = await store.LeaseDueAsync(
            workerId,
            handlersByType.Keys.ToArray(),
            nowUtc,
            leaseDuration,
            batchSize,
            cancellationToken);
        var completedCount = 0;
        var failedCount = 0;

        foreach (var job in leased)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var handler = handlersByType[job.JobType];
            try
            {
                await handler.HandleAsync(job, cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                var completedAtUtc = GetTransitionTime(nowUtc);
                if (await store.CompleteAsync(
                        job.JobId,
                        workerId,
                        job.LeaseToken!.Value,
                        completedAtUtc,
                        cancellationToken) is not null)
                {
                    completedCount++;
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception exception)
            {
                var failedAtUtc = GetTransitionTime(nowUtc);
                var nextAvailableAtUtc = failedAtUtc.Add(GetRetryDelay(job.AttemptCount));
                if (await store.FailAsync(
                        job.JobId,
                        workerId,
                        job.LeaseToken!.Value,
                        failedAtUtc,
                        nextAvailableAtUtc,
                        Describe(exception),
                        cancellationToken) is not null)
                {
                    failedCount++;
                }
            }
        }

        return new OutboxDispatchResult(leased.Count, completedCount, failedCount);
    }

    private DateTimeOffset GetTransitionTime(DateTimeOffset leasedAtUtc)
    {
        var current = timeProvider.GetUtcNow();
        return current < leasedAtUtc ? leasedAtUtc : current;
    }

    private static TimeSpan GetRetryDelay(int attemptCount)
    {
        var seconds = 1;
        for (var attempt = 1; attempt < attemptCount && seconds < MaxRetryDelay.TotalSeconds; attempt++)
        {
            seconds = Math.Min(seconds * 2, (int)MaxRetryDelay.TotalSeconds);
        }

        return TimeSpan.FromSeconds(seconds);
    }

    private static string Describe(Exception exception)
    {
        var description = $"{exception.GetType().FullName}: {exception.Message}";
        return description.Length <= OutboxJobLimits.MaxErrorLength
            ? description
            : description[..OutboxJobLimits.MaxErrorLength];
    }
}
