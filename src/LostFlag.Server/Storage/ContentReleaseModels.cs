using LostFlag.Server.Application;

namespace LostFlag.Server.Storage;

/// <summary>
/// Lifecycle of an immutable content snapshot. Publishing and retirement are
/// explicit operations so a revision cannot bypass its evidence gates.
/// </summary>
public enum ContentReleaseState
{
    Draft = 0,
    Imported = 10,
    ResourceComplete = 20,
    ProtocolVerified = 30,
    Published = 40,
    Retired = 50
}

/// <summary>
/// Immutable version tuple consumed by a client release. It deliberately has
/// no behavior beyond validating and retaining the exact captured revisions.
/// </summary>
public sealed record ContentReleaseSnapshot
{
    public const string UnpublishedPlayerGrowthRevision = "battle-growth-unpublished/v1";

    public ContentReleaseSnapshot(
        string releaseId,
        string clientRevision,
        string masterRevision,
        string resourceRevision,
        string translationRevision,
        string mainlineRevision,
        string activityRevision,
        string gachaRevision,
        string shopRevision,
        string missionRevision,
        string rewardRevision,
        string trainingRevision = "training-unpublished/v1",
        string playerGrowthRevision = UnpublishedPlayerGrowthRevision)
    {
        ReleaseId = ContentReleaseValidation.RequiredText(releaseId, nameof(releaseId));
        ClientRevision = ContentReleaseValidation.RequiredText(clientRevision, nameof(clientRevision));
        MasterRevision = ContentReleaseValidation.RequiredText(masterRevision, nameof(masterRevision));
        ResourceRevision = ContentReleaseValidation.RequiredText(resourceRevision, nameof(resourceRevision));
        TranslationRevision = ContentReleaseValidation.RequiredText(translationRevision, nameof(translationRevision));
        MainlineRevision = ContentReleaseValidation.RequiredText(
            mainlineRevision,
            nameof(mainlineRevision),
            maximumLength: 256);
        ActivityRevision = ContentReleaseValidation.RequiredText(activityRevision, nameof(activityRevision));
        GachaRevision = ContentReleaseValidation.RequiredText(gachaRevision, nameof(gachaRevision));
        ShopRevision = ContentReleaseValidation.RequiredText(shopRevision, nameof(shopRevision));
        MissionRevision = ContentReleaseValidation.RequiredText(missionRevision, nameof(missionRevision));
        RewardRevision = ContentReleaseValidation.RequiredText(rewardRevision, nameof(rewardRevision));
        TrainingRevision = ContentReleaseValidation.RequiredText(
            trainingRevision,
            nameof(trainingRevision));
        PlayerGrowthRevision = ContentReleaseValidation.RequiredText(
            playerGrowthRevision,
            nameof(playerGrowthRevision));
    }

    public string ReleaseId { get; }

    public string ClientRevision { get; }

    public string MasterRevision { get; }

    public string ResourceRevision { get; }

    public string TranslationRevision { get; }

    public string MainlineRevision { get; }

    public string ActivityRevision { get; }

    public string GachaRevision { get; }

    public string ShopRevision { get; }

    public string MissionRevision { get; }

    public string RewardRevision { get; }

    public string TrainingRevision { get; }

    public string PlayerGrowthRevision { get; }

    internal ContentReleaseSnapshot Copy(string releaseId) => new(
        releaseId,
        ClientRevision,
        MasterRevision,
        ResourceRevision,
        TranslationRevision,
        MainlineRevision,
        ActivityRevision,
        GachaRevision,
        ShopRevision,
        MissionRevision,
        RewardRevision,
        TrainingRevision,
        PlayerGrowthRevision);
}

