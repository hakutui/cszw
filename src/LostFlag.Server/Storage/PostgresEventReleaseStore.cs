using LostFlag.Server.Application;
using Npgsql;
using NpgsqlTypes;

namespace LostFlag.Server.Storage;

public sealed class PostgresEventReleaseStore(
    IConfiguration configuration,
    RecoveredEventCatalog catalog,
    EventNativeCombatDependencyLedgerCatalog nativeCombatDependencyLedger,
    LaunchEventStageCatalog? launchStages = null) : IEventReleaseStore
{
    private const string RevisionColumns =
        "revision_id, event_group_id, event_top_group_id, root_event_id, root_chapter_id, " +
        "content_state, unlock_policy, published_stage_ids, " +
        "published_exhibition_stage_ids, published_episode_ids, " +
        "resource_evidence_reference, resource_evidence_verified_at, " +
        "protocol_evidence_reference, protocol_evidence_verified_at, created_at";
    private const string DeploymentColumns =
        "deployment_id, revision_id, event_group_id, starts_at, ends_at, published_at, retired_at, replaces_deployment_id";
    private readonly string connectionString =
        configuration.GetConnectionString("LostFlag")
        ?? throw new InvalidOperationException("ConnectionStrings:LostFlag is required.");

    public string ProviderName => "Postgres";

    public async Task InitializeAsync(CancellationToken cancellationToken)
    {
        const string readinessSql =
            """
            SELECT revision_id, event_group_id, event_top_group_id, root_event_id,
                   root_chapter_id, content_state, unlock_policy,
                   published_stage_ids, published_exhibition_stage_ids,
                   published_episode_ids, resource_evidence_reference,
                   resource_evidence_verified_at, protocol_evidence_reference,
                   protocol_evidence_verified_at, snapshot_version, created_at
            FROM event_release_revisions LIMIT 0;
            SELECT deployment_id, revision_id, event_group_id, starts_at, ends_at,
                   published_at, retired_at, replaces_deployment_id
            FROM event_release_deployments LIMIT 0;
            SELECT release_id, deployment_id, revision_id, event_group_id,
                   starts_at, ends_at, published_at, retired_at,
                   replaces_deployment_id, created_at
            FROM local_release_preparation_recovery_journal LIMIT 0;
            """;

        await using var connection = await OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(readinessSql, connection);
        await command.ExecuteNonQueryAsync(cancellationToken);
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

        await using var connection = await OpenAsync(cancellationToken);
        const string sql =
            """
            INSERT INTO event_release_revisions
                (revision_id, event_group_id, event_top_group_id, root_event_id, root_chapter_id,
                 content_state, unlock_policy, published_stage_ids,
                 published_exhibition_stage_ids, published_episode_ids,
                 resource_evidence_reference, resource_evidence_verified_at,
                 protocol_evidence_reference, protocol_evidence_verified_at,
                 snapshot_version, created_at)
            VALUES
                (@revision_id, @event_group_id, @event_top_group_id, @root_event_id, @root_chapter_id,
                 @content_state, @unlock_policy, @published_stage_ids,
                 @published_exhibition_stage_ids, @published_episode_ids,
                 @resource_evidence_reference, @resource_evidence_verified_at,
                 @protocol_evidence_reference, @protocol_evidence_verified_at, 1, @created_at);
            """;
        await using var command = new NpgsqlCommand(sql, connection);
        AddRevisionParameters(command, revision);
        await command.ExecuteNonQueryAsync(cancellationToken);
        return revision;
    }

    public async Task<EventReleaseRevision?> GetRevisionAsync(
        Guid revisionId,
        CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        return await ReadRevisionAsync(connection, null, revisionId, cancellationToken);
    }

    public async Task<EventReleaseRevision> AdvanceRevisionAsync(
        Guid revisionId,
        EventContentState targetState,
        CancellationToken cancellationToken,
        EventReleaseEvidence? resourceEvidence = null,
        EventReleaseEvidence? protocolEvidence = null)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var revision = await ReadRevisionAsync(connection, null, revisionId, cancellationToken)
            ?? throw new EventReleaseRevisionNotFoundException();
        if (!EventReleasePolicy.CanAdvance(revision.ContentState, targetState))
        {
            throw new EventReleaseInvalidStateTransitionException(
                revision.ContentState,
                targetState);
        }

        var persistedResourceEvidence = revision.ResourceEvidence;
        var persistedProtocolEvidence = revision.ProtocolEvidence;
        switch (targetState)
        {
            case EventContentState.ResourceComplete:
                EventReleasePolicy.EnsureResourceEvidence(resourceEvidence);
                persistedResourceEvidence = resourceEvidence;
                break;
            case EventContentState.ProtocolVerified:
                EventReleasePolicy.EnsureResourceEvidence(revision.ResourceEvidence);
                EventReleasePolicy.EnsureProtocolEvidence(protocolEvidence);
                persistedProtocolEvidence = protocolEvidence;
                break;
            default:
                throw new EventReleaseInvalidStateTransitionException(
                    revision.ContentState,
                    targetState);
        }

        var advanced = await UpdateRevisionContentStateAsync(
            connection,
            null,
            revision.RevisionId,
            revision.ContentState,
            targetState,
            persistedResourceEvidence,
            persistedProtocolEvidence,
            cancellationToken);
        if (advanced is not null)
        {
            return advanced;
        }

        var current = await ReadRevisionAsync(connection, null, revisionId, cancellationToken)
            ?? throw new EventReleaseRevisionNotFoundException();
        throw new EventReleaseInvalidStateTransitionException(current.ContentState, targetState);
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
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await PostgresContentPublicationCoordinator.AcquireAsync(
            connection,
            transaction,
            cancellationToken);
        var revision = await ReadRevisionAsync(
            connection,
            transaction,
            revisionId,
            cancellationToken,
            forUpdate: true)
            ?? throw new EventReleaseRevisionNotFoundException();
        EnsurePublishable(revision.EventGroupId);
        EnsureProtocolVerified(revision);
        var publishedRevision = await UpdateRevisionContentStateAsync(
            connection,
            transaction,
            revision.RevisionId,
            EventContentState.ProtocolVerified,
            EventContentState.Published,
            revision.ResourceEvidence,
            revision.ProtocolEvidence,
            cancellationToken)
            ?? throw new EventReleaseNotReadyToPublishException(revision.ContentState);
        var deployment = CreateDeployment(
            publishedRevision,
            startsAtUtc,
            endsAtUtc,
            publishedAtUtc,
            null);
        var persisted = await InsertDeploymentAsync(connection, transaction, deployment, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return persisted;
    }

    public async Task<EventReleaseDeployment> RetireAsync(
        Guid deploymentId,
        DateTimeOffset retiredAtUtc,
        CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await PostgresContentPublicationCoordinator.AcquireAsync(
            connection,
            transaction,
            cancellationToken);
        var existing = await GetDeploymentAsync(
            connection,
            transaction,
            deploymentId,
            forUpdate: true,
            cancellationToken)
            ?? throw new InvalidOperationException("Event release deployment was not found.");

        if (existing.RetiredAtUtc is not null)
        {
            await transaction.CommitAsync(cancellationToken);
            return existing;
        }

        ValidateRetirementTime(existing, retiredAtUtc);

        var retired = await RetireDeploymentAsync(
            connection,
            transaction,
            existing,
            retiredAtUtc,
            cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return retired;
    }

    public async Task<EventReleaseDeployment> RetireAndRecordPreparationRecoveryAsync(
        string releaseId,
        Guid deploymentId,
        DateTimeOffset retiredAtUtc,
        CancellationToken cancellationToken)
    {
        ValidateReleaseId(releaseId);
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await PostgresContentPublicationCoordinator.AcquireAsync(
            connection,
            transaction,
            cancellationToken);
        var persisted = await GetDeploymentAsync(
            connection,
            transaction,
            deploymentId,
            forUpdate: true,
            cancellationToken)
            ?? throw new InvalidOperationException("Event release deployment was not found.");
        if (persisted.RetiredAtUtc is not null)
        {
            throw new InvalidOperationException(
                "A preparation recovery deployment must be unretired when it is journaled.");
        }
        ValidateRetirementTime(persisted, retiredAtUtc);

        var existing = await ReadPreparationRecoveryAsync(
            connection,
            transaction,
            releaseId,
            cancellationToken);
        if (existing is not null)
        {
            throw new InvalidOperationException(
                $"Release '{releaseId}' already has preparation recovery evidence.");
        }

        if (await PreparationRecoveryDeploymentExistsAsync(
                connection,
                transaction,
                deploymentId,
                cancellationToken))
        {
            throw new InvalidOperationException(
                $"Deployment {deploymentId:D} already belongs to another preparation recovery journal.");
        }

        var retired = await RetireDeploymentAsync(
            connection,
            transaction,
            persisted,
            retiredAtUtc,
            cancellationToken);

        const string sql =
            """
            INSERT INTO local_release_preparation_recovery_journal
                (release_id, deployment_id, revision_id, event_group_id, starts_at,
                 ends_at, published_at, retired_at, replaces_deployment_id, created_at)
            VALUES
                (@release_id, @deployment_id, @revision_id, @event_group_id, @starts_at,
                 @ends_at, @published_at, @retired_at, @replaces_deployment_id, @created_at);
            """;
        try
        {
            await using var command = new NpgsqlCommand(sql, connection, transaction);
            command.Parameters.AddWithValue("release_id", releaseId);
            AddDeploymentParameters(command, retired);
            command.Parameters.AddWithValue("created_at", retiredAtUtc);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
        catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            throw new InvalidOperationException(
                $"Deployment {deploymentId:D} already belongs to another preparation recovery journal.",
                exception);
        }

        await transaction.CommitAsync(cancellationToken);
        return retired;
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

        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await PostgresContentPublicationCoordinator.AcquireAsync(
            connection,
            transaction,
            cancellationToken);
        var journal = await ReadPreparationRecoveryAsync(
            connection,
            transaction,
            releaseId,
            cancellationToken);
        if (journal is null)
        {
            await transaction.CommitAsync(cancellationToken);
            return null;
        }

        var source = await GetDeploymentAsync(
            connection,
            transaction,
            journal.Deployment.DeploymentId,
            forUpdate: true,
            cancellationToken);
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

        if (await HasNewerPreparationWindowDeploymentAsync(
                connection,
                transaction,
                source.DeploymentId,
                revisionId,
                configuredStartsAtUtc,
                configuredEndsAtUtc,
                journal.CreatedAtUtc,
                cancellationToken))
        {
            throw new InvalidOperationException(
                $"Release '{releaseId}' has a newer deployment in its configured recovery window.");
        }

        var revision = await ReadRevisionAsync(
            connection,
            transaction,
            revisionId,
            cancellationToken,
            forUpdate: true)
            ?? throw new EventReleaseRevisionNotFoundException();
        EnsurePublishable(revision.EventGroupId);
        EnsurePublished(revision);
        var recovered = CreateDeployment(
            revision,
            recoveredAtUtc,
            configuredEndsAtUtc,
            recoveredAtUtc,
            source.DeploymentId);
        var persistedRecovery = await InsertDeploymentAsync(
            connection,
            transaction,
            recovered,
            cancellationToken);

        const string deleteSql =
            "DELETE FROM local_release_preparation_recovery_journal WHERE release_id = @release_id AND deployment_id = @deployment_id;";
        await using (var delete = new NpgsqlCommand(deleteSql, connection, transaction))
        {
            delete.Parameters.AddWithValue("release_id", releaseId);
            delete.Parameters.AddWithValue("deployment_id", source.DeploymentId);
            if (await delete.ExecuteNonQueryAsync(cancellationToken) != 1)
            {
                throw new InvalidOperationException(
                    $"Release '{releaseId}' preparation recovery evidence changed during recovery.");
            }
        }

        await transaction.CommitAsync(cancellationToken);
        return persistedRecovery;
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
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await PostgresContentPublicationCoordinator.AcquireAsync(
            connection,
            transaction,
            cancellationToken);
        var revision = await ReadRevisionAsync(
            connection,
            transaction,
            revisionId,
            cancellationToken,
            forUpdate: true)
            ?? throw new EventReleaseRevisionNotFoundException();
        EnsurePublishable(revision.EventGroupId);
        EnsurePublished(revision);
        var replaced = await GetCurrentForUpdateAsync(
            connection,
            transaction,
            startsAtUtc,
            cancellationToken);
        if (replaced is not null)
        {
            ValidateRetirementTime(replaced, startsAtUtc);

            const string retireSql =
                """
                UPDATE event_release_deployments
                SET retired_at = @retired_at
                WHERE deployment_id = @deployment_id;
                """;
            await using var retire = new NpgsqlCommand(retireSql, connection, transaction);
            retire.Parameters.AddWithValue("deployment_id", replaced.DeploymentId);
            retire.Parameters.AddWithValue("retired_at", startsAtUtc);
            await retire.ExecuteNonQueryAsync(cancellationToken);
        }

        var deployment = CreateDeployment(
            revision,
            startsAtUtc,
            endsAtUtc,
            publishedAtUtc,
            replaced?.DeploymentId);
        var persisted = await InsertDeploymentAsync(connection, transaction, deployment, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return persisted;
    }

    public async Task<EventReleaseDeployment?> GetCurrentAsync(
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        const string sql =
            """
            SELECT deployment_id, revision_id, event_group_id, starts_at, ends_at,
                   published_at, retired_at, replaces_deployment_id
            FROM event_release_deployments
            WHERE starts_at <= @now
              AND @now < COALESCE(retired_at, ends_at)
            ORDER BY starts_at DESC, deployment_id DESC
            LIMIT 1;
            """;
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("now", nowUtc);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadDeployment(reader) : null;
    }

    public async Task<IReadOnlyList<EventReleaseRevision>> ListRevisionsAsync(
        CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var sql = $"SELECT {RevisionColumns} FROM event_release_revisions " +
                  "ORDER BY created_at DESC, revision_id DESC;";
        await using var command = new NpgsqlCommand(sql, connection);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var revisions = new List<EventReleaseRevision>();
        while (await reader.ReadAsync(cancellationToken))
        {
            revisions.Add(ReadRevision(reader));
        }

        return revisions;
    }

    public async Task<IReadOnlyList<EventReleaseDeployment>> ListDeploymentHistoryAsync(
        CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        const string sql =
            """
            SELECT deployment_id, revision_id, event_group_id, starts_at, ends_at,
                   published_at, retired_at, replaces_deployment_id
            FROM event_release_deployments
            ORDER BY starts_at DESC, published_at DESC, deployment_id DESC;
            """;
        await using var command = new NpgsqlCommand(sql, connection);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var deployments = new List<EventReleaseDeployment>();
        while (await reader.ReadAsync(cancellationToken))
        {
            deployments.Add(ReadDeployment(reader));
        }

        return deployments;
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

    private async Task<EventReleaseDeployment> InsertDeploymentAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction? transaction,
        EventReleaseDeployment deployment,
        CancellationToken cancellationToken)
    {
        const string sql =
            """
            INSERT INTO event_release_deployments
                (deployment_id, revision_id, event_group_id, starts_at, ends_at,
                 published_at, retired_at, replaces_deployment_id)
            VALUES
                (@deployment_id, @revision_id, @event_group_id, @starts_at, @ends_at,
                 @published_at, @retired_at, @replaces_deployment_id)
            RETURNING deployment_id, revision_id, event_group_id, starts_at, ends_at,
                      published_at, retired_at, replaces_deployment_id;
            """;
        try
        {
            await using var command = new NpgsqlCommand(sql, connection, transaction);
            AddDeploymentParameters(command, deployment);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
            {
                throw new InvalidOperationException("Event release deployment could not be persisted.");
            }

            return ReadDeployment(reader);
        }
        catch (PostgresException exception) when (exception.SqlState == "23P01")
        {
            throw new EventReleaseWindowConflictException();
        }
    }

    private static async Task<EventReleaseRevision?> ReadRevisionAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction? transaction,
        Guid revisionId,
        CancellationToken cancellationToken,
        bool forUpdate = false)
    {
        var sql = $"SELECT {RevisionColumns} FROM event_release_revisions " +
                  "WHERE revision_id = @revision_id" +
                  (forUpdate ? " FOR UPDATE;" : ";");
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("revision_id", revisionId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadRevision(reader) : null;
    }

    private static async Task<EventReleaseRevision?> UpdateRevisionContentStateAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction? transaction,
        Guid revisionId,
        EventContentState expectedState,
        EventContentState targetState,
        EventReleaseEvidence? resourceEvidence,
        EventReleaseEvidence? protocolEvidence,
        CancellationToken cancellationToken)
    {
        var sql =
            $"""
            UPDATE event_release_revisions
            SET content_state = @target_state,
                resource_evidence_reference = @resource_evidence_reference,
                resource_evidence_verified_at = @resource_evidence_verified_at,
                protocol_evidence_reference = @protocol_evidence_reference,
                protocol_evidence_verified_at = @protocol_evidence_verified_at
            WHERE revision_id = @revision_id
              AND content_state = @expected_state
            RETURNING {RevisionColumns};
            """;
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("revision_id", revisionId);
        command.Parameters.AddWithValue("expected_state", (int)expectedState);
        command.Parameters.AddWithValue("target_state", (int)targetState);
        AddEvidenceParameters(command, "resource_evidence", resourceEvidence);
        AddEvidenceParameters(command, "protocol_evidence", protocolEvidence);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadRevision(reader) : null;
    }

    private static async Task<EventReleaseDeployment?> GetDeploymentAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid deploymentId,
        bool forUpdate,
        CancellationToken cancellationToken)
    {
        var sql = $"SELECT {DeploymentColumns} FROM event_release_deployments " +
                  "WHERE deployment_id = @deployment_id" +
                  (forUpdate ? " FOR UPDATE;" : ";");
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("deployment_id", deploymentId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadDeployment(reader) : null;
    }

    private static async Task<PreparationRecoveryJournalEntry?> ReadPreparationRecoveryAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        string releaseId,
        CancellationToken cancellationToken)
    {
        const string sql =
            """
            SELECT release_id, deployment_id, revision_id, event_group_id, starts_at,
                   ends_at, published_at, retired_at, replaces_deployment_id, created_at
            FROM local_release_preparation_recovery_journal
            WHERE release_id = @release_id
            FOR UPDATE;
            """;
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("release_id", releaseId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        return new PreparationRecoveryJournalEntry(
            reader.GetString(0),
            new EventReleaseDeployment(
                reader.GetGuid(1),
                reader.GetGuid(2),
                reader.GetInt32(3),
                reader.GetFieldValue<DateTimeOffset>(4),
                reader.GetFieldValue<DateTimeOffset>(5),
                reader.GetFieldValue<DateTimeOffset>(6),
                reader.GetFieldValue<DateTimeOffset>(7),
                reader.IsDBNull(8) ? null : reader.GetGuid(8)),
            reader.GetFieldValue<DateTimeOffset>(9));
    }

    private static async Task<bool> PreparationRecoveryDeploymentExistsAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid deploymentId,
        CancellationToken cancellationToken)
    {
        const string sql =
            """
            SELECT EXISTS (
                SELECT 1
                FROM local_release_preparation_recovery_journal
                WHERE deployment_id = @deployment_id);
            """;
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("deployment_id", deploymentId);
        return Convert.ToBoolean(await command.ExecuteScalarAsync(cancellationToken));
    }

    private static async Task<bool> HasNewerPreparationWindowDeploymentAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid sourceDeploymentId,
        Guid revisionId,
        DateTimeOffset configuredStartsAtUtc,
        DateTimeOffset configuredEndsAtUtc,
        DateTimeOffset journalCreatedAtUtc,
        CancellationToken cancellationToken)
    {
        const string sql =
            """
            SELECT EXISTS (
                SELECT 1
                FROM event_release_deployments
                WHERE deployment_id <> @source_deployment_id
                  AND revision_id = @revision_id
                  AND starts_at >= @configured_starts_at
                  AND starts_at < @configured_ends_at
                  AND ends_at = @configured_ends_at
                  AND published_at >= @journal_created_at);
            """;
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("source_deployment_id", sourceDeploymentId);
        command.Parameters.AddWithValue("revision_id", revisionId);
        command.Parameters.AddWithValue("configured_starts_at", configuredStartsAtUtc);
        command.Parameters.AddWithValue("configured_ends_at", configuredEndsAtUtc);
        command.Parameters.AddWithValue("journal_created_at", journalCreatedAtUtc);
        return Convert.ToBoolean(await command.ExecuteScalarAsync(cancellationToken));
    }

    private static async Task<EventReleaseDeployment> RetireDeploymentAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        EventReleaseDeployment deployment,
        DateTimeOffset retiredAtUtc,
        CancellationToken cancellationToken)
    {
        const string sql =
            """
            UPDATE event_release_deployments
            SET retired_at = @retired_at
            WHERE deployment_id = @deployment_id
              AND retired_at IS NULL
            RETURNING deployment_id, revision_id, event_group_id, starts_at, ends_at,
                      published_at, retired_at, replaces_deployment_id;
            """;
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("deployment_id", deployment.DeploymentId);
        command.Parameters.AddWithValue("retired_at", retiredAtUtc);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            throw new InvalidOperationException("Event release deployment could not be retired.");
        }

        return ReadDeployment(reader);
    }

    private static async Task<EventReleaseDeployment?> GetCurrentForUpdateAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken)
    {
        const string sql =
            """
            SELECT deployment_id, revision_id, event_group_id, starts_at, ends_at,
                   published_at, retired_at, replaces_deployment_id
            FROM event_release_deployments
            WHERE starts_at <= @now
              AND @now < COALESCE(retired_at, ends_at)
            ORDER BY starts_at DESC, deployment_id DESC
            LIMIT 1
            FOR UPDATE;
            """;
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("now", nowUtc);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadDeployment(reader) : null;
    }

    private async Task<NpgsqlConnection> OpenAsync(CancellationToken cancellationToken)
    {
        var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        return connection;
    }

    private static void AddRevisionParameters(NpgsqlCommand command, EventReleaseRevision revision)
    {
        command.Parameters.AddWithValue("revision_id", revision.RevisionId);
        command.Parameters.AddWithValue("event_group_id", revision.EventGroupId);
        command.Parameters.AddWithValue("event_top_group_id", revision.EventTopGroupId);
        command.Parameters.AddWithValue("root_event_id", revision.RootEventId);
        command.Parameters.AddWithValue("root_chapter_id", revision.RootChapterId);
        command.Parameters.AddWithValue("content_state", (int)revision.ContentState);
        command.Parameters.AddWithValue("unlock_policy", (int)revision.UnlockPolicy);
        command.Parameters.AddWithValue("published_stage_ids", revision.PublishedStageIds.ToArray());
        command.Parameters.AddWithValue(
            "published_exhibition_stage_ids",
            revision.PublishedExhibitionStageIds.ToArray());
        command.Parameters.AddWithValue("published_episode_ids", revision.PublishedEpisodeIds.ToArray());
        AddEvidenceParameters(command, "resource_evidence", revision.ResourceEvidence);
        AddEvidenceParameters(command, "protocol_evidence", revision.ProtocolEvidence);
        command.Parameters.AddWithValue("created_at", revision.CreatedAtUtc);
    }

    private static void AddEvidenceParameters(
        NpgsqlCommand command,
        string parameterPrefix,
        EventReleaseEvidence? evidence)
    {
        command.Parameters.Add($"{parameterPrefix}_reference", NpgsqlDbType.Text).Value =
            (object?)evidence?.EvidenceReference ?? DBNull.Value;
        command.Parameters.Add($"{parameterPrefix}_verified_at", NpgsqlDbType.TimestampTz).Value =
            (object?)evidence?.VerifiedAtUtc ?? DBNull.Value;
    }

    private static void AddDeploymentParameters(
        NpgsqlCommand command,
        EventReleaseDeployment deployment)
    {
        command.Parameters.AddWithValue("deployment_id", deployment.DeploymentId);
        command.Parameters.AddWithValue("revision_id", deployment.RevisionId);
        command.Parameters.AddWithValue("event_group_id", deployment.EventGroupId);
        command.Parameters.AddWithValue("starts_at", deployment.StartsAtUtc);
        command.Parameters.AddWithValue("ends_at", deployment.EndsAtUtc);
        command.Parameters.AddWithValue("published_at", deployment.PublishedAtUtc);
        command.Parameters.Add("retired_at", NpgsqlDbType.TimestampTz).Value =
            (object?)deployment.RetiredAtUtc ?? DBNull.Value;
        command.Parameters.Add("replaces_deployment_id", NpgsqlDbType.Uuid).Value =
            (object?)deployment.ReplacesDeploymentId ?? DBNull.Value;
    }

    private static EventReleaseRevision ReadRevision(NpgsqlDataReader reader) =>
        new(
            reader.GetGuid(0),
            reader.GetInt32(1),
            reader.GetInt32(2),
            reader.GetInt32(3),
            reader.GetInt32(4),
            (EventContentState)reader.GetInt32(5),
            (EventUnlockPolicy)reader.GetInt32(6),
            Array.AsReadOnly(reader.GetFieldValue<int[]>(7)),
            Array.AsReadOnly(reader.GetFieldValue<int[]>(8)),
            Array.AsReadOnly(reader.GetFieldValue<int[]>(9)),
            reader.GetFieldValue<DateTimeOffset>(14),
            ReadEvidence(reader, 10, 11),
            ReadEvidence(reader, 12, 13));

    private static void EnsureProtocolVerified(EventReleaseRevision revision)
    {
        if (revision.ContentState != EventContentState.ProtocolVerified)
        {
            throw new EventReleaseNotReadyToPublishException(revision.ContentState);
        }

        EventReleasePolicy.EnsureResourceEvidence(revision.ResourceEvidence);
        EventReleasePolicy.EnsureProtocolEvidence(revision.ProtocolEvidence);
    }

    private static EventReleaseEvidence? ReadEvidence(
        NpgsqlDataReader reader,
        int referenceOrdinal,
        int verifiedAtOrdinal)
    {
        if (reader.IsDBNull(referenceOrdinal) && reader.IsDBNull(verifiedAtOrdinal))
        {
            return null;
        }

        return new EventReleaseEvidence(
            reader.IsDBNull(referenceOrdinal) ? string.Empty : reader.GetString(referenceOrdinal),
            reader.IsDBNull(verifiedAtOrdinal)
                ? default
                : reader.GetFieldValue<DateTimeOffset>(verifiedAtOrdinal));
    }

    private static void EnsurePublished(EventReleaseRevision revision)
    {
        if (revision.ContentState != EventContentState.Published)
        {
            throw new EventReleaseNotRollbackableException(revision.ContentState);
        }
    }

    private static EventReleaseDeployment ReadDeployment(NpgsqlDataReader reader) =>
        new(
            reader.GetGuid(0),
            reader.GetGuid(1),
            reader.GetInt32(2),
            reader.GetFieldValue<DateTimeOffset>(3),
            reader.GetFieldValue<DateTimeOffset>(4),
            reader.GetFieldValue<DateTimeOffset>(5),
            reader.IsDBNull(6) ? null : reader.GetFieldValue<DateTimeOffset>(6),
            reader.IsDBNull(7) ? null : reader.GetGuid(7));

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

    private sealed record PreparationRecoveryJournalEntry(
        string ReleaseId,
        EventReleaseDeployment Deployment,
        DateTimeOffset CreatedAtUtc);
}
