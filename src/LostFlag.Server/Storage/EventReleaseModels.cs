namespace LostFlag.Server.Storage;

internal static class InMemoryEventCommerceCoordinator
{
    public static SemaphoreSlim Gate { get; } = new(1, 1);
}

public static class EventReleasePolicy
{
    private static readonly IReadOnlySet<int> FollowupEventGroupIds = new HashSet<int>
    {
        7, 8, 9, 11, 13, 14, 15, 17, 19, 21, 23, 25, 27, 29, 31, 33,
        35, 37, 39, 41, 43, 45, 47, 49, 51, 53, 55, 57, 59, 61, 63,
        65, 69, 71, 72, 75, 77, 78, 80, 81, 83, 84, 85, 87, 88, 91, 92, 93
    };

    public static bool IsFollowupEventGroup(int eventGroupId) =>
        FollowupEventGroupIds.Contains(eventGroupId);

    public static bool IsPublishable(int eventGroupId) =>
        eventGroupId is >= 1 and <= 5 || IsFollowupEventGroup(eventGroupId);

    public static bool CanAdvance(
        EventContentState currentState,
        EventContentState targetState) =>
        (currentState, targetState) switch
        {
            (EventContentState.Imported, EventContentState.ResourceComplete) => true,
            (EventContentState.ResourceComplete, EventContentState.ProtocolVerified) => true,
            _ => false
        };

    public static bool HasValidEvidence(EventReleaseEvidence? evidence) =>
        evidence is not null &&
        !string.IsNullOrWhiteSpace(evidence.EvidenceReference) &&
        evidence.VerifiedAtUtc != default &&
        evidence.VerifiedAtUtc.Offset == TimeSpan.Zero;

    public static bool IsReadyForProjection(EventReleaseRevision revision) =>
        revision.ContentState == EventContentState.Published &&
        HasValidEvidence(revision.ResourceEvidence) &&
        HasValidEvidence(revision.ProtocolEvidence);

    public static void EnsureResourceEvidence(EventReleaseEvidence? evidence)
    {
        if (!HasValidEvidence(evidence))
        {
            throw new EventReleaseResourceEvidenceRequiredException();
        }
    }

    public static void EnsureProtocolEvidence(EventReleaseEvidence? evidence)
    {
        if (!HasValidEvidence(evidence))
        {
            throw new EventReleaseProtocolEvidenceRequiredException();
        }
    }

    public static EventReleaseRevision Snapshot(
        RecoveredEventGroup group,
        EventUnlockPolicy unlockPolicy,
        DateTimeOffset createdAtUtc,
        IReadOnlyCollection<int>? publishedStageIds = null,
        IReadOnlyCollection<int>? publishedExhibitionStageIds = null,
        IReadOnlyCollection<int>? publishedEpisodeIds = null)
    {
        if (!Enum.IsDefined(unlockPolicy))
        {
            throw new ArgumentOutOfRangeException(nameof(unlockPolicy));
        }

        return new EventReleaseRevision(
            Guid.NewGuid(),
            group.EventGroupId,
            group.EventTopGroupId,
            group.RootEvent.EventId,
            group.RootEvent.ChapterEntry.ChapterId,
            EventContentState.Imported,
            unlockPolicy,
            SnapshotIds(
                publishedStageIds,
                group.Stages
                    .OrderBy(stage => stage.StageNo)
                    .ThenBy(stage => stage.StageId)
                    .Select(stage => stage.StageId),
                "stage"),
            SnapshotIds(
                publishedExhibitionStageIds,
                group.ExhibitionStages
                    .OrderBy(stage => stage.ExhibitionStageId)
                    .Select(stage => stage.ExhibitionStageId),
                "exhibition stage"),
            SnapshotIds(
                publishedEpisodeIds,
                group.Episodes
                    .OrderBy(episode => episode.EpisodeId)
                    .Select(episode => episode.EpisodeId),
                "episode"),
            createdAtUtc);
    }