/// <summary>
/// Operator-verifiable proof that one release gate was completed.
/// </summary>
public sealed record ContentReleaseEvidence
{
    public ContentReleaseEvidence(string evidenceReference, DateTimeOffset verifiedAtUtc)
    {
        EvidenceReference = ContentReleaseValidation.RequiredText(
            evidenceReference,
            nameof(evidenceReference),
            400);
        VerifiedAtUtc = ContentReleaseValidation.RequiredUtc(verifiedAtUtc, nameof(verifiedAtUtc));
    }

    public string EvidenceReference { get; }

    public DateTimeOffset VerifiedAtUtc { get; }
}

/// <summary>
/// Immutable history entry for a content-release snapshot. State transitions
/// create a replacement record with the same revision identity.
/// </summary>
public sealed record ContentReleaseRevision
{
    internal ContentReleaseRevision(
        Guid revisionId,
        Guid? basedOnRevisionId,
        ContentReleaseSnapshot snapshot,
        ContentReleaseState state,
        DateTimeOffset createdAtUtc,
        string createdBy,
        DateTimeOffset stateChangedAtUtc,
        string stateChangedBy,
        ContentReleaseEvidence? resourceEvidence,
        ContentReleaseEvidence? protocolEvidence,
        DateTimeOffset? publishedAtUtc,
        DateTimeOffset? retiredAtUtc)
    {
        if (revisionId == Guid.Empty)
        {
            throw new ArgumentException("Revision ID is required.", nameof(revisionId));
        }

        if (basedOnRevisionId == Guid.Empty)
        {
            throw new ArgumentException("Based-on revision ID cannot be empty.", nameof(basedOnRevisionId));
        }

        if (!Enum.IsDefined(state))
        {
            throw new ArgumentOutOfRangeException(nameof(state));
        }

        Snapshot = snapshot ?? throw new ArgumentNullException(nameof(snapshot));
        RevisionId = revisionId;
        BasedOnRevisionId = basedOnRevisionId;
        State = state;
        CreatedAtUtc = ContentReleaseValidation.RequiredUtc(createdAtUtc, nameof(createdAtUtc));
        CreatedBy = ContentReleaseValidation.RequiredText(createdBy, nameof(createdBy));
        StateChangedAtUtc = ContentReleaseValidation.RequiredUtc(
            stateChangedAtUtc,
            nameof(stateChangedAtUtc));
        StateChangedBy = ContentReleaseValidation.RequiredText(stateChangedBy, nameof(stateChangedBy));
        ResourceEvidence = resourceEvidence;
        ProtocolEvidence = protocolEvidence;
        PublishedAtUtc = publishedAtUtc is null
            ? null
            : ContentReleaseValidation.RequiredUtc(publishedAtUtc.Value, nameof(publishedAtUtc));
        RetiredAtUtc = retiredAtUtc is null
            ? null
            : ContentReleaseValidation.RequiredUtc(retiredAtUtc.Value, nameof(retiredAtUtc));

        ValidateLifecycle();
    }

    public Guid RevisionId { get; }

    public Guid? BasedOnRevisionId { get; }

    public ContentReleaseSnapshot Snapshot { get; }

    public ContentReleaseState State { get; }

    public DateTimeOffset CreatedAtUtc { get; }

    public string CreatedBy { get; }

    public DateTimeOffset StateChangedAtUtc { get; }

    public string StateChangedBy { get; }

    public ContentReleaseEvidence? ResourceEvidence { get; }

    public ContentReleaseEvidence? ProtocolEvidence { get; }

    public DateTimeOffset? PublishedAtUtc { get; }

    public DateTimeOffset? RetiredAtUtc { get; }

    internal static ContentReleaseRevision CreateDraft(
        ContentReleaseSnapshot snapshot,
        string createdBy,
        DateTimeOffset createdAtUtc) =>
        new(
            Guid.NewGuid(),
            null,
            snapshot,
            ContentReleaseState.Draft,
            createdAtUtc,
            createdBy,
            createdAtUtc,
            createdBy,
            null,
            null,
            null,
            null);

