using LostFlag.Server.Storage;

namespace LostFlag.Server.Application;

public sealed class ContentReleaseSchedulingService(
    IContentReleaseStore releases,
    IContentReleaseReferenceValidator validator,
    TimeProvider time)
{
    private long requestRetryAfterUtcTicks;

    public Task<IReadOnlyList<ContentReleaseSchedule>> ListAsync(CancellationToken ct) =>
        RequireSchedules().ListSchedulesAsync(ct);

    public Task<ContentReleaseScheduledResolution> ReadCurrentAsync(CancellationToken ct) =>
        RequireSchedules().ReadPublishedResolutionAsync(time.GetUtcNow, ct);

    public Task<ContentReleaseSchedule> ScheduleAsync(Guid revisionId, DateTimeOffset startsAtUtc,
        DateTimeOffset endsAtUtc, string scheduledBy, CancellationToken ct,
        bool activityOnly = false)
    {
        var schedule = new ContentReleaseSchedule(
            revisionId, startsAtUtc, endsAtUtc, time.GetUtcNow(), scheduledBy,
            ActivityOnly: activityOnly);
        return RequireSchedules().ScheduleAsync(schedule, async (revision, token) =>
        {
            var validation = await validator.ValidateScheduleAsync(revision.Snapshot, startsAtUtc, endsAtUtc, token);
            if (!validation.IsValid) throw new ContentReleaseReferenceValidationException(validation.Issues);
            if (time.GetUtcNow() >= startsAtUtc) throw new ContentReleaseScheduleConflictException();
        }, ct);
    }

    public Task<ContentReleaseSchedule> CancelAsync(Guid revisionId, string actor, CancellationToken ct) =>
        RequireSchedules().CancelScheduleAsync(revisionId, actor, time.GetUtcNow(), ct);

    public async Task<ContentReleaseScheduledResolution> ResolveAsync(CancellationToken ct)
    {
        if (releases is IContentReleaseScheduleStore schedules)
            return await schedules.ResolveScheduledAsync(time.GetUtcNow, ValidateAsync, ct);
        return new(await releases.GetPublishedAsync(ct), time.GetUtcNow());
    }

    public async Task<ContentReleaseScheduledResolution> ResolveRequestAsync(CancellationToken ct)
    {
        if (IsRequestActivationCoolingDown()) return await ReadCurrentAsync(ct);
        if (releases is not IContentReleaseScheduleStore schedules) return await ResolveAsync(ct);

        // The store checks the due schedule and the current publication together. Only
        // callers that see a due schedule wait for the activation transaction to finish.
        try
        {
            return await schedules.ResolveScheduledAsync(time.GetUtcNow, ValidateRequestActivationAsync, ct);
        }
        catch (Exception exception) when (exception is ContentReleaseReferenceValidationException or
            ContentReleaseInvalidStateTransitionException or ContentReleaseScheduleConflictException)
        {
            StartRequestActivationCooldown();
            return await ReadCurrentAsync(ct);
        }
    }

    private async Task ValidateRequestActivationAsync(ContentReleaseRevision revision, DateTimeOffset at, CancellationToken ct)
    {
        // A caller already waiting in the store must observe the cooldown before revalidating.
        if (IsRequestActivationCoolingDown()) throw new ContentReleaseScheduleConflictException();
        try
        {
            await ValidateAsync(revision, at, ct);
        }
        catch (ContentReleaseReferenceValidationException)
        {
            StartRequestActivationCooldown();
            throw;
        }
    }

    private bool IsRequestActivationCoolingDown() =>
        time.GetUtcNow().UtcTicks < Interlocked.Read(ref requestRetryAfterUtcTicks);

    private void StartRequestActivationCooldown()
    {
        var now = time.GetUtcNow();
        var previousRetryAt = Interlocked.Read(ref requestRetryAfterUtcTicks);
        if (now.UtcTicks >= previousRetryAt)
            Interlocked.CompareExchange(ref requestRetryAfterUtcTicks, now.AddMinutes(1).UtcTicks, previousRetryAt);
    }

    private async Task ValidateAsync(ContentReleaseRevision revision, DateTimeOffset at, CancellationToken ct)
    {
        var validation = await validator.ValidateScheduledActivationAsync(revision.Snapshot, at, ct);
        if (!validation.IsValid) throw new ContentReleaseReferenceValidationException(validation.Issues);
    }

    private IContentReleaseScheduleStore RequireSchedules() => releases as IContentReleaseScheduleStore
        ?? throw new NotSupportedException("This content-release store does not support schedules.");
}

public sealed class ContentReleaseScheduleWorker(
    ContentReleaseSchedulingService scheduling, TimeProvider time,
    ILogger<ContentReleaseScheduleWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var interval = TimeSpan.FromSeconds(15);
            try
            {
                await scheduling.ResolveAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception exception)
            {
                var codes = exception is ContentReleaseReferenceValidationException validation
                    ? string.Join(",", validation.Issues.Select(i => i.Code).Distinct()) : exception.GetType().Name;
                logger.LogError("Scheduled content activation failed: {Codes}", codes);
                interval = TimeSpan.FromMinutes(1);
            }
            try { await Task.Delay(interval, time, stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
        }
    }
}
