using LostFlag.Server.Application;

namespace LostFlag.Server.Storage;

public sealed class InMemoryEventReleaseStore(
    RecoveredEventCatalog catalog,
    EventNativeCombatDependencyLedgerCatalog nativeCombatDependencyLedger,
    LaunchEventStageCatalog? launchStages = null) : IEventReleaseStore
{
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly List<EventReleaseRevision> revisions = [];
    private readonly List<EventReleaseDeployment> deployments = [];
    private readonly Dictionary<string, PreparationRecoveryJournalEntry> preparationRecoveries =
        new(StringComparer.Ordinal);

    public string ProviderName => "InMemory";

    public Task InitializeAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.CompletedTask;
    }

    public async Task<EventReleaseRevision> CreateDraftRevisionAsync(
        int eventGroupId,
        DateTimeOffset createdAtUtc,
        CancellationToken cancellationToken,
        EventUnlockPolicy unlockPolicy = EventUnlockPolicy.Prerequisites,
        IReadOnlyCollection<int>? publishedStageIds = null,
        IReadOnlyCollection<int>? publishedExhibitionStageIds = null,
        IReadOnlyCollection<int>? publishedEpisodeIds = null)
    {
        var group = RequireGroup(eventGroupId);
        await gate.WaitAsync(cancellationToken);
        try
        {
            var revision = EventReleasePolicy.Snapshot(
                group,
                unlockPolicy,
                createdAtUtc,
                publishedStageIds,
                publishedExhibitionStageIds,
                publishedEpisodeIds);
            if (revision.PublishedStageIds.Count > 0 && launchStages is not null &&
                !nativeCombatDependencyLedger.IsPublishedStageSetClosed(revision.EventGroupId, revision.PublishedStageIds))
                launchStages.ValidatePublishedStages(revision.EventGroupId, revision.PublishedStageIds);
            else if (revision.EventGroupId == EventNativeCombatDependencyLedgerCatalog.EventGroupId)
            {
                nativeCombatDependencyLedger.ValidatePublishedStages(
                    revision.EventGroupId,
                    revision.PublishedStageIds);
            }
            revisions.Add(revision);
            return revision;
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<EventReleaseDeployment> PublishAsync(
        Guid revisionId,
        DateTimeOffset startsAtUtc,
        DateTimeOffset endsAtUtc,
        DateTimeOffset publishedAtUtc,
        CancellationToken cancellationToken)
    {
        ValidateWindow(startsAtUtc, endsAtUtc);
        ValidatePublicationTime(startsAtUtc, endsAtUtc, publishedAtUtc);
        await InMemoryEventCommerceCoordinator.Gate.WaitAsync(cancellationToken);
        try
        {
            await gate.WaitAsync(cancellationToken);
            try
            {
                var revisionIndex = RequireRevisionIndex(revisionId);
                var revision = revisions[revisionIndex];
                EnsurePublishable(revision.EventGroupId);
                EnsureProtocolVerified(revision);
                EnsureNoOverlap(deployments, startsAtUtc, endsAtUtc);
                var publishedRevision = revision with
                {
                    ContentState = EventContentState.Published
                };
                var deployment = CreateDeployment(
                    publishedRevision,
                    startsAtUtc,
                    endsAtUtc,
                    publishedAtUtc,
                    null);
                revisions[revisionIndex] = publishedRevision;
                deployments.Add(deployment);
                return deployment;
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

    public async Task<EventReleaseDeployment> RetireAsync(
        Guid deploymentId,
        DateTimeOffset retiredAtUtc,
        CancellationToken cancellationToken)
    {
        await InMemoryEventCommerceCoordinator.Gate.WaitAsync(cancellationToken);
        try
        {
            await gate.WaitAsync(cancellationToken);
            try
            {
                var index = deployments.FindIndex(deployment => deployment.DeploymentId == deploymentId);
                if (index < 0)
                {
                    throw new InvalidOperationException("Event release deployment was not found.");
                }

                var existing = deployments[index];
                if (existing.RetiredAtUtc is not null)
                {
                    return existing;
                }

                ValidateRetirementTime(existing, retiredAtUtc);

                var retired = existing with { RetiredAtUtc = retiredAtUtc };
                deployments[index] = retired;
                return retired;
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

    public async Task<EventReleaseDeployment> RetireAndRecordPreparationRecoveryAsync(
        string releaseId,
        Guid deploymentId,
        DateTimeOffset retiredAtUtc,
        CancellationToken cancellationToken)
    {
        ValidateReleaseId(releaseId);
        await InMemoryEventCommerceCoordinator.Gate.WaitAsync(cancellationToken);
        try
        {
            await gate.WaitAsync(cancellationToken);
            try
            {
                var index = deployments.FindIndex(deployment => deployment.DeploymentId == deploymentId);
                if (index < 0)
                {
                    throw new InvalidOperationException("Event release deployment was not found.");
                }

                var existing = deployments[index];
                if (existing.RetiredAtUtc is not null)
                {
                    throw new InvalidOperationException(
                        "A preparation recovery deployment must be unretired when it is journaled.");
                }

                ValidateRetirementTime(existing, retiredAtUtc);
                if (preparationRecoveries.ContainsKey(releaseId))
                {
                    throw new InvalidOperationException(
                        $"Release '{releaseId}' already has preparation recovery evidence.");
                }

                if (preparationRecoveries.Values.Any(entry =>
                        entry.Deployment.DeploymentId == deploymentId))
                {
                    throw new InvalidOperationException(
                        $"Deployment {deploymentId:D} already belongs to another preparation recovery journal.");
                }

                var retired = existing with { RetiredAtUtc = retiredAtUtc };
                preparationRecoveries.Add(
                    releaseId,
                    new PreparationRecoveryJournalEntry(releaseId, retired, retiredAtUtc));
                deployments[index] = retired;
                return retired;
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

    public async Task<EventReleaseDeployment?> RecoverPreparationDeploymentAsync(
        string releaseId,
        Guid revisionId,
        DateTimeOffset configuredStartsAtUtc,
        DateTimeOffset configuredEndsAtUtc,
        DateTimeOffset recoveredAtUtc,
        CancellationToken cancellationToken)
    {
        ValidateReleaseId(releaseId);
        ValidateWindow(configuredStartsAtUtc, configuredEndsAtUtc);
        if (recoveredAtUtc < configuredStartsAtUtc || recoveredAtUtc >= configuredEndsAtUtc)
        {
            throw new InvalidOperationException(
                "A preparation recovery deployment must start inside the configured event window.");
        }

        await InMemoryEventCommerceCoordinator.Gate.WaitAsync(cancellationToken);
        try
        {
            await gate.WaitAsync(cancellationToken);
            try
            {
                if (!preparationRecoveries.TryGetValue(releaseId, out var journal))
                {
                    return null;
                }

                var source = deployments.SingleOrDefault(deployment =>
                    deployment.DeploymentId == journal.Deployment.DeploymentId);
                if (source != journal.Deployment ||
                    source.RevisionId != revisionId ||
                    source.StartsAtUtc < configuredStartsAtUtc ||
                    source.StartsAtUtc >= configuredEndsAtUtc ||
                    source.EndsAtUtc != configuredEndsAtUtc ||
                    source.RetiredAtUtc is not { } retiredAtUtc ||
                    retiredAtUtc > recoveredAtUtc)
                {
                    throw new InvalidOperationException(
                        $"Release '{releaseId}' has invalid preparation recovery evidence.");
                }

                if (deployments.Any(deployment =>
                        deployment.DeploymentId != source.DeploymentId &&
                        deployment.RevisionId == revisionId &&
                        deployment.StartsAtUtc >= configuredStartsAtUtc &&
                        deployment.StartsAtUtc < configuredEndsAtUtc &&
                        deployment.EndsAtUtc == configuredEndsAtUtc &&
                        deployment.PublishedAtUtc >= journal.CreatedAtUtc))
                {
                    throw new InvalidOperationException(
                        $"Release '{releaseId}' has a newer deployment in its configured recovery window.");
                }

                var revision = RequireRevision(revisionId);
                EnsurePublishable(revision.EventGroupId);
                EnsurePublished(revision);
                EnsureNoOverlap(deployments, recoveredAtUtc, configuredEndsAtUtc);
                var recovered = CreateDeployment(
                    revision,
                    recoveredAtUtc,
                    configuredEndsAtUtc,
                    recoveredAtUtc,
                    source.DeploymentId);
                deployments.Add(recovered);
                preparationRecoveries.Remove(releaseId);
                return recovered;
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

    public async Task<EventReleaseDeployment> RollbackAsync(
        Guid revisionId,
        DateTimeOffset startsAtUtc,
        DateTimeOffset endsAtUtc,
        DateTimeOffset publishedAtUtc,
        CancellationToken cancellationToken)
    {
        ValidateWindow(startsAtUtc, endsAtUtc);
        ValidatePublicationTime(startsAtUtc, endsAtUtc, publishedAtUtc);
        await InMemoryEventCommerceCoordinator.Gate.WaitAsync(cancellationToken);
        try
        {
            await gate.WaitAsync(cancellationToken);
            try
            {
                var revision = RequireRevision(revisionId);
                EnsurePublishable(revision.EventGroupId);
                EnsurePublished(revision);
                var replacement = deployments.SingleOrDefault(
                    deployment =>
                        EventReleasePolicy.IsPublishable(deployment.EventGroupId) &&
                        deployment.IsCurrentAt(startsAtUtc));
                if (replacement is not null)
                {
                    ValidateRetirementTime(replacement, startsAtUtc);
                }

                var candidate = deployments
                    .Select(deployment => deployment == replacement
                        ? deployment with { RetiredAtUtc = startsAtUtc }
                        : deployment)
                    .ToList();
                EnsureNoOverlap(candidate, startsAtUtc, endsAtUtc);

                if (replacement is not null)
                {
                    var replacementIndex = deployments.FindIndex(
                        deployment => deployment.DeploymentId == replacement.DeploymentId);
                    deployments[replacementIndex] = replacement with { RetiredAtUtc = startsAtUtc };
                }

                var deployment = CreateDeployment(
                    revision,
                    startsAtUtc,
                    endsAtUtc,
                    publishedAtUtc,
                    replacement?.DeploymentId);
                deployments.Add(deployment);
                return deployment;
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

    public async Task<EventReleaseDeployment?> GetCurrentAsync(
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken)
    {
        await gate.WaitAsync(cancellationToken);
        try
        {
            return deployments.SingleOrDefault(deployment =>
                EventReleasePolicy.IsPublishable(deployment.EventGroupId) &&
                deployment.IsCurrentAt(nowUtc));
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<IReadOnlyList<EventReleaseRevision>> ListRevisionsAsync(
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

    public async Task<IReadOnlyList<EventReleaseDeployment>> ListDeploymentHistoryAsync(
        CancellationToken cancellationToken)
    {
        await gate.WaitAsync(cancellationToken);
        try
        {
            return deployments
                .OrderByDescending(deployment => deployment.StartsAtUtc)
                .ThenByDescending(deployment => deployment.PublishedAtUtc)
                .ThenByDescending(deployment => deployment.DeploymentId)
                .ToArray();
        }
        finally
        {
            gate.Release();
        }
    }

    private RecoveredEventGroup RequireGroup(int eventGroupId)
    {
        if (!catalog.TryGetGroup(eventGroupId, out var group) || group is null)
        {
            throw new ArgumentOutOfRangeException(
                nameof(eventGroupId),
                eventGroupId,
                "Only the five recovered event groups can receive release revisions.");
        }

        EnsurePublishable(eventGroupId);

        return group;
    }

    private static void EnsurePublishable(int eventGroupId)
    {
        if (!EventReleasePolicy.IsPublishable(eventGroupId))
        {
            throw new EventReleaseNotPublishableException(eventGroupId);
        }
    }

    public async Task<EventReleaseRevision?> GetRevisionAsync(
        Guid revisionId,
        CancellationToken cancellationToken)
    {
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

    public async Task<EventReleaseRevision> AdvanceRevisionAsync(
        Guid revisionId,
        EventContentState targetState,
        CancellationToken cancellationToken,
        EventReleaseEvidence? resourceEvidence = null,
        EventReleaseEvidence? protocolEvidence = null)
    {
        await gate.WaitAsync(cancellationToken);
        try
        {
            var revisionIndex = RequireRevisionIndex(revisionId);
            var revision = revisions[revisionIndex];
            if (!EventReleasePolicy.CanAdvance(revision.ContentState, targetState))
            {
                throw new EventReleaseInvalidStateTransitionException(
                    revision.ContentState,
                    targetState);
            }

            var advanced = targetState switch
            {
                EventContentState.ResourceComplete => revision with
                {
                    ContentState = targetState,
                    ResourceEvidence = RequireResourceEvidence(resourceEvidence)
                },
                EventContentState.ProtocolVerified => revision with
                {
                    ContentState = targetState,
                    ProtocolEvidence = RequireProtocolEvidence(
                        revision.ResourceEvidence,
                        protocolEvidence)
                },
                _ => throw new EventReleaseInvalidStateTransitionException(
                    revision.ContentState,
                    targetState)
            };
            revisions[revisionIndex] = advanced;
            return advanced;
        }
        finally
        {
            gate.Release();
        }
    }

    private static void EnsureProtocolVerified(EventReleaseRevision revision)
    {
        if (revision.ContentState != EventContentState.ProtocolVerified)
        {
            throw new EventReleaseNotReadyToPublishException(revision.ContentState);
        }

        EventReleasePolicy.EnsureResourceEvidence(revision.ResourceEvidence);
        EventReleasePolicy.EnsureProtocolEvidence(revision.ProtocolEvidence);
    }

    private static EventReleaseEvidence RequireResourceEvidence(EventReleaseEvidence? evidence)
    {
        EventReleasePolicy.EnsureResourceEvidence(evidence);
        return evidence!;
    }

    private static EventReleaseEvidence RequireProtocolEvidence(
        EventReleaseEvidence? resourceEvidence,
        EventReleaseEvidence? protocolEvidence)
    {
        EventReleasePolicy.EnsureResourceEvidence(resourceEvidence);
        EventReleasePolicy.EnsureProtocolEvidence(protocolEvidence);
        return protocolEvidence!;
    }

    private static void EnsurePublished(EventReleaseRevision revision)
    {
        if (revision.ContentState != EventContentState.Published)
        {
            throw new EventReleaseNotRollbackableException(revision.ContentState);
        }
    }

    private EventReleaseRevision RequireRevision(Guid revisionId) =>
        revisions[RequireRevisionIndex(revisionId)];

    private int RequireRevisionIndex(Guid revisionId)
    {
        var index = revisions.FindIndex(revision => revision.RevisionId == revisionId);
        return index >= 0 ? index : throw new EventReleaseRevisionNotFoundException();
    }

    private static EventReleaseDeployment CreateDeployment(
        EventReleaseRevision revision,
        DateTimeOffset startsAtUtc,
        DateTimeOffset endsAtUtc,
        DateTimeOffset publishedAtUtc,
        Guid? replacesDeploymentId)
    {
        ValidateWindow(startsAtUtc, endsAtUtc);
        ValidatePublicationTime(startsAtUtc, endsAtUtc, publishedAtUtc);
        return new EventReleaseDeployment(
            Guid.NewGuid(),
            revision.RevisionId,
            revision.EventGroupId,
            startsAtUtc,
            endsAtUtc,
            publishedAtUtc,
            null,
            replacesDeploymentId);
    }

    private static void ValidateWindow(DateTimeOffset startsAtUtc, DateTimeOffset endsAtUtc)
    {
        if (startsAtUtc >= endsAtUtc)
        {
            throw new ArgumentException("Event release deployment starts_at must be before ends_at.");
        }
    }

    private static void ValidatePublicationTime(
        DateTimeOffset startsAtUtc,
        DateTimeOffset endsAtUtc,
        DateTimeOffset publishedAtUtc)
    {
        if (publishedAtUtc < startsAtUtc || publishedAtUtc >= endsAtUtc)
        {
            throw new ArgumentException(
                "Event release deployment published_at must be inside its scheduled window.");
        }
    }

    private static void ValidateReleaseId(string releaseId)
    {
        if (string.IsNullOrWhiteSpace(releaseId) || releaseId.Length > 128)
        {
            throw new ArgumentException("A valid release ID is required.", nameof(releaseId));
        }
    }

    private static void ValidateRetirementTime(
        EventReleaseDeployment deployment,
        DateTimeOffset retiredAtUtc)
    {
        if (retiredAtUtc < deployment.StartsAtUtc || retiredAtUtc >= deployment.EndsAtUtc)
        {
            throw new InvalidOperationException(
                "An event release deployment can be retired only within its scheduled window.");
        }

        if (retiredAtUtc < deployment.PublishedAtUtc)
        {
            throw new InvalidOperationException(
                "An event release deployment cannot be retired before it was published.");
        }
    }

    private static void EnsureNoOverlap(
        IEnumerable<EventReleaseDeployment> existing,
        DateTimeOffset startsAtUtc,
        DateTimeOffset endsAtUtc)
    {
        if (existing.Any(deployment =>
                EventReleasePolicy.IsPublishable(deployment.EventGroupId) &&
                deployment.StartsAtUtc < deployment.EffectiveEndsAtUtc &&
                startsAtUtc < deployment.EffectiveEndsAtUtc &&
                deployment.StartsAtUtc < endsAtUtc))
        {
            throw new EventReleaseWindowConflictException();
        }
    }

    private sealed record PreparationRecoveryJournalEntry(
        string ReleaseId,
        EventReleaseDeployment Deployment,
        DateTimeOffset CreatedAtUtc);
}
