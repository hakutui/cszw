using System.Text.Json.Nodes;

namespace LostFlag.Server.Storage;

/// <summary>
/// States shared by the transactional outbox and the durable job queue.
/// </summary>
public enum OutboxJobState
{
    Pending = 10,
    Leased = 20,
    Completed = 30,
    Dead = 40
}

public sealed record OutboxJobRequest
{
    public OutboxJobRequest(
        string jobKey,
        string jobType,
        string aggregateType,
        string aggregateId,
        JsonObject payload,
        DateTimeOffset availableAtUtc,
        int maxAttempts,
        DateTimeOffset createdAtUtc)
    {
        JobKey = OutboxJobValidation.RequiredText(
            jobKey, nameof(jobKey), OutboxJobLimits.MaxJobKeyLength);
        JobType = OutboxJobValidation.RequiredText(
            jobType, nameof(jobType), OutboxJobLimits.MaxJobTypeLength);
        AggregateType = OutboxJobValidation.RequiredText(
            aggregateType, nameof(aggregateType), OutboxJobLimits.MaxAggregateTypeLength);
        AggregateId = OutboxJobValidation.RequiredText(
            aggregateId, nameof(aggregateId), OutboxJobLimits.MaxAggregateIdLength);
        ArgumentNullException.ThrowIfNull(payload);
        Payload = (JsonObject)payload.DeepClone();
        AvailableAtUtc = OutboxJobValidation.Utc(availableAtUtc, nameof(availableAtUtc));
        CreatedAtUtc = OutboxJobValidation.Utc(createdAtUtc, nameof(createdAtUtc));
        if (AvailableAtUtc < CreatedAtUtc)
        {
            throw new ArgumentException("A job cannot become available before it was created.", nameof(availableAtUtc));
        }

        if (maxAttempts is < 1 or > OutboxJobLimits.MaxAttempts)
        {
            throw new ArgumentOutOfRangeException(
                nameof(maxAttempts),
                maxAttempts,
                $"Max attempts must be between 1 and {OutboxJobLimits.MaxAttempts}.");
        }

        MaxAttempts = maxAttempts;
    }

    public string JobKey { get; }

    public string JobType { get; }

    public string AggregateType { get; }

    public string AggregateId { get; }

    public JsonObject Payload { get; }

    public DateTimeOffset AvailableAtUtc { get; }

    public int MaxAttempts { get; }

    public DateTimeOffset CreatedAtUtc { get; }

    internal OutboxJobRequest Copy() => new(
        JobKey,
        JobType,
        AggregateType,
        AggregateId,
        Payload,
        AvailableAtUtc,
        MaxAttempts,
        CreatedAtUtc);
}

public sealed record OutboxJob(
    Guid JobId,
    string JobKey,
    string JobType,
    string AggregateType,
    string AggregateId,
    JsonObject Payload,
    OutboxJobState JobState,
    DateTimeOffset AvailableAtUtc,
    int AttemptCount,
    int MaxAttempts,
    string? LeaseOwner,
    Guid? LeaseToken,
    DateTimeOffset? LeaseExpiresAtUtc,
    DateTimeOffset? CompletedAtUtc,
    DateTimeOffset? DeadAtUtc,
    string? LastError,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset UpdatedAtUtc)
{
    internal OutboxJob Copy() => this with { Payload = (JsonObject)Payload.DeepClone() };
}

public sealed record OutboxDispatchResult(int LeasedCount, int CompletedCount, int FailedCount);

public interface IOutboxJobStore
{
    string ProviderName { get; }

    Task InitializeAsync(CancellationToken cancellationToken);

    Task<OutboxJob> EnqueueAsync(OutboxJobRequest request, CancellationToken cancellationToken);

    Task<IReadOnlyList<OutboxJob>> LeaseDueAsync(
        string workerId,
        IReadOnlyCollection<string> supportedTypes,
        DateTimeOffset nowUtc,
        TimeSpan leaseDuration,
        int batchSize,
        CancellationToken cancellationToken);

    Task<OutboxJob?> CompleteAsync(
        Guid jobId,
        string workerId,
        Guid leaseToken,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken);

    Task<OutboxJob?> FailAsync(
        Guid jobId,
        string workerId,
        Guid leaseToken,
        DateTimeOffset nowUtc,
        DateTimeOffset nextAvailableAtUtc,
        string error,
        CancellationToken cancellationToken);
}

public interface IOutboxJobHandler
{
    string JobType { get; }

    Task HandleAsync(OutboxJob job, CancellationToken cancellationToken);
}

public sealed class OutboxJobConflictException(string jobKey) : InvalidOperationException(
    $"Outbox job key '{jobKey}' was already used with different job semantics.")
{
    public string JobKey { get; } = jobKey;
}

public static class OutboxJobLimits
{
    public const int MaxJobKeyLength = 240;
    public const int MaxJobTypeLength = 160;
    public const int MaxAggregateTypeLength = 120;
    public const int MaxAggregateIdLength = 200;
    public const int MaxWorkerIdLength = 160;
    public const int MaxErrorLength = 4000;
    public const int MaxAttempts = 100;
    public const int MaxBatchSize = 100;
    public static readonly TimeSpan MaxLeaseDuration = TimeSpan.FromHours(1);
}

internal static class OutboxJobValidation
{
    public static string RequiredText(string? value, string parameterName, int maximumLength)
    {
        var normalized = value?.Trim() ?? string.Empty;
        if (normalized.Length < 1 || normalized.Length > maximumLength)
        {
            throw new ArgumentException(
                $"{parameterName} must contain between 1 and {maximumLength} characters.",
                parameterName);
        }

        return normalized;
    }

    public static DateTimeOffset Utc(DateTimeOffset value, string parameterName)
    {
        if (value == default || value.Offset != TimeSpan.Zero)
        {
            throw new ArgumentException(
                $"{parameterName} must be a non-default UTC timestamp.",
                parameterName);
        }

        return value;
    }

    public static TimeSpan LeaseDuration(TimeSpan value)
    {
        if (value <= TimeSpan.Zero || value > OutboxJobLimits.MaxLeaseDuration)
        {
            throw new ArgumentOutOfRangeException(
                nameof(value),
                value,
                $"Lease duration must be greater than zero and no more than {OutboxJobLimits.MaxLeaseDuration}.");
        }

        return value;
    }

    public static int BatchSize(int value)
    {
        if (value is < 1 or > OutboxJobLimits.MaxBatchSize)
        {
            throw new ArgumentOutOfRangeException(
                nameof(value),
                value,
                $"Batch size must be between 1 and {OutboxJobLimits.MaxBatchSize}.");
        }

        return value;
    }

    public static void JobId(Guid jobId, string parameterName)
    {
        if (jobId == Guid.Empty)
        {
            throw new ArgumentException("A non-empty job id is required.", parameterName);
        }
    }

    public static void LeaseToken(Guid leaseToken)
    {
        if (leaseToken == Guid.Empty)
        {
            throw new ArgumentException("A non-empty lease token is required.", nameof(leaseToken));
        }
    }
}
