using LostFlag.Server.Application;

namespace LostFlag.Server.Storage;

public enum ContentReleaseScheduleState { Pending, Due, Active, Expired, Missed, Cancelled }

public sealed record ContentReleaseSchedule(
    Guid RevisionId,
    DateTimeOffset StartsAtUtc,
    DateTimeOffset EndsAtUtc,
    DateTimeOffset ScheduledAtUtc,
    string ScheduledBy,
    DateTimeOffset? ActivatedAtUtc = null,
    DateTimeOffset? CancelledAtUtc = null,
    string? CancelledBy = null,
    bool ActivityOnly = false,
    Guid? ActivatedRevisionId = null)
{
    public ContentReleaseScheduleState StateAt(DateTimeOffset now) => CancelledAtUtc is not null
        ? ContentReleaseScheduleState.Cancelled
        : now >= EndsAtUtc
            ? ActivatedAtUtc is null ? ContentReleaseScheduleState.Missed : ContentReleaseScheduleState.Expired
            : ActivatedAtUtc is not null ? ContentReleaseScheduleState.Active
                : now >= StartsAtUtc ? ContentReleaseScheduleState.Due : ContentReleaseScheduleState.Pending;

    public void Validate()
    {
        if (RevisionId == Guid.Empty || StartsAtUtc == default || EndsAtUtc == default ||
            ScheduledAtUtc == default || StartsAtUtc.Offset != TimeSpan.Zero ||
            EndsAtUtc.Offset != TimeSpan.Zero || ScheduledAtUtc.Offset != TimeSpan.Zero ||
            EndsAtUtc <= StartsAtUtc || StartsAtUtc <= ScheduledAtUtc ||
            string.IsNullOrWhiteSpace(ScheduledBy) || ScheduledBy.Length > 160 ||
            ActivatedAtUtc is not null || ActivatedRevisionId is not null ||
            CancelledAtUtc is not null || CancelledBy is not null)
            throw new ArgumentException("Invalid content-release schedule.");
    }
}

public sealed record ContentReleaseScheduledResolution(
    ContentReleaseRevision? Revision,
    DateTimeOffset ResolvedAtUtc,
    bool ActivityExpired = false);

public sealed class ContentReleaseScheduleConflictException() : InvalidOperationException(
    "The content-release schedule overlaps an existing window or cannot be changed.");

public interface IContentReleaseScheduleStore
{
    Task<ContentReleaseScheduledResolution> ReadPublishedResolutionAsync(
        Func<DateTimeOffset> utcNow, CancellationToken cancellationToken);

    Task<IReadOnlyList<ContentReleaseSchedule>> ListSchedulesAsync(CancellationToken cancellationToken);

    Task<ContentReleaseSchedule> ScheduleAsync(
        ContentReleaseSchedule schedule,
        Func<ContentReleaseRevision, CancellationToken, Task> validatePrecommitAsync,
        CancellationToken cancellationToken);

    Task<ContentReleaseSchedule> CancelScheduleAsync(
        Guid revisionId, string cancelledBy, DateTimeOffset cancelledAtUtc,
        CancellationToken cancellationToken);

    Task<ContentReleaseScheduledResolution> ResolveScheduledAsync(
        Func<DateTimeOffset> utcNow,
        Func<ContentReleaseRevision, DateTimeOffset, CancellationToken, Task> validatePrecommitAsync,
        CancellationToken cancellationToken);
}

internal static class ContentReleaseSchedulePolicy
{
    internal static IReadOnlyList<ContentReleaseRevision> ComposeActivityPublication(
        ContentReleaseRevision target, ContentReleaseRevision current, DateTimeOffset at)
    {
        var draft = target.CreateActivityDraftOn(current, at);
        var imported = draft.Advance(ContentReleaseState.Imported, "content-schedule", at, null, null);
        var evidence = $"content-schedule:activity:{target.RevisionId:D}:static:{current.RevisionId:D}";
        var resources = imported.Advance(ContentReleaseState.ResourceComplete, "content-schedule", at,
            new ContentReleaseEvidence(evidence, at), null);
        var verified = resources.Advance(ContentReleaseState.ProtocolVerified, "content-schedule", at,
            null, new ContentReleaseEvidence(evidence + ":activation-validated", at));
        return [draft, imported, resources, verified];
    }

    internal static void RequireUnchangedBaseline(ContentReleaseRevision? current, ContentReleaseRevision target)
    {
        if (current is null) return;
        var source = current.Snapshot;
        var next = target.Snapshot;
        var sameShop = ShopReleaseRevisionBundle.TryParse(source.ShopRevision, out var sourceShop) &&
            ShopReleaseRevisionBundle.TryParse(next.ShopRevision, out var nextShop)
            ? sourceShop!.ProductRevision == nextShop!.ProductRevision
            : source.ShopRevision == next.ShopRevision;
        // An activity cutover must not restore an older non-activity publication.
        if (source.ClientRevision != next.ClientRevision || source.MasterRevision != next.MasterRevision ||
            source.ResourceRevision != next.ResourceRevision || source.TranslationRevision != next.TranslationRevision ||
            source.MainlineRevision != next.MainlineRevision || source.GachaRevision != next.GachaRevision ||
            source.TrainingRevision != next.TrainingRevision || source.PlayerGrowthRevision != next.PlayerGrowthRevision ||
            !sameShop)
            throw new ContentReleaseScheduleConflictException();
    }
}
