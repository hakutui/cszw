using LostFlag.Server.Storage;

namespace LostFlag.Server.Application;

/// <summary>
/// Selects the event revision that is allowed by both the active deployment
/// window and the current immutable content release.
/// </summary>
internal static class EventReleaseSelectionResolver
{
    public static async Task<EventReleaseSelection> ResolveAsync(
        IEventReleaseStore releases,
        IContentReleaseStore? contentReleases,
        RecoveredEventCatalog catalog,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken,
        bool requirePublishedContentRelease = false)
    {
        var contentRelease = contentReleases is null
            ? null
            : await contentReleases.GetPublishedAsync(cancellationToken);
        var requiresContentBinding = contentRelease is not null || requirePublishedContentRelease;
        Guid? activityRevisionId = null;

        if (requirePublishedContentRelease && contentRelease is null)
        {
            return EventReleaseSelection.Rejected(null, null);
        }

        if (contentRelease is not null)
        {
            if (!Guid.TryParseExact(
                    contentRelease.Snapshot.ActivityRevision,
                    "D",
                    out var parsedActivityRevisionId))
            {
                return EventReleaseSelection.Rejected(
                    contentRelease.RevisionId,
                    activityRevisionId);
            }

            activityRevisionId = parsedActivityRevisionId;
        }

        var deployment = await releases.GetCurrentAsync(nowUtc, cancellationToken);
        if (contentReleases is not null)
        {
            var confirmedContentRelease = await contentReleases.GetPublishedAsync(cancellationToken);
            if (confirmedContentRelease?.RevisionId != contentRelease?.RevisionId)
            {
                return EventReleaseSelection.Rejected(
                    confirmedContentRelease?.RevisionId ?? contentRelease?.RevisionId,
                    null);
            }
        }

        if (requiresContentBinding &&
            (deployment is null || deployment.RevisionId != activityRevisionId))
        {
            return EventReleaseSelection.Rejected(
                contentRelease!.RevisionId,
                activityRevisionId);
        }

        return await ValidateAsync(
            releases,
            catalog,
            deployment,
            contentRelease?.RevisionId,
            activityRevisionId,
            requiresContentBinding,
            cancellationToken);
    }

    /// <summary>
    /// Resolves an event against the content-release snapshot that was already
    /// read for the current protocol request. The protocol executor reads that
    /// snapshot before it resolves the compatibility clock, so reading it
    /// again here only adds database round trips and can never improve the
    /// request's consistency boundary.
    /// </summary>
    public static async Task<EventReleaseSelection> ResolveWithPreloadedContentReleaseAsync(
        IEventReleaseStore releases,
        RecoveredEventCatalog catalog,
        ContentReleaseRevision? contentRelease,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken,
        bool requirePublishedContentRelease = false)
    {
        var requiresContentBinding = contentRelease is not null || requirePublishedContentRelease;
        Guid? activityRevisionId = null;

        if (requirePublishedContentRelease && contentRelease is null)
        {
            return EventReleaseSelection.Rejected(null, null);
        }
        if (contentRelease is not null)
        {
            if (!Guid.TryParseExact(
                    contentRelease.Snapshot.ActivityRevision,
                    "D",
                    out var parsedActivityRevisionId))
            {
                return EventReleaseSelection.Rejected(
                    contentRelease.RevisionId,
                    activityRevisionId);
            }

            activityRevisionId = parsedActivityRevisionId;
        }

        var deployment = await releases.GetCurrentAsync(nowUtc, cancellationToken);
        if (requiresContentBinding &&
            (deployment is null || deployment.RevisionId != activityRevisionId))
        {
            return EventReleaseSelection.Rejected(
                contentRelease!.RevisionId,
                activityRevisionId);
        }

        return await ValidateAsync(
            releases,
            catalog,
            deployment,
            contentRelease?.RevisionId,
            activityRevisionId,
            requiresContentBinding,
            cancellationToken);
    }

