namespace LostFlag.Server.Storage;

/// <summary>
/// Process-local outbox implementation used by offline flows and tests.
/// A single gate makes enqueue replay, leasing, and lease completion atomic.
/// </summary>
public sealed class InMemoryOutboxJobStore : IOutboxJobStore
{
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly Dictionary<Guid, OutboxJob> jobs = [];
    private readonly Dictionary<string, Guid> jobIdsByKey = new(StringComparer.Ordinal);

    public string ProviderName => "InMemory";

    public async Task InitializeAsync(CancellationToken cancellationToken)
    {
        await gate.WaitAsync(cancellationToken);
        try
        {
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<OutboxJob> EnqueueAsync(
        OutboxJobRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var candidate = request.Copy();

        await gate.WaitAsync(cancellationToken);
        try
        {
            if (jobIdsByKey.TryGetValue(candidate.JobKey, out var existingId))
            {
                var existing = jobs[existingId];
                if (!HasSameSemantics(existing, candidate))
                {
                    throw new OutboxJobConflictException(candidate.JobKey);
                }

                return existing.Copy();
            }

            var job = new OutboxJob(
                Guid.NewGuid(),
                candidate.JobKey,
                candidate.JobType,
                candidate.AggregateType,
                candidate.AggregateId,
                (System.Text.Json.Nodes.JsonObject)candidate.Payload.DeepClone(),
                OutboxJobState.Pending,
                candidate.AvailableAtUtc,
                0,
                candidate.MaxAttempts,
                null,
                null,
                null,
                null,
                null,
                null,
                candidate.CreatedAtUtc,
                candidate.CreatedAtUtc);
            jobs.Add(job.JobId, job);
            jobIdsByKey.Add(job.JobKey, job.JobId);
            return job.Copy();
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<IReadOnlyList<OutboxJob>> LeaseDueAsync(
        string workerId,
        IReadOnlyCollection<string> supportedTypes,
        DateTimeOffset nowUtc,
        TimeSpan leaseDuration,
        int batchSize,
        CancellationToken cancellationToken)
    {
        var normalizedWorkerId = OutboxJobValidation.RequiredText(
            workerId, nameof(workerId), OutboxJobLimits.MaxWorkerIdLength);
        ArgumentNullException.ThrowIfNull(supportedTypes);
        var normalizedTypes = supportedTypes
            .Select(type => OutboxJobValidation.RequiredText(
                type, nameof(supportedTypes), OutboxJobLimits.MaxJobTypeLength))
            .ToHashSet(StringComparer.Ordinal);
        nowUtc = OutboxJobValidation.Utc(nowUtc, nameof(nowUtc));
        leaseDuration = OutboxJobValidation.LeaseDuration(leaseDuration);
        batchSize = OutboxJobValidation.BatchSize(batchSize);

        if (normalizedTypes.Count == 0)
        {
            return [];
        }

        await gate.WaitAsync(cancellationToken);
        try
        {
            ExpireFinalAttempts(nowUtc);
            var leaseExpiresAtUtc = nowUtc.Add(leaseDuration);
            var leased = jobs.Values
                .Where(job => normalizedTypes.Contains(job.JobType) && IsDue(job, nowUtc))
                .OrderBy(job => job.AvailableAtUtc)
                .ThenBy(job => job.CreatedAtUtc)
                .ThenBy(job => job.JobId)
                .Take(batchSize)
                .Select(job => job with
                {
                    JobState = OutboxJobState.Leased,
                    AttemptCount = checked(job.AttemptCount + 1),
                    LeaseOwner = normalizedWorkerId,
                    LeaseToken = Guid.NewGuid(),
                    LeaseExpiresAtUtc = leaseExpiresAtUtc,
                    UpdatedAtUtc = nowUtc
                })
                .ToArray();

            foreach (var job in leased)
            {
                jobs[job.JobId] = job;
            }

            return leased.Select(job => job.Copy()).ToArray();
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<OutboxJob?> CompleteAsync(
        Guid jobId,
        string workerId,
        Guid leaseToken,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken)
    {
        OutboxJobValidation.JobId(jobId, nameof(jobId));
        var normalizedWorkerId = OutboxJobValidation.RequiredText(
            workerId, nameof(workerId), OutboxJobLimits.MaxWorkerIdLength);
        OutboxJobValidation.LeaseToken(leaseToken);
        nowUtc = OutboxJobValidation.Utc(nowUtc, nameof(nowUtc));

        await gate.WaitAsync(cancellationToken);
        try
        {
            if (!jobs.TryGetValue(jobId, out var current) || !OwnsLiveLease(
                    current, normalizedWorkerId, leaseToken, nowUtc))
            {
                return null;
            }

            EnsureForwardTime(current, nowUtc);
            var completed = current with
            {
                JobState = OutboxJobState.Completed,
                LeaseOwner = null,
                LeaseToken = null,
                LeaseExpiresAtUtc = null,
                CompletedAtUtc = nowUtc,
                UpdatedAtUtc = nowUtc
            };
            jobs[jobId] = completed;
            return completed.Copy();
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<OutboxJob?> FailAsync(
        Guid jobId,
        string workerId,
        Guid leaseToken,
        DateTimeOffset nowUtc,
        DateTimeOffset nextAvailableAtUtc,
        string error,
        CancellationToken cancellationToken)
    {
        OutboxJobValidation.JobId(jobId, nameof(jobId));
        var normalizedWorkerId = OutboxJobValidation.RequiredText(
            workerId, nameof(workerId), OutboxJobLimits.MaxWorkerIdLength);
        OutboxJobValidation.LeaseToken(leaseToken);
        nowUtc = OutboxJobValidation.Utc(nowUtc, nameof(nowUtc));
        nextAvailableAtUtc = OutboxJobValidation.Utc(nextAvailableAtUtc, nameof(nextAvailableAtUtc));
        if (nextAvailableAtUtc < nowUtc)
        {
            throw new ArgumentException(
                "The next availability time cannot be before the failure time.",
                nameof(nextAvailableAtUtc));
        }

        var normalizedError = OutboxJobValidation.RequiredText(
            error, nameof(error), OutboxJobLimits.MaxErrorLength);

        await gate.WaitAsync(cancellationToken);
        try
        {
            if (!jobs.TryGetValue(jobId, out var current) || !OwnsLiveLease(
                    current, normalizedWorkerId, leaseToken, nowUtc))
            {
                return null;
            }

            EnsureForwardTime(current, nowUtc);
            var failed = current.AttemptCount >= current.MaxAttempts
                ? current with
                {
                    JobState = OutboxJobState.Dead,
                    LeaseOwner = null,
                    LeaseToken = null,
                    LeaseExpiresAtUtc = null,
                    DeadAtUtc = nowUtc,
                    LastError = normalizedError,
                    UpdatedAtUtc = nowUtc
                }
                : current with
                {
                    JobState = OutboxJobState.Pending,
                    AvailableAtUtc = nextAvailableAtUtc,
                    LeaseOwner = null,
                    LeaseToken = null,
                    LeaseExpiresAtUtc = null,
                    LastError = normalizedError,
                    UpdatedAtUtc = nowUtc
                };
            jobs[jobId] = failed;
            return failed.Copy();
        }
        finally
        {
            gate.Release();
        }
    }

    private static bool HasSameSemantics(OutboxJob existing, OutboxJobRequest candidate) =>
        string.Equals(existing.JobType, candidate.JobType, StringComparison.Ordinal) &&
        string.Equals(existing.AggregateType, candidate.AggregateType, StringComparison.Ordinal) &&
        string.Equals(existing.AggregateId, candidate.AggregateId, StringComparison.Ordinal) &&
        System.Text.Json.Nodes.JsonNode.DeepEquals(existing.Payload, candidate.Payload) &&
        existing.AvailableAtUtc == candidate.AvailableAtUtc &&
        existing.MaxAttempts == candidate.MaxAttempts &&
        existing.CreatedAtUtc == candidate.CreatedAtUtc;

    private static bool IsDue(OutboxJob job, DateTimeOffset nowUtc) =>
        job.AttemptCount < job.MaxAttempts &&
        job.AvailableAtUtc <= nowUtc &&
        (job.JobState == OutboxJobState.Pending ||
         job.JobState == OutboxJobState.Leased && job.LeaseExpiresAtUtc <= nowUtc);

    private void ExpireFinalAttempts(DateTimeOffset nowUtc)
    {
        foreach (var current in jobs.Values
                     .Where(job =>
                         job.JobState == OutboxJobState.Leased &&
                         job.LeaseExpiresAtUtc <= nowUtc &&
                         job.AttemptCount >= job.MaxAttempts)
                     .ToArray())
        {
            jobs[current.JobId] = current with
            {
                JobState = OutboxJobState.Dead,
                LeaseOwner = null,
                LeaseToken = null,
                LeaseExpiresAtUtc = null,
                DeadAtUtc = nowUtc,
                LastError = current.LastError ?? "Lease expired after the final attempt.",
                UpdatedAtUtc = nowUtc
            };
        }
    }

    private static bool OwnsLiveLease(
        OutboxJob job,
        string workerId,
        Guid leaseToken,
        DateTimeOffset nowUtc) =>
        job.JobState == OutboxJobState.Leased &&
        string.Equals(job.LeaseOwner, workerId, StringComparison.Ordinal) &&
        job.LeaseToken == leaseToken &&
        job.LeaseExpiresAtUtc > nowUtc;

    private static void EnsureForwardTime(OutboxJob job, DateTimeOffset nowUtc)
    {
        if (nowUtc < job.UpdatedAtUtc)
        {
            throw new ArgumentException(
                "A job transition cannot move backward in time.",
                nameof(nowUtc));
        }
    }
}