    internal ContentReleaseRevision Advance(
        ContentReleaseState targetState,
        string changedBy,
        DateTimeOffset changedAtUtc,
        ContentReleaseEvidence? resourceEvidence,
        ContentReleaseEvidence? protocolEvidence)
    {
        if (!ContentReleasePolicy.CanAdvance(State, targetState))
        {
            throw new ContentReleaseInvalidStateTransitionException(State, targetState);
        }

        var actor = ContentReleaseValidation.RequiredText(changedBy, nameof(changedBy));
        var changedAt = RequireForwardStateTime(changedAtUtc, nameof(changedAtUtc));

        return targetState switch
        {
            ContentReleaseState.Imported when resourceEvidence is null && protocolEvidence is null => With(
                targetState,
                changedAt,
                actor,
                null,
                null,
                null,
                null),
            ContentReleaseState.ResourceComplete when resourceEvidence is not null && protocolEvidence is null => With(
                targetState,
                changedAt,
                actor,
                resourceEvidence,
                null,
                null,
                null),
            ContentReleaseState.ProtocolVerified when resourceEvidence is null &&
                                                   protocolEvidence is not null &&
                                                   ResourceEvidence is not null => With(
                targetState,
                changedAt,
                actor,
                ResourceEvidence,
                protocolEvidence,
                null,
                null),
            ContentReleaseState.ResourceComplete =>
                throw new ContentReleaseResourceEvidenceRequiredException(),
            ContentReleaseState.ProtocolVerified =>
                throw new ContentReleaseProtocolEvidenceRequiredException(),
            _ => throw new ArgumentException(
                "Evidence can be supplied only at the corresponding release gate.",
                nameof(resourceEvidence))
        };
    }

    internal ContentReleaseRevision Publish(string publishedBy, DateTimeOffset publishedAtUtc)
    {
        if (State != ContentReleaseState.ProtocolVerified)
        {
            throw new ContentReleaseNotReadyToPublishException(State);
        }

        if (ResourceEvidence is null)
        {
            throw new ContentReleaseResourceEvidenceRequiredException();
        }

        if (ProtocolEvidence is null)
        {
            throw new ContentReleaseProtocolEvidenceRequiredException();
        }

        var actor = ContentReleaseValidation.RequiredText(publishedBy, nameof(publishedBy));
        var publishedAt = RequireForwardStateTime(publishedAtUtc, nameof(publishedAtUtc));

        return With(
            ContentReleaseState.Published,
            publishedAt,
            actor,
            ResourceEvidence,
            ProtocolEvidence,
            publishedAt,
            null);
    }

    internal ContentReleaseRevision Retire(string retiredBy, DateTimeOffset retiredAtUtc)
    {
        if (State != ContentReleaseState.Published || PublishedAtUtc is null)
        {
            throw new ContentReleaseNotPublishedException(State);
        }

        var actor = ContentReleaseValidation.RequiredText(retiredBy, nameof(retiredBy));
        var retiredAt = RequireForwardStateTime(retiredAtUtc, nameof(retiredAtUtc));
        if (retiredAt < PublishedAtUtc.Value)
        {
            throw new ArgumentException(
                "A release cannot be retired before it was published.",
                nameof(retiredAtUtc));
        }

        return With(
            ContentReleaseState.Retired,
            retiredAt,
            actor,
            ResourceEvidence,
            ProtocolEvidence,
            PublishedAtUtc,
            retiredAt);
    }

