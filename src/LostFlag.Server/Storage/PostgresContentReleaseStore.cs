using Npgsql;
using NpgsqlTypes;
using System.Text.Json.Nodes;

namespace LostFlag.Server.Storage;

public sealed partial class PostgresContentReleaseStore(IConfiguration configuration, TimeProvider? timeProvider = null) : IContentReleaseStore, IContentReleaseScheduleStore
{
    private const string RevisionColumns =
        "revision_id, release_id, based_on_revision_id, content_state, " +
        "client_revision, master_revision, resource_revision, translation_revision, " +
        "mainline_revision, training_revision, player_growth_revision, activity_revision, gacha_revision, shop_revision, mission_revision, reward_revision, " +
        "resource_evidence_reference, resource_evidence_verified_at, " +
        "protocol_evidence_reference, protocol_evidence_verified_at, " +
        "created_at, created_by, state_changed_at, state_changed_by, published_at, retired_at";

    private readonly string connectionString =
        configuration.GetConnectionString("LostFlag")
        ?? throw new InvalidOperationException("ConnectionStrings:LostFlag is required.");

    public string ProviderName => "Postgres";

    public async Task InitializeAsync(CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            $"SELECT {RevisionColumns} FROM content_release_revisions LIMIT 0;",
            connection);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<ContentReleaseRevision> CreateDraftAsync(
        ContentReleaseSnapshot snapshot,
        string createdBy,
        DateTimeOffset createdAtUtc,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var draft = ContentReleaseRevision.CreateDraft(snapshot, createdBy, createdAtUtc);

        await using var connection = await OpenAsync(cancellationToken);
        try
        {
            await InsertRevisionAsync(connection, null, draft, cancellationToken);
            return draft;
        }
        catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            throw new ContentReleaseIdConflictException(snapshot.ReleaseId);
        }
    }

    public async Task<ContentReleaseRevision?> GetAsync(
        Guid revisionId,
        CancellationToken cancellationToken)
    {
        EnsureRevisionId(revisionId);
        await using var connection = await OpenAsync(cancellationToken);
        return await ReadAsync(connection, null, revisionId, false, cancellationToken);
    }

    public async Task<IReadOnlyList<ContentReleaseRevision>> ListAsync(
        CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            $"SELECT {RevisionColumns} FROM content_release_revisions " +
            "ORDER BY created_at DESC, revision_id DESC;",
            connection);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var revisions = new List<ContentReleaseRevision>();
        while (await reader.ReadAsync(cancellationToken))
        {
            revisions.Add(ReadRevision(reader));
        }

        return revisions;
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
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var current = await ReadAsync(
            connection,
            transaction,
            revisionId,
            true,
            cancellationToken) ?? throw new ContentReleaseNotFoundException(revisionId);
        var advanced = current.Advance(
            targetState,
            changedBy,
            changedAtUtc,
            resourceEvidence,
            protocolEvidence);

        await UpdateAsync(connection, transaction, current.State, advanced, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return advanced;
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
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await PostgresContentPublicationCoordinator.AcquireAsync(
            connection,
            transaction,
            cancellationToken);

        await using (var pending = new NpgsqlCommand(
            "SELECT EXISTS (SELECT 1 FROM content_release_schedules WHERE revision_id = @revision " +
            "AND activated_at IS NULL AND cancelled_at IS NULL);", connection, transaction))
        {
            pending.Parameters.AddWithValue("revision", revisionId);
            if ((bool)(await pending.ExecuteScalarAsync(cancellationToken))!)
                throw new ContentReleaseScheduleConflictException();
        }

        var target = await ReadAsync(
            connection,
            transaction,
            revisionId,
            true,
            cancellationToken) ?? throw new ContentReleaseNotFoundException(revisionId);
        var published = target.Publish(publishedBy, publishedAtUtc);
        if (validatePrecommitAsync is not null)
        {
            await validatePrecommitAsync(cancellationToken);
        }

        var transition = await PublishInTransactionAsync(
            connection, transaction, target, published, publishedBy, publishedAtUtc, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return transition;
    }

    private static async Task<ContentReleasePublicationTransition> PublishInTransactionAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction,
        ContentReleaseRevision target, ContentReleaseRevision published,
        string publishedBy, DateTimeOffset publishedAtUtc, CancellationToken cancellationToken)
    {
        var active = await ReadPublishedAsync(connection, transaction, true, cancellationToken);
        ContentReleaseRevision? retired = null;
        if (active is not null)
        {
            retired = active.Retire(publishedBy, publishedAtUtc);
            await UpdateAsync(connection, transaction, active.State, retired, cancellationToken);
            await EnqueueLifecycleJobAsync(
                connection,
                transaction,
                retired,
                ContentReleaseJobTypes.Retired,
                cancellationToken);
        }

        await UpdateAsync(connection, transaction, target.State, published, cancellationToken);
        await EnqueueLifecycleJobAsync(
            connection,
            transaction,
            published,
            ContentReleaseJobTypes.Published,
            cancellationToken);
        return new ContentReleasePublicationTransition(published, retired);
    }

    public async Task<ContentReleaseRevision> RetireAsync(
        Guid revisionId,
        string retiredBy,
        DateTimeOffset retiredAtUtc,
        CancellationToken cancellationToken)
    {
        EnsureRevisionId(revisionId);
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await PostgresContentPublicationCoordinator.AcquireAsync(
            connection,
            transaction,
            cancellationToken);
        var current = await ReadAsync(
            connection,
            transaction,
            revisionId,
            true,
            cancellationToken) ?? throw new ContentReleaseNotFoundException(revisionId);
        var retired = current.Retire(retiredBy, retiredAtUtc);
        await UpdateAsync(connection, transaction, current.State, retired, cancellationToken);
        await EnqueueLifecycleJobAsync(
            connection,
            transaction,
            retired,
            ContentReleaseJobTypes.Retired,
            cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return retired;
    }

    public async Task<ContentReleaseRevision> CreateRollbackDraftAsync(
        Guid sourceRevisionId,
        string newReleaseId,
        string createdBy,
        DateTimeOffset createdAtUtc,
        CancellationToken cancellationToken)
    {
        EnsureRevisionId(sourceRevisionId);
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var source = await ReadAsync(
            connection,
            transaction,
            sourceRevisionId,
            true,
            cancellationToken) ?? throw new ContentReleaseNotFoundException(sourceRevisionId);
        var draft = ContentReleaseRevision.CreateRollbackDraft(
            source,
            newReleaseId,
            createdBy,
            createdAtUtc);
        try
        {
            await InsertRevisionAsync(connection, transaction, draft, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return draft;
        }
        catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            throw new ContentReleaseIdConflictException(draft.Snapshot.ReleaseId);
        }
    }

    public async Task<ContentReleaseRevision?> GetPublishedAsync(
        CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        return await ReadPublishedAsync(connection, null, false, cancellationToken);
    }

    private static async Task InsertRevisionAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction? transaction,
        ContentReleaseRevision revision,
        CancellationToken cancellationToken)
    {
        const string sql =
            """
            INSERT INTO content_release_revisions (
                revision_id, release_id, based_on_revision_id, content_state,
                client_revision, master_revision, resource_revision, translation_revision,
                mainline_revision, training_revision, player_growth_revision, activity_revision, gacha_revision, shop_revision, mission_revision, reward_revision,
                resource_evidence_reference, resource_evidence_verified_at,
                protocol_evidence_reference, protocol_evidence_verified_at,
                created_at, created_by, state_changed_at, state_changed_by,
                published_at, retired_at)
            VALUES (
                @revision_id, @release_id, @based_on_revision_id, @content_state,
                @client_revision, @master_revision, @resource_revision, @translation_revision,
                @mainline_revision, @training_revision, @player_growth_revision, @activity_revision, @gacha_revision, @shop_revision, @mission_revision, @reward_revision,
                @resource_evidence_reference, @resource_evidence_verified_at,
                @protocol_evidence_reference, @protocol_evidence_verified_at,
                @created_at, @created_by, @state_changed_at, @state_changed_by,
                @published_at, @retired_at);
            """;
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        AddRevisionParameters(command, revision);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task EnqueueLifecycleJobAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        ContentReleaseRevision revision,
        string jobType,
        CancellationToken cancellationToken)
    {
        var occurredAtUtc = revision.StateChangedAtUtc;
        var request = new OutboxJobRequest(
            $"content-release:{revision.RevisionId:D}:{revision.State.ToString().ToLowerInvariant()}",
            jobType,
            "content_release",
            revision.RevisionId.ToString("D"),
            new JsonObject
            {
                ["revision_id"] = revision.RevisionId.ToString("D"),
                ["release_id"] = revision.Snapshot.ReleaseId,
                ["state"] = revision.State.ToString(),
                ["occurred_at"] = occurredAtUtc.ToString("O"),
                ["actor"] = revision.StateChangedBy
            },
            occurredAtUtc,
            10,
            occurredAtUtc);
        await PostgresOutboxJobStore.EnqueueInTransactionAsync(
            connection,
            transaction,
            request,
            cancellationToken);
    }

    private static async Task UpdateAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        ContentReleaseState expectedState,
        ContentReleaseRevision revision,
        CancellationToken cancellationToken)
    {
        const string sql =
            """
            UPDATE content_release_revisions
            SET content_state = @content_state,
                resource_evidence_reference = @resource_evidence_reference,
                resource_evidence_verified_at = @resource_evidence_verified_at,
                protocol_evidence_reference = @protocol_evidence_reference,
                protocol_evidence_verified_at = @protocol_evidence_verified_at,
                state_changed_at = @state_changed_at,
                state_changed_by = @state_changed_by,
                published_at = @published_at,
                retired_at = @retired_at
            WHERE revision_id = @revision_id
              AND content_state = @expected_state;
            """;
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        AddRevisionParameters(command, revision);
        command.Parameters.AddWithValue("expected_state", (int)expectedState);
        var affected = await command.ExecuteNonQueryAsync(cancellationToken);
        if (affected != 1)
        {
            throw new ContentReleaseInvalidStateTransitionException(expectedState, revision.State);
        }
    }

    private static async Task<ContentReleaseRevision?> ReadAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction? transaction,
        Guid revisionId,
        bool forUpdate,
        CancellationToken cancellationToken)
    {
        var sql = $"SELECT {RevisionColumns} FROM content_release_revisions " +
                  "WHERE revision_id = @revision_id" +
                  (forUpdate ? " FOR UPDATE;" : ";");
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("revision_id", revisionId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadRevision(reader) : null;
    }

    private static async Task<ContentReleaseRevision?> ReadPublishedAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction? transaction,
        bool forUpdate,
        CancellationToken cancellationToken)
    {
        var sql = $"SELECT {RevisionColumns} FROM content_release_revisions " +
                  "WHERE content_state = 40" +
                  (forUpdate ? " FOR UPDATE;" : ";");
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadRevision(reader) : null;
    }

    private async Task<NpgsqlConnection> OpenAsync(CancellationToken cancellationToken)
    {
        var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        return connection;
    }

    private static void AddRevisionParameters(
        NpgsqlCommand command,
        ContentReleaseRevision revision)
    {
        command.Parameters.AddWithValue("revision_id", revision.RevisionId);
        command.Parameters.Add("release_id", NpgsqlDbType.Text).Value = revision.Snapshot.ReleaseId;
        command.Parameters.Add("based_on_revision_id", NpgsqlDbType.Uuid).Value =
            revision.BasedOnRevisionId ?? (object)DBNull.Value;
        command.Parameters.AddWithValue("content_state", (int)revision.State);
        command.Parameters.Add("client_revision", NpgsqlDbType.Text).Value = revision.Snapshot.ClientRevision;
        command.Parameters.Add("master_revision", NpgsqlDbType.Text).Value = revision.Snapshot.MasterRevision;
        command.Parameters.Add("resource_revision", NpgsqlDbType.Text).Value = revision.Snapshot.ResourceRevision;
        command.Parameters.Add("translation_revision", NpgsqlDbType.Text).Value = revision.Snapshot.TranslationRevision;
        command.Parameters.Add("mainline_revision", NpgsqlDbType.Text).Value = revision.Snapshot.MainlineRevision;
        command.Parameters.Add("training_revision", NpgsqlDbType.Text).Value = revision.Snapshot.TrainingRevision;
        command.Parameters.Add("player_growth_revision", NpgsqlDbType.Text).Value =
            revision.Snapshot.PlayerGrowthRevision;
        command.Parameters.Add("activity_revision", NpgsqlDbType.Text).Value = revision.Snapshot.ActivityRevision;
        command.Parameters.Add("gacha_revision", NpgsqlDbType.Text).Value = revision.Snapshot.GachaRevision;
        command.Parameters.Add("shop_revision", NpgsqlDbType.Text).Value = revision.Snapshot.ShopRevision;
        command.Parameters.Add("mission_revision", NpgsqlDbType.Text).Value = revision.Snapshot.MissionRevision;
        command.Parameters.Add("reward_revision", NpgsqlDbType.Text).Value = revision.Snapshot.RewardRevision;
        AddEvidenceParameters(command, "resource_evidence", revision.ResourceEvidence);
        AddEvidenceParameters(command, "protocol_evidence", revision.ProtocolEvidence);
        command.Parameters.AddWithValue("created_at", revision.CreatedAtUtc);
        command.Parameters.Add("created_by", NpgsqlDbType.Text).Value = revision.CreatedBy;
        command.Parameters.AddWithValue("state_changed_at", revision.StateChangedAtUtc);
        command.Parameters.Add("state_changed_by", NpgsqlDbType.Text).Value = revision.StateChangedBy;
        command.Parameters.Add("published_at", NpgsqlDbType.TimestampTz).Value =
            revision.PublishedAtUtc ?? (object)DBNull.Value;
        command.Parameters.Add("retired_at", NpgsqlDbType.TimestampTz).Value =
            revision.RetiredAtUtc ?? (object)DBNull.Value;
    }

    private static void AddEvidenceParameters(
        NpgsqlCommand command,
        string prefix,
        ContentReleaseEvidence? evidence)
    {
        command.Parameters.Add($"{prefix}_reference", NpgsqlDbType.Text).Value =
            evidence?.EvidenceReference ?? (object)DBNull.Value;
        command.Parameters.Add($"{prefix}_verified_at", NpgsqlDbType.TimestampTz).Value =
            evidence?.VerifiedAtUtc ?? (object)DBNull.Value;
    }

    private static ContentReleaseRevision ReadRevision(NpgsqlDataReader reader) =>
        new(
            reader.GetGuid(0),
            reader.IsDBNull(2) ? null : reader.GetGuid(2),
            new ContentReleaseSnapshot(
                reader.GetString(1),
                reader.GetString(4),
                reader.GetString(5),
                reader.GetString(6),
                reader.GetString(7),
                reader.GetString(8),
                reader.GetString(11),
                reader.GetString(12),
                reader.GetString(13),
                reader.GetString(14),
                reader.GetString(15),
                reader.GetString(9),
                reader.GetString(10)),
            (ContentReleaseState)reader.GetInt32(3),
            reader.GetFieldValue<DateTimeOffset>(20),
            reader.GetString(21),
            reader.GetFieldValue<DateTimeOffset>(22),
            reader.GetString(23),
            ReadEvidence(reader, 16),
            ReadEvidence(reader, 18),
            reader.IsDBNull(24) ? null : reader.GetFieldValue<DateTimeOffset>(24),
            reader.IsDBNull(25) ? null : reader.GetFieldValue<DateTimeOffset>(25));

    private static ContentReleaseEvidence? ReadEvidence(NpgsqlDataReader reader, int offset) =>
        reader.IsDBNull(offset)
            ? null
            : new ContentReleaseEvidence(
                reader.GetString(offset),
                reader.GetFieldValue<DateTimeOffset>(offset + 1));

    private static void EnsureRevisionId(Guid revisionId)
    {
        if (revisionId == Guid.Empty)
        {
            throw new ArgumentException("Revision ID is required.", nameof(revisionId));
        }
    }
}
