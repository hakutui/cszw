using System.Text.Json;
using LostFlag.Server.Application;
using Npgsql;

namespace LostFlag.Server.Storage;

internal sealed class PostgresMissionRewardClaimStore(
    IConfiguration configuration,
    PostgresPlayerAssetStore playerAssets,
    TimeProvider? timeProvider = null) :
    IMissionRewardClaimStore
{
    public PostgresMissionRewardClaimStore(IConfiguration configuration)
        : this(configuration, new PostgresPlayerAssetStore(configuration), null)
    {
    }

    private readonly string connectionString =
        configuration.GetConnectionString("LostFlag")
        ?? throw new InvalidOperationException("ConnectionStrings:LostFlag is required.");
    private readonly TimeProvider clock = timeProvider ?? TimeProvider.System;

    public string ProviderName => "Postgres";

    public async Task InitializeAsync(CancellationToken cancellationToken)
    {
        const string readinessSql =
            """
            SELECT user_id, mission_id, stage_id, mission_revision, claimed_at
            FROM mission_reward_claims LIMIT 0;
            SELECT user_id, mission_id, event_group_id, point_threshold,
                   reward_type, reward_id, reward_num, mission_revision,
                   request_fingerprint, claimed_at
            FROM event_mission_reward_claims LIMIT 0;
            """;
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(readinessSql, connection);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<IReadOnlySet<int>> ListClaimedMissionIdsAsync(
        long userId,
        CancellationToken cancellationToken)
    {
        const string sql =
            """
            SELECT mission_id FROM mission_reward_claims WHERE user_id = @user_id
            UNION
            SELECT mission_id FROM event_mission_reward_claims WHERE user_id = @user_id
            UNION
            SELECT mission_id FROM launch_event_mission_claims WHERE user_id = @user_id AND claim_date = DATE '1970-01-01'
            ORDER BY mission_id;
            """;
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("user_id", userId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var result = new HashSet<int>();
        while (await reader.ReadAsync(cancellationToken))
        {
            result.Add(reader.GetInt32(0));
        }

        return result;
    }

    public async Task<MissionRewardClaimResult> ClaimAsync(
        MissionRewardClaimCommand command,
        Func<IReadOnlyList<int>, long, PlayerAssetBalances, string> responseFactory,
        CancellationToken cancellationToken)
    {
        MissionRewardClaimPolicy.Validate(command);
        ArgumentNullException.ThrowIfNull(responseFactory);

        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        try
        {
            await PostgresPlayerAssetLock.AcquireAsync(
                connection,
                transaction,
                command.UserId,
                cancellationToken);

            var operation = await PostgresPlayerOperationStore.ClaimAsync(
                connection,
                transaction,
                command.UserId,
                MissionRewardClaimPolicy.OperationRoute,
                command.OperationId,
                command.RequestFingerprint,
                command.RequestedAtUtc,
                cancellationToken,
                retryFailedOperation: command.IsLegacyOperation);
            switch (operation.Status)
            {
                case PostgresPlayerOperationClaimStatus.Replayed:
                    await transaction.CommitAsync(cancellationToken);
                    return new MissionRewardClaimResult(
                        MissionRewardClaimStatus.Replayed,
                        operation.ResponseJson,
                        null);
                case PostgresPlayerOperationClaimStatus.Failed:
                    await transaction.CommitAsync(cancellationToken);
                    return new MissionRewardClaimResult(
                        MissionRewardClaimStatus.Failed,
                        operation.ResponseJson,
                        operation.ErrorCode);
                case PostgresPlayerOperationClaimStatus.Conflict:
                    await transaction.CommitAsync(cancellationToken);
                    return new MissionRewardClaimResult(
                        MissionRewardClaimStatus.Conflict,
                        null,
                        null);
                case PostgresPlayerOperationClaimStatus.InProgress:
                    await transaction.CommitAsync(cancellationToken);
                    return new MissionRewardClaimResult(
                        MissionRewardClaimStatus.OperationInProgress,
                        null,
                        null);
                case PostgresPlayerOperationClaimStatus.Started:
                    break;
                default:
                    throw new InvalidOperationException(
                        "The mission reward operation has an unsupported state.");
            }

            var source = MissionRewardClaimPolicy.GetSource(command.MissionIds);
            long responseProgress = 1;
            DateTimeOffset? executionNow = null;
            if (source == MissionRewardSource.EventPoint && command.EventDeploymentId is { } deploymentId)
            {
                executionNow = await PostgresEventRewardExecution.AuthorizeAsync(
                    connection, transaction, deploymentId, null,
                    Event1PointMissionCatalog.EventGroupId,
                    command.ContentReleaseRevisionId, clock, cancellationToken);
                if (executionNow is null)
                {
                    return await CompleteFailureAsync(
                        connection, transaction, command,
                        MissionRewardClaimPolicy.EventMissionUnavailableErrorCode,
                        persistFailure: false,
                        cancellationToken: cancellationToken);
                }
            }
            if (source == MissionRewardSource.EventPoint &&
                (!MissionReleaseCatalog.IncludesEventPointMissions(command.MissionRevision) ||
                 !command.EventMissionAvailable))
            {
                return await CompleteFailureAsync(
                    connection,
                    transaction,
                    command,
                    MissionRewardClaimPolicy.EventMissionUnavailableErrorCode,
                    persistFailure: false,
                    cancellationToken: cancellationToken);
            }

            if (source == MissionRewardSource.NormalStage)
            {
                var stageProgress = await ReadStageProgressForUpdateAsync(
                    connection,
                    transaction,
                    command.UserId,
                    cancellationToken);
                if (!MissionRewardClaimPolicy.IsCompleted(stageProgress, command.MissionIds))
                {
                    return await CompleteFailureAsync(
                        connection,
                        transaction,
                        command,
                        MissionRewardClaimPolicy.MissionNotCompletedErrorCode,
                        persistFailure: !command.IsLegacyOperation,
                        cancellationToken: cancellationToken);
                }

                var evidence = await ReadSettlementEvidenceAsync(
                    connection,
                    transaction,
                    command.UserId,
                    command.MissionIds,
                    cancellationToken);
                if (!HasExactSettlementEvidence(evidence, command.MissionIds))
                {
                    return await CompleteFailureAsync(
                        connection,
                        transaction,
                        command,
                        MissionRewardClaimPolicy.RewardUnavailableErrorCode,
                        persistFailure: !command.IsLegacyOperation,
                        cancellationToken: cancellationToken);
                }
            }

            var claimed = await ReadClaimedMissionIdsForUpdateAsync(
                connection,
                transaction,
                command.UserId,
                cancellationToken);
            if (command.MissionIds.Any(claimed.Contains))
            {
                return await CompleteFailureAsync(
                    connection,
                    transaction,
                    command,
                    MissionRewardClaimPolicy.AlreadyClaimedErrorCode,
                    persistFailure: !command.IsLegacyOperation,
                    cancellationToken: cancellationToken);
            }

            if (source == MissionRewardSource.EventPoint)
            {
                var eventProgress = await ReadEventProgressForUpdateAsync(
                    connection,
                    transaction,
                    command.UserId,
                    cancellationToken);
                if (!MissionRewardClaimPolicy.IsEventPointCompleted(
                        eventProgress,
                        command.MissionIds) ||
                    !MissionRewardClaimPolicy.AreEventPrerequisitesSatisfied(
                        claimed,
                        command.MissionIds))
                {
                    return await CompleteFailureAsync(
                        connection,
                        transaction,
                        command,
                        MissionRewardClaimPolicy.MissionNotCompletedErrorCode,
                        persistFailure: !command.IsLegacyOperation,
                        cancellationToken: cancellationToken);
                }

                responseProgress = eventProgress!.TotalEventPoint;
            }

            foreach (var missionId in command.MissionIds)
            {
                if (source == MissionRewardSource.EventPoint)
                {
                    await InsertEventClaimAsync(
                        connection,
                        transaction,
                        command.UserId,
                        MissionRewardClaimPolicy.GetDefinition(missionId),
                        command.RequestFingerprint,
                        executionNow ?? command.RequestedAtUtc,
                        cancellationToken);
                }
                else
                {
                    await InsertClaimAsync(
                        connection,
                        transaction,
                        command.UserId,
                        missionId,
                        command.MissionRevision,
                        command.RequestedAtUtc,
                        cancellationToken);
                }
            }

            if (source == MissionRewardSource.EventPoint)
            {
                var grants = command.MissionIds
                    .Select((missionId, index) =>
                    {
                        var definition = MissionRewardClaimPolicy.GetDefinition(missionId);
                        return new PlayerAssetLedgerEntry(
                            null,
                            command.UserId,
                            $"event_mission:{missionId}",
                            "event_mission",
                            missionId,
                            definition.AssortmentType,
                            definition.AssetId,
                            definition.Amount,
                            (executionNow ?? command.RequestedAtUtc).ToUniversalTime());
                    })
                    .ToArray();
                var inserted = await playerAssets.InsertLedgerEntriesInTransactionAsync(
                    connection,
                    transaction,
                    grants,
                    ignoreDuplicates: false,
                    cancellationToken);
                if (inserted != grants.Length)
                {
                    throw new InvalidOperationException(
                        "The event mission rewards were not credited exactly once.");
                }
            }

            var afterAssets = await playerAssets.ReadInTransactionAsync(
                connection, transaction, command.UserId, false, cancellationToken);
            var responseJson = responseFactory(command.MissionIds, responseProgress, afterAssets);
            ValidateResponseJson(responseJson);
            await PostgresPlayerOperationStore.CompleteAsync(
                connection,
                transaction,
                command.UserId,
                MissionRewardClaimPolicy.OperationRoute,
                command.OperationId,
                command.RequestFingerprint,
                responseJson,
                executionNow ?? command.RequestedAtUtc,
                cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return new MissionRewardClaimResult(
                MissionRewardClaimStatus.Completed,
                responseJson,
                null);
        }
        catch
        {
            await transaction.RollbackAsync(CancellationToken.None);
            throw;
        }
    }

    private static async Task<MissionRewardClaimResult> CompleteFailureAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        MissionRewardClaimCommand command,
        string errorCode,
        bool persistFailure,
        CancellationToken cancellationToken)
    {
        if (persistFailure)
        {
            await PostgresPlayerOperationStore.FailAsync(
                connection,
                transaction,
                command.UserId,
                MissionRewardClaimPolicy.OperationRoute,
                command.OperationId,
                command.RequestFingerprint,
                "{}",
                errorCode,
                command.RequestedAtUtc,
                cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        else
        {
            // A legacy client has no stable operation identity. Its transient
            // business failure must not block a later retry after battle state
            // changes, so roll back the pending operation row entirely.
            await transaction.RollbackAsync(CancellationToken.None);
        }

        return new MissionRewardClaimResult(
            MissionRewardClaimStatus.Failed,
            "{}",
            errorCode);
    }

    private static async Task<BattleStageProgressState?> ReadStageProgressForUpdateAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long userId,
        CancellationToken cancellationToken)
    {
        const string sql =
            """
            SELECT stage_id, clear_count, mission_mask
            FROM player_stage_progress
            WHERE user_id = @user_id
              AND stage_id = @stage_id
              AND is_cleared
            FOR UPDATE;
            """;
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("user_id", userId);
        command.Parameters.AddWithValue("stage_id", FirstNormalStageSettlementPolicy.StageId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? new BattleStageProgressState(
                reader.GetInt32(0),
                reader.GetInt32(1),
                reader.GetInt32(2))
            : null;
    }

    private static async Task<PlayerEventProgressState?> ReadEventProgressForUpdateAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long userId,
        CancellationToken cancellationToken)
    {
        const string sql =
            """
            SELECT event_group_id, event_point, total_event_point
            FROM player_event_progress
            WHERE user_id = @user_id
              AND event_group_id = @event_group_id
            FOR UPDATE;
            """;
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("user_id", userId);
        command.Parameters.AddWithValue(
            "event_group_id",
            Event1PointMissionCatalog.EventGroupId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? new PlayerEventProgressState(
                reader.GetInt32(0),
                reader.GetInt64(1),
                reader.GetInt64(2))
            : null;
    }

    private static async Task<IReadOnlyList<PlayerAssetLedgerEntry>>
        ReadSettlementEvidenceAsync(
            NpgsqlConnection connection,
            NpgsqlTransaction transaction,
            long userId,
            IReadOnlyList<int> missionIds,
            CancellationToken cancellationToken)
    {
        const string sql =
            """
            SELECT ticket_id, user_id, source_key, source_kind, source_id,
                   assortment_type, asset_id, delta, created_at
            FROM player_asset_ledger
            WHERE user_id = @user_id
              AND source_kind = 'mission'
              AND source_id = ANY(@mission_ids)
            ORDER BY ledger_id;
            """;
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("user_id", userId);
        command.Parameters.AddWithValue(
            "mission_ids",
            missionIds.Select(missionId => (long)missionId).ToArray());
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var entries = new List<PlayerAssetLedgerEntry>();
        while (await reader.ReadAsync(cancellationToken))
        {
            entries.Add(new PlayerAssetLedgerEntry(
                reader.IsDBNull(0) ? null : reader.GetGuid(0),
                reader.GetInt64(1),
                reader.GetString(2),
                reader.GetString(3),
                reader.GetInt64(4),
                reader.GetInt32(5),
                reader.GetInt64(6),
                reader.GetInt64(7),
                reader.GetFieldValue<DateTimeOffset>(8)));
        }

        return entries;
    }

    private static async Task<IReadOnlySet<int>> ReadClaimedMissionIdsForUpdateAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long userId,
        CancellationToken cancellationToken)
    {
        const string normalSql =
            """
            SELECT mission_id
            FROM mission_reward_claims
            WHERE user_id = @user_id
            FOR UPDATE;
            """;
        var result = new HashSet<int>();
        await ReadClaimedMissionIdsFromTableAsync(
            normalSql,
            connection,
            transaction,
            userId,
            result,
            cancellationToken);

        const string eventSql =
            """
            SELECT mission_id
            FROM event_mission_reward_claims
            WHERE user_id = @user_id
            FOR UPDATE;
            """;
        await ReadClaimedMissionIdsFromTableAsync(
            eventSql,
            connection,
            transaction,
            userId,
            result,
            cancellationToken);
        await ReadClaimedMissionIdsFromTableAsync(
            "SELECT mission_id FROM launch_event_mission_claims WHERE user_id=@user_id AND claim_date=DATE '1970-01-01' FOR UPDATE;",
            connection, transaction, userId, result, cancellationToken);
        return result;
    }

    private static async Task ReadClaimedMissionIdsFromTableAsync(
        string sql,
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long userId,
        ISet<int> result,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("user_id", userId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            result.Add(reader.GetInt32(0));
        }
    }

    private static async Task InsertClaimAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long userId,
        int missionId,
        string missionRevision,
        DateTimeOffset claimedAtUtc,
        CancellationToken cancellationToken)
    {
        const string sql =
            """
            INSERT INTO mission_reward_claims
                (user_id, mission_id, stage_id, mission_revision, claimed_at)
            VALUES
                (@user_id, @mission_id, @stage_id, @mission_revision, @claimed_at);
            """;
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("user_id", userId);
        command.Parameters.AddWithValue("mission_id", missionId);
        command.Parameters.AddWithValue("stage_id", FirstNormalStageSettlementPolicy.StageId);
        command.Parameters.AddWithValue("mission_revision", missionRevision);
        command.Parameters.AddWithValue("claimed_at", claimedAtUtc.ToUniversalTime());
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task InsertEventClaimAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long userId,
        MissionRewardDefinition definition,
        string requestFingerprint,
        DateTimeOffset claimedAtUtc,
        CancellationToken cancellationToken)
    {
        const string sql =
            """
            INSERT INTO event_mission_reward_claims
                (user_id, mission_id, event_group_id, point_threshold,
                 reward_type, reward_id, reward_num, mission_revision,
                 request_fingerprint, claimed_at)
            VALUES
                (@user_id, @mission_id, @event_group_id, @point_threshold,
                 @reward_type, @reward_id, @reward_num, @mission_revision,
                 @request_fingerprint, @claimed_at);
            """;
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("user_id", userId);
        command.Parameters.AddWithValue("mission_id", definition.MissionId);
        command.Parameters.AddWithValue(
            "event_group_id",
            Event1PointMissionCatalog.EventGroupId);
        command.Parameters.AddWithValue("point_threshold", definition.ProgressTarget);
        command.Parameters.AddWithValue("reward_type", definition.AssortmentType);
        command.Parameters.AddWithValue("reward_id", definition.AssetId);
        command.Parameters.AddWithValue("reward_num", definition.Amount);
        command.Parameters.AddWithValue(
            "mission_revision",
            Event1PointMissionCatalog.Revision);
        command.Parameters.AddWithValue("request_fingerprint", requestFingerprint);
        command.Parameters.AddWithValue("claimed_at", claimedAtUtc.ToUniversalTime());
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static bool HasExactSettlementEvidence(
        IReadOnlyList<PlayerAssetLedgerEntry> ledger,
        IReadOnlyList<int> missionIds)
    {
        foreach (var missionId in missionIds)
        {
            var definition = MissionRewardClaimPolicy.GetDefinition(missionId);
            var matches = ledger.Where(entry => entry.SourceId == definition.MissionId).ToArray();
            if (matches.Length != 1 ||
                matches[0].AssortmentType != definition.AssortmentType ||
                matches[0].AssetId != definition.AssetId ||
                matches[0].Delta != definition.Amount ||
                matches[0].Delta <= 0)
            {
                return false;
            }
        }

        return true;
    }

    private static void ValidateResponseJson(string responseJson)
    {
        if (string.IsNullOrWhiteSpace(responseJson))
        {
            throw new InvalidOperationException(
                "Mission reward claim responses must be stored as non-empty JSON.");
        }

        using var _ = JsonDocument.Parse(responseJson);
    }

    private async Task<NpgsqlConnection> OpenAsync(CancellationToken cancellationToken)
    {
        var connection = new NpgsqlConnection(connectionString);
        try
        {
            await connection.OpenAsync(cancellationToken);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }
}
