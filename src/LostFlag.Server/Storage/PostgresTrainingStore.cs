using System.Text.Json;
using LostFlag.Server.Application;
using Npgsql;
using NpgsqlTypes;

namespace LostFlag.Server.Storage;

internal sealed class PostgresTrainingStore(
    IConfiguration configuration,
    PostgresPlayerAssetStore? playerAssetStore = null,
    BattleGrowthCatalog? growthCatalog = null) : ITrainingStore
{
    private sealed record DailyUsage(int UsedCount, int RecoveryCount);

    private sealed record StoredProgress(
        int ClearCount,
        int MissionMask,
        IReadOnlyList<TrainingDeckPosition> LastDeck);

    private sealed record StoredOperation(string RequestFingerprint, string ResponseJson);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly string connectionString =
        configuration.GetConnectionString("LostFlag")
        ?? throw new InvalidOperationException("ConnectionStrings:LostFlag is required.");
    private readonly PostgresPlayerAssetStore playerAssets =
        playerAssetStore ?? new PostgresPlayerAssetStore(configuration);

    public string ProviderName => "PostgreSQL";

    public async Task InitializeAsync(CancellationToken cancellationToken)
    {
        const string sql =
            """
            SELECT user_id, category_id, business_date, used_count, recovery_count, updated_at
            FROM player_training_daily_usage LIMIT 0;
            SELECT user_id, stage_id, clear_count, mission_mask, first_cleared_at,
                   last_cleared_at, last_clear_deck_json, updated_at
            FROM player_training_stage_progress LIMIT 0;
            SELECT ticket_id, user_id, session_fingerprint, category_id, stage_id,
                   deck_json, request_fingerprint, started_at, business_date,
                   training_revision, reward_revision, content_release_revision_id,
                   reward_snapshot_json, state, completed_operation_id,
                   completed_request_fingerprint, completed_response_json,
                   completed_at, expired_at
            FROM training_tickets LIMIT 0;
            SELECT operation_row_id, user_id, route, operation_id,
                   request_fingerprint, response_json, created_at
            FROM training_operations LIMIT 0;
            SELECT ledger_id, user_id, ticket_id, operation_id, source_key,
                   stage_id, assortment_type, asset_id, amount, created_at
            FROM training_reward_ledger LIMIT 0;
            """;
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<TrainingProjectionState> GetProjectionAsync(
        long userId,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken)
    {
        var businessDate = GameBusinessCalendar.GetBusinessDate(nowUtc);
        await using var connection = await OpenAsync(cancellationToken);
        var usage = await ReadUsageAsync(
            connection,
            transaction: null,
            userId,
            businessDate,
            forUpdate: false,
            cancellationToken) ?? new DailyUsage(0, 0);
        var progress = await ReadProgressesAsync(
            connection,
            transaction: null,
            userId,
            cancellationToken);
        return BuildProjection(userId, businessDate, usage, progress);
    }

    public async Task<IReadOnlyList<TrainingDeckPosition>> GetLastClearDeckAsync(
        long userId,
        int stageId,
        CancellationToken cancellationToken)
    {
        _ = TrainingContentCatalog.RequireStage(stageId);
        await using var connection = await OpenAsync(cancellationToken);
        var progress = await ReadProgressAsync(
            connection,
            transaction: null,
            userId,
            stageId,
            forUpdate: false,
            cancellationToken);
        return progress?.LastDeck ?? [];
    }

    public async Task<TrainingStartResult> StartAsync(
        TrainingStartCommand command,
        CancellationToken cancellationToken)
    {
        ValidateStart(command);
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await PostgresPlayerAssetLock.AcquireAsync(
            connection,
            transaction,
            command.UserId,
            cancellationToken);

        await ExpireActiveAsync(
            connection,
            transaction,
            command.UserId,
            command.StartedAtUtc,
            cancellationToken);
        var active = await ReadActiveTicketAsync(
            connection,
            transaction,
            command.UserId,
            forUpdate: true,
            cancellationToken);
        if (active is not null)
        {
            if (active.SessionId == command.SessionId &&
                active.StageId == command.StageId &&
                active.CategoryId == command.CategoryId &&
                active.RequestFingerprint == command.RequestFingerprint)
            {
                var currentBusinessDate = GameBusinessCalendar.GetBusinessDate(
                    command.StartedAtUtc);
                var replayUsage = await RequireUsageAsync(
                    connection,
                    transaction,
                    command.UserId,
                    currentBusinessDate,
                    command.StartedAtUtc,
                    cancellationToken);
                await transaction.CommitAsync(cancellationToken);
                return new TrainingStartResult(
                    active,
                    BuildStatus(currentBusinessDate, replayUsage),
                    true);
            }

            throw new TrainingStateException(
                "training_battle_already_active",
                "已有演习战斗正在进行中。");
        }

        await RequireStageOpenedAsync(
            connection,
            transaction,
            command.UserId,
            command.StageId,
            cancellationToken);
        var businessDate = GameBusinessCalendar.GetBusinessDate(command.StartedAtUtc);
        var usage = await RequireUsageAsync(
            connection,
            transaction,
            command.UserId,
            businessDate,
            command.StartedAtUtc,
            cancellationToken);
        var stage = TrainingContentCatalog.RequireStage(command.StageId);
        stage = TrainingAdditionalRewardPolicy.Freeze(stage,
            await TrainingAdditionalRewardPolicy.HasSkillAsync(connection, transaction, command.UserId, command.Deck, cancellationToken), 1);
        if (!stage.IsPractice && TrainingContentCatalog.GetRemainingCount(
                usage.UsedCount,
                usage.RecoveryCount) <= 0)
        {
            throw new TrainingStateException(
                "training_limit_exhausted",
                "今日演习次数已用完。");
        }

        var nextUsage = stage.IsPractice ? usage : usage with { UsedCount = checked(usage.UsedCount + 1) };
        await UpdateUsageAsync(
            connection,
            transaction,
            command.UserId,
            businessDate,
            nextUsage,
            command.StartedAtUtc,
            cancellationToken);
        var ticket = new TrainingTicketState(
            Guid.NewGuid(),
            command.UserId,
            command.SessionId,
            command.CategoryId,
            command.StageId,
            command.Deck.ToArray(),
            command.RequestFingerprint,
            command.StartedAtUtc,
            businessDate,
            command.TrainingRevision,
            command.RewardRevision,
            command.ContentReleaseRevisionId,
            IsCompleted: false,
            IsExpired: false,
            CompletedRequestFingerprint: null,
            CompletedResponseJson: null);
        await InsertTicketAsync(
            connection,
            transaction,
            ticket,
            stage,
            cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new TrainingStartResult(ticket, BuildStatus(businessDate, nextUsage), false);
    }

    public async Task<TrainingOperationResult> FinishAsync(
        TrainingFinishCommand command,
        CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await PostgresPlayerAssetLock.AcquireAsync(
            connection,
            transaction,
            command.UserId,
            cancellationToken);
        var ticket = await ReadActiveTicketAsync(
            connection,
            transaction,
            command.UserId,
            forUpdate: true,
            cancellationToken);
        if (ticket is null || ticket.SessionId != command.SessionId)
        {
            var explicitOperationId = TrainingOperationPolicy.NormalizeExplicitOperationId(
                command.OperationId);
            if (explicitOperationId is not null)
            {
                var completedOperation = await ReadOperationAsync(
                    connection,
                    transaction,
                    command.UserId,
                    TrainingOperationPolicy.FinishRoute,
                    explicitOperationId,
                    cancellationToken);
                if (completedOperation is not null)
                {
                    RequireMatchingFingerprint(completedOperation, command.RequestFingerprint);
                    await transaction.CommitAsync(cancellationToken);
                    return new TrainingOperationResult(completedOperation.ResponseJson, true);
                }
            }

            var replay = await ReadCompletedTicketReplayAsync(
                connection,
                transaction,
                command.UserId,
                command.SessionId,
                command.RequestFingerprint,
                cancellationToken);
            if (replay?.CompletedResponseJson is not null)
            {
                await transaction.CommitAsync(cancellationToken);
                return new TrainingOperationResult(replay.CompletedResponseJson, true);
            }

            throw new TrainingStateException(
                "training_battle_not_found",
                "没有可结算的演习战斗。");
        }

        if (command.FinishedAtUtc >= ticket.StartedAtUtc + TrainingContentCatalog.TicketLifetime)
        {
            await MarkExpiredAsync(
                connection,
                transaction,
                ticket.TicketId,
                command.FinishedAtUtc,
                cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            throw new TrainingStateException(
                "training_battle_expired",
                "演习战斗已过期，请重新开始。");
        }

        var operationId = TrainingOperationPolicy.RequireOperationId(
            command.OperationId,
            TrainingOperationPolicy.BuildLegacyFinishId(ticket.TicketId));
        var storedOperation = await ReadOperationAsync(
            connection,
            transaction,
            command.UserId,
            TrainingOperationPolicy.FinishRoute,
            operationId,
            cancellationToken);
        if (storedOperation is not null)
        {
            RequireMatchingFingerprint(storedOperation, command.RequestFingerprint);
            await transaction.CommitAsync(cancellationToken);
            return new TrainingOperationResult(storedOperation.ResponseJson, true);
        }

        var stage = DeserializeStageSnapshot(await ReadStageSnapshotJsonAsync(
            connection,
            transaction,
            ticket.TicketId,
            cancellationToken));
        TrainingOperationPolicy.ValidateVictoryEvidence(stage, command);
        var beforeProgress = await ReadProgressStateAsync(
            connection,
            transaction,
            command.UserId,
            stage,
            forUpdate: true,
            cancellationToken);
        var afterProgress = beforeProgress;
        var isFirstClear = false;
        IReadOnlyList<PlayerAssetMutation> grants = [];
        IReadOnlyList<int> released = [];
        if (command.IsVictory)
        {
            isFirstClear = !beforeProgress.IsCleared;
            var missionMask = beforeProgress.MissionMask |
                (stage.IsPractice ? 0 : TrainingContentCatalog.EvaluateMissionMask(command.SurvivorCount));
            var newlyCompleted = missionMask & ~beforeProgress.MissionMask;
            grants = TrainingContentCatalog.BuildRewardMutations(
                stage,
                clearCount: 1,
                newlyCompleted,
                allMissionsNewlyCompleted:
                    missionMask == TrainingContentCatalog.CompleteMissionMask &&
                    beforeProgress.MissionMask != TrainingContentCatalog.CompleteMissionMask);
            afterProgress = beforeProgress with
            {
                IsCleared = true,
                ClearCount = checked(beforeProgress.ClearCount + 1),
                MissionMask = missionMask
            };
            released = isFirstClear ? GetReleasedStageIds(stage.StageId) : [];
        }

        var businessDate = GameBusinessCalendar.GetBusinessDate(command.FinishedAtUtc);
        var currentUsage = await RequireUsageAsync(
            connection,
            transaction,
            command.UserId,
            businessDate,
            command.FinishedAtUtc,
            cancellationToken);
        var beforeAssets = await playerAssets.ReadInTransactionAsync(
            connection,
            transaction,
            command.UserId,
            lockForUpdate: true,
            cancellationToken);
        var afterAssets = grants.Count == 0
            ? beforeAssets
            : PlayerAssetPolicy.ApplyMutations(beforeAssets, grants);
        var outcome = new TrainingSettlementOutcome(
            stage,
            ClearCount: command.IsVictory ? 1 : 0,
            command.IsVictory,
            isFirstClear,
            BuildStatus(businessDate, currentUsage),
            beforeProgress,
            afterProgress,
            beforeAssets,
            afterAssets,
            grants,
            released)
        {
            BeforeStamina = await ReadStaminaAsync(connection, transaction, command.UserId, cancellationToken),
            Growth = await ApplyGrowthAsync(connection, transaction, command.PlayerSnapshot, stage,
                command.IsVictory ? 1 : 0, ticket.Deck, cancellationToken)
        };
        var responseJson = command.ResponseFactory(outcome);
        if (grants.Count > 0)
        {
            await ApplyAssetTransactionAsync(
                connection,
                transaction,
                command.UserId,
                $"training-finish:{ticket.TicketId:D}",
                command.RequestFingerprint,
                "training",
                stage.StageId,
                grants,
                responseJson,
                command.FinishedAtUtc,
                cancellationToken);
            await InsertRewardLedgerAsync(
                connection,
                transaction,
                command.UserId,
                ticket.TicketId,
                operationId,
                stage.StageId,
                grants,
                command.FinishedAtUtc,
                cancellationToken);
            await UpsertProgressAsync(
                connection,
                transaction,
                command.UserId,
                stage.StageId,
                afterProgress,
                ticket.Deck,
                command.FinishedAtUtc,
                cancellationToken);
        }

        await CompleteTicketAsync(
            connection,
            transaction,
            ticket.TicketId,
            operationId,
            command.RequestFingerprint,
            responseJson,
            command.FinishedAtUtc,
            cancellationToken);
        await InsertOperationAsync(
            connection,
            transaction,
            command.UserId,
            TrainingOperationPolicy.FinishRoute,
            operationId,
            command.RequestFingerprint,
            responseJson,
            command.FinishedAtUtc,
            isLegacyOperation: false,
            cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new TrainingOperationResult(responseJson, false);
    }

    public async Task<TrainingOperationResult> SkipAsync(
        TrainingSkipCommand command,
        CancellationToken cancellationToken)
    {
        if (command.SkipCount is <= 0 or > TrainingContentCatalog.MaximumSkipCount)
        {
            throw new TrainingStateException(
                "invalid_training_skip_count",
                "演习跳过次数无效。");
        }

        var stage = TrainingContentCatalog.RequireStage(command.StageId);
        if (stage.IsPractice)
            throw new TrainingStateException("training_skip_not_supported", "木桩演习不支持跳过。");
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await PostgresPlayerAssetLock.AcquireAsync(
            connection,
            transaction,
            command.UserId,
            cancellationToken);
        if (command.IsLegacyOperation)
        {
            var legacyReplay = await ReadLegacyOperationAsync(
                connection,
                transaction,
                command.UserId,
                TrainingOperationPolicy.SkipRoute,
                command.RequestFingerprint,
                command.SkippedAtUtc,
                cancellationToken);
            if (legacyReplay is not null)
            {
                await transaction.CommitAsync(cancellationToken);
                return new TrainingOperationResult(legacyReplay.ResponseJson, true);
            }
        }
        else
        {
            var explicitReplay = await ReadOperationAsync(
                connection,
                transaction,
                command.UserId,
                TrainingOperationPolicy.SkipRoute,
                TrainingOperationPolicy.RequireOperationId(command.OperationId),
                cancellationToken);
            if (explicitReplay is not null)
            {
                RequireMatchingFingerprint(explicitReplay, command.RequestFingerprint);
                await transaction.CommitAsync(cancellationToken);
                return new TrainingOperationResult(explicitReplay.ResponseJson, true);
            }
        }

        if (!TrainingReleaseCatalog.PublishesStage(command.TrainingRevision, command.StageId) ||
            !RewardReleaseCatalog.IsCurrent(command.RewardRevision))
        {
            throw new TrainingStateException(
                "training_content_unavailable",
                "演习内容版本暂不可用，请稍后重试。");
        }

        await ExpireActiveAsync(
            connection,
            transaction,
            command.UserId,
            command.SkippedAtUtc,
            cancellationToken);
        if (await ReadActiveTicketAsync(
                connection,
                transaction,
                command.UserId,
                forUpdate: true,
                cancellationToken) is not null)
        {
            throw new TrainingStateException(
                "training_battle_already_active",
                "已有演习战斗正在进行中。");
        }

        var beforeProgress = await ReadProgressStateAsync(
            connection,
            transaction,
            command.UserId,
            stage,
            forUpdate: true,
            cancellationToken);
        if (!beforeProgress.IsCleared)
        {
            throw new TrainingStateException(
                "training_skip_locked",
                "首次通关后才能跳过该演习。");
        }

        var businessDate = GameBusinessCalendar.GetBusinessDate(command.SkippedAtUtc);
        var usage = await RequireUsageAsync(
            connection,
            transaction,
            command.UserId,
            businessDate,
            command.SkippedAtUtc,
            cancellationToken);
        var operationId = TrainingOperationPolicy.RequireOperationId(command.OperationId);
        var storedOperation = await ReadOperationAsync(
            connection,
            transaction,
            command.UserId,
            TrainingOperationPolicy.SkipRoute,
            operationId,
            cancellationToken);
        if (storedOperation is not null)
        {
            RequireMatchingFingerprint(storedOperation, command.RequestFingerprint);
            await transaction.CommitAsync(cancellationToken);
            return new TrainingOperationResult(storedOperation.ResponseJson, true);
        }

        if (TrainingContentCatalog.GetRemainingCount(
                usage.UsedCount,
                usage.RecoveryCount) < command.SkipCount)
        {
            throw new TrainingStateException(
                "training_limit_exhausted",
                "剩余演习次数不足。");
        }

        var nextUsage = usage with { UsedCount = checked(usage.UsedCount + command.SkipCount) };
        var afterProgress = beforeProgress with
        {
            ClearCount = checked(beforeProgress.ClearCount + command.SkipCount)
        };
        var skipDeck = (await ReadProgressAsync(connection, transaction, command.UserId,
            stage.StageId, true, cancellationToken))?.LastDeck ?? [];
        stage = TrainingAdditionalRewardPolicy.Freeze(stage,
            await TrainingAdditionalRewardPolicy.HasSkillAsync(connection, transaction, command.UserId, skipDeck, cancellationToken), command.SkipCount);
        var grants = TrainingContentCatalog.BuildRewardMutations(
            stage,
            command.SkipCount,
            newlyCompletedMissionMask: 0,
            allMissionsNewlyCompleted: false);
        var beforeAssets = await playerAssets.ReadInTransactionAsync(
            connection,
            transaction,
            command.UserId,
            lockForUpdate: true,
            cancellationToken);
        var afterAssets = PlayerAssetPolicy.ApplyMutations(beforeAssets, grants);
        var outcome = new TrainingSettlementOutcome(
            stage,
            command.SkipCount,
            IsVictory: true,
            IsFirstClear: false,
            BuildStatus(businessDate, nextUsage),
            beforeProgress,
            afterProgress,
            beforeAssets,
            afterAssets,
            grants,
            [])
        {
            BeforeStamina = await ReadStaminaAsync(connection, transaction, command.UserId, cancellationToken),
            Growth = await ApplyGrowthAsync(connection, transaction, command.PlayerSnapshot, stage,
                command.SkipCount, (await ReadProgressAsync(connection, transaction, command.UserId,
                    stage.StageId, true, cancellationToken))?.LastDeck ?? [], cancellationToken)
        };
        var responseJson = command.ResponseFactory(outcome);
        await ApplyAssetTransactionAsync(
            connection,
            transaction,
            command.UserId,
            $"training-skip:{operationId}",
            command.RequestFingerprint,
            "training_skip",
            stage.StageId,
            grants,
            responseJson,
            command.SkippedAtUtc,
            cancellationToken);
        await UpdateUsageAsync(
            connection,
            transaction,
            command.UserId,
            businessDate,
            nextUsage,
            command.SkippedAtUtc,
            cancellationToken);
        await UpsertProgressAsync(
            connection,
            transaction,
            command.UserId,
            stage.StageId,
            afterProgress,
            (await ReadProgressAsync(
                connection,
                transaction,
                command.UserId,
                stage.StageId,
                forUpdate: true,
                cancellationToken))?.LastDeck ?? [],
            command.SkippedAtUtc,
            cancellationToken);
        await InsertRewardLedgerAsync(
            connection,
            transaction,
            command.UserId,
            ticketId: null,
            operationId,
            stage.StageId,
            grants,
            command.SkippedAtUtc,
            cancellationToken);
        await InsertOperationAsync(
            connection,
            transaction,
            command.UserId,
            TrainingOperationPolicy.SkipRoute,
            operationId,
            command.RequestFingerprint,
            responseJson,
            command.SkippedAtUtc,
            command.IsLegacyOperation,
            cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new TrainingOperationResult(responseJson, false);
    }

    public async Task<TrainingOperationResult> RecoverAsync(
        TrainingRecoveryCommand command,
        CancellationToken cancellationToken)
    {
        if (command.CategoryId != TrainingContentCatalog.CategoryId ||
            command.UseCount is <= 0 or > 99)
        {
            throw new TrainingStateException(
                "invalid_training_recovery_body",
                "演习次数恢复请求无效。");
        }

        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await PostgresPlayerAssetLock.AcquireAsync(
            connection,
            transaction,
            command.UserId,
            cancellationToken);
        if (command.IsLegacyOperation)
        {
            var legacyReplay = await ReadLegacyOperationAsync(
                connection,
                transaction,
                command.UserId,
                TrainingOperationPolicy.RecoveryRoute,
                command.RequestFingerprint,
                command.RecoveredAtUtc,
                cancellationToken);
            if (legacyReplay is not null)
            {
                await transaction.CommitAsync(cancellationToken);
                return new TrainingOperationResult(legacyReplay.ResponseJson, true);
            }
        }
        else
        {
            var explicitReplay = await ReadOperationAsync(
                connection,
                transaction,
                command.UserId,
                TrainingOperationPolicy.RecoveryRoute,
                TrainingOperationPolicy.RequireOperationId(command.OperationId),
                cancellationToken);
            if (explicitReplay is not null)
            {
                RequireMatchingFingerprint(explicitReplay, command.RequestFingerprint);
                await transaction.CommitAsync(cancellationToken);
                return new TrainingOperationResult(explicitReplay.ResponseJson, true);
            }
        }

        var businessDate = GameBusinessCalendar.GetBusinessDate(command.RecoveredAtUtc);
        var usage = await RequireUsageAsync(
            connection,
            transaction,
            command.UserId,
            businessDate,
            command.RecoveredAtUtc,
            cancellationToken);
        var operationId = TrainingOperationPolicy.RequireOperationId(command.OperationId);
        var storedOperation = await ReadOperationAsync(
            connection,
            transaction,
            command.UserId,
            TrainingOperationPolicy.RecoveryRoute,
            operationId,
            cancellationToken);
        if (storedOperation is not null)
        {
            RequireMatchingFingerprint(storedOperation, command.RequestFingerprint);
            await transaction.CommitAsync(cancellationToken);
            return new TrainingOperationResult(storedOperation.ResponseJson, true);
        }

        var mutation = new PlayerAssetMutation(
            FirstNormalStageSettlementPolicy.ItemAssortmentType,
            TrainingContentCatalog.RecoveryItemId,
            -command.UseCount);
        var beforeAssets = await playerAssets.ReadInTransactionAsync(
            connection,
            transaction,
            command.UserId,
            lockForUpdate: true,
            cancellationToken);
        PlayerAssetBalances afterAssets;
        try
        {
            afterAssets = PlayerAssetPolicy.ApplyMutations(beforeAssets, [mutation]);
        }
        catch (InvalidOperationException)
        {
            throw new TrainingStateException(
                "training_recovery_item_insufficient",
                "演习次数恢复道具不足。");
        }

        var nextUsage = usage with
        {
            RecoveryCount = checked(usage.RecoveryCount + command.UseCount)
        };
        var responseJson = command.ResponseFactory(new TrainingRecoveryOutcome(
            BuildStatus(businessDate, nextUsage),
            beforeAssets,
            afterAssets));
        await ApplyAssetTransactionAsync(
            connection,
            transaction,
            command.UserId,
            $"training-recovery:{operationId}",
            command.RequestFingerprint,
            "training_recovery",
            TrainingContentCatalog.CategoryId,
            [mutation],
            responseJson,
            command.RecoveredAtUtc,
            cancellationToken);
        await UpdateUsageAsync(
            connection,
            transaction,
            command.UserId,
            businessDate,
            nextUsage,
            command.RecoveredAtUtc,
            cancellationToken);
        await InsertOperationAsync(
            connection,
            transaction,
            command.UserId,
            TrainingOperationPolicy.RecoveryRoute,
            operationId,
            command.RequestFingerprint,
            responseJson,
            command.RecoveredAtUtc,
            command.IsLegacyOperation,
            cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new TrainingOperationResult(responseJson, false);
    }

    private async Task ApplyAssetTransactionAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long userId,
        string operationKey,
        string requestFingerprint,
        string sourceKind,
        long sourceId,
        IReadOnlyList<PlayerAssetMutation> mutations,
        string responseJson,
        DateTimeOffset createdAtUtc,
        CancellationToken cancellationToken)
    {
        var result = await playerAssets.TransactInTransactionAsync(
            connection,
            transaction,
            new PlayerAssetTransactionCommand(
                userId,
                operationKey,
                requestFingerprint,
                sourceKind,
                sourceId,
                mutations,
                responseJson,
                createdAtUtc),
            cancellationToken);
        if (result.Status == PlayerAssetTransactionStatus.InsufficientBalance)
        {
            throw new TrainingStateException(
                "training_recovery_item_insufficient",
                "演习次数恢复道具不足。");
        }

        if (result.Status == PlayerAssetTransactionStatus.Conflict)
        {
            throw new TrainingStateException(
                "training_operation_replay_conflict",
                "该演习操作标识已用于其他请求。");
        }

        if (result.Status is not PlayerAssetTransactionStatus.Completed and
            not PlayerAssetTransactionStatus.Replayed)
        {
            throw new TrainingStateException(
                "training_reward_settlement_failed",
                "演习奖励结算失败，请稍后重试。");
        }
    }

    private static async Task<BattleStaminaState?> ReadStaminaAsync(NpgsqlConnection c, NpgsqlTransaction t,
        long user, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand(
            "SELECT max_stamina,current_stamina,reserved_stamina FROM player_battle_stamina WHERE user_id=@user FOR UPDATE;", c, t);
        command.Parameters.AddWithValue("user", user);
        await using var reader = await command.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? new BattleStaminaState(reader.GetInt32(0), reader.GetInt32(1), reader.GetInt32(2)) : null;
    }

    private async Task<BattleGrowthSettlement?> ApplyGrowthAsync(NpgsqlConnection c, NpgsqlTransaction t,
        PlayerRecord? snapshot, TrainingStageDefinition stage, int count,
        IReadOnlyList<TrainingDeckPosition> deck, CancellationToken ct)
    {
        if (snapshot is null || count == 0 || stage.UserExperience == 0 && stage.UnitExperience == 0)
            return null;
        var player = await PostgresPlayerStore.ReadInTransactionAsync(c, t, snapshot.UserId, ct);
        var growth = TrainingGrowthPolicy.Apply(player, stage, count, deck, growthCatalog)!;
        await using (var update = new NpgsqlCommand(
            "UPDATE players SET user_rank=@rank,user_exp=@exp WHERE user_id=@user;", c, t))
        {
            update.Parameters.AddWithValue("user", player.UserId);
            update.Parameters.AddWithValue("rank", growth.AfterPlayer.Rank);
            update.Parameters.AddWithValue("exp", growth.AfterPlayer.Exp);
            await update.ExecuteNonQueryAsync(ct);
        }
        foreach (var change in growth.Units)
        {
            await using var update = new NpgsqlCommand(
                "UPDATE player_units SET level=@level,exp=@exp WHERE user_id=@user AND unit_id=@unit;", c, t);
            update.Parameters.AddWithValue("user", player.UserId);
            update.Parameters.AddWithValue("unit", change.After.UnitId);
            update.Parameters.AddWithValue("level", change.After.Level);
            update.Parameters.AddWithValue("exp", change.After.Exp);
            await update.ExecuteNonQueryAsync(ct);
        }
        await using var stamina = new NpgsqlCommand(
            "INSERT INTO player_battle_stamina(user_id,max_stamina,current_stamina,reserved_stamina) " +
            "VALUES(@user,@max,@initial,0) ON CONFLICT(user_id) DO UPDATE SET max_stamina=@max;", c, t);
        stamina.Parameters.AddWithValue("user", player.UserId);
        stamina.Parameters.AddWithValue("max", growth.AfterPlayer.MaxStamina);
        stamina.Parameters.AddWithValue("initial", FirstNormalStageSettlementPolicy.MaxStamina);
        await stamina.ExecuteNonQueryAsync(ct);
        return growth;
    }

    private static TrainingProjectionState BuildProjection(
        long userId,
        DateOnly businessDate,
        DailyUsage usage,
        IReadOnlyDictionary<int, StoredProgress> progress)
    {
        _ = userId;
        var stages = TrainingContentCatalog.Stages
            .Select(stage =>
            {
                progress.TryGetValue(stage.StageId, out var current);
                var opened = stage.PrerequisiteStageId is null ||
                    progress.TryGetValue(stage.PrerequisiteStageId.Value, out var prerequisite) &&
                    prerequisite.ClearCount > 0;
                return new TrainingStageProgressState(
                    stage.StageId,
                    opened,
                    current?.ClearCount > 0,
                    current?.ClearCount ?? 0,
                    current?.MissionMask ?? 0);
            })
            .ToArray();
        return new TrainingProjectionState([BuildStatus(businessDate, usage)], stages);
    }

    private static TrainingCategoryStatusState BuildStatus(
        DateOnly businessDate,
        DailyUsage usage) =>
        new(
            TrainingContentCatalog.CategoryId,
            TrainingContentCatalog.GetRemainingCount(usage.UsedCount, usage.RecoveryCount),
            businessDate);

    private static async Task<DailyUsage> RequireUsageAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long userId,
        DateOnly businessDate,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken)
    {
        const string insertSql =
            """
            INSERT INTO player_training_daily_usage
                (user_id, category_id, business_date, used_count, recovery_count, updated_at)
            VALUES (@user_id, 4, @business_date, 0, 0, @updated_at)
            ON CONFLICT (user_id, category_id, business_date) DO NOTHING;
            """;
        await using (var insert = new NpgsqlCommand(insertSql, connection, transaction))
        {
            insert.Parameters.AddWithValue("user_id", userId);
            insert.Parameters.AddWithValue("business_date", businessDate);
            insert.Parameters.AddWithValue("updated_at", nowUtc);
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }

        return await ReadUsageAsync(
            connection,
            transaction,
            userId,
            businessDate,
            forUpdate: true,
            cancellationToken) ?? throw new InvalidOperationException(
            "The training daily usage row could not be initialized.");
    }

    private static async Task<DailyUsage?> ReadUsageAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction? transaction,
        long userId,
        DateOnly businessDate,
        bool forUpdate,
        CancellationToken cancellationToken)
    {
        var sql =
            "SELECT used_count, recovery_count FROM player_training_daily_usage " +
            "WHERE user_id = @user_id AND category_id = 4 AND business_date = @business_date" +
            (forUpdate ? " FOR UPDATE;" : ";");
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("user_id", userId);
        command.Parameters.AddWithValue("business_date", businessDate);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? new DailyUsage(reader.GetInt32(0), reader.GetInt32(1))
            : null;
    }

    private static async Task UpdateUsageAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long userId,
        DateOnly businessDate,
        DailyUsage usage,
        DateTimeOffset updatedAtUtc,
        CancellationToken cancellationToken)
    {
        const string sql =
            """
            UPDATE player_training_daily_usage
            SET used_count = @used_count,
                recovery_count = @recovery_count,
                updated_at = @updated_at
            WHERE user_id = @user_id
              AND category_id = 4
              AND business_date = @business_date;
            """;
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("user_id", userId);
        command.Parameters.AddWithValue("business_date", businessDate);
        command.Parameters.AddWithValue("used_count", usage.UsedCount);
        command.Parameters.AddWithValue("recovery_count", usage.RecoveryCount);
        command.Parameters.AddWithValue("updated_at", updatedAtUtc);
        if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
        {
            throw new InvalidOperationException("The training daily usage row could not be updated.");
        }
    }

    private static async Task<IReadOnlyDictionary<int, StoredProgress>> ReadProgressesAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction? transaction,
        long userId,
        CancellationToken cancellationToken)
    {
        const string sql =
            """
            SELECT stage_id, clear_count, mission_mask, last_clear_deck_json::text
            FROM player_training_stage_progress
            WHERE user_id = @user_id
            ORDER BY stage_id;
            """;
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("user_id", userId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var result = new Dictionary<int, StoredProgress>();
        while (await reader.ReadAsync(cancellationToken))
        {
            result[reader.GetInt32(0)] = new StoredProgress(
                reader.GetInt32(1),
                reader.GetInt32(2),
                DeserializeDeck(reader.GetString(3)));
        }

        return result;
    }

    private static async Task<StoredProgress?> ReadProgressAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction? transaction,
        long userId,
        int stageId,
        bool forUpdate,
        CancellationToken cancellationToken)
    {
        var sql =
            "SELECT clear_count, mission_mask, last_clear_deck_json::text " +
            "FROM player_training_stage_progress " +
            "WHERE user_id = @user_id AND stage_id = @stage_id" +
            (forUpdate ? " FOR UPDATE;" : ";");
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("user_id", userId);
        command.Parameters.AddWithValue("stage_id", stageId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? new StoredProgress(
                reader.GetInt32(0),
                reader.GetInt32(1),
                DeserializeDeck(reader.GetString(2)))
            : null;
    }

    private static async Task<TrainingStageProgressState> ReadProgressStateAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long userId,
        TrainingStageDefinition stage,
        bool forUpdate,
        CancellationToken cancellationToken)
    {
        var progress = await ReadProgressAsync(
            connection,
            transaction,
            userId,
            stage.StageId,
            forUpdate,
            cancellationToken);
        var opened = stage.PrerequisiteStageId is null ||
            (await ReadProgressAsync(
                connection,
                transaction,
                userId,
                stage.PrerequisiteStageId.Value,
                forUpdate: false,
                cancellationToken))?.ClearCount > 0;
        return new TrainingStageProgressState(
            stage.StageId,
            opened,
            progress?.ClearCount > 0,
            progress?.ClearCount ?? 0,
            progress?.MissionMask ?? 0);
    }

    private static async Task RequireStageOpenedAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long userId,
        int stageId,
        CancellationToken cancellationToken)
    {
        var stage = TrainingContentCatalog.RequireStage(stageId);
        if (stage.PrerequisiteStageId is null)
        {
            return;
        }

        var prerequisite = await ReadProgressAsync(
            connection,
            transaction,
            userId,
            stage.PrerequisiteStageId.Value,
            forUpdate: true,
            cancellationToken);
        if (prerequisite?.ClearCount <= 0)
        {
            throw new TrainingStateException(
                "training_stage_locked",
                "请先通关前置演习关卡。");
        }
    }

    private static async Task UpsertProgressAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long userId,
        int stageId,
        TrainingStageProgressState progress,
        IReadOnlyList<TrainingDeckPosition> deck,
        DateTimeOffset clearedAtUtc,
        CancellationToken cancellationToken)
    {
        const string sql =
            """
            INSERT INTO player_training_stage_progress
                (user_id, stage_id, clear_count, mission_mask,
                 first_cleared_at, last_cleared_at, last_clear_deck_json, updated_at)
            VALUES
                (@user_id, @stage_id, @clear_count, @mission_mask,
                 @cleared_at, @cleared_at, @deck_json, @cleared_at)
            ON CONFLICT (user_id, stage_id) DO UPDATE SET
                clear_count = EXCLUDED.clear_count,
                mission_mask = EXCLUDED.mission_mask,
                last_cleared_at = EXCLUDED.last_cleared_at,
                last_clear_deck_json = EXCLUDED.last_clear_deck_json,
                updated_at = EXCLUDED.updated_at;
            """;
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("user_id", userId);
        command.Parameters.AddWithValue("stage_id", stageId);
        command.Parameters.AddWithValue("clear_count", progress.ClearCount);
        command.Parameters.AddWithValue("mission_mask", progress.MissionMask);
        command.Parameters.AddWithValue("cleared_at", clearedAtUtc);
        command.Parameters.Add("deck_json", NpgsqlDbType.Jsonb).Value = JsonSerializer.Serialize(deck, JsonOptions);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task InsertTicketAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        TrainingTicketState ticket,
        TrainingStageDefinition stage,
        CancellationToken cancellationToken)
    {
        const string sql =
            """
            INSERT INTO training_tickets
                (ticket_id, user_id, session_fingerprint, category_id, stage_id,
                 deck_json, request_fingerprint, started_at, business_date,
                 training_revision, reward_revision, content_release_revision_id,
                 reward_snapshot_json, state)
            VALUES
                (@ticket_id, @user_id, @session_fingerprint, @category_id, @stage_id,
                 @deck_json, @request_fingerprint, @started_at, @business_date,
                 @training_revision, @reward_revision, @content_release_revision_id,
                 @reward_snapshot_json, 'active');
            """;
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("ticket_id", ticket.TicketId);
        command.Parameters.AddWithValue("user_id", ticket.UserId);
        command.Parameters.AddWithValue("session_fingerprint", ticket.SessionId);
        command.Parameters.AddWithValue("category_id", ticket.CategoryId);
        command.Parameters.AddWithValue("stage_id", ticket.StageId);
        command.Parameters.Add("deck_json", NpgsqlDbType.Jsonb).Value = JsonSerializer.Serialize(ticket.Deck, JsonOptions);
        command.Parameters.AddWithValue("request_fingerprint", ticket.RequestFingerprint);
        command.Parameters.AddWithValue("started_at", ticket.StartedAtUtc);
        command.Parameters.AddWithValue("business_date", ticket.BusinessDate);
        command.Parameters.AddWithValue("training_revision", ticket.TrainingRevision);
        command.Parameters.AddWithValue("reward_revision", ticket.RewardRevision);
        command.Parameters.Add("content_release_revision_id", NpgsqlDbType.Uuid).Value =
            ticket.ContentReleaseRevisionId ?? (object)DBNull.Value;
        command.Parameters.Add("reward_snapshot_json", NpgsqlDbType.Jsonb).Value =
            JsonSerializer.Serialize(stage, JsonOptions);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<TrainingTicketState?> ReadActiveTicketAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long userId,
        bool forUpdate,
        CancellationToken cancellationToken)
    {
        var sql =
            """
            SELECT ticket_id, user_id, session_fingerprint, category_id, stage_id,
                   deck_json::text, request_fingerprint, started_at, business_date,
                   training_revision, reward_revision, content_release_revision_id,
                   state, completed_request_fingerprint, completed_response_json
            FROM training_tickets
            WHERE user_id = @user_id AND state = 'active'
            """ + (forUpdate ? " FOR UPDATE;" : ";");
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("user_id", userId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadTicket(reader) : null;
    }

    private static async Task<TrainingTicketState?> ReadCompletedTicketReplayAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long userId,
        string sessionId,
        string requestFingerprint,
        CancellationToken cancellationToken)
    {
        const string sql =
            """
            SELECT ticket_id, user_id, session_fingerprint, category_id, stage_id,
                   deck_json::text, request_fingerprint, started_at, business_date,
                   training_revision, reward_revision, content_release_revision_id,
                   state, completed_request_fingerprint, completed_response_json
            FROM training_tickets
            WHERE user_id = @user_id
              AND session_fingerprint = @session_fingerprint
              AND state = 'completed'
              AND completed_request_fingerprint = @request_fingerprint
            ORDER BY completed_at DESC, started_at DESC
            LIMIT 1
            FOR UPDATE;
            """;
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("user_id", userId);
        command.Parameters.AddWithValue("session_fingerprint", sessionId);
        command.Parameters.AddWithValue("request_fingerprint", requestFingerprint);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadTicket(reader) : null;
    }

    private static TrainingTicketState ReadTicket(NpgsqlDataReader reader)
    {
        var state = reader.GetString(12);
        return new TrainingTicketState(
            reader.GetGuid(0),
            reader.GetInt64(1),
            reader.GetString(2),
            reader.GetInt32(3),
            reader.GetInt32(4),
            DeserializeDeck(reader.GetString(5)),
            reader.GetString(6),
            reader.GetFieldValue<DateTimeOffset>(7),
            reader.GetFieldValue<DateOnly>(8),
            reader.GetString(9),
            reader.GetString(10),
            reader.IsDBNull(11) ? null : reader.GetGuid(11),
            IsCompleted: state == "completed",
            IsExpired: state == "expired",
            reader.IsDBNull(13) ? null : reader.GetString(13),
            reader.IsDBNull(14) ? null : reader.GetString(14));
    }

    private static async Task ExpireActiveAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long userId,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken)
    {
        const string sql =
            """
            UPDATE training_tickets
            SET state = 'expired', expired_at = @expired_at
            WHERE user_id = @user_id
              AND state = 'active'
              AND started_at <= @expires_before;
            """;
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("user_id", userId);
        command.Parameters.AddWithValue("expired_at", nowUtc);
        command.Parameters.AddWithValue("expires_before", nowUtc - TrainingContentCatalog.TicketLifetime);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task MarkExpiredAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid ticketId,
        DateTimeOffset expiredAtUtc,
        CancellationToken cancellationToken)
    {
        const string sql =
            """
            UPDATE training_tickets
            SET state = 'expired', expired_at = @expired_at
            WHERE ticket_id = @ticket_id AND state = 'active';
            """;
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("ticket_id", ticketId);
        command.Parameters.AddWithValue("expired_at", expiredAtUtc);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task CompleteTicketAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid ticketId,
        string operationId,
        string requestFingerprint,
        string responseJson,
        DateTimeOffset completedAtUtc,
        CancellationToken cancellationToken)
    {
        const string sql =
            """
            UPDATE training_tickets
            SET state = 'completed',
                completed_operation_id = @operation_id,
                completed_request_fingerprint = @request_fingerprint,
                completed_response_json = @response_json,
                completed_at = @completed_at
            WHERE ticket_id = @ticket_id AND state = 'active';
            """;
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("ticket_id", ticketId);
        command.Parameters.AddWithValue("operation_id", operationId);
        command.Parameters.AddWithValue("request_fingerprint", requestFingerprint);
        command.Parameters.AddWithValue("response_json", responseJson);
        command.Parameters.AddWithValue("completed_at", completedAtUtc);
        if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
        {
            throw new InvalidOperationException("The training ticket could not be completed.");
        }
    }

    private static async Task<string> ReadStageSnapshotJsonAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid ticketId,
        CancellationToken cancellationToken)
    {
        const string sql =
            "SELECT reward_snapshot_json::text FROM training_tickets WHERE ticket_id = @ticket_id;";
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("ticket_id", ticketId);
        return (string)(await command.ExecuteScalarAsync(cancellationToken)
            ?? throw new InvalidOperationException("The training reward snapshot could not be read."));
    }

    private static async Task<StoredOperation?> ReadOperationAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long userId,
        string route,
        string operationId,
        CancellationToken cancellationToken)
    {
        const string sql =
            """
            SELECT request_fingerprint, response_json
            FROM training_operations
            WHERE user_id = @user_id AND route = @route AND operation_id = @operation_id
            FOR UPDATE;
            """;
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("user_id", userId);
        command.Parameters.AddWithValue("route", route);
        command.Parameters.AddWithValue("operation_id", operationId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? new StoredOperation(reader.GetString(0), reader.GetString(1))
            : null;
    }

    private static async Task<StoredOperation?> ReadLegacyOperationAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long userId,
        string route,
        string requestFingerprint,
        DateTimeOffset requestedAtUtc,
        CancellationToken cancellationToken)
    {
        const string sql =
            """
            SELECT request_fingerprint, response_json
            FROM training_operations
            WHERE user_id = @user_id
              AND route = @route
              AND request_fingerprint = @request_fingerprint
              AND is_legacy_operation
              AND replay_until >= @requested_at
            ORDER BY created_at DESC, operation_row_id DESC
            LIMIT 1
            FOR UPDATE;
            """;
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("user_id", userId);
        command.Parameters.AddWithValue("route", route);
        command.Parameters.AddWithValue("request_fingerprint", requestFingerprint);
        command.Parameters.AddWithValue("requested_at", requestedAtUtc);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? new StoredOperation(reader.GetString(0), reader.GetString(1))
            : null;
    }

    private static async Task InsertOperationAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long userId,
        string route,
        string operationId,
        string requestFingerprint,
        string responseJson,
        DateTimeOffset createdAtUtc,
        bool isLegacyOperation,
        CancellationToken cancellationToken)
    {
        const string sql =
            """
            INSERT INTO training_operations
                (operation_row_id, user_id, route, operation_id,
                 request_fingerprint, response_json, created_at,
                 is_legacy_operation, replay_until)
            VALUES
                (@operation_row_id, @user_id, @route, @operation_id,
                 @request_fingerprint, @response_json, @created_at,
                 @is_legacy_operation, @replay_until);
            """;
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("operation_row_id", Guid.NewGuid());
        command.Parameters.AddWithValue("user_id", userId);
        command.Parameters.AddWithValue("route", route);
        command.Parameters.AddWithValue("operation_id", operationId);
        command.Parameters.AddWithValue("request_fingerprint", requestFingerprint);
        command.Parameters.AddWithValue("response_json", responseJson);
        command.Parameters.AddWithValue("created_at", createdAtUtc);
        command.Parameters.AddWithValue("is_legacy_operation", isLegacyOperation);
        command.Parameters.Add("replay_until", NpgsqlDbType.TimestampTz).Value =
            isLegacyOperation
                ? createdAtUtc + TrainingOperationPolicy.LegacyReplayWindow
                : DBNull.Value;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task InsertRewardLedgerAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long userId,
        Guid? ticketId,
        string operationId,
        int stageId,
        IReadOnlyList<PlayerAssetMutation> grants,
        DateTimeOffset createdAtUtc,
        CancellationToken cancellationToken)
    {
        const string sql =
            """
            INSERT INTO training_reward_ledger
                (user_id, ticket_id, operation_id, source_key, stage_id,
                 assortment_type, asset_id, amount, created_at)
            VALUES
                (@user_id, @ticket_id, @operation_id, @source_key, @stage_id,
                 @assortment_type, @asset_id, @amount, @created_at);
            """;
        for (var index = 0; index < grants.Count; index++)
        {
            var grant = grants[index];
            if (grant.Delta <= 0)
            {
                continue;
            }

            await using var command = new NpgsqlCommand(sql, connection, transaction);
            command.Parameters.AddWithValue("user_id", userId);
            command.Parameters.Add("ticket_id", NpgsqlDbType.Uuid).Value = ticketId ?? (object)DBNull.Value;
            command.Parameters.AddWithValue("operation_id", operationId);
            command.Parameters.AddWithValue("source_key", $"training:{operationId}:{index}");
            command.Parameters.AddWithValue("stage_id", stageId);
            command.Parameters.AddWithValue("assortment_type", grant.AssortmentType);
            command.Parameters.AddWithValue("asset_id", grant.AssetId);
            command.Parameters.AddWithValue("amount", grant.Delta);
            command.Parameters.AddWithValue("created_at", createdAtUtc);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    private static void RequireMatchingFingerprint(
        StoredOperation operation,
        string requestFingerprint)
    {
        if (!string.Equals(operation.RequestFingerprint, requestFingerprint, StringComparison.Ordinal))
        {
            throw new TrainingStateException(
                "training_operation_replay_conflict",
                "该演习操作标识已用于其他请求。");
        }
    }

    private static TrainingStageDefinition DeserializeStageSnapshot(string json) =>
        JsonSerializer.Deserialize<TrainingStageDefinition>(json, JsonOptions)
        ?? throw new InvalidOperationException("The training reward snapshot is invalid.");

    private static IReadOnlyList<TrainingDeckPosition> DeserializeDeck(string json) =>
        JsonSerializer.Deserialize<TrainingDeckPosition[]>(json, JsonOptions) ?? [];

    private static IReadOnlyList<int> GetReleasedStageIds(int clearedStageId) =>
        TrainingContentCatalog.Stages
            .Where(stage => stage.PrerequisiteStageId == clearedStageId)
            .Select(stage => stage.StageId)
            .ToArray();

    private static void ValidateStart(TrainingStartCommand command)
    {
        if (command.UserId <= 0 ||
            string.IsNullOrWhiteSpace(command.SessionId) ||
            command.CategoryId != TrainingContentCatalog.CategoryId ||
            !TrainingReleaseCatalog.PublishesStage(command.TrainingRevision, command.StageId) ||
            !RewardReleaseCatalog.IsCurrent(command.RewardRevision) ||
            command.Deck.Count is <= 0 or > 9 ||
            command.Deck.Any(position => position.Position is < 1 or > 9 || position.UnitId <= 0) ||
            command.Deck.Select(position => position.Position).Distinct().Count() != command.Deck.Count ||
            command.Deck.Select(position => position.UnitId).Distinct().Count() != command.Deck.Count ||
            string.IsNullOrWhiteSpace(command.RequestFingerprint))
        {
            throw new TrainingStateException(
                "invalid_training_start",
                "演习开战请求无效。");
        }
    }

    private async Task<NpgsqlConnection> OpenAsync(CancellationToken cancellationToken)
    {
        var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        return connection;
    }
}
