using LostFlag.Server.Application;
using LostFlag.Server.Storage;
using Microsoft.Extensions.Configuration;
using Npgsql;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class PostgresEventReleaseStoreTests
{
    private static readonly IReadOnlyCollection<int> PublishedEventOneStageIds =
        [5001101, 5001102, 5001103, 5001104, 5001105];

    [Fact]
    public async Task LegacyRevisionMigratesOnceWithoutExpandingANewEmptySnapshot()
    {
        await using var scope = await PostgresEventReleaseScope.CreateLegacyAsync();
        var legacyRevisionId = await scope.SeedLegacyRevisionAsync(1);
        await scope.MigrateAsync();
        var emptyRevision = await scope.Store.CreateDraftRevisionAsync(
            2,
            DateTimeOffset.UtcNow,
            CancellationToken.None,
            publishedStageIds: [],
            publishedExhibitionStageIds: [],
            publishedEpisodeIds: []);

        var reloaded = CreateStore(scope.Configuration, scope.Catalog, scope.NativeCombatDependencyLedger);
        await reloaded.InitializeAsync(CancellationToken.None);
        await reloaded.InitializeAsync(CancellationToken.None);
        var revisions = await reloaded.ListRevisionsAsync(CancellationToken.None);
        var legacy = revisions.Single(revision => revision.RevisionId == legacyRevisionId);
        var group = scope.Catalog.Groups.Single(candidate => candidate.EventGroupId == 1);

        Assert.Equal(
            group.Stages
                .OrderBy(stage => stage.StageNo)
                .ThenBy(stage => stage.StageId)
                .Select(stage => stage.StageId),
            legacy.PublishedStageIds);
        Assert.Empty(legacy.PublishedExhibitionStageIds);
        Assert.Equal(
            group.Episodes.OrderBy(episode => episode.EpisodeId).Select(episode => episode.EpisodeId),
            legacy.PublishedEpisodeIds);
        Assert.Empty(revisions.Single(revision =>
            revision.RevisionId == emptyRevision.RevisionId).PublishedStageIds);
        Assert.Empty(revisions.Single(revision =>
            revision.RevisionId == emptyRevision.RevisionId).PublishedEpisodeIds);

        var startsAt = DateTimeOffset.UtcNow.AddDays(1);
        await Assert.ThrowsAsync<EventReleaseResourceEvidenceRequiredException>(
            () => reloaded.PublishAsync(
                legacyRevisionId,
                startsAt,
                startsAt.AddDays(1),
                startsAt,
                CancellationToken.None));
    }

    [Fact]
    public async Task PostgreSqlReadinessIsMonotonicAndConcurrentPublishingCommitsOneDeployment()
    {
        await using var scope = await PostgresEventReleaseScope.CreateAsync();
        var createdAt = new DateTimeOffset(2026, 8, 14, 9, 0, 0, TimeSpan.Zero);
        var revision = await scope.Store.CreateDraftRevisionAsync(
            1,
            createdAt,
            CancellationToken.None,
            publishedStageIds: PublishedEventOneStageIds,
            publishedEpisodeIds: [30010001]);
        var snapshotEpisodeIds = revision.PublishedEpisodeIds.ToArray();

        await Assert.ThrowsAsync<EventReleaseInvalidStateTransitionException>(
            () => scope.Store.AdvanceRevisionAsync(
                revision.RevisionId,
                EventContentState.ProtocolVerified,
                CancellationToken.None));
        await scope.Store.AdvanceRevisionAsync(
            revision.RevisionId,
            EventContentState.ResourceComplete,
            CancellationToken.None,
            resourceEvidence: new EventReleaseEvidence(
                "event-release/1/resources/r1",
                createdAt.AddMinutes(1)));
        await Assert.ThrowsAsync<EventReleaseInvalidStateTransitionException>(
            () => scope.Store.AdvanceRevisionAsync(
                revision.RevisionId,
                EventContentState.ResourceComplete,
                CancellationToken.None));
        await Assert.ThrowsAsync<EventReleaseProtocolEvidenceRequiredException>(
            () => scope.Store.AdvanceRevisionAsync(
                revision.RevisionId,
                EventContentState.ProtocolVerified,
                CancellationToken.None));
        await scope.Store.AdvanceRevisionAsync(
            revision.RevisionId,
            EventContentState.ProtocolVerified,
            CancellationToken.None,
            protocolEvidence: new EventReleaseEvidence(
                "event-release/1/protocol/r1",
                createdAt.AddMinutes(2)));

        var startsAt = createdAt.AddDays(1);
        var endsAt = createdAt.AddDays(2);
        var concurrentStore = CreateStore(
            scope.Configuration,
            scope.Catalog,
            scope.NativeCombatDependencyLedger);
        var attempts = await Task.WhenAll(
            CapturePublishAsync(scope.Store, revision.RevisionId, startsAt, endsAt, startsAt),
            CapturePublishAsync(concurrentStore, revision.RevisionId, startsAt, endsAt, startsAt));

        Assert.Single(attempts, attempt => attempt.Deployment is not null);
        Assert.Single(attempts, attempt =>
            attempt.Exception is EventReleaseNotReadyToPublishException);

        var reloaded = CreateStore(scope.Configuration, scope.Catalog, scope.NativeCombatDependencyLedger);
        await reloaded.InitializeAsync(CancellationToken.None);
        var persisted = await reloaded.GetRevisionAsync(revision.RevisionId, CancellationToken.None);
        var history = await reloaded.ListDeploymentHistoryAsync(CancellationToken.None);

        Assert.NotNull(persisted);
        Assert.Equal(EventContentState.Published, persisted!.ContentState);
        Assert.Equal(snapshotEpisodeIds, persisted.PublishedEpisodeIds);
        Assert.Equal(
            "event-release/1/resources/r1",
            persisted.ResourceEvidence!.EvidenceReference);
        Assert.Equal(
            "event-release/1/protocol/r1",
            persisted.ProtocolEvidence!.EvidenceReference);
        Assert.Single(history);
    }

    [Fact]
    public async Task PostgresDraftRevisionAcceptsThePublishedFirstFiveAndRejectsInvalidStageSetsBeforeWriting()
    {
        await using var scope = await PostgresEventReleaseScope.CreateAsync();
        var createdAt = new DateTimeOffset(2026, 9, 4, 9, 0, 0, TimeSpan.Zero);

        var incomplete = await Assert.ThrowsAsync<EventNativeCombatPublicationException>(() =>
            scope.Store.CreateDraftRevisionAsync(
                1,
                createdAt,
                CancellationToken.None,
                publishedStageIds: [5001101]));
        Assert.Equal(
            EventNativeCombatPublicationFailureReason.IncompleteStageSet,
            incomplete.Reason);
        Assert.Empty(await scope.Store.ListRevisionsAsync(CancellationToken.None));

        var pending = await Assert.ThrowsAsync<EventNativeCombatPublicationException>(() =>
            scope.Store.CreateDraftRevisionAsync(
                1,
                createdAt,
                CancellationToken.None,
                publishedStageIds: [5001106]));
        Assert.Equal(EventNativeCombatPublicationFailureReason.PendingStage, pending.Reason);
        Assert.Empty(await scope.Store.ListRevisionsAsync(CancellationToken.None));

        var revision = await scope.Store.CreateDraftRevisionAsync(
            1,
            createdAt,
            CancellationToken.None,
            publishedStageIds: PublishedEventOneStageIds);

        Assert.Equal(PublishedEventOneStageIds, revision.PublishedStageIds);
    }

    [Fact]
    public async Task PostgreSqlPersistsRetirementAndRollbackWithOneEffectiveCurrentDeployment()
    {
        await using var scope = await PostgresEventReleaseScope.CreateAsync();
        var publishedAt = new DateTimeOffset(2026, 8, 14, 9, 0, 0, TimeSpan.Zero);
        var firstRevision = await scope.Store.CreateProtocolVerifiedRevisionAsync(
            1,
            publishedAt,
            CancellationToken.None,
            EventUnlockPolicy.DirectView,
            publishedStageIds: PublishedEventOneStageIds);
        var secondRevision = await scope.Store.CreateProtocolVerifiedRevisionAsync(
            2,
            publishedAt.AddMinutes(1),
            CancellationToken.None);
        var first = await scope.Store.PublishAsync(
            firstRevision.RevisionId,
            publishedAt.AddDays(1),
            publishedAt.AddDays(10),
            publishedAt.AddDays(1),
            CancellationToken.None);

        await Assert.ThrowsAsync<EventReleaseWindowConflictException>(
            () => scope.Store.PublishAsync(
                secondRevision.RevisionId,
                publishedAt.AddDays(2),
                publishedAt.AddDays(11),
                publishedAt.AddDays(2),
                CancellationToken.None));
        Assert.Equal(
            EventContentState.ProtocolVerified,
            (await scope.Store.GetRevisionAsync(secondRevision.RevisionId, CancellationToken.None))!
                .ContentState);

        var handover = publishedAt.AddDays(3);
        await scope.Store.RetireAsync(first.DeploymentId, handover, CancellationToken.None);
        var second = await scope.Store.PublishAsync(
            secondRevision.RevisionId,
            handover,
            publishedAt.AddDays(12),
            handover,
            CancellationToken.None);
        var rollbackAt = publishedAt.AddDays(5);
        var rollback = await scope.Store.RollbackAsync(
            firstRevision.RevisionId,
            rollbackAt,
            publishedAt.AddDays(15),
            rollbackAt,
            CancellationToken.None);

        var reloaded = CreateStore(scope.Configuration, scope.Catalog, scope.NativeCombatDependencyLedger);
        await reloaded.InitializeAsync(CancellationToken.None);
        var current = await reloaded.GetCurrentAsync(rollbackAt.AddMinutes(1), CancellationToken.None);
        var history = await reloaded.ListDeploymentHistoryAsync(CancellationToken.None);

        Assert.Equal("Postgres", reloaded.ProviderName);
        Assert.Equal(rollback.DeploymentId, current!.DeploymentId);
        Assert.Equal(second.DeploymentId, rollback.ReplacesDeploymentId);
        Assert.Equal(3, history.Count);
        Assert.Equal(handover, history.Single(item => item.DeploymentId == first.DeploymentId).RetiredAtUtc);
        Assert.Equal(rollbackAt, history.Single(item => item.DeploymentId == second.DeploymentId).RetiredAtUtc);
        var revisions = await reloaded.ListRevisionsAsync(CancellationToken.None);
        Assert.Equal(2, revisions.Count);
        var reloadedFirstRevision = revisions.Single(item => item.RevisionId == firstRevision.RevisionId);
        Assert.Equal(EventContentState.Published, reloadedFirstRevision.ContentState);
        Assert.Equal(EventUnlockPolicy.DirectView, reloadedFirstRevision.UnlockPolicy);
        Assert.NotEmpty(reloadedFirstRevision.PublishedStageIds);
        Assert.NotEmpty(reloadedFirstRevision.PublishedEpisodeIds);
    }

    [Fact]
    public async Task PostgreSqlRetirementAndRollbackCannotPrecedeDeploymentPublication()
    {
        await using var scope = await PostgresEventReleaseScope.CreateAsync();
        var startsAt = new DateTimeOffset(2026, 8, 15, 0, 0, 0, TimeSpan.Zero);
        var firstRevision = await scope.Store.CreateProtocolVerifiedRevisionAsync(
            1,
            startsAt.AddDays(-1),
            CancellationToken.None,
            publishedStageIds: PublishedEventOneStageIds);
        var secondRevision = await scope.Store.CreateProtocolVerifiedRevisionAsync(
            2,
            startsAt.AddDays(-1),
            CancellationToken.None);
        var first = await scope.Store.PublishAsync(
            firstRevision.RevisionId,
            startsAt,
            startsAt.AddDays(10),
            startsAt.AddHours(1),
            CancellationToken.None);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => scope.Store.RetireAsync(
                first.DeploymentId,
                startsAt.AddMinutes(30),
                CancellationToken.None));
        var directWrite = await Assert.ThrowsAsync<PostgresException>(
            () => scope.SetRetiredAtAsync(
                first.DeploymentId,
                startsAt.AddMinutes(30)));
        Assert.Equal(PostgresErrorCodes.CheckViolation, directWrite.SqlState);

        var handover = startsAt.AddHours(2);
        await scope.Store.RetireAsync(first.DeploymentId, handover, CancellationToken.None);
        var replacement = await scope.Store.PublishAsync(
            secondRevision.RevisionId,
            handover,
            startsAt.AddDays(12),
            handover.AddHours(1),
            CancellationToken.None);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => scope.Store.RollbackAsync(
                firstRevision.RevisionId,
                handover.AddMinutes(30),
                startsAt.AddDays(13),
                handover.AddMinutes(30),
                CancellationToken.None));
        Assert.Null((await scope.Store.ListDeploymentHistoryAsync(CancellationToken.None))
            .Single(deployment => deployment.DeploymentId == replacement.DeploymentId)
            .RetiredAtUtc);
    }

    [Fact]
    public async Task PostgreSqlPublishAndRollbackRejectPublishedAtOutsideTheDeploymentWindow()
    {
        await using var scope = await PostgresEventReleaseScope.CreateAsync();
        var startsAt = UtcNowAtWholeSecond().AddHours(-1);
        var endsAt = startsAt.AddHours(6);
        var revision = await scope.Store.CreateProtocolVerifiedRevisionAsync(
            1,
            startsAt,
            CancellationToken.None,
            publishedStageIds: PublishedEventOneStageIds);

        await Assert.ThrowsAsync<ArgumentException>(() => scope.Store.PublishAsync(
            revision.RevisionId,
            startsAt,
            endsAt,
            startsAt.AddTicks(-1),
            CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() => scope.Store.PublishAsync(
            revision.RevisionId,
            startsAt,
            endsAt,
            endsAt,
            CancellationToken.None));
        Assert.Empty(await scope.Store.ListDeploymentHistoryAsync(CancellationToken.None));

        var published = await scope.Store.PublishAsync(
            revision.RevisionId,
            startsAt,
            endsAt,
            startsAt,
            CancellationToken.None);
        var retiredAt = startsAt.AddMinutes(5);
        await scope.Store.RetireAsync(published.DeploymentId, retiredAt, CancellationToken.None);

        await Assert.ThrowsAsync<ArgumentException>(() => scope.Store.RollbackAsync(
            revision.RevisionId,
            startsAt.AddMinutes(10),
            endsAt.AddHours(1),
            startsAt.AddMinutes(9),
            CancellationToken.None));
        Assert.Equal(
            retiredAt,
            (await scope.Store.ListDeploymentHistoryAsync(CancellationToken.None))
                .Single(deployment => deployment.DeploymentId == published.DeploymentId)
                .RetiredAtUtc);
    }

    [Fact]
    public async Task PostgreSqlPreparationRecoveryRetirementIsAtomicAndRejectsManualRetirement()
    {
        await using var scope = await PostgresEventReleaseScope.CreateAsync();
        var now = UtcNowAtWholeSecond();
        var startsAt = now.AddMinutes(-1);
        var endsAt = now.AddHours(4);
        var revision = await scope.Store.CreateProtocolVerifiedRevisionAsync(
            1,
            startsAt,
            CancellationToken.None,
            publishedStageIds: PublishedEventOneStageIds);
        var deployment = await scope.Store.PublishAsync(
            revision.RevisionId,
            startsAt,
            endsAt,
            startsAt,
            CancellationToken.None);
        var concurrentStore = CreateStore(
            scope.Configuration,
            scope.Catalog,
            scope.NativeCombatDependencyLedger);

        var attempts = await Task.WhenAll(
            CapturePreparationRetirementAsync(scope.Store, "postgres-release-atomic", deployment.DeploymentId, now),
            CapturePreparationRetirementAsync(concurrentStore, "postgres-release-atomic", deployment.DeploymentId, now));

        Assert.Single(attempts, attempt => attempt.Deployment is not null);
        Assert.Single(attempts, attempt => attempt.Exception is InvalidOperationException);
        Assert.Equal(1, await scope.CountPreparationRecoveryRowsAsync());
        Assert.Equal(
            now,
            (await scope.Store.ListDeploymentHistoryAsync(CancellationToken.None))
                .Single(item => item.DeploymentId == deployment.DeploymentId)
                .RetiredAtUtc);

        var recovered = await scope.Store.RecoverPreparationDeploymentAsync(
            "postgres-release-atomic",
            revision.RevisionId,
            startsAt,
            endsAt,
            now.AddMinutes(1),
            CancellationToken.None);
        Assert.NotNull(recovered);
        Assert.Equal(0, await scope.CountPreparationRecoveryRowsAsync());

        await scope.Store.RetireAsync(recovered!.DeploymentId, now.AddMinutes(2), CancellationToken.None);
        var manualRevision = await scope.Store.CreateProtocolVerifiedRevisionAsync(
            1,
            startsAt,
            CancellationToken.None,
            publishedStageIds: PublishedEventOneStageIds);
        var manualDeployment = await scope.Store.PublishAsync(
            manualRevision.RevisionId,
            now.AddMinutes(2),
            endsAt,
            now.AddMinutes(2),
            CancellationToken.None);
        await scope.SetRetiredAtAsync(manualDeployment.DeploymentId, now.AddMinutes(3));

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            scope.Store.RetireAndRecordPreparationRecoveryAsync(
                "postgres-release-manual",
                manualDeployment.DeploymentId,
                now.AddMinutes(3),
                CancellationToken.None));
        Assert.Equal(0, await scope.CountPreparationRecoveryRowsAsync());
    }

    [Fact]
    public async Task PostgreSqlPreparationRecoveryRejectsANewerDeploymentInTheSameConfiguredWindow()
    {
        await using var scope = await PostgresEventReleaseScope.CreateAsync();
        var now = UtcNowAtWholeSecond();
        var startsAt = now.AddMinutes(-1);
        var endsAt = now.AddHours(4);
        var revision = await scope.Store.CreateProtocolVerifiedRevisionAsync(
            1,
            startsAt,
            CancellationToken.None,
            publishedStageIds: PublishedEventOneStageIds);
        var source = await scope.Store.PublishAsync(
            revision.RevisionId,
            startsAt,
            endsAt,
            startsAt,
            CancellationToken.None);
        await scope.Store.RetireAndRecordPreparationRecoveryAsync(
            "postgres-release-newer",
            source.DeploymentId,
            now,
            CancellationToken.None);
        await scope.Store.RollbackAsync(
            revision.RevisionId,
            now.AddMinutes(10),
            endsAt,
            now.AddMinutes(10),
            CancellationToken.None);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            scope.Store.RecoverPreparationDeploymentAsync(
                "postgres-release-newer",
                revision.RevisionId,
                startsAt,
                endsAt,
                now.AddMinutes(20),
                CancellationToken.None));
        Assert.Contains("newer deployment", exception.Message, StringComparison.Ordinal);
        Assert.Equal(1, await scope.CountPreparationRecoveryRowsAsync());
    }

    [Fact]
    public async Task FourthRedWhiteDeploymentProjectsAndPreventsOverlapUntilRetired()
    {
        await using var scope = await PostgresEventReleaseScope.CreateAsync();
        var startsAt = new DateTimeOffset(2026, 8, 16, 0, 0, 0, TimeSpan.Zero);
        var endsAt = startsAt.AddDays(10);
        var fourthRevision = await scope.Store.CreateProtocolVerifiedRevisionAsync(
            4, startsAt.AddDays(-1), CancellationToken.None);
        var fourth = await scope.Store.PublishAsync(fourthRevision.RevisionId,
            startsAt, endsAt, startsAt, CancellationToken.None);
        Assert.Equal(4, (await scope.Store.GetCurrentAsync(startsAt.AddHours(1), CancellationToken.None))!.EventGroupId);

        var firstRevision = await scope.Store.CreateProtocolVerifiedRevisionAsync(
            1,
            startsAt.AddDays(-1),
            CancellationToken.None,
            publishedStageIds: PublishedEventOneStageIds);
        await Assert.ThrowsAsync<EventReleaseWindowConflictException>(() => scope.Store.PublishAsync(
            firstRevision.RevisionId,
            startsAt,
            endsAt,
            startsAt,
            CancellationToken.None));
        await scope.Store.RetireAsync(fourth.DeploymentId, startsAt.AddHours(2), CancellationToken.None);
        var first = await scope.Store.PublishAsync(firstRevision.RevisionId,
            startsAt.AddHours(2), endsAt, startsAt.AddHours(2), CancellationToken.None);
        Assert.Equal(
            first.DeploymentId,
            (await scope.Store.GetCurrentAsync(startsAt.AddHours(3), CancellationToken.None))!
                .DeploymentId);

        var secondRevision = await scope.Store.CreateProtocolVerifiedRevisionAsync(
            2,
            startsAt,
            CancellationToken.None);
        await scope.Store.PublishAsync(
            secondRevision.RevisionId,
            startsAt.AddDays(-10),
            startsAt.AddDays(-1),
            startsAt.AddDays(-10),
            CancellationToken.None);
        var rollback = await scope.Store.RollbackAsync(
            secondRevision.RevisionId,
            startsAt.AddDays(2),
            endsAt.AddDays(2),
            startsAt.AddDays(2),
            CancellationToken.None);

        Assert.Equal(first.DeploymentId, rollback.ReplacesDeploymentId);
        Assert.Contains(
            await scope.Store.ListDeploymentHistoryAsync(CancellationToken.None),
            deployment => deployment.EventGroupId == 4 && deployment.RetiredAtUtc == startsAt.AddHours(2));
    }

    private static DateTimeOffset UtcNowAtWholeSecond()
    {
        var utcNow = DateTimeOffset.UtcNow;
        return utcNow.AddTicks(-(utcNow.Ticks % TimeSpan.TicksPerSecond));
    }

    private static async Task<PublishAttempt> CapturePublishAsync(
        IEventReleaseStore store,
        Guid revisionId,
        DateTimeOffset startsAt,
        DateTimeOffset endsAt,
        DateTimeOffset publishedAt)
    {
        try
        {
            return new PublishAttempt(
                await store.PublishAsync(
                    revisionId,
                    startsAt,
                    endsAt,
                    publishedAt,
                    CancellationToken.None),
                null);
        }
        catch (Exception exception)
        {
            return new PublishAttempt(null, exception);
        }
    }

    private sealed record PublishAttempt(
        EventReleaseDeployment? Deployment,
        Exception? Exception);

    private static async Task<PublishAttempt> CapturePreparationRetirementAsync(
        IEventReleaseStore store,
        string releaseId,
        Guid deploymentId,
        DateTimeOffset retiredAtUtc)
    {
        try
        {
            return new PublishAttempt(
                await store.RetireAndRecordPreparationRecoveryAsync(
                    releaseId,
                    deploymentId,
                    retiredAtUtc,
                    CancellationToken.None),
                null);
        }
        catch (Exception exception)
        {
            return new PublishAttempt(null, exception);
        }
    }

    private sealed class PostgresEventReleaseScope : IAsyncDisposable
    {
        private readonly string schemaName;
        private readonly string schemaConnectionString;
        private readonly string scopedConnectionString;

        private PostgresEventReleaseScope(
            string schemaName,
            string schemaConnectionString,
            IConfiguration configuration,
            RecoveredEventCatalog catalog,
            EventNativeCombatDependencyLedgerCatalog nativeCombatDependencyLedger,
            PostgresEventReleaseStore store)
        {
            this.schemaName = schemaName;
            this.schemaConnectionString = schemaConnectionString;
            scopedConnectionString = configuration.GetConnectionString("LostFlag")!;
            Configuration = configuration;
            Catalog = catalog;
            NativeCombatDependencyLedger = nativeCombatDependencyLedger;
            Store = store;
        }

        public IConfiguration Configuration { get; }

        public RecoveredEventCatalog Catalog { get; }

        public EventNativeCombatDependencyLedgerCatalog NativeCombatDependencyLedger { get; }

        public PostgresEventReleaseStore Store { get; }

        public async Task SeedArchivedDuplicateDeploymentAsync(
            DateTimeOffset startsAt,
            DateTimeOffset endsAt)
        {
            await using var connection = new NpgsqlConnection(scopedConnectionString);
            await connection.OpenAsync();
            var revisionId = Guid.NewGuid();
            const string sql =
                """
                INSERT INTO event_release_revisions
                    (revision_id, event_group_id, event_top_group_id, root_event_id, root_chapter_id, created_at)
                VALUES
                    (@revision_id, 4, 401, 41, 0, @created_at);
                INSERT INTO event_release_deployments
                    (deployment_id, revision_id, event_group_id, starts_at, ends_at, published_at)
                VALUES
                    (@deployment_id, @revision_id, 4, @starts_at, @ends_at, @published_at);
                """;
            await using var command = new NpgsqlCommand(sql, connection);
            command.Parameters.AddWithValue("revision_id", revisionId);
            command.Parameters.AddWithValue("deployment_id", Guid.NewGuid());
            command.Parameters.AddWithValue("starts_at", startsAt);
            command.Parameters.AddWithValue("ends_at", endsAt);
            command.Parameters.AddWithValue("created_at", startsAt.AddDays(-1));
            command.Parameters.AddWithValue("published_at", startsAt.AddDays(-1));
            await command.ExecuteNonQueryAsync();
        }

        public async Task<Guid> SeedLegacyRevisionAsync(int eventGroupId)
        {
            var group = Catalog.Groups.Single(candidate => candidate.EventGroupId == eventGroupId);
            var revisionId = Guid.NewGuid();
            await using var connection = new NpgsqlConnection(scopedConnectionString);
            await connection.OpenAsync();
            const string sql =
                """
                INSERT INTO event_release_revisions
                    (revision_id, event_group_id, event_top_group_id, root_event_id,
                     root_chapter_id, created_at)
                VALUES
                    (@revision_id, @event_group_id, @event_top_group_id, @root_event_id,
                     @root_chapter_id, @created_at);
                """;
            await using var command = new NpgsqlCommand(sql, connection);
            command.Parameters.AddWithValue("revision_id", revisionId);
            command.Parameters.AddWithValue("event_group_id", group.EventGroupId);
            command.Parameters.AddWithValue("event_top_group_id", group.EventTopGroupId);
            command.Parameters.AddWithValue("root_event_id", group.RootEvent.EventId);
            command.Parameters.AddWithValue(
                "root_chapter_id",
                group.RootEvent.ChapterEntry.ChapterId);
            command.Parameters.AddWithValue("created_at", DateTimeOffset.UtcNow);
            await command.ExecuteNonQueryAsync();
            return revisionId;
        }

        public async Task SetRetiredAtAsync(
            Guid deploymentId,
            DateTimeOffset retiredAtUtc)
        {
            await using var connection = new NpgsqlConnection(scopedConnectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(
                "UPDATE event_release_deployments SET retired_at = @retired_at WHERE deployment_id = @deployment_id;",
                connection);
            command.Parameters.AddWithValue("deployment_id", deploymentId);
            command.Parameters.AddWithValue("retired_at", retiredAtUtc);
            await command.ExecuteNonQueryAsync();
        }

        public async Task<long> CountPreparationRecoveryRowsAsync()
        {
            await using var connection = new NpgsqlConnection(scopedConnectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(
                "SELECT COUNT(*) FROM local_release_preparation_recovery_journal;",
                connection);
            return Convert.ToInt64(await command.ExecuteScalarAsync());
        }

        public Task MigrateAsync() =>
            MigrateAsync(CancellationToken.None);

        public static Task<PostgresEventReleaseScope> CreateAsync() =>
            CreateAsync(migrate: true);

        public static async Task<PostgresEventReleaseScope> CreateLegacyAsync()
        {
            var scope = await CreateAsync(migrate: false);
            await scope.PrepareLegacySchemaAsync();
            return scope;
        }

        private static async Task<PostgresEventReleaseScope> CreateAsync(bool migrate)
        {
            var schemaConnectionString = PostgresTestEnvironment.RequireConnectionString();
            var schemaName = $"lostflag_event_release_{Guid.NewGuid():N}";
            try
            {
                await using var connection = new NpgsqlConnection(schemaConnectionString);
                await connection.OpenAsync();
                await using var command = new NpgsqlCommand(
                    $"CREATE SCHEMA \"{schemaName}\";",
                    connection);
                await command.ExecuteNonQueryAsync();
            }
            catch (NpgsqlException exception)
            {
                throw PostgresTestEnvironment.Unavailable(exception);
            }

            var connectionString = new NpgsqlConnectionStringBuilder(schemaConnectionString)
            {
                SearchPath = schemaName
            }.ConnectionString;
            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ConnectionStrings:LostFlag"] = connectionString
                })
                .Build();
            var catalog = RecoveredEventCatalog.Load(FindCatalogPath());
            var nativeCombatDependencyLedger = EventNativeCombatDependencyLedgerCatalog
                .LoadFromContentRoot(FindServerContentRoot(), catalog);
            var store = CreateStore(configuration, catalog, nativeCombatDependencyLedger);
            var scope = new PostgresEventReleaseScope(
                schemaName,
                schemaConnectionString,
                configuration,
                catalog,
                nativeCombatDependencyLedger,
                store);
            if (migrate)
            {
                await scope.MigrateAsync();
            }

            return scope;
        }

        private async Task MigrateAsync(CancellationToken cancellationToken)
        {
            await PostgresTestEnvironment.MigrateAsync(Configuration, cancellationToken);
            await Store.InitializeAsync(cancellationToken);
        }

        private async Task PrepareLegacySchemaAsync()
        {
            await PostgresTestEnvironment.ApplyMigrationsThroughAsync(
                Configuration,
                10,
                CancellationToken.None);
            await using var connection = new NpgsqlConnection(scopedConnectionString);
            await connection.OpenAsync();
            await using (var command = new NpgsqlCommand(
                             """
                             CREATE TABLE event_release_revisions (
                                 revision_id UUID PRIMARY KEY,
                                 event_group_id INTEGER NOT NULL CHECK (event_group_id BETWEEN 1 AND 5),
                                 event_top_group_id INTEGER NOT NULL,
                                 root_event_id INTEGER NOT NULL,
                                 root_chapter_id INTEGER NOT NULL,
                                 created_at TIMESTAMPTZ NOT NULL
                             );
                             """,
                             connection))
            {
                await command.ExecuteNonQueryAsync();
            }
        }

        public async ValueTask DisposeAsync()
        {
            await using var connection = new NpgsqlConnection(schemaConnectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(
                $"DROP SCHEMA IF EXISTS \"{schemaName}\" CASCADE;",
                connection);
            await command.ExecuteNonQueryAsync();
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

        private static string FindServerContentRoot()
        {
            var contentDirectory = Path.GetDirectoryName(FindCatalogPath())
                ?? throw new InvalidOperationException("Could not find the server content directory.");
            return Directory.GetParent(contentDirectory)?.FullName
                ?? throw new InvalidOperationException("Could not find the server content root.");
        }
    }

    private static PostgresEventReleaseStore CreateStore(
        IConfiguration configuration,
        RecoveredEventCatalog catalog,
        EventNativeCombatDependencyLedgerCatalog nativeCombatDependencyLedger) =>
        new(configuration, catalog, nativeCombatDependencyLedger);
}
