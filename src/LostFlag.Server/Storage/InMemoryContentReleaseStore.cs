namespace LostFlag.Server.Storage;

/// <summary>
/// Process-local content-release history for development and tests. One lock
/// covers every operation, including the publish handover of the active entry.
/// </summary>
public sealed partial class InMemoryContentReleaseStore : IContentReleaseStore, IContentReleaseScheduleStore
{
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly List<ContentReleaseRevision> revisions = [];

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

    public async Task<ContentReleaseRevision> CreateDraftAsync(
        ContentReleaseSnapshot snapshot,
        string createdBy,
        DateTimeOffset createdAtUtc,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var draft = ContentReleaseRevision.CreateDraft(snapshot, createdBy, createdAtUtc);

        await gate.WaitAsync(cancellationToken);
        try
        {
            EnsureReleaseIdAvailable(draft.Snapshot.ReleaseId);
            revisions.Add(draft);
            return draft;
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<ContentReleaseRevision?> GetAsync(
        Guid revisionId,
        CancellationToken cancellationToken)
    {
        EnsureRevisionId(revisionId);
        await gate.WaitAsync(cancellationToken);
        try
        {
            return revisions.SingleOrDefault(revision => revision.RevisionId == revisionId);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<IReadOnlyList<ContentReleaseRevision>> ListAsync(
        CancellationToken cancellationToken)
    {
        await gate.WaitAsync(cancellationToken);
        try
        {
            return revisions
                .OrderByDescending(revision => revision.CreatedAtUtc)
                .ThenByDescending(revision => revision.RevisionId)
                .ToArray();
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<ContentReleaseRevision> AdvanceAsync(
        Guid revisionId,
        ContentReleaseState targetState,
        string changedBy,
        DateTimeOffset changedAtUtc,
        ContentReleaseEvidence? resourceEvidence,
        ContentReleaseEvidence? protocolEvidence,
        CancellationToken cancellationToken)
    {
        EnsureRevisionId(revisionId);
        await gate.WaitAsync(cancellationToken);
        try
        {
            var index = RequireRevisionIndex(revisionId);
            var advanced = revisions[index].Advance(
                targetState,
                changedBy,
                changedAtUtc,
                resourceEvidence,
                protocolEvidence);
            revisions[index] = advanced;
            return advanced;
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<ContentReleaseRevision> PublishAsync(
        Guid revisionId,
        string publishedBy,
        DateTimeOffset publishedAtUtc,
        CancellationToken cancellationToken)
    {
        var transition = await PublishCoreAsync(
            revisionId,
            publishedBy,
            publishedAtUtc,
            null,
            cancellationToken);
        return transition.Published;
    }

    public Task<ContentReleasePublicationTransition> PublishValidatedAsync(
        Guid revisionId,
        string publishedBy,
        DateTimeOffset publishedAtUtc,
        Func<CancellationToken, Task> validatePrecommitAsync,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(validatePrecommitAsync);
        return PublishCoreAsync(
            revisionId,
            publishedBy,
            publishedAtUtc,
            validatePrecommitAsync,
            cancellationToken);
    }

    private async Task<ContentReleasePublicationTransition> PublishCoreAsync(
        Guid revisionId,
        string publishedBy,
        DateTimeOffset publishedAtUtc,
        Func<CancellationToken, Task>? validatePrecommitAsync,
        CancellationToken cancellationToken)
    {
        EnsureRevisionId(revisionId);
        await InMemoryEventCommerceCoordinator.Gate.WaitAsync(cancellationToken);
        try
        {
            await gate.WaitAsync(cancellationToken);
            try
            {
                var targetIndex = RequireRevisionIndex(revisionId);
                if (schedules.Any(s => s.RevisionId == revisionId && s.ActivatedAtUtc is null && s.CancelledAtUtc is null))
                    throw new ContentReleaseScheduleConflictException();
                var published = revisions[targetIndex].Publish(publishedBy, publishedAtUtc);
                if (validatePrecommitAsync is not null)
                {
                    await validatePrecommitAsync(cancellationToken);
                }

                var activeIndex = revisions.FindIndex(
                    revision => revision.State == ContentReleaseState.Published);
                ContentReleaseRevision? retired = null;
                if (activeIndex >= 0)
                {
                    retired = revisions[activeIndex].Retire(publishedBy, publishedAtUtc);
                    revisions[activeIndex] = retired;
                }

                revisions[targetIndex] = published;
                return new ContentReleasePublicationTransition(published, retired);
            }
            finally
            {
                gate.Release();
            }
        }
        finally
        {
            InMemoryEventCommerceCoordinator.Gate.Release();
        }
    }

    public async Task<ContentReleaseRevision> RetireAsync(
        Guid revisionId,
        string retiredBy,
        DateTimeOffset retiredAtUtc,
        CancellationToken cancellationToken)
    {
        EnsureRevisionId(revisionId);
        await gate.WaitAsync(cancellationToken);
        try
        {
            var index = RequireRevisionIndex(revisionId);
            var retired = revisions[index].Retire(retiredBy, retiredAtUtc);
            revisions[index] = retired;
            return retired;
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<ContentReleaseRevision> CreateRollbackDraftAsync(
        Guid sourceRevisionId,
        string newReleaseId,
        string createdBy,
        DateTimeOffset createdAtUtc,
        CancellationToken cancellationToken)
    {
        EnsureRevisionId(sourceRevisionId);
        await gate.WaitAsync(cancellationToken);
        try
        {
            var source = revisions[RequireRevisionIndex(sourceRevisionId)];
            var draft = ContentReleaseRevision.CreateRollbackDraft(
                source,
                newReleaseId,
                createdBy,
                createdAtUtc);
            EnsureReleaseIdAvailable(draft.Snapshot.ReleaseId);
            revisions.Add(draft);
            return draft;
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<ContentReleaseRevision?> GetPublishedAsync(CancellationToken cancellationToken)
    {
        await gate.WaitAsync(cancellationToken);
        try
        {
            return revisions.SingleOrDefault(revision => revision.State == ContentReleaseState.Published);
        }
        finally
        {
            gate.Release();
        }
    }

    private int RequireRevisionIndex(Guid revisionId)
    {
        var index = revisions.FindIndex(revision => revision.RevisionId == revisionId);
        return index >= 0
            ? index
            : throw new ContentReleaseNotFoundException(revisionId);
    }

    private void EnsureReleaseIdAvailable(string releaseId)
    {
        if (revisions.Any(revision => string.Equals(
                revision.Snapshot.ReleaseId,
                releaseId,
                StringComparison.Ordinal)))
        {
            throw new ContentReleaseIdConflictException(releaseId);
        }
    }

    private static void EnsureRevisionId(Guid revisionId)
    {
        if (revisionId == Guid.Empty)
        {
            throw new ArgumentException("Revision ID is required.", nameof(revisionId));
        }
    }
}