    /// <summary>
    /// Rebuilds an activity-only publication on top of the current static
    /// release. Calendar scheduling therefore does not depend on app/resource
    /// version strings, while the prepared activity references stay frozen.
    /// </summary>
    internal ContentReleaseRevision CreateActivityDraftOn(ContentReleaseRevision current, DateTimeOffset at)
    {
        ArgumentNullException.ThrowIfNull(current);
        if (State != ContentReleaseState.ProtocolVerified ||
            current.State != ContentReleaseState.Published)
        {
            throw new ContentReleaseScheduleConflictException();
        }

        var activityShop = ShopReleaseRevisionBundle.TryParse(Snapshot.ShopRevision, out var targetShop) &&
            ShopReleaseRevisionBundle.TryParse(current.Snapshot.ShopRevision, out var currentShop)
            ? ShopReleaseRevisionBundle.Create(targetShop!.EventShopRevisionId, currentShop!.ProductRevision)
            : Snapshot.ShopRevision;
        var snapshot = new ContentReleaseSnapshot(
            $"scheduled-{RevisionId:N}-{Guid.NewGuid():N}",
            current.Snapshot.ClientRevision,
            current.Snapshot.MasterRevision,
            current.Snapshot.ResourceRevision,
            current.Snapshot.TranslationRevision,
            current.Snapshot.MainlineRevision,
            Snapshot.ActivityRevision,
            current.Snapshot.GachaRevision,
            activityShop,
            Snapshot.MissionRevision,
            Snapshot.RewardRevision,
            current.Snapshot.TrainingRevision,
            current.Snapshot.PlayerGrowthRevision);
        return CreateDraft(snapshot, "content-schedule", at);
    }

    internal static ContentReleaseRevision CreateRollbackDraft(
        ContentReleaseRevision source,
        string newReleaseId,
        string createdBy,
        DateTimeOffset createdAtUtc)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (source.State is not (ContentReleaseState.Published or ContentReleaseState.Retired))
        {
            throw new ContentReleaseNotRollbackableException(source.State);
        }

        var createdAt = ContentReleaseValidation.RequiredUtc(createdAtUtc, nameof(createdAtUtc));
        if (createdAt < source.StateChangedAtUtc)
        {
            throw new ArgumentException(
                "A rollback draft cannot predate the source release state.",
                nameof(createdAtUtc));
        }

