namespace LostFlag.Server.Storage;

public sealed partial class InMemoryContentReleaseStore
{
    private readonly List<ContentReleaseSchedule> schedules = [];

    public async Task<ContentReleaseScheduledResolution> ReadPublishedResolutionAsync(
        Func<DateTimeOffset> utcNow, CancellationToken cancellationToken)
    {
        await gate.WaitAsync(cancellationToken);
        try
        {
            var current = revisions.SingleOrDefault(r => r.State == ContentReleaseState.Published);
            var now = utcNow();
            now = current?.PublishedAtUtc > now ? current.PublishedAtUtc.Value : now;
            return ResolveCurrent(current, now);
        }
        finally { gate.Release(); }
    }

    public async Task<IReadOnlyList<ContentReleaseSchedule>> ListSchedulesAsync(CancellationToken cancellationToken)
    {
        await gate.WaitAsync(cancellationToken);
        try { return schedules.OrderBy(s => s.StartsAtUtc).ToArray(); }
        finally { gate.Release(); }
    }

    public async Task<ContentReleaseSchedule> ScheduleAsync(
        ContentReleaseSchedule schedule,
        Func<ContentReleaseRevision, CancellationToken, Task> validatePrecommitAsync,
        CancellationToken cancellationToken)
    {
        schedule.Validate();
        ArgumentNullException.ThrowIfNull(validatePrecommitAsync);
        await InMemoryEventCommerceCoordinator.Gate.WaitAsync(cancellationToken);
        try
        {
            await gate.WaitAsync(cancellationToken);
            try
            {
                var target = revisions[RequireRevisionIndex(schedule.RevisionId)];
                _ = target.Publish(schedule.ScheduledBy, schedule.StartsAtUtc);
                if (!schedule.ActivityOnly)
                    ContentReleaseSchedulePolicy.RequireUnchangedBaseline(
                        revisions.SingleOrDefault(r => r.State == ContentReleaseState.Published), target);
                if (schedules.Any(s => s.RevisionId == schedule.RevisionId ||
                    (s.CancelledAtUtc is null && s.StartsAtUtc < schedule.EndsAtUtc && schedule.StartsAtUtc < s.EndsAtUtc)))
                    throw new ContentReleaseScheduleConflictException();
                await validatePrecommitAsync(target, cancellationToken);
                schedules.Add(schedule);
                return schedule;
            }
            finally { gate.Release(); }
        }
        finally { InMemoryEventCommerceCoordinator.Gate.Release(); }
    }

    public async Task<ContentReleaseSchedule> CancelScheduleAsync(
        Guid revisionId, string cancelledBy, DateTimeOffset cancelledAtUtc,
        CancellationToken cancellationToken)
    {
        await InMemoryEventCommerceCoordinator.Gate.WaitAsync(cancellationToken);
        try
        {
            await gate.WaitAsync(cancellationToken);
            try
            {
                var index = schedules.FindIndex(s => s.RevisionId == revisionId);
                if (index < 0) throw new ContentReleaseNotFoundException(revisionId);
                var schedule = schedules[index];
                ValidateCancellation(schedule, cancelledBy, cancelledAtUtc);
                return schedules[index] = schedule with { CancelledAtUtc = cancelledAtUtc, CancelledBy = cancelledBy };
            }
            finally { gate.Release(); }
        }
        finally { InMemoryEventCommerceCoordinator.Gate.Release(); }
    }

    public async Task<ContentReleaseScheduledResolution> ResolveScheduledAsync(
        Func<DateTimeOffset> utcNow,
        Func<ContentReleaseRevision, DateTimeOffset, CancellationToken, Task> validatePrecommitAsync,
        CancellationToken cancellationToken)
    {
        await InMemoryEventCommerceCoordinator.Gate.WaitAsync(cancellationToken);
        try
        {
            await gate.WaitAsync(cancellationToken);
            try
            {
                var now = utcNow();
                var scheduleIndex = schedules.FindIndex(s => s.ActivatedAtUtc is null && s.CancelledAtUtc is null &&
                    s.StartsAtUtc <= now && now < s.EndsAtUtc);
                if (scheduleIndex >= 0)
                {
                    var schedule = schedules[scheduleIndex];
                    var targetIndex = RequireRevisionIndex(schedule.RevisionId);
                    var target = revisions[targetIndex];
                    var current = revisions.SingleOrDefault(revision => revision.State == ContentReleaseState.Published);
                    IReadOnlyList<ContentReleaseRevision>? composition = null;
                    if (schedule.ActivityOnly && current is not null)
                    {
                        composition = ContentReleaseSchedulePolicy.ComposeActivityPublication(target, current, now);
                        target = composition[^1];
                    }
                    else
                    {
                        ContentReleaseSchedulePolicy.RequireUnchangedBaseline(current, target);
                    }
                    await validatePrecommitAsync(target, now, cancellationToken);
                    // Do not commit a window that expired while its dependencies were checked.
                    now = utcNow();
                    if (now >= schedule.EndsAtUtc) throw new ContentReleaseScheduleConflictException();
                    var published = target.Publish("content-schedule", now);
                    var activeIndex = revisions.FindIndex(r => r.State == ContentReleaseState.Published);
                    if (activeIndex >= 0)
                        revisions[activeIndex] = revisions[activeIndex].Retire("content-schedule", now);
                    if (composition is null) revisions[targetIndex] = published;
                    else revisions.Add(published);
                    schedules[scheduleIndex] = schedule with
                    {
                        ActivatedAtUtc = now,
                        ActivatedRevisionId = published.RevisionId
                    };
                }
                return ResolveCurrent(revisions.SingleOrDefault(r => r.State == ContentReleaseState.Published), now);
            }
            finally { gate.Release(); }
        }
        finally { InMemoryEventCommerceCoordinator.Gate.Release(); }
    }

    private ContentReleaseScheduledResolution ResolveCurrent(ContentReleaseRevision? current, DateTimeOffset now) =>
        new(current, now, current is not null && schedules.Any(s =>
            (s.ActivatedRevisionId ?? s.RevisionId) == current.RevisionId &&
            s.ActivatedAtUtc is not null && s.CancelledAtUtc is null && s.EndsAtUtc <= now));

    internal static void ValidateCancellation(ContentReleaseSchedule schedule, string actor, DateTimeOffset at)
    {
        if (schedule.ActivatedAtUtc is not null || schedule.CancelledAtUtc is not null)
            throw new ContentReleaseScheduleConflictException();
        if (string.IsNullOrWhiteSpace(actor) || actor.Length > 160 || at.Offset != TimeSpan.Zero || at < schedule.ScheduledAtUtc)
            throw new ArgumentException("Invalid schedule cancellation.");
    }
}