    public static Task<EventReleaseSelection> ResolveSnapshotAsync(
        IEventReleaseStore releases,
        RecoveredEventCatalog catalog,
        EventCompatibilitySnapshot snapshot,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (snapshot.RequiresContentRelease &&
            (snapshot.ContentReleaseRevisionId is null ||
             snapshot.ActivityRevisionId is null ||
             snapshot.Deployment is null ||
             snapshot.Deployment.RevisionId != snapshot.ActivityRevisionId))
        {
            return Task.FromResult(EventReleaseSelection.Rejected(
                snapshot.ContentReleaseRevisionId,
                snapshot.ActivityRevisionId));
        }

        if (snapshot.ResolvedRevision is not null)
        {
            return Task.FromResult(
                ValidateResolvedSnapshot(
                    catalog,
                    snapshot.Deployment,
                    snapshot.ResolvedRevision,
                    snapshot.ContentReleaseRevisionId,
                    snapshot.ActivityRevisionId,
                    snapshot.RequiresContentRelease));
        }

        return ValidateAsync(
            releases,
            catalog,
            snapshot.Deployment,
            snapshot.ContentReleaseRevisionId,
            snapshot.ActivityRevisionId,
            snapshot.RequiresContentRelease,
            cancellationToken);
    }

    private static EventReleaseSelection ValidateResolvedSnapshot(
        RecoveredEventCatalog catalog,
        EventReleaseDeployment? deployment,
        EventReleaseRevision revision,
        Guid? contentReleaseRevisionId,
        Guid? activityRevisionId,
        bool requiresContentBinding)
    {
        if (deployment is null ||
            revision.RevisionId != deployment.RevisionId ||
            !EventReleasePolicy.IsPublishable(deployment.EventGroupId) ||
            !EventReleasePolicy.IsReadyForProjection(revision) ||
            revision.EventGroupId != deployment.EventGroupId ||
            !catalog.TryGetGroup(deployment.EventGroupId, out var group) ||
            group is null ||
            revision.EventTopGroupId != group.EventTopGroupId ||
            revision.RootEventId != group.RootEvent.EventId ||
            revision.RootChapterId != group.RootEvent.ChapterEntry.ChapterId)
        {
            return new EventReleaseSelection(
                null,
                null,
                contentReleaseRevisionId,
                activityRevisionId,
                requiresContentBinding);
        }

        return new EventReleaseSelection(
            deployment,
            revision,
            contentReleaseRevisionId,
            activityRevisionId,
            requiresContentBinding);
    }

    private static async Task<EventReleaseSelection> ValidateAsync(
        IEventReleaseStore releases,
        RecoveredEventCatalog catalog,
        EventReleaseDeployment? deployment,
        Guid? contentReleaseRevisionId,
        Guid? activityRevisionId,
        bool requiresContentBinding,
        CancellationToken cancellationToken)
    {
        if (deployment is null)
        {
            return new EventReleaseSelection(
                null,
                null,
                contentReleaseRevisionId,
                activityRevisionId,
                requiresContentBinding);
        }

        var revision = await releases.GetRevisionAsync(
            deployment.RevisionId,
            cancellationToken);
        if (revision is null ||
            !EventReleasePolicy.IsPublishable(deployment.EventGroupId) ||
            !EventReleasePolicy.IsReadyForProjection(revision) ||
            revision.EventGroupId != deployment.EventGroupId ||
            !catalog.TryGetGroup(deployment.EventGroupId, out var group) ||
            group is null ||
            revision.EventTopGroupId != group.EventTopGroupId ||
            revision.RootEventId != group.RootEvent.EventId ||
            revision.RootChapterId != group.RootEvent.ChapterEntry.ChapterId)
        {
            return new EventReleaseSelection(
                null,
                null,
                contentReleaseRevisionId,
                activityRevisionId,
                requiresContentBinding);
        }

        return new EventReleaseSelection(
            deployment,
            revision,
            contentReleaseRevisionId,
            activityRevisionId,
            requiresContentBinding);
    }
}

internal sealed record EventReleaseSelection(
    EventReleaseDeployment? Deployment,
    EventReleaseRevision? Revision,
    Guid? ContentReleaseRevisionId,
    Guid? ActivityRevisionId,
    bool RequiresContentRelease)
{
    public bool IsResolved => Deployment is not null && Revision is not null;

    public static EventReleaseSelection Rejected(
        Guid? contentReleaseRevisionId,
        Guid? activityRevisionId) =>
        new(
            null,
            null,
            contentReleaseRevisionId,
            activityRevisionId,
            true);
}