        return new ContentReleaseRevision(
            Guid.NewGuid(),
            source.RevisionId,
            source.Snapshot.Copy(newReleaseId),
            ContentReleaseState.Draft,
            createdAt,
            createdBy,
            createdAt,
            createdBy,
            null,
            null,
            null,
            null);
    }

    private ContentReleaseRevision With(
        ContentReleaseState state,
        DateTimeOffset stateChangedAtUtc,
        string stateChangedBy,
        ContentReleaseEvidence? resourceEvidence,
        ContentReleaseEvidence? protocolEvidence,
        DateTimeOffset? publishedAtUtc,
        DateTimeOffset? retiredAtUtc) =>
        new(
            RevisionId,
            BasedOnRevisionId,
            Snapshot,
            state,
            CreatedAtUtc,
            CreatedBy,
            stateChangedAtUtc,
            stateChangedBy,
            resourceEvidence,
            protocolEvidence,
            publishedAtUtc,
            retiredAtUtc);

    private void ValidateLifecycle()
    {
        if (StateChangedAtUtc < CreatedAtUtc)
        {
            throw new ArgumentException("A release state cannot predate its creation.");
        }

        if (ResourceEvidence is { } resourceEvidence &&
            resourceEvidence.VerifiedAtUtc > StateChangedAtUtc)
        {
            throw new ArgumentException("Resource evidence cannot be verified after the recorded state change.");
        }

        if (ProtocolEvidence is { } protocolEvidence &&
            protocolEvidence.VerifiedAtUtc > StateChangedAtUtc)
        {
            throw new ArgumentException("Protocol evidence cannot be verified after the recorded state change.");
        }

        switch (State)
        {
            case ContentReleaseState.Draft or ContentReleaseState.Imported:
                RequireNoEvidenceOrLifecycleTimestamps();
                break;
            case ContentReleaseState.ResourceComplete:
                if (ResourceEvidence is null)
                {
                    throw new ContentReleaseResourceEvidenceRequiredException();
                }

                if (ProtocolEvidence is not null)
                {
                    throw new ArgumentException("Protocol evidence is premature for a resource-complete revision.");
                }

                RequireNoLifecycleTimestamps();
                break;
            case ContentReleaseState.ProtocolVerified:
                if (ResourceEvidence is null)
                {
                    throw new ContentReleaseResourceEvidenceRequiredException();
                }

                if (ProtocolEvidence is null)
                {
                    throw new ContentReleaseProtocolEvidenceRequiredException();
                }

                RequireNoLifecycleTimestamps();
                break;
            case ContentReleaseState.Published:
                if (ResourceEvidence is null)
                {
                    throw new ContentReleaseResourceEvidenceRequiredException();
                }

                if (ProtocolEvidence is null)
                {
                    throw new ContentReleaseProtocolEvidenceRequiredException();
                }

                if (PublishedAtUtc is null || RetiredAtUtc is not null)
                {
                    throw new ArgumentException("Published revisions require only a published timestamp.");
                }

                break;
            case ContentReleaseState.Retired:
                if (ResourceEvidence is null)
                {
                    throw new ContentReleaseResourceEvidenceRequiredException();
                }

                if (ProtocolEvidence is null)
                {
                    throw new ContentReleaseProtocolEvidenceRequiredException();
                }

                if (PublishedAtUtc is null || RetiredAtUtc is null)
                {
                    throw new ArgumentException("Retired revisions require published and retired timestamps.");
                }

                if (RetiredAtUtc < PublishedAtUtc)
                {
                    throw new ArgumentException("A release cannot be retired before it was published.");
                }

                break;
        }
    }

    private DateTimeOffset RequireForwardStateTime(DateTimeOffset value, string parameterName)
    {
        var timestamp = ContentReleaseValidation.RequiredUtc(value, parameterName);
        if (timestamp < StateChangedAtUtc)
        {
            throw new ArgumentException(
                "A release state transition cannot predate the previous transition.",
                parameterName);
        }

        return timestamp;
    }

    private void RequireNoEvidenceOrLifecycleTimestamps()
    {
        if (ResourceEvidence is not null || ProtocolEvidence is not null)
        {
            throw new ArgumentException("Evidence is premature for this revision state.");
        }

        RequireNoLifecycleTimestamps();
    }

    private void RequireNoLifecycleTimestamps()
    {
        if (PublishedAtUtc is not null || RetiredAtUtc is not null)
        {
            throw new ArgumentException("Lifecycle timestamps are premature for this revision state.");
        }
    }
}

public interface IContentReleaseStore
{
    string ProviderName { get; }

    Task InitializeAsync(CancellationToken cancellationToken);

    Task<ContentReleaseRevision> CreateDraftAsync(
        ContentReleaseSnapshot snapshot,
        string createdBy,
        DateTimeOffset createdAtUtc,
        CancellationToken cancellationToken);

    Task<ContentReleaseRevision?> GetAsync(Guid revisionId, CancellationToken cancellationToken);

    Task<IReadOnlyList<ContentReleaseRevision>> ListAsync(CancellationToken cancellationToken);

    Task<ContentReleaseRevision> AdvanceAsync(
        Guid revisionId,
        ContentReleaseState targetState,
        string changedBy,
        DateTimeOffset changedAtUtc,
        ContentReleaseEvidence? resourceEvidence,
        ContentReleaseEvidence? protocolEvidence,
        CancellationToken cancellationToken);

    Task<ContentReleaseRevision> PublishAsync(
        Guid revisionId,
        string publishedBy,
        DateTimeOffset publishedAtUtc,
        CancellationToken cancellationToken);

    Task<ContentReleasePublicationTransition> PublishValidatedAsync(
        Guid revisionId,
        string publishedBy,
        DateTimeOffset publishedAtUtc,
        Func<CancellationToken, Task> validatePrecommitAsync,
        CancellationToken cancellationToken);

    Task<ContentReleaseRevision> RetireAsync(
        Guid revisionId,
        string retiredBy,
        DateTimeOffset retiredAtUtc,
        CancellationToken cancellationToken);