    private static IReadOnlyList<int> SnapshotIds(
        IReadOnlyCollection<int>? selectedIds,
        IEnumerable<int> availableIds,
        string label)
    {
        var available = availableIds.ToArray();
        var availableSet = available.ToHashSet();
        var selected = selectedIds?.ToArray() ?? available;
        if (selected.Any(id => id <= 0) || selected.Distinct().Count() != selected.Length)
        {
            throw new ArgumentException($"Published {label} IDs must be positive and unique.");
        }

        if (selected.Any(id => !availableSet.Contains(id)))
        {
            throw new ArgumentException($"Published {label} IDs must belong to the recovered event group.");
        }

        var selectedSet = selected.ToHashSet();
        return Array.AsReadOnly(available.Where(selectedSet.Contains).ToArray());
    }
}

public enum EventContentState
{
    Imported = 10,
    ResourceComplete = 20,
    ProtocolVerified = 30,
    Published = 40
}

public enum EventUnlockPolicy
{
    Prerequisites = 0,
    DirectView = 1
}

/// <summary>
/// Stable operator-supplied reference to a completed release validation and
/// the time it was verified. Resource and protocol evidence are persisted
/// separately on a revision so a later state transition can re-check them.
/// </summary>
public sealed record EventReleaseEvidence(
    string EvidenceReference,
    DateTimeOffset VerifiedAtUtc);

/// <summary>
/// Catalog snapshot of one recovered event group at the time an operator
/// creates a release draft. The catalog identity remains fixed while
/// readiness state and its evidence are recorded through the release flow.
/// </summary>
public sealed record EventReleaseRevision(
    Guid RevisionId,
    int EventGroupId,
    int EventTopGroupId,
    int RootEventId,
    int RootChapterId,
    EventContentState ContentState,
    EventUnlockPolicy UnlockPolicy,
    IReadOnlyList<int> PublishedStageIds,
    IReadOnlyList<int> PublishedExhibitionStageIds,
    IReadOnlyList<int> PublishedEpisodeIds,
    DateTimeOffset CreatedAtUtc,
    EventReleaseEvidence? ResourceEvidence = null,
    EventReleaseEvidence? ProtocolEvidence = null);

/// <summary>
/// A scheduled publication of an immutable revision. Retiring a deployment
/// closes its effective window without altering the revision it references.
/// </summary>
public sealed record EventReleaseDeployment(
    Guid DeploymentId,
    Guid RevisionId,
    int EventGroupId,
    DateTimeOffset StartsAtUtc,
    DateTimeOffset EndsAtUtc,
    DateTimeOffset PublishedAtUtc,
    DateTimeOffset? RetiredAtUtc,
    Guid? ReplacesDeploymentId)
{
    public DateTimeOffset EffectiveEndsAtUtc =>
        RetiredAtUtc is { } retiredAt && retiredAt < EndsAtUtc
            ? retiredAt
            : EndsAtUtc;

    public bool IsCurrentAt(DateTimeOffset nowUtc) =>
        StartsAtUtc <= nowUtc && nowUtc < EffectiveEndsAtUtc;
}

public interface IEventReleaseStore
{
    string ProviderName { get; }

    Task InitializeAsync(CancellationToken cancellationToken);

    Task<EventReleaseRevision> CreateDraftRevisionAsync(
        int eventGroupId,
        DateTimeOffset createdAtUtc,
        CancellationToken cancellationToken,
        EventUnlockPolicy unlockPolicy = EventUnlockPolicy.Prerequisites,
        IReadOnlyCollection<int>? publishedStageIds = null,
        IReadOnlyCollection<int>? publishedExhibitionStageIds = null,
        IReadOnlyCollection<int>? publishedEpisodeIds = null);

    Task<EventReleaseRevision?> GetRevisionAsync(
        Guid revisionId,
        CancellationToken cancellationToken);

