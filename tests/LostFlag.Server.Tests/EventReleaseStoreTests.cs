using LostFlag.Server.Application;
using LostFlag.Server.Configuration;
using LostFlag.Server.Storage;
using Microsoft.Extensions.Options;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class EventReleaseStoreTests
{
    private static readonly IReadOnlyCollection<int> PublishedEventOneStageIds =
        [5001101, 5001102, 5001103, 5001104, 5001105];

    [Fact]
    public async Task DraftRevisionSnapshotsOnlyARecoveredEventGroup()
    {
        var catalog = RecoveredEventCatalog.Load(FindCatalogPath());
        var store = CreateStore(catalog);
        var createdAt = new DateTimeOffset(2026, 8, 14, 9, 0, 0, TimeSpan.Zero);

        var revision = await store.CreateDraftRevisionAsync(
            3,
            createdAt,
            CancellationToken.None,
            EventUnlockPolicy.DirectView);

        var group = catalog.Groups.Single(candidate => candidate.EventGroupId == 3);
        Assert.Equal(group.EventTopGroupId, revision.EventTopGroupId);
        Assert.Equal(group.RootEvent.EventId, revision.RootEventId);
        Assert.Equal(group.RootEvent.ChapterEntry.ChapterId, revision.RootChapterId);
        Assert.Equal(EventContentState.Imported, revision.ContentState);
        Assert.Equal(EventUnlockPolicy.DirectView, revision.UnlockPolicy);
        Assert.Null(revision.ResourceEvidence);
        Assert.Null(revision.ProtocolEvidence);
        Assert.Equal(
            group.Stages.Select(stage => stage.StageId).Order(),
            revision.PublishedStageIds.Order());
        Assert.Equal(
            group.ExhibitionStages.Select(stage => stage.ExhibitionStageId).Order(),
            revision.PublishedExhibitionStageIds.Order());
        Assert.Equal(
            group.Episodes.Select(episode => episode.EpisodeId).Order(),
            revision.PublishedEpisodeIds.Order());
        Assert.Equal(createdAt, revision.CreatedAtUtc);
        Assert.Empty(await store.ListDeploymentHistoryAsync(CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            () => store.CreateDraftRevisionAsync(6, createdAt, CancellationToken.None));
        var recoveredFourth = await store.CreateDraftRevisionAsync(4, createdAt, CancellationToken.None);
        Assert.Equal(4, recoveredFourth.EventGroupId);
        Assert.Equal(EventContentState.Imported, recoveredFourth.ContentState);
    }

    [Fact]
    public async Task RevisionReadinessAdvancesOneStepAtATimeAndPublishingPreservesItsSnapshot()
    {
        var catalog = RecoveredEventCatalog.Load(FindCatalogPath());
        var store = CreateStore(catalog);
        var createdAt = new DateTimeOffset(2026, 8, 14, 9, 0, 0, TimeSpan.Zero);
        var revision = await store.CreateDraftRevisionAsync(
            1,
            createdAt,
            CancellationToken.None,
            publishedStageIds: PublishedEventOneStageIds,
            publishedEpisodeIds: [30010001]);
        var snapshotEpisodeIds = revision.PublishedEpisodeIds.ToArray();

        await Assert.ThrowsAsync<EventReleaseInvalidStateTransitionException>(
            () => store.AdvanceRevisionAsync(
                revision.RevisionId,
                EventContentState.ProtocolVerified,
                CancellationToken.None));

        await Assert.ThrowsAsync<EventReleaseResourceEvidenceRequiredException>(
            () => store.AdvanceRevisionAsync(
                revision.RevisionId,
                EventContentState.ResourceComplete,
                CancellationToken.None));

        var resourceEvidence = new EventReleaseEvidence(
            "event-release/1/resources/r1",
            createdAt.AddMinutes(1));

        var resourceComplete = await store.AdvanceRevisionAsync(
            revision.RevisionId,
            EventContentState.ResourceComplete,
            CancellationToken.None,
            resourceEvidence: resourceEvidence);
        Assert.Equal(EventContentState.ResourceComplete, resourceComplete.ContentState);
        Assert.Equal(snapshotEpisodeIds, resourceComplete.PublishedEpisodeIds);
        Assert.Equal(resourceEvidence, resourceComplete.ResourceEvidence);
        Assert.Null(resourceComplete.ProtocolEvidence);

        await Assert.ThrowsAsync<EventReleaseInvalidStateTransitionException>(
            () => store.AdvanceRevisionAsync(
                revision.RevisionId,
                EventContentState.ResourceComplete,
                CancellationToken.None));

        await Assert.ThrowsAsync<EventReleaseProtocolEvidenceRequiredException>(
            () => store.AdvanceRevisionAsync(
                revision.RevisionId,
                EventContentState.ProtocolVerified,
                CancellationToken.None));

        var protocolEvidence = new EventReleaseEvidence(
            "event-release/1/protocol/r1",
            createdAt.AddMinutes(2));
        var protocolVerified = await store.AdvanceRevisionAsync(
            revision.RevisionId,
            EventContentState.ProtocolVerified,
            CancellationToken.None,
            protocolEvidence: protocolEvidence);
        Assert.Equal(EventContentState.ProtocolVerified, protocolVerified.ContentState);
        Assert.Equal(resourceEvidence, protocolVerified.ResourceEvidence);
        Assert.Equal(protocolEvidence, protocolVerified.ProtocolEvidence);
        await Assert.ThrowsAsync<EventReleaseInvalidStateTransitionException>(
            () => store.AdvanceRevisionAsync(
                revision.RevisionId,
                EventContentState.ResourceComplete,
                CancellationToken.None));

        var deployment = await store.PublishAsync(
            revision.RevisionId,
            createdAt.AddDays(1),
            createdAt.AddDays(2),
            createdAt.AddDays(1),
            CancellationToken.None);
        var published = await store.GetRevisionAsync(revision.RevisionId, CancellationToken.None);

        Assert.Equal(revision.RevisionId, deployment.RevisionId);
        Assert.NotNull(published);
        Assert.Equal(EventContentState.Published, published!.ContentState);
        Assert.Equal(snapshotEpisodeIds, published.PublishedEpisodeIds);
        Assert.Equal(resourceEvidence, published.ResourceEvidence);
        Assert.Equal(protocolEvidence, published.ProtocolEvidence);
        await Assert.ThrowsAsync<EventReleaseNotReadyToPublishException>(
            () => store.PublishAsync(
                revision.RevisionId,
                createdAt.AddDays(3),
                createdAt.AddDays(4),
                createdAt.AddDays(3),
                CancellationToken.None));
        await Assert.ThrowsAsync<EventReleaseNotRollbackableException>(
            async () =>
            {
                var imported = await store.CreateDraftRevisionAsync(
                    2,
                    createdAt,
                    CancellationToken.None);
                await store.RollbackAsync(
                    imported.RevisionId,
                    createdAt.AddDays(5),
                    createdAt.AddDays(6),
                    createdAt.AddDays(5),
                    CancellationToken.None);
            });
        await Assert.ThrowsAsync<EventReleaseRevisionNotFoundException>(
            () => store.AdvanceRevisionAsync(
                Guid.NewGuid(),
                EventContentState.ResourceComplete,
                CancellationToken.None));
    }

    [Fact]
    public async Task DraftRevisionAcceptsThePublishedFirstFiveAndRejectsInvalidStageSetsBeforeAddingState()
    {
        var store = CreateStore(RecoveredEventCatalog.Load(FindCatalogPath()));
        var createdAt = new DateTimeOffset(2026, 9, 4, 9, 0, 0, TimeSpan.Zero);

        var incomplete = await Assert.ThrowsAsync<EventNativeCombatPublicationException>(() =>
            store.CreateDraftRevisionAsync(
                1,
                createdAt,
                CancellationToken.None,
                publishedStageIds: [5001101]));
        Assert.Equal(
            EventNativeCombatPublicationFailureReason.IncompleteStageSet,
            incomplete.Reason);
        Assert.Empty(await store.ListRevisionsAsync(CancellationToken.None));

        var pending = await Assert.ThrowsAsync<EventNativeCombatPublicationException>(() =>
            store.CreateDraftRevisionAsync(
                1,
                createdAt,
                CancellationToken.None,
                publishedStageIds: [5001106]));
        Assert.Equal(EventNativeCombatPublicationFailureReason.PendingStage, pending.Reason);
        Assert.Empty(await store.ListRevisionsAsync(CancellationToken.None));

        var revision = await store.CreateDraftRevisionAsync(
            1,
            createdAt,
            CancellationToken.None,
            publishedStageIds: PublishedEventOneStageIds);

        Assert.Equal(PublishedEventOneStageIds, revision.PublishedStageIds);
    }

    [Fact]
    public async Task PublishRetireAndRollbackPreserveImmutableRevisionHistory()
    {
        var store = CreateStore(
            RecoveredEventCatalog.Load(FindCatalogPath()));
        var publishedAt = new DateTimeOffset(2026, 8, 14, 9, 0, 0, TimeSpan.Zero);
        var firstRevision = await store.CreateProtocolVerifiedRevisionAsync(
            1,
            publishedAt,
            CancellationToken.None,
            publishedStageIds: PublishedEventOneStageIds);
        var secondRevision = await store.CreateProtocolVerifiedRevisionAsync(
            2,
            publishedAt.AddMinutes(1),
            CancellationToken.None);
        var first = await store.PublishAsync(
            firstRevision.RevisionId,
            publishedAt.AddDays(1),
            publishedAt.AddDays(10),
            publishedAt.AddDays(1),
            CancellationToken.None);

        await Assert.ThrowsAsync<EventReleaseWindowConflictException>(
            () => store.PublishAsync(
                secondRevision.RevisionId,
                publishedAt.AddDays(2),
                publishedAt.AddDays(11),
                publishedAt.AddDays(2),
                CancellationToken.None));
        Assert.Equal(
            EventContentState.ProtocolVerified,
            (await store.GetRevisionAsync(secondRevision.RevisionId, CancellationToken.None))!
                .ContentState);

        var handover = publishedAt.AddDays(3);
        var retired = await store.RetireAsync(first.DeploymentId, handover, CancellationToken.None);
        var second = await store.PublishAsync(
            secondRevision.RevisionId,
            handover,
            publishedAt.AddDays(12),
            handover,
            CancellationToken.None);

        Assert.Equal(handover, retired.RetiredAtUtc);
        Assert.Equal(second.DeploymentId, (await store.GetCurrentAsync(
            handover.AddMinutes(1),
            CancellationToken.None))!.DeploymentId);

        var rollbackAt = publishedAt.AddDays(5);
        var rollback = await store.RollbackAsync(
            firstRevision.RevisionId,
            rollbackAt,
            publishedAt.AddDays(15),
            rollbackAt,
            CancellationToken.None);
        var history = await store.ListDeploymentHistoryAsync(CancellationToken.None);

        Assert.Equal(firstRevision.RevisionId, rollback.RevisionId);
        Assert.Equal(second.DeploymentId, rollback.ReplacesDeploymentId);
        Assert.Equal(rollback.DeploymentId, (await store.GetCurrentAsync(
            rollbackAt.AddMinutes(1),
            CancellationToken.None))!.DeploymentId);
        Assert.Equal(3, history.Count);
        Assert.Equal(rollbackAt, history.Single(item => item.DeploymentId == second.DeploymentId).RetiredAtUtc);
        Assert.Equal(1, firstRevision.EventGroupId);
        Assert.Equal(101, firstRevision.EventTopGroupId);
        Assert.Equal(
            EventContentState.Published,
            (await store.GetRevisionAsync(firstRevision.RevisionId, CancellationToken.None))!
                .ContentState);
    }

    [Fact]
    public async Task RetirementAndRollbackCannotPrecedeDeploymentPublication()
    {
        var store = CreateStore(
            RecoveredEventCatalog.Load(FindCatalogPath()));
        var startsAt = new DateTimeOffset(2026, 8, 15, 0, 0, 0, TimeSpan.Zero);
        var firstRevision = await store.CreateProtocolVerifiedRevisionAsync(
            1,
            startsAt.AddDays(-1),
            CancellationToken.None,
            publishedStageIds: PublishedEventOneStageIds);
        var secondRevision = await store.CreateProtocolVerifiedRevisionAsync(
            2,
            startsAt.AddDays(-1),
            CancellationToken.None);
        var first = await store.PublishAsync(
            firstRevision.RevisionId,
            startsAt,
            startsAt.AddDays(10),
            startsAt.AddHours(1),
            CancellationToken.None);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => store.RetireAsync(
                first.DeploymentId,
                startsAt.AddMinutes(30),
                CancellationToken.None));
        Assert.Null((await store.ListDeploymentHistoryAsync(CancellationToken.None))
            .Single(deployment => deployment.DeploymentId == first.DeploymentId)
            .RetiredAtUtc);

        var handover = startsAt.AddHours(2);
        await store.RetireAsync(first.DeploymentId, handover, CancellationToken.None);
        var replacement = await store.PublishAsync(
            secondRevision.RevisionId,
            handover,
            startsAt.AddDays(12),
            handover.AddHours(1),
            CancellationToken.None);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => store.RollbackAsync(
                firstRevision.RevisionId,
                handover.AddMinutes(30),
                startsAt.AddDays(13),
                handover.AddMinutes(30),
                CancellationToken.None));
        Assert.Null((await store.ListDeploymentHistoryAsync(CancellationToken.None))
            .Single(deployment => deployment.DeploymentId == replacement.DeploymentId)
            .RetiredAtUtc);
    }

    [Fact]
    public async Task PublishAndRollbackRejectPublishedAtOutsideTheDeploymentWindow()
    {
        var store = CreateStore(
            RecoveredEventCatalog.Load(FindCatalogPath()));
        var startsAt = DateTimeOffset.UtcNow.AddHours(-1);
        var endsAt = startsAt.AddHours(6);
        var revision = await store.CreateProtocolVerifiedRevisionAsync(
            1,
            startsAt,
            CancellationToken.None,
            publishedStageIds: PublishedEventOneStageIds);

        await Assert.ThrowsAsync<ArgumentException>(() => store.PublishAsync(
            revision.RevisionId,
            startsAt,
            endsAt,
            startsAt.AddTicks(-1),
            CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() => store.PublishAsync(
            revision.RevisionId,
            startsAt,
            endsAt,
            endsAt,
            CancellationToken.None));
        Assert.Empty(await store.ListDeploymentHistoryAsync(CancellationToken.None));

        var published = await store.PublishAsync(
            revision.RevisionId,
            startsAt,
            endsAt,
            startsAt,
            CancellationToken.None);
        var retiredAt = startsAt.AddMinutes(5);
        await store.RetireAsync(published.DeploymentId, retiredAt, CancellationToken.None);

        await Assert.ThrowsAsync<ArgumentException>(() => store.RollbackAsync(
            revision.RevisionId,
            startsAt.AddMinutes(10),
            endsAt.AddHours(1),
            startsAt.AddMinutes(9),
            CancellationToken.None));
        Assert.Equal(
            retiredAt,
            (await store.ListDeploymentHistoryAsync(CancellationToken.None))
                .Single(deployment => deployment.DeploymentId == published.DeploymentId)
                .RetiredAtUtc);
    }

    [Fact]
    public async Task PreparationRecoveryRetirementIsAtomicAndRejectsManualRetirement()
    {
        var now = DateTimeOffset.UtcNow;
        var startsAt = now.AddMinutes(-1);
        var endsAt = now.AddHours(4);
        var retiredAt = now;
        var store = CreateStore(
            RecoveredEventCatalog.Load(FindCatalogPath()));
        var revision = await store.CreateProtocolVerifiedRevisionAsync(
            1,
            startsAt,
            CancellationToken.None,
            publishedStageIds: PublishedEventOneStageIds);
        var deployment = await store.PublishAsync(
            revision.RevisionId,
            startsAt,
            endsAt,
            startsAt,
            CancellationToken.None);

        var attempts = await Task.WhenAll(
            CapturePreparationRetirementAsync(store, "release-atomic", deployment.DeploymentId, retiredAt),
            CapturePreparationRetirementAsync(store, "release-atomic", deployment.DeploymentId, retiredAt));

        Assert.Single(attempts, attempt => attempt.Deployment is not null);
        Assert.Single(attempts, attempt => attempt.Exception is InvalidOperationException);
        Assert.Equal(
            retiredAt,
            (await store.ListDeploymentHistoryAsync(CancellationToken.None))
                .Single(item => item.DeploymentId == deployment.DeploymentId)
                .RetiredAtUtc);

        var recovered = await store.RecoverPreparationDeploymentAsync(
            "release-atomic",
            revision.RevisionId,
            startsAt,
            endsAt,
            now.AddMinutes(1),
            CancellationToken.None);
        Assert.NotNull(recovered);
        Assert.Null(await store.RecoverPreparationDeploymentAsync(
            "release-atomic",
            revision.RevisionId,
            startsAt,
            endsAt,
            now.AddMinutes(2),
            CancellationToken.None));

        var manuallyRetiredStore = CreateStore(
            RecoveredEventCatalog.Load(FindCatalogPath()));
        var manuallyRetiredRevision = await manuallyRetiredStore.CreateProtocolVerifiedRevisionAsync(
            1,
            startsAt,
            CancellationToken.None,
            publishedStageIds: PublishedEventOneStageIds);
        var manuallyRetiredDeployment = await manuallyRetiredStore.PublishAsync(
            manuallyRetiredRevision.RevisionId,
            startsAt,
            endsAt,
            startsAt,
            CancellationToken.None);
        await manuallyRetiredStore.RetireAsync(
            manuallyRetiredDeployment.DeploymentId,
            retiredAt,
            CancellationToken.None);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            manuallyRetiredStore.RetireAndRecordPreparationRecoveryAsync(
                "release-manual",
                manuallyRetiredDeployment.DeploymentId,
                retiredAt,
                CancellationToken.None));
        Assert.Null(await manuallyRetiredStore.RecoverPreparationDeploymentAsync(
            "release-manual",
            manuallyRetiredRevision.RevisionId,
            startsAt,
            endsAt,
            now.AddMinutes(1),
            CancellationToken.None));
    }

    [Fact]
    public async Task PreparationRecoveryRejectsANewerDeploymentInTheSameConfiguredWindow()
    {
        var now = DateTimeOffset.UtcNow;
        var startsAt = now.AddMinutes(-1);
        var endsAt = now.AddHours(4);
        var store = CreateStore(
            RecoveredEventCatalog.Load(FindCatalogPath()));
        var revision = await store.CreateProtocolVerifiedRevisionAsync(
            1,
            startsAt,
            CancellationToken.None,
            publishedStageIds: PublishedEventOneStageIds);
        var source = await store.PublishAsync(
            revision.RevisionId,
            startsAt,
            endsAt,
            startsAt,
            CancellationToken.None);
        await store.RetireAndRecordPreparationRecoveryAsync(
            "release-newer",
            source.DeploymentId,
            now,
            CancellationToken.None);
        await store.RollbackAsync(
            revision.RevisionId,
            now.AddMinutes(10),
            endsAt,
            now.AddMinutes(10),
            CancellationToken.None);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            store.RecoverPreparationDeploymentAsync(
                "release-newer",
                revision.RevisionId,
                startsAt,
                endsAt,
                now.AddMinutes(20),
                CancellationToken.None));
        Assert.Contains("newer deployment", exception.Message, StringComparison.Ordinal);
    }

    private static async Task<PreparationRetirementAttempt> CapturePreparationRetirementAsync(
        IEventReleaseStore store,
        string releaseId,
        Guid deploymentId,
        DateTimeOffset retiredAtUtc)
    {
        try
        {
            return new PreparationRetirementAttempt(
                await store.RetireAndRecordPreparationRecoveryAsync(
                    releaseId,
                    deploymentId,
                    retiredAtUtc,
                    CancellationToken.None),
                null);
        }
        catch (Exception exception)
        {
            return new PreparationRetirementAttempt(null, exception);
        }
    }

    private sealed record PreparationRetirementAttempt(
        EventReleaseDeployment? Deployment,
        Exception? Exception);

    [Fact]
    public async Task RequestSnapshotKeepsHeaderTimeAndEventProjectionOnOneDeployment()
    {
        var catalog = RecoveredEventCatalog.Load(FindCatalogPath());
        var store = CreateStore(catalog);
        var eventOptions = new EventOptions { EnablePublishedEvents = true };
        var lostFlagOptions = new LostFlagOptions();
        var snapshotAccessor = new EventCompatibilitySnapshotAccessor();
        var contentReleases = new InMemoryContentReleaseStore();
        var now = DateTimeOffset.UtcNow;
        var firstRevision = await store.CreateProtocolVerifiedRevisionAsync(
            1,
            now.AddMinutes(-2),
            CancellationToken.None,
            publishedStageIds: PublishedEventOneStageIds);
        var first = await store.PublishAsync(
            firstRevision.RevisionId,
            now.AddHours(-1),
            now.AddHours(2),
            now.AddMinutes(-1),
            CancellationToken.None);
        var firstContentRelease = await contentReleases.PublishContentReleaseAsync(
            "content-a",
            firstRevision.RevisionId.ToString("D"),
            now.AddMinutes(-10),
            CancellationToken.None);
        var contentSnapshotAccessor = new ContentReleaseRequestSnapshotAccessor
        {
            Current = new ContentReleaseRequestSnapshot(firstContentRelease, ResolvedAtUtc: now)
        };
        var contentReader = new SwitchingContentReleaseReader(
            contentReleases,
            () => Task.CompletedTask);
        var resolver = new EventCompatibilityTimeResolver(
            store,
            catalog,
            Options.Create(eventOptions),
            Options.Create(lostFlagOptions),
            contentReleases: contentReader,
            requestSnapshotAccessor: contentSnapshotAccessor);
        var snapshot = await resolver.ResolveAsync(CancellationToken.None);
        Assert.Equal(first.DeploymentId, snapshot.Deployment!.DeploymentId);
        Assert.True(snapshot.RequiresContentRelease);
        Assert.Equal(firstContentRelease.RevisionId, snapshot.ContentReleaseRevisionId);
        Assert.Equal(firstRevision.RevisionId, snapshot.ActivityRevisionId);
        Assert.Equal(firstRevision.RevisionId, snapshot.ResolvedRevision!.RevisionId);
        Assert.Equal(0, contentReader.PublishedReadCount);
        snapshotAccessor.Current = snapshot;

        var handover = DateTimeOffset.UtcNow;
        await store.RetireAsync(first.DeploymentId, handover, CancellationToken.None);
        var secondRevision = await store.CreateProtocolVerifiedRevisionAsync(
            2,
            handover,
            CancellationToken.None);
        await store.PublishAsync(
            secondRevision.RevisionId,
            handover,
            handover.AddHours(2),
            handover,
            CancellationToken.None);
        await contentReleases.PublishContentReleaseAsync(
            "content-b",
            secondRevision.RevisionId.ToString("D"),
            handover,
            CancellationToken.None);

        var projectionReleases = new CountingEventReleaseReader(store);
        var projection = new EventReleaseProjectionService(
            projectionReleases,
            catalog,
            EventNativeCombatDependencyLedgerCatalog.LoadFromContentRoot(
                FindServerContentRoot(),
                catalog),
            Options.Create(eventOptions),
            Options.Create(lostFlagOptions),
            snapshotAccessor,
            contentReleases);
        var active = await projection.GetActiveAsync(CancellationToken.None);

        Assert.NotNull(active);
        Assert.Equal(1, active.EventGroupId);
        Assert.Equal(101, active.EventTopGroupId);
        Assert.Equal(
            "2019-12-16 14:59:59",
            snapshot.ServerTime.ToString("yyyy-MM-dd HH:mm:ss"));
        Assert.Equal(0, projectionReleases.RevisionReadCount);
    }

    [Theory]
    [InlineData("not-an-event-revision")]
    [InlineData("11111111111111111111111111111111")]
    [InlineData("{11111111-1111-1111-1111-111111111111}")]
    public async Task InvalidPublishedActivityRevisionDisablesStaticFallbackAndHistoricalClock(
        string activityRevision)
    {
        var catalog = RecoveredEventCatalog.Load(FindCatalogPath());
        var eventReleases = CreateStore(catalog);
        var contentReleases = new InMemoryContentReleaseStore();
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var lostFlagOptions = new LostFlagOptions();
        var compatibilityTime = lostFlagOptions.CompatibilityServerTime;
        var eventOptions = new EventOptions
        {
            EnablePublishedEvents = true,
            EnableStaticDefinitionFallback = true,
            Definitions =
            [
                new EventDefinition
                {
                    EventTopGroupId = 101,
                    EventGroupId = 1,
                    Key = "legacy-static-event",
                    Template = "StoryEvent",
                    StartsAt = compatibilityTime.AddHours(-1),
                    EndsAt = compatibilityTime.AddHours(1)
                }
            ]
        };
        await contentReleases.PublishContentReleaseAsync(
            "invalid-activity",
            activityRevision,
            clock.GetUtcNow().AddMinutes(-5),
            CancellationToken.None);

        var resolver = new EventCompatibilityTimeResolver(
            eventReleases,
            catalog,
            Options.Create(eventOptions),
            Options.Create(lostFlagOptions),
            clock,
            contentReleases);
        var snapshot = await resolver.ResolveAsync(CancellationToken.None);
        var projection = new EventReleaseProjectionService(
            eventReleases,
            catalog,
            EventNativeCombatDependencyLedgerCatalog.LoadFromContentRoot(
                FindServerContentRoot(),
                catalog),
            Options.Create(eventOptions),
            Options.Create(lostFlagOptions),
            contentReleases: contentReleases);

        Assert.True(snapshot.RequiresContentRelease);
        Assert.NotNull(snapshot.ContentReleaseRevisionId);
        Assert.Null(snapshot.ActivityRevisionId);
        Assert.Null(snapshot.Deployment);
        Assert.Equal(compatibilityTime, snapshot.ServerTime);
        Assert.NotNull(eventOptions.GetActiveEvent(compatibilityTime));
        Assert.Null(await projection.GetActiveAsync(CancellationToken.None));
    }

    [Fact]
    public async Task ExpiredContentSnapshotKeepsHistoricalClockButHidesActiveDeploymentAndStaticFallback()
    {
        var catalog = RecoveredEventCatalog.Load(FindCatalogPath());
        var eventReleases = CreateStore(catalog);
        var contentReleases = new InMemoryContentReleaseStore();
        var clock = new ManualTimeProvider(
            new DateTimeOffset(2030, 5, 6, 3, 0, 0, TimeSpan.Zero));
        var now = clock.GetUtcNow();
        var revision = await eventReleases.CreateProtocolVerifiedRevisionAsync(
            1,
            now.AddMinutes(-10),
            CancellationToken.None,
            publishedStageIds: PublishedEventOneStageIds);
        var deployment = await eventReleases.PublishAsync(
            revision.RevisionId,
            now.AddHours(-1),
            now.AddHours(1),
            now.AddMinutes(-5),
            CancellationToken.None);
        var contentRelease = await contentReleases.PublishContentReleaseAsync(
            "expired-content-snapshot",
            revision.RevisionId.ToString("D"),
            now.AddMinutes(-4),
            CancellationToken.None);
        var lostFlagOptions = new LostFlagOptions();
        var eventOptions = new EventOptions
        {
            EnablePublishedEvents = true,
            EnableStaticDefinitionFallback = true,
            Definitions =
            [
                new EventDefinition
                {
                    EventTopGroupId = 101,
                    EventGroupId = 1,
                    Key = "legacy-static-event",
                    Template = "StoryEvent",
                    StartsAt = lostFlagOptions.CompatibilityServerTime.AddHours(-1),
                    EndsAt = lostFlagOptions.CompatibilityServerTime.AddHours(1)
                }
            ]
        };
        var contentSnapshotAccessor = new ContentReleaseRequestSnapshotAccessor
        {
            Current = new ContentReleaseRequestSnapshot(
                contentRelease,
                RequiresPublishedRelease: true,
                ResolvedAtUtc: now,
                ActivityExpired: true)
        };
        var resolver = new EventCompatibilityTimeResolver(
            eventReleases,
            catalog,
            Options.Create(eventOptions),
            Options.Create(lostFlagOptions),
            clock,
            contentReleases,
            contentSnapshotAccessor);

        clock.Advance(TimeSpan.FromMinutes(15));
        var snapshot = await resolver.ResolveAsync(CancellationToken.None);

        Assert.Equal(lostFlagOptions.CompatibilityServerTime.AddMinutes(15), snapshot.ServerTime);
        Assert.Null(snapshot.Deployment);
        Assert.Null(snapshot.ResolvedRevision);
        Assert.Equal(contentRelease.RevisionId, snapshot.ContentReleaseRevisionId);
        Assert.Equal(revision.RevisionId, snapshot.ActivityRevisionId);
        Assert.True(snapshot.RequiresContentRelease);
        Assert.Equal(
            deployment.DeploymentId,
            (await eventReleases.GetCurrentAsync(clock.GetUtcNow(), CancellationToken.None))!.DeploymentId);

        var compatibilitySnapshotAccessor = new EventCompatibilitySnapshotAccessor
        {
            Current = snapshot
        };
        var projection = new EventReleaseProjectionService(
            eventReleases,
            catalog,
            EventNativeCombatDependencyLedgerCatalog.LoadFromContentRoot(
                FindServerContentRoot(),
                catalog),
            Options.Create(eventOptions),
            Options.Create(lostFlagOptions),
            compatibilitySnapshotAccessor,
            contentReleases);

        Assert.NotNull(eventOptions.GetActiveEvent(snapshot.ServerTime));
        Assert.Null(await projection.GetActiveAsync(CancellationToken.None));
    }

    [Fact]
    public async Task PublishedContentReleaseRejectsAnotherCurrentEventRevision()
    {
        var catalog = RecoveredEventCatalog.Load(FindCatalogPath());
        var eventReleases = CreateStore(catalog);
        var contentReleases = new InMemoryContentReleaseStore();
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var now = clock.GetUtcNow();
        var currentRevision = await eventReleases.CreateProtocolVerifiedRevisionAsync(
            1,
            now.AddMinutes(-5),
            CancellationToken.None,
            publishedStageIds: PublishedEventOneStageIds);
        await eventReleases.PublishAsync(
            currentRevision.RevisionId,
            now.AddHours(-1),
            now.AddHours(1),
            now.AddMinutes(-4),
            CancellationToken.None);
        var otherRevision = await eventReleases.CreateProtocolVerifiedRevisionAsync(
            2,
            now.AddMinutes(-3),
            CancellationToken.None);
        await eventReleases.PublishAsync(
            otherRevision.RevisionId,
            now.AddHours(2),
            now.AddHours(3),
            now.AddHours(2),
            CancellationToken.None);
        await contentReleases.PublishContentReleaseAsync(
            "mismatched-activity",
            otherRevision.RevisionId.ToString("D"),
            now.AddMinutes(-10),
            CancellationToken.None);
        var eventOptions = new EventOptions { EnablePublishedEvents = true };
        var lostFlagOptions = new LostFlagOptions();
        var resolver = new EventCompatibilityTimeResolver(
            eventReleases,
            catalog,
            Options.Create(eventOptions),
            Options.Create(lostFlagOptions),
            clock,
            contentReleases: contentReleases);
        var projection = new EventReleaseProjectionService(
            eventReleases,
            catalog,
            EventNativeCombatDependencyLedgerCatalog.LoadFromContentRoot(
                FindServerContentRoot(),
                catalog),
            Options.Create(eventOptions),
            Options.Create(lostFlagOptions),
            contentReleases: contentReleases);

        var snapshot = await resolver.ResolveAsync(CancellationToken.None);

        Assert.True(snapshot.RequiresContentRelease);
        Assert.Equal(otherRevision.RevisionId, snapshot.ActivityRevisionId);
        Assert.Null(snapshot.Deployment);
        Assert.Equal(lostFlagOptions.CompatibilityServerTime, snapshot.ServerTime);
        Assert.Null(await projection.GetActiveAsync(CancellationToken.None));
    }

    [Fact]
    public async Task ContentReleaseHandoverDuringSelectionFailsClosed()
    {
        var catalog = RecoveredEventCatalog.Load(FindCatalogPath());
        var eventReleases = CreateStore(catalog);
        var contentReleases = new InMemoryContentReleaseStore();
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var now = clock.GetUtcNow();
        var currentRevision = await eventReleases.CreateProtocolVerifiedRevisionAsync(
            1,
            now.AddMinutes(-10),
            CancellationToken.None,
            publishedStageIds: PublishedEventOneStageIds);
        await eventReleases.PublishAsync(
            currentRevision.RevisionId,
            now.AddHours(-1),
            now.AddHours(1),
            now.AddMinutes(-9),
            CancellationToken.None);
        var nextRevision = await eventReleases.CreateProtocolVerifiedRevisionAsync(
            2,
            now.AddMinutes(-8),
            CancellationToken.None);
        await eventReleases.PublishAsync(
            nextRevision.RevisionId,
            now.AddHours(2),
            now.AddHours(3),
            now.AddHours(2),
            CancellationToken.None);
        await contentReleases.PublishContentReleaseAsync(
            "content-before-handover",
            currentRevision.RevisionId.ToString("D"),
            now.AddMinutes(-20),
            CancellationToken.None);
        var switchingReader = new SwitchingContentReleaseReader(
            contentReleases,
            () => contentReleases.PublishContentReleaseAsync(
                "content-after-handover",
                nextRevision.RevisionId.ToString("D"),
                now.AddMinutes(-5),
                CancellationToken.None));
        var resolver = new EventCompatibilityTimeResolver(
            eventReleases,
            catalog,
            Options.Create(new EventOptions { EnablePublishedEvents = true }),
            Options.Create(new LostFlagOptions()),
            clock,
            switchingReader);

        var snapshot = await resolver.ResolveAsync(CancellationToken.None);

        Assert.True(snapshot.RequiresContentRelease);
        Assert.Null(snapshot.ActivityRevisionId);
        Assert.Null(snapshot.Deployment);
    }

    [Fact]
    public async Task CompatibilityClockAdvancesWithoutLeavingTheHistoricalEventWindow()
    {
        var catalog = RecoveredEventCatalog.Load(FindCatalogPath());
        var store = CreateStore(catalog);
        var eventOptions = new EventOptions { EnablePublishedEvents = true };
        var lostFlagOptions = new LostFlagOptions();
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var revision = await store.CreateProtocolVerifiedRevisionAsync(
            1,
            clock.GetUtcNow(),
            CancellationToken.None,
            publishedStageIds: PublishedEventOneStageIds);
        await store.PublishAsync(
            revision.RevisionId,
            clock.GetUtcNow().AddMinutes(-1),
            clock.GetUtcNow().AddHours(6),
            clock.GetUtcNow(),
            CancellationToken.None);
        var resolver = new EventCompatibilityTimeResolver(
            store,
            catalog,
            Options.Create(eventOptions),
            Options.Create(lostFlagOptions),
            clock);

        var before = await resolver.ResolveAsync(CancellationToken.None);
        clock.Advance(TimeSpan.FromHours(3));
        var after = await resolver.ResolveAsync(CancellationToken.None);

        Assert.Equal(TimeSpan.FromHours(3), after.ServerTime - before.ServerTime);
        Assert.Equal(before.Deployment!.DeploymentId, after.Deployment!.DeploymentId);
    }

    [Fact]
    public async Task CompatibilityClockKeepsItsOriginWhenResolverIsRebuilt()
    {
        var catalog = RecoveredEventCatalog.Load(FindCatalogPath());
        var store = CreateStore(catalog);
        var eventOptions = new EventOptions();
        var lostFlagOptions = new LostFlagOptions();
        var clock = new ManualTimeProvider(
            new DateTimeOffset(2030, 5, 6, 3, 0, 0, TimeSpan.Zero));
        var anchors = new InMemoryCompatibilityClockAnchorStore();

        var firstResolver = new EventCompatibilityTimeResolver(
            store,
            catalog,
            Options.Create(eventOptions),
            Options.Create(lostFlagOptions),
            clock,
            clockAnchorStore: anchors);
        var before = await firstResolver.ResolveAsync(CancellationToken.None);

        clock.Advance(TimeSpan.FromHours(1));
        var rebuiltResolver = new EventCompatibilityTimeResolver(
            store,
            catalog,
            Options.Create(eventOptions),
            Options.Create(lostFlagOptions),
            clock,
            clockAnchorStore: anchors);
        var after = await rebuiltResolver.ResolveAsync(CancellationToken.None);

        Assert.Equal(TimeSpan.FromHours(1), after.ServerTime - before.ServerTime);
        Assert.Equal(
            lostFlagOptions.CompatibilityServerTime.AddHours(1),
            after.ServerTime);
    }

    private sealed class ManualTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        private DateTimeOffset current = utcNow;

        public override DateTimeOffset GetUtcNow() => current;

        public void Advance(TimeSpan elapsed) => current = current.Add(elapsed);
    }

    private sealed class SwitchingContentReleaseReader(
        IContentReleaseStore inner,
        Func<Task> switchAfterFirstRead) : IContentReleaseStore
    {
        private int publishedReadCount;

        public int PublishedReadCount => Volatile.Read(ref publishedReadCount);

        public string ProviderName => inner.ProviderName;

        public Task InitializeAsync(CancellationToken cancellationToken) =>
            inner.InitializeAsync(cancellationToken);

        public Task<ContentReleaseRevision> CreateDraftAsync(
            ContentReleaseSnapshot snapshot,
            string createdBy,
            DateTimeOffset createdAtUtc,
            CancellationToken cancellationToken) =>
            inner.CreateDraftAsync(snapshot, createdBy, createdAtUtc, cancellationToken);

        public Task<ContentReleaseRevision?> GetAsync(
            Guid revisionId,
            CancellationToken cancellationToken) =>
            inner.GetAsync(revisionId, cancellationToken);

        public Task<IReadOnlyList<ContentReleaseRevision>> ListAsync(
            CancellationToken cancellationToken) =>
            inner.ListAsync(cancellationToken);

        public Task<ContentReleaseRevision> AdvanceAsync(
            Guid revisionId,
            ContentReleaseState targetState,
            string changedBy,
            DateTimeOffset changedAtUtc,
            ContentReleaseEvidence? resourceEvidence,
            ContentReleaseEvidence? protocolEvidence,
            CancellationToken cancellationToken) =>
            inner.AdvanceAsync(
                revisionId,
                targetState,
                changedBy,
                changedAtUtc,
                resourceEvidence,
                protocolEvidence,
                cancellationToken);

        public Task<ContentReleaseRevision> PublishAsync(
            Guid revisionId,
            string publishedBy,
            DateTimeOffset publishedAtUtc,
            CancellationToken cancellationToken) =>
            inner.PublishAsync(revisionId, publishedBy, publishedAtUtc, cancellationToken);

        public Task<ContentReleasePublicationTransition> PublishValidatedAsync(
            Guid revisionId,
            string publishedBy,
            DateTimeOffset publishedAtUtc,
            Func<CancellationToken, Task> validatePrecommitAsync,
            CancellationToken cancellationToken) =>
            inner.PublishValidatedAsync(
                revisionId,
                publishedBy,
                publishedAtUtc,
                validatePrecommitAsync,
                cancellationToken);

        public Task<ContentReleaseRevision> RetireAsync(
            Guid revisionId,
            string retiredBy,
            DateTimeOffset retiredAtUtc,
            CancellationToken cancellationToken) =>
            inner.RetireAsync(revisionId, retiredBy, retiredAtUtc, cancellationToken);

        public Task<ContentReleaseRevision> CreateRollbackDraftAsync(
            Guid sourceRevisionId,
            string newReleaseId,
            string createdBy,
            DateTimeOffset createdAtUtc,
            CancellationToken cancellationToken) =>
            inner.CreateRollbackDraftAsync(
                sourceRevisionId,
                newReleaseId,
                createdBy,
                createdAtUtc,
                cancellationToken);

        public async Task<ContentReleaseRevision?> GetPublishedAsync(
            CancellationToken cancellationToken)
        {
            var current = await inner.GetPublishedAsync(cancellationToken);
            if (Interlocked.Increment(ref publishedReadCount) == 1)
            {
                await switchAfterFirstRead();
            }

            return current;
        }
    }

    private sealed class CountingEventReleaseReader(IEventReleaseStore inner) : IEventReleaseStore
    {
        private int revisionReadCount;

        public string ProviderName => inner.ProviderName;

        public int RevisionReadCount => Volatile.Read(ref revisionReadCount);

        public Task InitializeAsync(CancellationToken cancellationToken) =>
            inner.InitializeAsync(cancellationToken);

        public Task<EventReleaseRevision> CreateDraftRevisionAsync(
            int eventGroupId,
            DateTimeOffset createdAtUtc,
            CancellationToken cancellationToken,
            EventUnlockPolicy unlockPolicy = EventUnlockPolicy.Prerequisites,
            IReadOnlyCollection<int>? publishedStageIds = null,
            IReadOnlyCollection<int>? publishedExhibitionStageIds = null,
            IReadOnlyCollection<int>? publishedEpisodeIds = null) =>
            inner.CreateDraftRevisionAsync(
                eventGroupId,
                createdAtUtc,
                cancellationToken,
                unlockPolicy,
                publishedStageIds,
                publishedExhibitionStageIds,
                publishedEpisodeIds);

        public Task<EventReleaseRevision?> GetRevisionAsync(
            Guid revisionId,
            CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref revisionReadCount);
            return inner.GetRevisionAsync(revisionId, cancellationToken);
        }

        public Task<EventReleaseRevision> AdvanceRevisionAsync(
            Guid revisionId,
            EventContentState targetState,
            CancellationToken cancellationToken,
            EventReleaseEvidence? resourceEvidence = null,
            EventReleaseEvidence? protocolEvidence = null) =>
            inner.AdvanceRevisionAsync(
                revisionId,
                targetState,
                cancellationToken,
                resourceEvidence,
                protocolEvidence);

        public Task<EventReleaseDeployment> PublishAsync(
            Guid revisionId,
            DateTimeOffset startsAtUtc,
            DateTimeOffset endsAtUtc,
            DateTimeOffset publishedAtUtc,
            CancellationToken cancellationToken) =>
            inner.PublishAsync(
                revisionId,
                startsAtUtc,
                endsAtUtc,
                publishedAtUtc,
                cancellationToken);

        public Task<EventReleaseDeployment> RetireAsync(
            Guid deploymentId,
            DateTimeOffset retiredAtUtc,
            CancellationToken cancellationToken) =>
            inner.RetireAsync(deploymentId, retiredAtUtc, cancellationToken);

        public Task<EventReleaseDeployment> RetireAndRecordPreparationRecoveryAsync(
            string releaseId,
            Guid deploymentId,
            DateTimeOffset retiredAtUtc,
            CancellationToken cancellationToken) =>
            inner.RetireAndRecordPreparationRecoveryAsync(
                releaseId,
                deploymentId,
                retiredAtUtc,
                cancellationToken);

        public Task<EventReleaseDeployment?> RecoverPreparationDeploymentAsync(
            string releaseId,
            Guid revisionId,
            DateTimeOffset configuredStartsAtUtc,
            DateTimeOffset configuredEndsAtUtc,
            DateTimeOffset recoveredAtUtc,
            CancellationToken cancellationToken) =>
            inner.RecoverPreparationDeploymentAsync(
                releaseId,
                revisionId,
                configuredStartsAtUtc,
                configuredEndsAtUtc,
                recoveredAtUtc,
                cancellationToken);

        public Task<EventReleaseDeployment> RollbackAsync(
            Guid revisionId,
            DateTimeOffset startsAtUtc,
            DateTimeOffset endsAtUtc,
            DateTimeOffset publishedAtUtc,
            CancellationToken cancellationToken) =>
            inner.RollbackAsync(
                revisionId,
                startsAtUtc,
                endsAtUtc,
                publishedAtUtc,
                cancellationToken);

        public Task<EventReleaseDeployment?> GetCurrentAsync(
            DateTimeOffset nowUtc,
            CancellationToken cancellationToken) =>
            inner.GetCurrentAsync(nowUtc, cancellationToken);

        public Task<IReadOnlyList<EventReleaseRevision>> ListRevisionsAsync(
            CancellationToken cancellationToken) =>
            inner.ListRevisionsAsync(cancellationToken);

        public Task<IReadOnlyList<EventReleaseDeployment>> ListDeploymentHistoryAsync(
            CancellationToken cancellationToken) =>
            inner.ListDeploymentHistoryAsync(cancellationToken);
    }

    private static string FindCatalogPath()
    {
        foreach (var startingDirectory in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            for (var directory = new DirectoryInfo(startingDirectory); directory is not null; directory = directory.Parent)
            {
                var outputPath = Path.Combine(
                    directory.FullName,
                    "Content",
                    RecoveredEventCatalog.FileName);
                if (File.Exists(outputPath))
                {
                    return outputPath;
                }

                var sourcePath = Path.Combine(
                    directory.FullName,
                    "src",
                    "LostFlag.Server",
                    "Content",
                    RecoveredEventCatalog.FileName);
                if (File.Exists(sourcePath))
                {
                    return sourcePath;
                }
            }
        }

        throw new FileNotFoundException($"Could not find {RecoveredEventCatalog.FileName}.");
    }

    private static InMemoryEventReleaseStore CreateStore(RecoveredEventCatalog catalog) =>
        new(
            catalog,
            EventNativeCombatDependencyLedgerCatalog.LoadFromContentRoot(
                FindServerContentRoot(),
                catalog));

    private static string FindServerContentRoot()
    {
        var contentDirectory = Path.GetDirectoryName(FindCatalogPath())
            ?? throw new InvalidOperationException("Could not find the server content directory.");
        return Directory.GetParent(contentDirectory)?.FullName
            ?? throw new InvalidOperationException("Could not find the server content root.");
    }
}