    Task<ContentReleaseRevision> CreateRollbackDraftAsync(
        Guid sourceRevisionId,
        string newReleaseId,
        string createdBy,
        DateTimeOffset createdAtUtc,
        CancellationToken cancellationToken);

    Task<ContentReleaseRevision?> GetPublishedAsync(CancellationToken cancellationToken);
}

public sealed record ContentReleasePublicationTransition(
    ContentReleaseRevision Published,
    ContentReleaseRevision? Retired);

public static class ContentReleasePolicy
{
    public static bool CanAdvance(ContentReleaseState currentState, ContentReleaseState targetState) =>
        (currentState, targetState) is
            (ContentReleaseState.Draft, ContentReleaseState.Imported) or
            (ContentReleaseState.Imported, ContentReleaseState.ResourceComplete) or
            (ContentReleaseState.ResourceComplete, ContentReleaseState.ProtocolVerified);
}

public static class ContentReleaseJobTypes
{
    public const string Published = "content_release.published";
    public const string Retired = "content_release.retired";
}

public sealed class ContentReleaseNotFoundException(Guid revisionId) : InvalidOperationException(
    $"Content release revision '{revisionId:D}' was not found.")
{
    public Guid RevisionId { get; } = revisionId;
}

public sealed class ContentReleaseIdConflictException(string releaseId) : InvalidOperationException(
    $"Content release ID '{releaseId}' already exists.")
{
    public string ReleaseId { get; } = releaseId;
}

public sealed class ContentReleaseInvalidStateTransitionException(
    ContentReleaseState currentState,
    ContentReleaseState targetState) : InvalidOperationException(
    $"Content release revision cannot advance from {currentState} to {targetState}.")
{
    public ContentReleaseState CurrentState { get; } = currentState;

    public ContentReleaseState TargetState { get; } = targetState;
}

public sealed class ContentReleaseResourceEvidenceRequiredException : InvalidOperationException
{
    public ContentReleaseResourceEvidenceRequiredException()
        : base("Resource evidence is required before this content release can advance.")
    {
    }
}

public sealed class ContentReleaseProtocolEvidenceRequiredException : InvalidOperationException
{
    public ContentReleaseProtocolEvidenceRequiredException()
        : base("Protocol evidence is required before this content release can advance or publish.")
    {
    }
}

public sealed class ContentReleaseNotReadyToPublishException(ContentReleaseState currentState) :
    InvalidOperationException(
        $"Only protocol-verified content releases can be published; current state is {currentState}.")
{
    public ContentReleaseState CurrentState { get; } = currentState;
}

public sealed class ContentReleaseNotPublishedException(ContentReleaseState currentState) :
    InvalidOperationException(
        $"Only published content releases can be retired; current state is {currentState}.")
{
    public ContentReleaseState CurrentState { get; } = currentState;
}

public sealed class ContentReleaseNotRollbackableException(ContentReleaseState currentState) :
    InvalidOperationException(
        $"Only published or retired content releases can create rollback drafts; current state is {currentState}.")
{
    public ContentReleaseState CurrentState { get; } = currentState;
}

internal static class ContentReleaseValidation
{
    public static string RequiredText(string? value, string parameterName, int maximumLength = 160)
    {
        var normalized = value?.Trim();
        if (string.IsNullOrEmpty(normalized))
        {
            throw new ArgumentException("A non-empty value is required.", parameterName);
        }

        if (normalized.Length > maximumLength)
        {
            throw new ArgumentException(
                $"Value must not exceed {maximumLength} characters.",
                parameterName);
        }

        return normalized;
    }

    public static DateTimeOffset RequiredUtc(DateTimeOffset value, string parameterName)
    {
        if (value == default || value.Offset != TimeSpan.Zero)
        {
            throw new ArgumentException("A non-default UTC timestamp is required.", parameterName);
        }

        return value;
    }
}