    Task<EventReleaseRevision> AdvanceRevisionAsync(
        Guid revisionId,
        EventContentState targetState,
        CancellationToken cancellationToken,
        EventReleaseEvidence? resourceEvidence = null,
        EventReleaseEvidence? protocolEvidence = null);

    Task<EventReleaseDeployment> PublishAsync(
        Guid revisionId,
        DateTimeOffset startsAtUtc,
        DateTimeOffset endsAtUtc,
        DateTimeOffset publishedAtUtc,
        CancellationToken cancellationToken);

    Task<EventReleaseDeployment> RetireAsync(
        Guid deploymentId,
        DateTimeOffset retiredAtUtc,
        CancellationToken cancellationToken);

    Task<EventReleaseDeployment> RetireAndRecordPreparationRecoveryAsync(
        string releaseId,
        Guid deploymentId,
        DateTimeOffset retiredAtUtc,
        CancellationToken cancellationToken);

    Task<EventReleaseDeployment?> RecoverPreparationDeploymentAsync(
        string releaseId,
        Guid revisionId,
        DateTimeOffset configuredStartsAtUtc,
        DateTimeOffset configuredEndsAtUtc,
        DateTimeOffset recoveredAtUtc,
        CancellationToken cancellationToken);

    /// <summary>
    /// Publishes a fresh deployment for an older immutable revision. If a
    /// deployment is current at the replacement start, it is retired at that
    /// exact boundary before the replacement is inserted.
    /// </summary>
    Task<EventReleaseDeployment> RollbackAsync(
        Guid revisionId,
        DateTimeOffset startsAtUtc,
        DateTimeOffset endsAtUtc,
        DateTimeOffset publishedAtUtc,
        CancellationToken cancellationToken);

    Task<EventReleaseDeployment?> GetCurrentAsync(
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<EventReleaseRevision>> ListRevisionsAsync(
        CancellationToken cancellationToken);

    Task<IReadOnlyList<EventReleaseDeployment>> ListDeploymentHistoryAsync(
        CancellationToken cancellationToken);
}

public sealed class EventReleaseWindowConflictException : InvalidOperationException
{
    public EventReleaseWindowConflictException()
        : base("Event release deployment windows must not overlap.")
    {
    }
}

public sealed class EventReleaseNotPublishableException(int eventGroupId) : InvalidOperationException(
    $"Event group {eventGroupId} is retained as historical evidence and cannot be published.")
{
    public int EventGroupId { get; } = eventGroupId;
}

public sealed class EventReleaseRevisionNotFoundException : InvalidOperationException
{
    public EventReleaseRevisionNotFoundException()
        : base("Event release revision was not found.")
    {
    }
}

public sealed class EventReleaseInvalidStateTransitionException(
    EventContentState currentState,
    EventContentState targetState) : InvalidOperationException(
    $"Event release revision cannot advance from {currentState} to {targetState}.")
{
    public EventContentState CurrentState { get; } = currentState;

    public EventContentState TargetState { get; } = targetState;
}

public sealed class EventReleaseNotReadyToPublishException(EventContentState currentState) :
    InvalidOperationException(
        $"Only protocol-verified event revisions can be published; current state is {currentState}.")
{
    public EventContentState CurrentState { get; } = currentState;
}

public sealed class EventReleaseResourceEvidenceRequiredException : InvalidOperationException
{
    public EventReleaseResourceEvidenceRequiredException()
        : base("Event release revisions require valid resource evidence before they can advance or publish.")
    {
    }
}

public sealed class EventReleaseProtocolEvidenceRequiredException : InvalidOperationException
{
    public EventReleaseProtocolEvidenceRequiredException()
        : base("Event release revisions require valid protocol evidence before they can advance or publish.")
    {
    }
}

public sealed class EventReleaseNotRollbackableException(EventContentState currentState) :
    InvalidOperationException(
        $"Only previously published event revisions can be rolled back; current state is {currentState}.")
{
    public EventContentState CurrentState { get; } = currentState;
}
