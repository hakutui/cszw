using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using Npgsql;

namespace LostFlag.Server.Storage;

internal sealed partial class PostgresBattleSettlementStore(
    IConfiguration configuration,
    RecoveredEventCatalog? recoveredEventCatalog = null,
    RecoveredEventPointCatalog? recoveredEventPointCatalog = null,
    PostgresPlayerAssetStore? playerAssetStore = null,
    MainlineStageLedgerCatalog? mainlineStageLedger = null,
    OrdinaryMainlineDropCatalog? ordinaryMainlineDropCatalog = null,
    BattleGrowthCatalog? battleGrowthCatalog = null,
    TimeProvider? timeProvider = null,
    UnitSkillLevelUpCatalog? skillCatalog = null,
    AlphaPlayableUnitCatalog? unitCatalog = null,
    EquipmentCatalogService? equipmentCatalog = null,
    EventBattleDropCatalog? eventDropCatalog = null,
    EventActivityProfileCatalog? activityProfiles = null) :
    IBattleSettlementStore,
    IUnitSkillLevelUpStore,
    IUnitExpItemUseStore,
    IUnitRankUpStore,
    IUnitPromotionStore,
    IPlayerStaminaRecoveryStore,
    IOrdinaryBattleSkipStore
{
    private static readonly JsonSerializerOptions DeckJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private static readonly JsonSerializerOptions CombatSnapshotJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };

    private static readonly JsonSerializerOptions EventCombatSnapshotJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };

    private static readonly JsonSerializerOptions DropSnapshotJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };

    private static readonly JsonSerializerOptions PromotionJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };
    private static readonly JsonSerializerOptions RankUpJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };
    private sealed record StoredOrdinaryBattleSkipOperation(
        string RequestFingerprint,
        string ResponseJson);

    private readonly string connectionString =
        configuration.GetConnectionString("LostFlag")
        ?? throw new InvalidOperationException("ConnectionStrings:LostFlag is required.");
    private readonly PostgresPlayerAssetStore playerAssets =
        playerAssetStore ?? new PostgresPlayerAssetStore(configuration);
    private readonly TimeProvider clock = timeProvider ?? TimeProvider.System;
    private readonly UnitSkillLevelUpCatalog skillCatalog =
        skillCatalog ?? UnitSkillLevelUpCatalog.EmbeddedDefault;
    private readonly EventActivityProfileCatalog activityProfiles =
        activityProfiles ?? EventActivityProfileCatalog.Default;

    public string ProviderName => "Postgres";

    public async Task InitializeAsync(CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        const string readinessSql =
            """
            SELECT user_id, max_stamina, current_stamina, reserved_stamina
            FROM player_battle_stamina LIMIT 0;
            SELECT user_id, user_rank, user_exp
            FROM players LIMIT 0;
            SELECT ticket_id, event_group_id, reward_skill_point,
                   reward_user_exp, first_clear_reward_user_exp,
                   reward_unit_exp, content_release_revision_id, growth_revision,
                   combat_snapshot_json, event_combat_snapshot_json,
                   drop_revision, drop_snapshot_json
            FROM battle_tickets LIMIT 0;
            SELECT ticket_id, user_id, growth_revision, before_rank,
                   before_exp, after_rank, after_exp, user_exp_delta
            FROM battle_player_growth_ledger LIMIT 0;
            SELECT ticket_id, user_id, unit_id, growth_revision,
                   before_level, before_exp, after_level, after_exp,
                   unit_exp_delta
            FROM battle_unit_growth_ledger LIMIT 0;
            SELECT user_id, stage_id, mission_mask
            FROM player_stage_progress LIMIT 0;
            SELECT user_id, unit_id, learning_type, skill_slot
            FROM player_unit_skills LIMIT 0;
            SELECT user_id, operation_id, request_fingerprint, state,
                   item_id, item_count, response_json
            FROM player_stamina_recovery_operations LIMIT 0;
            SELECT user_id, operation_id, request_fingerprint,
                   is_legacy_operation, replay_until, rule_revision,
                   unit_id, item_lines, credited_exp, response_json
            FROM player_unit_exp_item_operations LIMIT 0;
            SELECT user_id, operation_id, request_fingerprint,
                   is_legacy_operation, replay_until, rule_revision,
                   rule_snapshot_json, rule_fingerprint, material_debit_json,
                   unit_id, before_rank, after_rank, response_json
            FROM player_unit_rank_up_operations LIMIT 0;
            SELECT user_id, operation_id, request_fingerprint,
                   is_legacy_operation, replay_until, rule_revision,
                   rule_snapshot_json, rule_fingerprint, unit_id,
                   before_promotion_level, after_promotion_level, response_json
            FROM player_unit_promotion_operations LIMIT 0;
            SELECT user_id, operation_id, request_fingerprint,
                   is_legacy_operation, replay_until, rule_revision,
                   rule_snapshot_json, rule_fingerprint, unit_id,
                   learning_type, skill_slot, skill_id, before_level,
                   after_level, use_skill_pt, entry_count, response_json
            FROM player_unit_skill_level_up_operations LIMIT 0;
            SELECT user_id, auth_id, request_revision, status, position,
                   request_id, duration_seconds, source_ticket_id,
                   source_drop_ordinal, drawing_item_id
            FROM player_expeditions LIMIT 0;
            SELECT operation_id, user_id, client_operation_id, request_fingerprint,
                   stage_id, deck_id, skip_num, rule_revision,
                   content_release_revision_id, growth_revision,
                   skip_ticket_item_id, stamina_cost_each, response_json,
                   created_at, completed_at
            FROM ordinary_battle_skip_operations LIMIT 0;
            SELECT operation_id, run_index, ticket_id
            FROM ordinary_battle_skip_runs LIMIT 0;
            """;
        await using var command = new NpgsqlCommand(readinessSql, connection);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<PersistentBattleTicketStartResult> StartAsync(
        long userId,
        string sessionId,
        int stageId,
        IReadOnlyList<BattleDeckPositionSnapshot> deck,
        string requestFingerprint,
        DateTimeOffset startedAtUtc,
        CancellationToken cancellationToken,
        bool allowSameSessionRepeat = false,
        int? staminaCost = null,
        Guid? contentReleaseRevisionId = null,
        string? growthRevision = null,
        PlayerRecord? playerSnapshot = null,
        BattleStageCombatSnapshot? combatSnapshot = null,
        Func<OrdinaryBattleDropSnapshot>? dropSnapshotFactory = null,
        bool importLegacyTicketWithoutDropSnapshot = false,
        EventBattleCombatSnapshot? eventCombatSnapshot = null,
        Func<IReadOnlyList<BattleDeckPositionSnapshot>, OrdinaryBattleDropSnapshot>? frozenDeckDropSnapshotFactory = null)
    {
        if (!BattleSettlementStagePolicy.IsSupported(stageId, mainlineStageLedger))
        {
            throw new ArgumentOutOfRangeException(nameof(stageId));
        }

        var guests = deck.Where(position => position.Mercenary is not null).ToArray();
        if (guests.Length > 1 || guests.Any(position =>
                position.Mercenary!.OwnerUserId <= 0 || position.Mercenary.OwnerUserId == userId))
        {
            return new PersistentBattleTicketStartResult(
                PersistentBattleTicketStartStatus.UnitStateUnavailable, null);
        }

        var sessionFingerprint = Fingerprint(sessionId);
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        if (guests.Length == 1)
        {
            // Before stamina, progress or any row lock: opposite-direction borrowing must use
            // the same global player-lock order as support/asset mutations.
            await PostgresMercenaryBorrowSnapshotLoader.AcquirePlayerLocksAsync(
                connection, transaction, userId, guests[0].Mercenary!.OwnerUserId, cancellationToken);
        }
        else
        {
            await PostgresPlayerAssetLock.AcquireAsync(connection, transaction, userId, cancellationToken);
        }
        var stamina = await LockStaminaAsync(connection, transaction, userId, cancellationToken);
        stamina = await ReleaseExpiredReservationsAsync(
            connection,
            transaction,
            userId,
            startedAtUtc,
            stamina,
            cancellationToken);
        stamina = await ReleaseOtherSessionReservationsAsync(
            connection,
            transaction,
            userId,
            sessionFingerprint,
            startedAtUtc,
            stamina,
            cancellationToken);

        // The stamina row lock above serializes this user with finish/start
        // transactions even when the uncleared stage has no progress row yet.
        var progress = await GetStageProgressForUpdateAsync(
            connection,
            transaction,
            userId,
            stageId,
            cancellationToken);

        var existing = await GetLatestSessionTicketAsync(
            connection,
            transaction,
            userId,
            sessionFingerprint,
            lockForUpdate: true,
            cancellationToken);
        if (existing is { IsExpired: false, IsCompleted: false })
        {
            await transaction.CommitAsync(cancellationToken);
            return new PersistentBattleTicketStartResult(
                string.Equals(existing.RequestFingerprint, requestFingerprint, StringComparison.Ordinal)
                    ? PersistentBattleTicketStartStatus.Replayed
                    : PersistentBattleTicketStartStatus.AlreadyActive,
                existing.TicketId);
        }

        if (existing?.IsCompleted == true && !allowSameSessionRepeat)
        {
            await transaction.CommitAsync(cancellationToken);
            return new PersistentBattleTicketStartResult(
                PersistentBattleTicketStartStatus.AlreadyCompleted,
                existing.TicketId);
        }

        if (growthRevision is not null)
        {
            if (battleGrowthCatalog is null ||
                !string.Equals(
                    growthRevision,
                    BattleGrowthCatalog.RevisionId,
                    StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    "A battle start requested an unsupported growth revision.");
            }

            var playerGrowth = await LockPlayerGrowthAsync(
                connection,
                transaction,
                userId,
                cancellationToken);
            if (!battleGrowthCatalog.TryGetPlayerRank(
                    playerGrowth.Rank,
                    out var growthRank) ||
                growthRank is null)
            {
                throw new InvalidOperationException(
                    "The player's persisted rank is outside the official growth curve.");
            }

            if (stamina.ReservedStamina != 0)
            {
                throw new InvalidOperationException(
                    "A new growth-enabled ticket cannot inherit a stale stamina reservation.");
            }

            // Rank growth updates the natural recovery cap. Manually restored
            // stamina above that cap remains available until the player spends it.
            stamina = stamina with
            {
                MaxStamina = growthRank.MaxStamina
            };
            await UpdateStaminaStateAsync(
                connection,
                transaction,
                userId,
                stamina,
                cancellationToken);
        }

        // Completed tickets stay in the append-only history, but a fresh
        // battle_start in the same authenticated session begins a new attempt.
        // The client protocol carries no server ticket ID; therefore the most
        // recent start is the only finish target once this row is inserted.
        var effectiveStaminaCost = BattleSettlementStagePolicy.ResolveStaminaCost(
            stageId,
            progress?.IsCleared == true,
            staminaCost,
            recoveredEventCatalog,
            mainlineStageLedger);
        var frozenDeck = await FreezeBattleStartDeckAsync(
            connection,
            transaction,
            userId,
            stageId,
            deck,
            cancellationToken);
        if (frozenDeck is null || unitCatalog is not null && !UnitRankEquipmentSlotPolicy.Validate(unitCatalog, frozenDeck))
        {
            await transaction.CommitAsync(cancellationToken);
            return new PersistentBattleTicketStartResult(
                PersistentBattleTicketStartStatus.UnitStateUnavailable,
                null);
        }

        effectiveStaminaCost = BattleStartMechanismPolicy.StaminaCost(
            effectiveStaminaCost, frozenDeck.Select(position => position.UnitId));
        if (stamina.AvailableStamina < effectiveStaminaCost)
        {
            await transaction.CommitAsync(cancellationToken);
            return new PersistentBattleTicketStartResult(
                PersistentBattleTicketStartStatus.InsufficientStamina,
                null);
        }

        // Guest gear was reloaded from its owner under both player locks. It must never be
        // checked against the borrower's inventory, even when auth IDs happen to overlap.
        var ownedFrozenDeck = frozenDeck.Where(position => position.Mercenary is null).ToArray();
        if (!await LockAndValidateEquipmentSnapshotsAsync(
                connection,
                transaction,
                userId,
                ownedFrozenDeck,
                cancellationToken))
        {
            var equipmentInWarehouse = await AnySnapshotEquipmentInWarehouseAsync(
                connection,
                transaction,
                userId,
                ownedFrozenDeck,
                cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return new PersistentBattleTicketStartResult(
                equipmentInWarehouse
                    ? PersistentBattleTicketStartStatus.EquipmentInWarehouse
                    : PersistentBattleTicketStartStatus.EquipmentUnavailable,
                null);
        }

        var ticketId = Guid.NewGuid();
        var eventPointRule = recoveredEventPointCatalog?.TryGetStage(stageId, out var recoveredRule) == true
            ? recoveredRule
            : null;
        var isEventStage = BattleSettlementStagePolicy.IsEventStage(stageId);
        if (isEventStage && eventPointRule is null)
        {
            throw new InvalidOperationException(
                "A recovered event stage cannot start without its exact settlement rule.");
        }
        if (eventPointRule is not null && eventCombatSnapshot is not null)
        {
            var pointBreakdown = EventPointBonusPolicy.CalculateBreakdown(
                eventPointRule,
                frozenDeck,
                activityProfiles,
                eventCombatSnapshot.ActivityStartsAtUtc);
            eventCombatSnapshot = eventCombatSnapshot with
            {
                BaseEventPoint = pointBreakdown.BaseReward,
                BonusEventPoint = pointBreakdown.BonusReward
            };
        }
        var rewardSnapshot = BattleSettlementStagePolicy.ResolveRewardSnapshot(
            stageId,
            recoveredEventPointCatalog,
            mainlineStageLedger);
        combatSnapshot ??= BattleStageCombatSnapshotPolicy.ResolveMainline(
            stageId,
            mainlineStageLedger);
        if (combatSnapshot is not null &&
            !BattleStageCombatSnapshotPolicy.IsComplete(combatSnapshot, stageId))
        {
            throw new InvalidOperationException(
                "A battle start supplied an incomplete combat snapshot.");
        }

        if (contentReleaseRevisionId is not null &&
            MainlineReleaseCatalog.IsManagedStage(stageId) &&
            combatSnapshot is null)
        {
            throw new InvalidOperationException(
                "A published mainline battle cannot start without its combat snapshot.");
        }

        if (isEventStage &&
            !EventBattleCombatSnapshotPolicy.IsComplete(eventCombatSnapshot, stageId))
        {
            throw new InvalidOperationException(
                "A recovered event battle cannot start without its combat snapshot.");
        }

        if (!isEventStage &&
            eventCombatSnapshot is not null)
        {
            throw new InvalidOperationException(
                "Only a recovered event battle may carry an event combat snapshot.");
        }

        var isPublishedMainline = contentReleaseRevisionId is not null &&
            MainlineReleaseCatalog.IsManagedStage(stageId);
        // The ordinary-drop Master mirrors the published mainline scope, but a stage
        // published ahead of its drop rows still grants no items and legitimately
        // starts without a drop snapshot.
        var carriesOrdinaryDrops = isPublishedMainline &&
            ordinaryMainlineDropCatalog is not null &&
            ordinaryMainlineDropCatalog.TryGetStage(stageId, out _);
        var carriesEventDrops = isEventStage &&
            eventDropCatalog is not null &&
            eventDropCatalog.TryGetStage(stageId, out _);
        if (importLegacyTicketWithoutDropSnapshot &&
            (!isPublishedMainline || dropSnapshotFactory is not null))
        {
            throw new InvalidOperationException(
                "Only an imported published-mainline fixture may omit its drop snapshot.");
        }

        if ((carriesOrdinaryDrops || carriesEventDrops) &&
            dropSnapshotFactory is null &&
            frozenDeckDropSnapshotFactory is null &&
            !importLegacyTicketWithoutDropSnapshot)
        {
            throw new InvalidOperationException(
                "A battle with an approved drop table cannot start without its drop snapshot.");
        }

        var dropSnapshot = frozenDeckDropSnapshotFactory?.Invoke(frozenDeck) ?? dropSnapshotFactory?.Invoke();
        if (dropSnapshot is not null && !(isEventStage
                ? eventDropCatalog is not null &&
                  EventBattleDropSnapshotPolicy.IsComplete(
                      dropSnapshot,
                      stageId,
                      eventDropCatalog)
                : MainlineReleaseCatalog.IsManagedStage(stageId) &&
                  ordinaryMainlineDropCatalog is not null &&
                  OrdinaryBattleDropSnapshotPolicy.IsComplete(
                      dropSnapshot,
                      stageId,
                      ordinaryMainlineDropCatalog)))
        {
            throw new InvalidOperationException(
                "A battle start supplied an incomplete drop snapshot.");
        }

        var effectiveStartedAtUtc = existing is null ||
            startedAtUtc > existing.StartedAtUtc.AddMilliseconds(1)
            ? startedAtUtc
            : existing.StartedAtUtc.AddMilliseconds(1);
        const string insertSql =
            """
            INSERT INTO battle_tickets
                (ticket_id, user_id, session_fingerprint, stage_id, deck_json,
                 request_fingerprint, started_at, stamina_cost,
                 event_group_id, event_point_delta, reward_user_exp,
                 first_clear_reward_user_exp, reward_unit_exp, reward_skill_point,
                 content_release_revision_id, growth_revision, combat_snapshot_json,
                 event_combat_snapshot_json, drop_revision, drop_snapshot_json, state)
            VALUES
                (@ticket_id, @user_id, @session_fingerprint, @stage_id, @deck_json::jsonb,
                 @request_fingerprint, @started_at, @stamina_cost,
                 @event_group_id, @event_point_delta, @reward_user_exp,
                 @first_clear_reward_user_exp, @reward_unit_exp, @reward_skill_point,
                 @content_release_revision_id, @growth_revision, @combat_snapshot_json::jsonb,
                 @event_combat_snapshot_json::jsonb,
                 @drop_revision, @drop_snapshot_json::jsonb, 'active');
            """;
        await using (var insert = new NpgsqlCommand(insertSql, connection, transaction))
        {
            insert.Parameters.AddWithValue("ticket_id", ticketId);
            insert.Parameters.AddWithValue("user_id", userId);
            insert.Parameters.AddWithValue("session_fingerprint", sessionFingerprint);
            insert.Parameters.AddWithValue("stage_id", stageId);
            insert.Parameters.AddWithValue("deck_json", JsonSerializer.Serialize(frozenDeck));
            insert.Parameters.AddWithValue("request_fingerprint", requestFingerprint);
            insert.Parameters.AddWithValue("started_at", effectiveStartedAtUtc);
            insert.Parameters.AddWithValue("stamina_cost", effectiveStaminaCost);
            insert.Parameters.Add("event_group_id", NpgsqlTypes.NpgsqlDbType.Integer).Value =
                eventPointRule is null ? DBNull.Value : LaunchEventMissionCatalog.ResolveMissionFamily(eventPointRule.EventGroupId);
            insert.Parameters.AddWithValue(
                "event_point_delta",
                EventPointBonusPolicy.Calculate(eventPointRule, frozenDeck, activityProfiles,
                    eventCombatSnapshot?.ActivityStartsAtUtc, eventCombatSnapshot?.ActivityEndsAtUtc, startedAtUtc));
            insert.Parameters.AddWithValue("reward_user_exp", rewardSnapshot?.UserExperience ?? 0);
            insert.Parameters.AddWithValue(
                "first_clear_reward_user_exp",
                rewardSnapshot?.FirstClearUserExperience ?? 0);
            insert.Parameters.AddWithValue("reward_unit_exp", rewardSnapshot?.UnitExperience ?? 0);
            insert.Parameters.AddWithValue("reward_skill_point", rewardSnapshot?.SkillPoints ?? 0);
            insert.Parameters.Add("content_release_revision_id", NpgsqlTypes.NpgsqlDbType.Uuid).Value =
                contentReleaseRevisionId is null ? DBNull.Value : contentReleaseRevisionId.Value;
            insert.Parameters.Add("growth_revision", NpgsqlTypes.NpgsqlDbType.Text).Value =
                growthRevision is null ? DBNull.Value : growthRevision;
            insert.Parameters.Add("combat_snapshot_json", NpgsqlTypes.NpgsqlDbType.Text).Value =
                combatSnapshot is null
                    ? DBNull.Value
                    : JsonSerializer.Serialize(combatSnapshot, CombatSnapshotJsonOptions);
            insert.Parameters.Add("event_combat_snapshot_json", NpgsqlTypes.NpgsqlDbType.Text).Value =
                eventCombatSnapshot is null
                    ? DBNull.Value
                    : JsonSerializer.Serialize(
                        eventCombatSnapshot,
                        EventCombatSnapshotJsonOptions);
            insert.Parameters.Add("drop_revision", NpgsqlTypes.NpgsqlDbType.Text).Value =
                dropSnapshot is null ? DBNull.Value : dropSnapshot.RuleRevision;
            insert.Parameters.Add("drop_snapshot_json", NpgsqlTypes.NpgsqlDbType.Text).Value =
                dropSnapshot is null
                    ? DBNull.Value
                    : JsonSerializer.Serialize(dropSnapshot, DropSnapshotJsonOptions);
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }

        await UpdateStaminaAsync(
            connection,
            transaction,
            userId,
            stamina.CurrentStamina,
            stamina.ReservedStamina + effectiveStaminaCost,
            cancellationToken);
        if (guests.Length == 1)
        {
            await PostgresMercenaryRewards.RecordStartAsync(connection, transaction, ticketId, userId,
                guests[0].Mercenary!, effectiveStartedAtUtc, cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
        return new PersistentBattleTicketStartResult(PersistentBattleTicketStartStatus.Created, ticketId);
    }

    public async Task<BattleTicketSnapshot?> GetTicketAsync(
        long userId,
        string sessionId,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var stamina = await LockStaminaAsync(connection, transaction, userId, cancellationToken);
        await ReleaseExpiredReservationsAsync(
            connection,
            transaction,
            userId,
            nowUtc,
            stamina,
            cancellationToken);
        var ticket = await GetLatestSessionTicketAsync(
            connection,
            transaction,
            userId,
            Fingerprint(sessionId),
            lockForUpdate: false,
            cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return ticket?.IsExpired == true ? null : ticket;
    }

    public async Task<PersistentBattleFinishResult> FinishAsync(
        long userId,
        string sessionId,
        Guid ticketId,
        string requestFingerprint,
        int missionMask,
        DateTimeOffset finishedAtUtc,
        Func<BattleSettlementOutcome, string> responseFactory,
        CancellationToken cancellationToken,
        PlayerRecord? playerSnapshot = null,
        IReadOnlyCollection<int>? skippedStageIds = null)
    {
        ArgumentNullException.ThrowIfNull(responseFactory);
        if ((missionMask & ~7) != 0 || (missionMask & 1) == 0)
        {
            throw new ArgumentOutOfRangeException(nameof(missionMask));
        }

        var sessionFingerprint = Fingerprint(sessionId);
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await PostgresPlayerAssetLock.AcquireAsync(
            connection,
            transaction,
            userId,
            cancellationToken);
        var stamina = await LockStaminaAsync(connection, transaction, userId, cancellationToken);
        var staminaBeforeRelease = stamina;
        stamina = await ReleaseExpiredReservationsAsync(
            connection,
            transaction,
            userId,
            finishedAtUtc,
            stamina,
            cancellationToken);
        var ticket = await GetLatestSessionTicketAsync(
            connection,
            transaction,
            userId,
            sessionFingerprint,
            lockForUpdate: true,
            cancellationToken);
        if (ticket is null || ticket.IsExpired)
        {
            await transaction.CommitAsync(cancellationToken);
            return new PersistentBattleFinishResult(PersistentBattleFinishStatus.Missing, null, null);
        }

        if (ticket.TicketId != ticketId)
        {
            await transaction.CommitAsync(cancellationToken);
            return new PersistentBattleFinishResult(PersistentBattleFinishStatus.Superseded, null, null);
        }

        if (ticket.IsCompleted)
        {
            var isReplay = !BattleResponseRetentionPolicy.IsExpiredResponse(ticket.StoredResponseJson) &&
                string.Equals(
                ticket.CompletedRequestFingerprint,
                requestFingerprint,
                StringComparison.Ordinal);
            await transaction.CommitAsync(cancellationToken);
            return new PersistentBattleFinishResult(
                isReplay ? PersistentBattleFinishStatus.Replayed : PersistentBattleFinishStatus.AlreadyCompleted,
                isReplay ? ticket.StoredResponseJson : null,
                null);
        }

        if (stamina.CurrentStamina < ticket.StaminaCost || stamina.ReservedStamina < ticket.StaminaCost)
        {
            // Carry the observed numbers: a bare message cannot distinguish a drained balance
            // from a reservation that was released out from under an otherwise valid ticket.
            throw new InvalidOperationException(
                "The active battle ticket has no valid stamina reservation. " +
                $"current={stamina.CurrentStamina} reserved={stamina.ReservedStamina} " +
                $"reservedBeforeRelease={staminaBeforeRelease.ReservedStamina} " +
                $"cost={ticket.StaminaCost} ticket={ticket.TicketId} " +
                $"ticketStarted={ticket.StartedAtUtc:O} finishedAt={finishedAtUtc:O} " +
                $"expired={ticket.IsExpired} completed={ticket.IsCompleted}");
        }

        var before = stamina;
        var beforeAssets = await playerAssets.ReadInTransactionAsync(
            connection,
            transaction,
            userId,
            lockForUpdate: true,
            cancellationToken);
        var authoritativeUnitSkills = await ReadUnitSkillsAsync(
            connection,
            transaction,
            userId,
            lockForUpdate: true,
            cancellationToken);
        var requestedSkippedStageIds = MainlineChapterBatchClearPolicy.ResolveStageIds(
            ticket.StageId, skippedStageIds, mainlineStageLedger, missionMask);

        var settlementStageIds = requestedSkippedStageIds
            .Append(ticket.StageId)
            .Distinct()
            .OrderBy(stageId => stageId)
            .ToArray();

        var lockedProgress = new Dictionary<int, BattleStageProgressState?>();
        foreach (var stageId in settlementStageIds)
        {
            lockedProgress[stageId] = await GetStageProgressForUpdateAsync(
                connection,
                transaction,
                userId,
                stageId,
                cancellationToken);
        }

        var previousProgress = lockedProgress[ticket.StageId];
        var persistedMissionMask = BattleSettlementStagePolicy.GetPersistedMissionMask(
            ticket.StageId,
            missionMask,
            ticket.CombatSnapshot);
        var isFirstClear = previousProgress is null || !previousProgress.IsCleared;
        var previousMissionMask = previousProgress?.MissionMask ?? 0;
        var cumulativeMissionMask = previousMissionMask | persistedMissionMask;
        var newlyCompletedMask = persistedMissionMask & ~previousMissionMask;
        var allMissionsNewlyCompleted =
            previousMissionMask != 7 && cumulativeMissionMask == 7;
        var linkedRewardEntries = requestedSkippedStageIds.SelectMany(stageId =>
            MainlineChapterBatchClearPolicy.BuildRewardEntries(
                ticket.TicketId, userId, stageId, lockedProgress[stageId]?.MissionMask ?? 0,
                persistedMissionMask, finishedAtUtc, mainlineStageLedger)).ToArray();
        var linkedFirstClearExperience = linkedRewardEntries
            .Where(entry => entry.SourceKind == "first_clear").Sum(entry => entry.Amount);
        var growthReward = MainlineChapterBatchClearPolicy.IncludeFirstClearExperience(
            ticket.RewardSnapshot, isFirstClear, linkedFirstClearExperience);
        BattleGrowthSettlement? growth = null;
        if (ticket.GrowthRevision is not null)
        {
            if (battleGrowthCatalog is null || playerSnapshot is null)
            {
                throw new InvalidOperationException(
                    "A growth-enabled battle finish requires the approved catalog and player snapshot.");
            }

            var persistedPlayerGrowth = await LockPlayerGrowthAsync(
                connection,
                transaction,
                userId,
                cancellationToken);
            var recipientUnitIds = BattleUnitStateSnapshotPolicy.GetOwnedGrowthRecipientIds(ticket.Deck);
            var persistedUnits = await LockGrowthUnitsAsync(
                connection,
                transaction,
                userId,
                recipientUnitIds,
                cancellationToken);
            var authoritativePlayer = playerSnapshot with
            {
                UserRank = persistedPlayerGrowth.Rank,
                UserExp = persistedPlayerGrowth.Exp,
                Units = persistedUnits
            };
            growth = BattleGrowthPolicy.Apply(
                authoritativePlayer,
                recipientUnitIds,
                growthReward,
                isFirstClear || linkedFirstClearExperience > 0,
                ticket.GrowthRevision,
                battleGrowthCatalog,
                ticket.Deck.Select(position => position.UnitId), ticket.Deck, unitCatalog: unitCatalog);
            if (growth is null || growth.BeforePlayer.MaxStamina != before.MaxStamina)
            {
                throw new InvalidOperationException(
                    "The growth-enabled ticket stamina does not match the frozen player rank.");
            }
        }

        var after = new BattleStaminaState(
            growth?.AfterPlayer.MaxStamina ?? stamina.MaxStamina,
            stamina.CurrentStamina - ticket.StaminaCost,
            stamina.ReservedStamina - ticket.StaminaCost);
        var rewardEntries = ticket.RewardSnapshot is not null
            ? BuildRewardLedgerEntries(
                ticket,
                isFirstClear,
                newlyCompletedMask,
                allMissionsNewlyCompleted,
                finishedAtUtc)
            : Array.Empty<BattleRewardLedgerEntry>();
        rewardEntries = rewardEntries.Concat(linkedRewardEntries).ToArray();
        var rewardAssets = rewardEntries
            .Where(entry => PlayerAssetPolicy.IsAssetized(entry, mainlineStageLedger, ticket.EventCombatSnapshot))
            .Select(entry => PlayerAssetPolicy.ToAssetLedgerEntry(entry, mainlineStageLedger, ticket.EventCombatSnapshot))
            .ToArray();
        var dropAssets = PlayerAssetPolicy.ToOrdinaryBattleDropLedgerEntries(
            ticket.TicketId,
            userId,
            ticket.DropSnapshot,
            finishedAtUtc);
        var grantedAssets = BattleStartMechanismPolicy.AddCoinBonus(rewardAssets.Concat(dropAssets).ToArray(), ticket.Deck, unitCatalog);
        var afterAssets = PlayerAssetPolicy.Apply(beforeAssets, grantedAssets);
        BattleEventPointSettlement? eventPointSettlement = null;
        if (ticket.EventGroupId is int eventGroupId && ticket.EventPointDelta > 0)
        {
            var beforeEvent = await GetEventProgressForUpdateAsync(
                    connection,
                    transaction,
                    userId,
                    eventGroupId,
                    cancellationToken)
                ?? new PlayerEventProgressState(eventGroupId, 0, 0);
            var afterEvent = beforeEvent with
            {
                EventPoint = checked(beforeEvent.EventPoint + ticket.EventPointDelta),
                TotalEventPoint = checked(beforeEvent.TotalEventPoint + ticket.EventPointDelta)
            };
            var pointBreakdown = EventPointBonusPolicy.ResolveBreakdown(
                recoveredEventPointCatalog?.TryGetStage(ticket.StageId, out var rule) == true
                    ? rule
                    : null,
                ticket.EventCombatSnapshot,
                ticket.EventPointDelta);
            eventPointSettlement = new BattleEventPointSettlement(
                eventGroupId,
                ticket.EventPointDelta,
                beforeEvent,
                afterEvent)
            {
                BaseReward = pointBreakdown.BaseReward,
                BonusReward = pointBreakdown.BonusReward
            };
        }
        foreach (var stageId in settlementStageIds)
        {
            if (stageId == ticket.StageId)
            {
                await UpsertStageProgressAsync(
                    connection,
                    transaction,
                    userId,
                    stageId,
                    persistedMissionMask,
                    finishedAtUtc,
                    cancellationToken);
            }
            else
            {
                await UpsertBatchClearedStageProgressAsync(
                    connection,
                    transaction,
                    userId,
                    stageId,
                    persistedMissionMask,
                    finishedAtUtc,
                    cancellationToken);
            }
        }
        await UpdateStaminaStateAsync(
            connection,
            transaction,
            userId,
            after,
            cancellationToken);
        if (growth is not null)
        {
            await PersistGrowthAsync(
                connection,
                transaction,
                ticket,
                growth,
                finishedAtUtc,
                cancellationToken);
        }
        await InsertRewardLedgerAsync(
            connection,
            transaction,
            rewardEntries,
            cancellationToken);
        await playerAssets.InsertLedgerEntriesInTransactionAsync(
            connection,
            transaction,
            grantedAssets,
            ignoreDuplicates: false,
            cancellationToken);
        await InsertDroppedExpeditionRequestsAsync(
            connection,
            transaction,
            ticket,
            finishedAtUtc,
            cancellationToken);
        if (eventPointSettlement is not null)
        {
            await UpsertEventProgressAsync(
                connection,
                transaction,
                userId,
                eventPointSettlement.After,
                finishedAtUtc,
                cancellationToken);
            await InsertEventPointLedgerAsync(
                connection,
                transaction,
                ticket,
                eventPointSettlement,
                finishedAtUtc,
                cancellationToken);
        }

        var outcome = new BattleSettlementOutcome(
            isFirstClear,
            before,
            after,
            cumulativeMissionMask,
            beforeAssets,
            afterAssets,
            grantedAssets,
            eventPointSettlement,
            growth,
            authoritativeUnitSkills)
        {
            SkippedStages = requestedSkippedStageIds.Select(stageId => new BattleSkippedStageSettlement(
                stageId, persistedMissionMask | (lockedProgress[stageId]?.MissionMask ?? 0))).ToArray()
        };
        var responseJson = responseFactory(outcome);
        if (string.IsNullOrWhiteSpace(responseJson))
        {
            throw new InvalidOperationException("Battle settlement responses must be stored as non-empty JSON.");
        }

        const string completeSql =
            """
            UPDATE battle_tickets
            SET state = 'completed',
                completed_request_fingerprint = @request_fingerprint,
                completed_response_json = @response_json,
                completed_at = @completed_at
            WHERE ticket_id = @ticket_id AND state = 'active';
            """;
        await using (var complete = new NpgsqlCommand(completeSql, connection, transaction))
        {
            complete.Parameters.AddWithValue("request_fingerprint", requestFingerprint);
            complete.Parameters.AddWithValue("response_json", responseJson);
            complete.Parameters.AddWithValue("completed_at", finishedAtUtc);
            complete.Parameters.AddWithValue("ticket_id", ticket.TicketId);
            if (await complete.ExecuteNonQueryAsync(cancellationToken) != 1)
            {
                throw new InvalidOperationException("Battle ticket completion lost its active reservation.");
            }
        }

        await PostgresMercenaryRewards.MarkSettledAsync(
            connection, transaction, ticket.TicketId, userId, finishedAtUtc, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new PersistentBattleFinishResult(
            PersistentBattleFinishStatus.Completed,
            responseJson,
            outcome);
    }

    public async Task<PersistentBattleFinishResult> FinishDefeatAsync(
        long userId,
        string sessionId,
        Guid ticketId,
        string requestFingerprint,
        DateTimeOffset finishedAtUtc,
        Func<BattleSettlementOutcome, string> responseFactory,
        CancellationToken cancellationToken,
        PlayerRecord? playerSnapshot = null)
    {
        ArgumentNullException.ThrowIfNull(responseFactory);

        var sessionFingerprint = Fingerprint(sessionId);
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await PostgresPlayerAssetLock.AcquireAsync(
            connection,
            transaction,
            userId,
            cancellationToken);
        var stamina = await LockStaminaAsync(connection, transaction, userId, cancellationToken);
        var staminaBeforeRelease = stamina;
        stamina = await ReleaseExpiredReservationsAsync(
            connection,
            transaction,
            userId,
            finishedAtUtc,
            stamina,
            cancellationToken);
        var ticket = await GetLatestSessionTicketAsync(
            connection,
            transaction,
            userId,
            sessionFingerprint,
            lockForUpdate: true,
            cancellationToken);
        if (ticket is null || ticket.IsExpired)
        {
            await transaction.CommitAsync(cancellationToken);
            return new PersistentBattleFinishResult(PersistentBattleFinishStatus.Missing, null, null);
        }

        if (ticket.TicketId != ticketId)
        {
            await transaction.CommitAsync(cancellationToken);
            return new PersistentBattleFinishResult(PersistentBattleFinishStatus.Superseded, null, null);
        }

        if (ticket.IsCompleted)
        {
            var isReplay = !BattleResponseRetentionPolicy.IsExpiredResponse(ticket.StoredResponseJson) &&
                string.Equals(
                ticket.CompletedRequestFingerprint,
                requestFingerprint,
                StringComparison.Ordinal);
            await transaction.CommitAsync(cancellationToken);
            return new PersistentBattleFinishResult(
                isReplay ? PersistentBattleFinishStatus.Replayed : PersistentBattleFinishStatus.AlreadyCompleted,
                isReplay ? ticket.StoredResponseJson : null,
                null);
        }

        if (stamina.CurrentStamina < ticket.StaminaCost || stamina.ReservedStamina < ticket.StaminaCost)
        {
            throw new InvalidOperationException(
                "The active battle ticket has no valid stamina reservation. " +
                $"current={stamina.CurrentStamina} reserved={stamina.ReservedStamina} " +
                $"reservedBeforeRelease={staminaBeforeRelease.ReservedStamina} " +
                $"cost={ticket.StaminaCost} ticket={ticket.TicketId} " +
                $"ticketStarted={ticket.StartedAtUtc:O} finishedAt={finishedAtUtc:O} " +
                $"expired={ticket.IsExpired} completed={ticket.IsCompleted}");
        }

        var beforeAssets = await playerAssets.ReadInTransactionAsync(
            connection,
            transaction,
            userId,
            lockForUpdate: true,
            cancellationToken);
        var authoritativeUnitSkills = await ReadUnitSkillsAsync(
            connection,
            transaction,
            userId,
            lockForUpdate: true,
            cancellationToken);
        var previousProgress = await GetStageProgressForUpdateAsync(
            connection,
            transaction,
            userId,
            ticket.StageId,
            cancellationToken);
        var after = stamina with
        {
            ReservedStamina = stamina.ReservedStamina - ticket.StaminaCost
        };
        var outcome = new BattleSettlementOutcome(
            false,
            stamina,
            after,
            previousProgress?.MissionMask ?? 0,
            beforeAssets,
            beforeAssets,
            Array.Empty<PlayerAssetLedgerEntry>(),
            null,
            null,
            authoritativeUnitSkills);
        var responseJson = responseFactory(outcome);
        if (string.IsNullOrWhiteSpace(responseJson))
        {
            throw new InvalidOperationException("Battle settlement responses must be stored as non-empty JSON.");
        }

        await UpdateStaminaAsync(
            connection,
            transaction,
            userId,
            after.CurrentStamina,
            after.ReservedStamina,
            cancellationToken,
            preserveRecoveryAnchor: true);

        const string defeatSql =
            """
            UPDATE battle_tickets
            SET state = 'defeated',
                completed_request_fingerprint = @request_fingerprint,
                completed_response_json = @response_json,
                completed_at = @completed_at
            WHERE ticket_id = @ticket_id AND state = 'active';
            """;
        await using (var defeat = new NpgsqlCommand(defeatSql, connection, transaction))
        {
            defeat.Parameters.AddWithValue("request_fingerprint", requestFingerprint);
            defeat.Parameters.AddWithValue("response_json", responseJson);
            defeat.Parameters.AddWithValue("completed_at", finishedAtUtc);
            defeat.Parameters.AddWithValue("ticket_id", ticket.TicketId);
            if (await defeat.ExecuteNonQueryAsync(cancellationToken) != 1)
            {
                throw new InvalidOperationException("Battle ticket defeat lost its active reservation.");
            }
        }

        await transaction.CommitAsync(cancellationToken);
        return new PersistentBattleFinishResult(
            PersistentBattleFinishStatus.Completed,
            responseJson,
            outcome);
    }

    public async Task<IReadOnlySet<int>> ListClearedStageIdsAsync(
        long userId,
        CancellationToken cancellationToken)
    {
        const string sql =
            """
            SELECT stage_id
            FROM player_stage_progress
            WHERE user_id = @user_id AND is_cleared;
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

    public async Task<BattleStageProgressState?> GetStageProgressAsync(
        long userId,
        int stageId,
        CancellationToken cancellationToken)
    {
        const string sql =
            """
            SELECT stage_id, clear_count, mission_mask
            FROM player_stage_progress
            WHERE user_id = @user_id AND stage_id = @stage_id;
            """;
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("user_id", userId);
        command.Parameters.AddWithValue("stage_id", stageId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? new BattleStageProgressState(
                reader.GetInt32(0),
                reader.GetInt32(1),
                reader.GetInt32(2))
            : null;
    }

    public async Task<IReadOnlyDictionary<int, BattleStageProgressState>> GetStageProgressAsync(
        long userId,
        IReadOnlyCollection<int> stageIds,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (stageIds.Count == 0)
        {
            return new Dictionary<int, BattleStageProgressState>();
        }

        const string sql =
            """
            SELECT stage_id, clear_count, mission_mask
            FROM player_stage_progress
            WHERE user_id = @user_id AND stage_id = ANY(@stage_ids);
            """;
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("user_id", userId);
        command.Parameters.AddWithValue("stage_ids", stageIds.ToArray());
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var result = new Dictionary<int, BattleStageProgressState>();
        while (await reader.ReadAsync(cancellationToken))
        {
            var stageId = reader.GetInt32(0);
            result[stageId] = new BattleStageProgressState(
                stageId,
                reader.GetInt32(1),
                reader.GetInt32(2));
        }

        return result;
    }

    public async Task<BattleStaminaState> GetStaminaAsync(
        long userId,
        CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var stamina = await LockStaminaAsync(connection, transaction, userId, cancellationToken);
        stamina = await ReleaseExpiredReservationsAsync(
            connection,
            transaction,
            userId,
            DateTimeOffset.UtcNow,
            stamina,
            cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return stamina;
    }

    public async Task<PlayerEventProgressState?> GetEventProgressAsync(
        long userId,
        int eventGroupId,
        CancellationToken cancellationToken)
    {
        const string sql =
            """
            SELECT event_group_id, event_point, total_event_point
            FROM player_event_progress
            WHERE user_id = @user_id AND event_group_id = @event_group_id;
            """;
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("user_id", userId);
        command.Parameters.AddWithValue("event_group_id", eventGroupId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? new PlayerEventProgressState(
                reader.GetInt32(0),
                reader.GetInt64(1),
                reader.GetInt64(2))
            : null;
    }

    public async Task<IReadOnlyList<PlayerEventProgressState>> ListEventProgressAsync(
        long userId,
        CancellationToken cancellationToken)
    {
        const string sql =
            """
            SELECT event_group_id, event_point, total_event_point
            FROM player_event_progress
            WHERE user_id = @user_id
            ORDER BY event_group_id;
            """;
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("user_id", userId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var result = new List<PlayerEventProgressState>();
        while (await reader.ReadAsync(cancellationToken))
        {
            result.Add(new PlayerEventProgressState(
                reader.GetInt32(0),
                reader.GetInt64(1),
                reader.GetInt64(2)));
        }

        return result;
    }

    public async Task<IReadOnlyList<BattleRewardLedgerEntry>> ListRewardLedgerAsync(
        long userId,
        CancellationToken cancellationToken)
    {
        const string sql =
            """
            SELECT ticket_id, user_id, stage_id, source_kind, source_id,
                   assortment_type, asset_id, amount, created_at
            FROM battle_reward_ledger
            WHERE user_id = @user_id
            ORDER BY created_at, ledger_id;
            """;
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("user_id", userId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var entries = new List<BattleRewardLedgerEntry>();
        while (await reader.ReadAsync(cancellationToken))
        {
            entries.Add(new BattleRewardLedgerEntry(
                reader.GetGuid(0),
                reader.GetInt64(1),
                reader.GetInt32(2),
                reader.GetString(3),
                reader.GetInt64(4),
                reader.GetInt32(5),
                reader.GetInt64(6),
                reader.GetInt32(7),
                reader.GetFieldValue<DateTimeOffset>(8)));
        }

        return entries;
    }

    public Task<PlayerAssetBalances> GetAssetsAsync(
        long userId,
        CancellationToken cancellationToken) =>
        playerAssets.GetAssetsAsync(userId, cancellationToken);

    public Task<IReadOnlyList<PlayerAssetLedgerEntry>> ListAssetLedgerAsync(
        long userId,
        CancellationToken cancellationToken) =>
        playerAssets.ListLedgerAsync(userId, cancellationToken);

    public async Task<StaminaRecoveryResult> RecoverAsync(
        StaminaRecoveryCommand command,
        Func<
            BattleStaminaState,
            BattleStaminaState,
            PlayerAssetBalances,
            PlayerAssetBalances,
            string> responseFactory,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(responseFactory);
        StaminaRecoveryPolicy.Validate(command);

        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        try
        {
            await PostgresPlayerAssetLock.AcquireAsync(
                connection,
                transaction,
                command.UserId,
                cancellationToken);
            if (!await LockAuthorizedPlayerAsync(
                    connection,
                    transaction,
                    command,
                    cancellationToken))
            {
                await transaction.RollbackAsync(cancellationToken);
                return RecoveryResult(StaminaRecoveryStatus.Unauthorized);
            }

            if (command.IsLegacyOperation)
            {
                var legacyReplay = await ReadActiveLegacyStaminaRecoveryAsync(
                    connection,
                    transaction,
                    command.UserId,
                    command.RequestFingerprint,
                    command.RequestedAtUtc,
                    cancellationToken);
                if (legacyReplay is not null)
                {
                    await transaction.CommitAsync(cancellationToken);
                    return ReplayStaminaRecovery(
                        legacyReplay,
                        command.RequestFingerprint);
                }
            }

            var inserted = await InsertPendingStaminaRecoveryOperationAsync(
                connection,
                transaction,
                command,
                cancellationToken);
            if (!inserted)
            {
                var stored = await ReadStaminaRecoveryOperationAsync(
                    connection,
                    transaction,
                    command.UserId,
                    command.OperationId,
                    cancellationToken)
                    ?? throw new InvalidOperationException(
                        "The stamina recovery operation disappeared after a uniqueness conflict.");
                await transaction.CommitAsync(cancellationToken);
                return ReplayStaminaRecovery(stored, command.RequestFingerprint);
            }

            var beforeStamina = await LockStaminaAsync(
                connection,
                transaction,
                command.UserId,
                cancellationToken);
            var beforeAssets = await playerAssets.ReadInTransactionAsync(
                connection,
                transaction,
                command.UserId,
                lockForUpdate: true,
                cancellationToken);

            var plan = StaminaRecoveryPolicy.AggregatePlan(command.ItemPlan);
            if (plan.Any(use =>
                    !StaminaRecoveryPolicy.TryGetRecoveryAmount(use.ItemId, out _)))
            {
                var failure = await CompleteFailureAsync(
                    connection,
                    transaction,
                    command,
                    beforeStamina,
                    beforeAssets,
                    StaminaRecoveryStatus.Unsupported,
                    StaminaRecoveryPolicy.UnsupportedErrorCode,
                    recoveryAmount: null,
                    cancellationToken);
                await transaction.CommitAsync(cancellationToken);
                return failure;
            }

            // Every item is priced, so the nominal total is now safe to compute. It
            // is what the plan would restore with no cap, which is also what the
            // journal records as recovery_amount.
            var recoveryAmount = checked((int)StaminaRecoveryPolicy.CalculateRecoveryAmount(command));
            var preciousCoinCost =
                (long)command.PreciousCoinCount * StaminaRecoveryPolicy.PreciousCoinPrice;

            if (beforeStamina.CurrentStamina >= StaminaRecoveryPolicy.ManualRecoveryStaminaLimit)
            {
                var failure = await CompleteFailureAsync(
                    connection,
                    transaction,
                    command,
                    beforeStamina,
                    beforeAssets,
                    StaminaRecoveryStatus.StaminaFull,
                    StaminaRecoveryPolicy.StaminaFullErrorCode,
                    recoveryAmount,
                    cancellationToken);
                await transaction.CommitAsync(cancellationToken);
                return failure;
            }

            var shortItem = plan.FirstOrDefault(use =>
                (beforeAssets.Items
                    .SingleOrDefault(item => item.ItemId == use.ItemId)
                    ?.Amount ?? 0) < use.ItemCount);
            if (shortItem is not null)
            {
                var failure = await CompleteFailureAsync(
                    connection,
                    transaction,
                    command,
                    beforeStamina,
                    beforeAssets,
                    StaminaRecoveryStatus.InsufficientItem,
                    StaminaRecoveryPolicy.ItemNotOwnedErrorCode,
                    recoveryAmount,
                    cancellationToken);
                await transaction.CommitAsync(cancellationToken);
                return failure;
            }

            if (beforeAssets.FreeCoin < preciousCoinCost)
            {
                var failure = await CompleteFailureAsync(
                    connection,
                    transaction,
                    command,
                    beforeStamina,
                    beforeAssets,
                    StaminaRecoveryStatus.InsufficientPreciousCoin,
                    StaminaRecoveryPolicy.PreciousCoinShortageErrorCode,
                    recoveryAmount,
                    cancellationToken);
                await transaction.CommitAsync(cancellationToken);
                return failure;
            }

            var restored = Math.Min(
                (long)StaminaRecoveryPolicy.ManualRecoveryStaminaLimit -
                    beforeStamina.CurrentStamina,
                recoveryAmount);
            var afterStamina = beforeStamina with
            {
                CurrentStamina = checked(beforeStamina.CurrentStamina + (int)restored)
            };
            var mutations = plan
                .Select(use => new PlayerAssetMutation(
                    StaminaRecoveryPolicy.ItemAssortmentType,
                    use.ItemId,
                    -use.ItemCount))
                .ToList();
            if (preciousCoinCost > 0)
            {
                mutations.Add(new PlayerAssetMutation(
                    StaminaRecoveryPolicy.PreciousCoinAssortmentType,
                    0,
                    -preciousCoinCost));
            }

            var afterAssets = PlayerAssetPolicy.ApplyMutations(beforeAssets, mutations);
            var responseJson = responseFactory(
                beforeStamina,
                afterStamina,
                beforeAssets,
                afterAssets);
            if (string.IsNullOrWhiteSpace(responseJson))
            {
                throw new InvalidOperationException(
                    "Stamina recovery responses must be stored as non-empty JSON.");
            }

            // The original single-item route keeps its unsuffixed source key; any
            // plan that spends more than one thing needs one key per row because
            // player_asset_ledger is UNIQUE (user_id, source_key).
            var singleItemRoute = plan.Count == 1 && command.PreciousCoinCount == 0;
            var ledgerEntries = plan
                .Select(use => new PlayerAssetLedgerEntry(
                    null,
                    command.UserId,
                    singleItemRoute
                        ? StaminaRecoveryPolicy.BuildAssetSourceKey(command.OperationId)
                        : StaminaRecoveryPolicy.BuildAssetSourceKey(
                            command.OperationId,
                            $"item-{use.ItemId}"),
                    StaminaRecoveryPolicy.Operation,
                    use.ItemId,
                    StaminaRecoveryPolicy.ItemAssortmentType,
                    use.ItemId,
                    -use.ItemCount,
                    command.RequestedAtUtc))
                .ToList();
            if (preciousCoinCost > 0)
            {
                ledgerEntries.Add(new PlayerAssetLedgerEntry(
                    null,
                    command.UserId,
                    StaminaRecoveryPolicy.BuildAssetSourceKey(
                        command.OperationId,
                        "precious-coin"),
                    StaminaRecoveryPolicy.Operation,
                    0,
                    StaminaRecoveryPolicy.PreciousCoinAssortmentType,
                    0,
                    -preciousCoinCost,
                    command.RequestedAtUtc));
            }

            var ledgerInserted = await playerAssets.InsertLedgerEntriesInTransactionAsync(
                connection,
                transaction,
                ledgerEntries,
                ignoreDuplicates: false,
                cancellationToken);
            if (ledgerInserted != ledgerEntries.Count)
            {
                throw new InvalidOperationException(
                    "The stamina recovery ledger rows could not be inserted.");
            }

            await UpdateStaminaAsync(
                connection,
                transaction,
                command.UserId,
                afterStamina.CurrentStamina,
                afterStamina.ReservedStamina,
                cancellationToken);
            await CompleteStaminaRecoveryOperationAsync(
                connection,
                transaction,
                command,
                beforeStamina,
                afterStamina,
                beforeAssets,
                afterAssets,
                responseJson,
                recoveryAmount,
                (int)restored,
                cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return new StaminaRecoveryResult(
                StaminaRecoveryStatus.Completed,
                responseJson,
                beforeStamina,
                afterStamina,
                beforeAssets,
                afterAssets,
                null);
        }
        catch
        {
            await transaction.RollbackAsync(CancellationToken.None);
            throw;
        }
    }

    public async Task<IReadOnlyList<PlayerUnitSkillRecord>> GetUnitSkillsAsync(
        long userId,
        CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        return await ReadUnitSkillsAsync(
            connection,
            transaction: null,
            userId,
            lockForUpdate: false,
            cancellationToken);
    }

    public async Task<UnitSkillLevelUpResult> LevelUpAsync(
        UnitSkillLevelUpCommand command,
        Func<PlayerAssetBalances, IReadOnlyList<PlayerUnitSkillRecord>, string> responseFactory,
        CancellationToken cancellationToken) =>
        await LevelUpBatchAsync(
            UnitSkillLevelUpBatchCommand.FromSingle(command),
            responseFactory,
            cancellationToken);

    public async Task<UnitSkillLevelUpResult> LevelUpBatchAsync(
        UnitSkillLevelUpBatchCommand command,
        Func<PlayerAssetBalances, IReadOnlyList<PlayerUnitSkillRecord>, string> responseFactory,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(responseFactory);
        UnitSkillLevelUpBatchPolicy.Validate(command, skillCatalog);

        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        try
        {
            await PostgresPlayerAssetLock.AcquireAsync(
                connection,
                transaction,
                command.UserId,
                cancellationToken);
            if (!await LockAuthorizedPlayerAsync(
                    connection,
                    transaction,
                    command.UserId,
                    command.AccessToken,
                    command.SessionId,
                    command.DeviceUuid,
                    cancellationToken))
            {
                await transaction.RollbackAsync(cancellationToken);
                return UnitSkillResult(UnitSkillLevelUpStatus.Unauthorized);
            }

            var evaluatedAtUtc = clock.GetUtcNow().ToUniversalTime();
            var replay = command.IsLegacyOperation
                ? await ReadLegacyUnitSkillLevelUpOperationAsync(
                    connection,
                    transaction,
                    command.UserId,
                    command.RequestFingerprint,
                    evaluatedAtUtc,
                    cancellationToken)
                : await ReadUnitSkillLevelUpOperationAsync(
                    connection,
                    transaction,
                    command.UserId,
                    command.OperationId,
                    cancellationToken);
            if (replay is not null)
            {
                if (!string.Equals(
                        replay.RequestFingerprint,
                        command.RequestFingerprint,
                        StringComparison.Ordinal))
                {
                    await transaction.RollbackAsync(cancellationToken);
                    return UnitSkillResult(UnitSkillLevelUpStatus.Conflict);
                }

                var replayAssets = await playerAssets.ReadInTransactionAsync(
                    connection,
                    transaction,
                    command.UserId,
                    lockForUpdate: false,
                    cancellationToken);
                var replaySkills = await ReadUnitSkillsAsync(
                    connection,
                    transaction,
                    command.UserId,
                    lockForUpdate: false,
                    cancellationToken);
                await transaction.CommitAsync(cancellationToken);
                return new UnitSkillLevelUpResult(
                    UnitSkillLevelUpStatus.Replayed,
                    replay.ResponseJson,
                    replayAssets,
                    replaySkills);
            }

            if (command.IsLegacyOperation && command.Entries.Count == 1 &&
                CapturedUnitSkillLevelUpPolicies.IsExact(command.ToSingle(command.Entries[0])))
            {
                var historicalResponse = await ReadSkillTransactionResponseAsync(
                    connection,
                    transaction,
                    command.UserId,
                    command.RequestFingerprint,
                    lockForUpdate: true,
                    cancellationToken);
                if (historicalResponse is not null)
                {
                    var historicalAssets = await playerAssets.ReadInTransactionAsync(
                        connection,
                        transaction,
                        command.UserId,
                        lockForUpdate: false,
                        cancellationToken);
                    var historicalSkills = await ReadUnitSkillsAsync(
                        connection,
                        transaction,
                        command.UserId,
                        lockForUpdate: false,
                        cancellationToken);
                    await transaction.CommitAsync(cancellationToken);
                    return new UnitSkillLevelUpResult(
                        UnitSkillLevelUpStatus.Replayed,
                        historicalResponse,
                        historicalAssets,
                        historicalSkills);
                }
            }

            var beforeUnit = await LockOwnedUnitForExpItemUseAsync(
                connection,
                transaction,
                command.UserId,
                command.UnitId,
                cancellationToken);
            if (beforeUnit is null)
            {
                await transaction.RollbackAsync(cancellationToken);
                return UnitSkillResult(UnitSkillLevelUpStatus.UnitNotOwned);
            }

            var plannedSkills = new List<(
                UnitSkillLevelUpCommand Command,
                PlayerUnitSkillRecord? CurrentSkill,
                PlayerUnitSkillRecord AfterSkill)>(command.Entries.Count);
            foreach (var entry in command.Entries)
            {
                var singleCommand = command.ToSingle(entry);
                var currentSkill = await LockUnitSkillAsync(
                    connection,
                    transaction,
                    singleCommand,
                    cancellationToken);
                var applyStatus = UnitSkillLevelUpProgressionPolicy.TryApply(
                    singleCommand,
                    beforeUnit,
                    currentSkill,
                    out var afterSkill,
                    skillCatalog);
                if (applyStatus != UnitSkillLevelUpStatus.Completed)
                {
                    await transaction.RollbackAsync(cancellationToken);
                    return UnitSkillResult(applyStatus);
                }

                plannedSkills.Add((singleCommand, currentSkill, afterSkill));
            }

            var currentSkillPoints = await LockSkillPointBalanceAsync(
                connection,
                transaction,
                command.UserId,
                cancellationToken);
            if (currentSkillPoints < command.TotalSkillPoints)
            {
                await transaction.RollbackAsync(cancellationToken);
                return UnitSkillResult(UnitSkillLevelUpStatus.InsufficientSkillPoints);
            }

            await DebitSkillPointsAsync(connection, transaction, command, cancellationToken);
            foreach (var plannedSkill in plannedSkills)
            {
                await WriteUnitSkillLevelAsync(
                    connection,
                    transaction,
                    plannedSkill.Command,
                    plannedSkill.CurrentSkill,
                    plannedSkill.AfterSkill,
                    cancellationToken);
            }

            var afterAssets = await playerAssets.ReadInTransactionAsync(
                connection,
                transaction,
                command.UserId,
                lockForUpdate: false,
                cancellationToken);
            var afterSkills = await ReadUnitSkillsAsync(
                connection,
                transaction,
                command.UserId,
                lockForUpdate: false,
                cancellationToken);
            var responseJson = responseFactory(afterAssets, afterSkills);
            if (string.IsNullOrWhiteSpace(responseJson))
            {
                throw new InvalidOperationException(
                    "Unit skill level-up responses must be stored as non-empty JSON.");
            }

            var completedAtUtc = clock.GetUtcNow().ToUniversalTime();
            await InsertUnitSkillLevelUpOperationAsync(
                connection,
                transaction,
                command,
                responseJson,
                completedAtUtc,
                cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return new UnitSkillLevelUpResult(
                UnitSkillLevelUpStatus.Completed,
                responseJson,
                afterAssets,
                afterSkills);
        }
        catch
        {
            await transaction.RollbackAsync(CancellationToken.None);
            throw;
        }
    }

    private static UnitSkillLevelUpResult UnitSkillResult(UnitSkillLevelUpStatus status) =>
        new(status, null, null, null);

    public async Task<UnitExpItemUseResult> UseExpItemsAsync(
        UnitExpItemUseCommand command,
        Func<PlayerUnitRecord, PlayerAssetBalances, string> responseFactory,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(responseFactory);
        UnitExpItemProgressionPolicy.Validate(command);

        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        try
        {
            await PostgresPlayerAssetLock.AcquireAsync(
                connection,
                transaction,
                command.UserId,
                cancellationToken);
            var evaluatedAtUtc = clock.GetUtcNow().ToUniversalTime();
            if (!await LockAuthorizedPlayerAsync(connection, transaction, command, cancellationToken))
            {
                await transaction.RollbackAsync(cancellationToken);
                return new UnitExpItemUseResult(
                    UnitExpItemUseStatus.Unauthorized,
                    null,
                    null,
                    null,
                    null);
            }

            var replay = command.IsLegacyOperation
                ? await ReadLegacyUnitExpItemOperationAsync(
                    connection,
                    transaction,
                    command.UserId,
                    command.RequestFingerprint,
                    evaluatedAtUtc,
                    cancellationToken)
                : await ReadUnitExpItemOperationAsync(
                    connection,
                    transaction,
                    command.UserId,
                    command.OperationId,
                    cancellationToken);
            if (replay is not null &&
                !string.Equals(
                    replay.RequestFingerprint,
                    command.RequestFingerprint,
                    StringComparison.Ordinal))
            {
                await transaction.RollbackAsync(cancellationToken);
                return new UnitExpItemUseResult(
                    UnitExpItemUseStatus.Conflict,
                    null,
                    null,
                    null,
                    null);
            }

            if (replay is not null)
            {
                await transaction.CommitAsync(cancellationToken);
                return new UnitExpItemUseResult(
                    UnitExpItemUseStatus.Replayed,
                    replay.ResponseJson,
                    null,
                    null,
                    null);
            }

            var beforeUnit = await LockOwnedUnitForExpItemUseAsync(
                connection,
                transaction,
                command.UserId,
                command.UnitId,
                cancellationToken);
            if (beforeUnit is null)
            {
                await transaction.RollbackAsync(cancellationToken);
                return new UnitExpItemUseResult(
                    UnitExpItemUseStatus.UnitNotOwned,
                    null,
                    null,
                    null,
                    null);
            }

            PlayerUnitRecord afterUnit;
            int creditedExperience;
            try
            {
                if (!UnitExpItemProgressionPolicy.TryApply(
                        command,
                        beforeUnit,
                        battleGrowthCatalog ?? throw new InvalidOperationException(
                            "The unit EXP growth catalog is unavailable."),
                        out afterUnit,
                        out creditedExperience))
                {
                    await transaction.RollbackAsync(cancellationToken);
                    return new UnitExpItemUseResult(
                        UnitExpItemUseStatus.LevelCapReached,
                        null,
                        beforeUnit,
                        beforeUnit,
                        null);
                }
            }
            catch (InvalidOperationException)
            {
                await transaction.RollbackAsync(cancellationToken);
                return new UnitExpItemUseResult(
                    UnitExpItemUseStatus.UnitStateConflict,
                    null,
                    beforeUnit,
                    null,
                    null);
            }

            var beforeAssets = await playerAssets.ReadInTransactionAsync(
                connection,
                transaction,
                command.UserId,
                lockForUpdate: true,
                cancellationToken);
            var availableItems = beforeAssets.Items.ToDictionary(item => item.ItemId, item => item.Amount);
            if (command.Items.Any(line =>
                    availableItems.GetValueOrDefault(line.ItemId) < line.ItemCount))
            {
                await transaction.RollbackAsync(cancellationToken);
                return new UnitExpItemUseResult(
                    UnitExpItemUseStatus.InsufficientItem,
                    null,
                    null,
                    null,
                    null);
            }

            await DebitExpItemsAsync(
                connection,
                transaction,
                command,
                cancellationToken);
            afterUnit = await UpdateUnitForExpItemUseAsync(
                connection,
                transaction,
                command.UserId,
                beforeUnit,
                afterUnit,
                cancellationToken);
            var afterAssets = await playerAssets.ReadInTransactionAsync(
                connection,
                transaction,
                command.UserId,
                lockForUpdate: false,
                cancellationToken);
            var responseJson = responseFactory(afterUnit, afterAssets);
            if (string.IsNullOrWhiteSpace(responseJson))
            {
                throw new InvalidOperationException(
                    "Unit EXP-item responses must be stored as non-empty JSON.");
            }
            var completedAtUtc = clock.GetUtcNow().ToUniversalTime();

            await InsertUnitExpItemTransactionAsync(
                connection,
                transaction,
                command,
                beforeUnit,
                afterUnit,
                creditedExperience,
                responseJson,
                completedAtUtc,
                cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return new UnitExpItemUseResult(
                UnitExpItemUseStatus.Completed,
                responseJson,
                beforeUnit,
                afterUnit,
                afterAssets);
        }
        catch
        {
            await transaction.RollbackAsync(CancellationToken.None);
            throw;
        }
    }

    public async Task<UnitRankUpResult> RankUpAsync(
        UnitRankUpCommand command,
        Func<UnitRankUpRule, IReadOnlyList<PlayerUnitSkillRecord>, PlayerUnitRecord, PlayerUnitRecord,
            PlayerAssetBalances, PlayerAssetBalances, string>
            responseFactory,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(responseFactory);
        UnitRankUpProgressionPolicy.Validate(command);

        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        try
        {
            await PostgresPlayerAssetLock.AcquireAsync(
                connection,
                transaction,
                command.UserId,
                cancellationToken);
            if (!await LockAuthorizedPlayerAsync(connection, transaction, command, cancellationToken))
            {
                await transaction.RollbackAsync(cancellationToken);
                return RankUpResult(UnitRankUpStatus.Unauthorized);
            }
            var evaluatedAtUtc = clock.GetUtcNow().ToUniversalTime();

            var replay = command.IsLegacyOperation
                ? await ReadLegacyUnitRankUpOperationAsync(
                    connection,
                    transaction,
                    command.UserId,
                    command.RequestFingerprint,
                    evaluatedAtUtc,
                    cancellationToken)
                : await ReadUnitRankUpOperationAsync(
                    connection,
                    transaction,
                    command.UserId,
                    command.OperationId,
                    cancellationToken);
            if (replay is not null)
            {
                if (!string.Equals(
                        replay.RequestFingerprint,
                        command.RequestFingerprint,
                        StringComparison.Ordinal))
                {
                    await transaction.RollbackAsync(cancellationToken);
                    return RankUpResult(UnitRankUpStatus.Conflict);
                }

                await transaction.CommitAsync(cancellationToken);
                return new UnitRankUpResult(
                    UnitRankUpStatus.Replayed,
                    replay.ResponseJson,
                    null,
                    null,
                    null,
                    null,
                    replay.Rule,
                    replay.MaterialDebits);
            }

            var beforeUnit = await LockOwnedUnitForExpItemUseAsync(
                connection,
                transaction,
                command.UserId,
                command.UnitId,
                cancellationToken);
            if (beforeUnit is null)
            {
                await transaction.RollbackAsync(cancellationToken);
                return RankUpResult(UnitRankUpStatus.UnitNotOwned);
            }

            var applyStatus = UnitRankUpProgressionPolicy.TryApply(
                command,
                beforeUnit,
                out var afterUnit);
            if (applyStatus != UnitRankUpStatus.Completed)
            {
                await transaction.RollbackAsync(cancellationToken);
                return RankUpResult(applyStatus);
            }

            var rule = command.Rule ?? throw new InvalidOperationException(
                "A completed unit Rank-up has no rule snapshot.");
            var beforeAssets = await playerAssets.ReadInTransactionAsync(
                connection,
                transaction,
                command.UserId,
                lockForUpdate: true,
                cancellationToken);
            var materialBalances = beforeAssets.Items.ToDictionary(
                item => checked((int)item.ItemId),
                item => item.Amount);
            if (!UnitRankUpProgressionPolicy.TryAllocateMaterials(
                    rule,
                    materialBalances,
                    out var debits))
            {
                await transaction.RollbackAsync(cancellationToken);
                return RankUpResult(UnitRankUpStatus.InsufficientMaterials);
            }

            await DebitRankUpMaterialsAsync(
                connection,
                transaction,
                command,
                debits,
                cancellationToken);
            afterUnit = await UpdateUnitForRankUpAsync(
                connection,
                transaction,
                command,
                rule,
                cancellationToken);
            await PostgresUnitRankPassivePersistence.EnsureAsync(
                connection,
                transaction,
                command.UserId,
                afterUnit.UnitId,
                afterUnit.UnitRank,
                clock.GetUtcNow().ToUniversalTime(),
                skillCatalog,
                cancellationToken);
            var afterAssets = await playerAssets.ReadInTransactionAsync(
                connection,
                transaction,
                command.UserId,
                lockForUpdate: false,
                cancellationToken);
            var skills = await ReadUnitSkillsAsync(
                connection,
                transaction,
                command.UserId,
                lockForUpdate: true,
                cancellationToken);
            var responseJson = responseFactory(
                rule,
                skills,
                beforeUnit,
                afterUnit,
                beforeAssets,
                afterAssets);
            if (string.IsNullOrWhiteSpace(responseJson))
            {
                throw new InvalidOperationException(
                    "Unit Rank-up responses must be stored as non-empty JSON.");
            }

            var completedAtUtc = clock.GetUtcNow().ToUniversalTime();
            await InsertUnitRankUpOperationAsync(
                connection,
                transaction,
                command,
                rule,
                debits,
                beforeUnit,
                afterUnit,
                responseJson,
                completedAtUtc,
                cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return new UnitRankUpResult(
                UnitRankUpStatus.Completed,
                responseJson,
                beforeUnit,
                afterUnit,
                beforeAssets,
                afterAssets,
                rule,
                debits);
        }
        catch
        {
            await transaction.RollbackAsync(CancellationToken.None);
            throw;
        }
    }

    public async Task<UnitPromotionResult> PromoteAsync(
        UnitPromotionCommand command,
        Func<UnitPromotionRule, PlayerUnitRecord, PlayerUnitRecord, PlayerAssetBalances, PlayerAssetBalances, string>
            responseFactory,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(responseFactory);
        UnitPromotionProgressionPolicy.Validate(command);

        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        try
        {
            await PostgresPlayerAssetLock.AcquireAsync(
                connection,
                transaction,
                command.UserId,
                cancellationToken);
            if (!await LockAuthorizedPlayerAsync(connection, transaction, command, cancellationToken))
            {
                await transaction.RollbackAsync(cancellationToken);
                return new UnitPromotionResult(
                    UnitPromotionStatus.Unauthorized,
                    null,
                    null,
                    null,
                    null,
                    null,
                    null);
            }

            var replay = command.IsLegacyOperation
                ? await ReadLegacyUnitPromotionOperationAsync(
                    connection,
                    transaction,
                    command.UserId,
                    command.RequestFingerprint,
                    command.RequestedAtUtc,
                    cancellationToken)
                : await ReadUnitPromotionOperationAsync(
                    connection,
                    transaction,
                    command.UserId,
                    command.OperationId,
                    cancellationToken);
            var matchedHistoricalFingerprint = false;
            if (replay is null && command.IsLegacyOperation &&
                command.UnitId == PreviewBoundMinagiPromotionPolicy.UnitId)
            {
                replay = await ReadLegacyUnitPromotionOperationAsync(
                    connection,
                    transaction,
                    command.UserId,
                    PreviewBoundMinagiPromotionPolicy.BuildRequestFingerprint(command.UnitId),
                    command.RequestedAtUtc,
                    cancellationToken);
                matchedHistoricalFingerprint = replay is not null;
            }
            if (replay is not null)
            {
                if (!string.Equals(
                        replay.RequestFingerprint,
                        command.RequestFingerprint,
                        StringComparison.Ordinal) &&
                    !matchedHistoricalFingerprint)
                {
                    await transaction.RollbackAsync(cancellationToken);
                    return new UnitPromotionResult(
                        UnitPromotionStatus.Conflict,
                        null,
                        null,
                        null,
                        null,
                        null,
                        null);
                }

                await transaction.CommitAsync(cancellationToken);
                return new UnitPromotionResult(
                    UnitPromotionStatus.Replayed,
                    replay.ResponseJson,
                    null,
                    null,
                    null,
                    null,
                    replay.Rule);
            }

            var beforeUnit = await LockOwnedUnitForExpItemUseAsync(
                connection,
                transaction,
                command.UserId,
                command.UnitId,
                cancellationToken);
            if (beforeUnit is null)
            {
                await transaction.RollbackAsync(cancellationToken);
                return new UnitPromotionResult(
                    UnitPromotionStatus.UnitNotOwned,
                    null,
                    null,
                    null,
                    null,
                    null,
                    null);
            }

            var applyStatus = UnitPromotionProgressionPolicy.TryApply(
                command,
                beforeUnit,
                out var afterUnit);
            if (applyStatus != UnitPromotionStatus.Completed)
            {
                await transaction.RollbackAsync(cancellationToken);
                return new UnitPromotionResult(
                    applyStatus,
                    null,
                    null,
                    null,
                    null,
                    null,
                    null);
            }

            var rule = command.Rule ?? throw new InvalidOperationException(
                "A completed unit Promotion has no rule snapshot.");
            var materialBalances = await LockPromotionMaterialBalancesAsync(
                connection,
                transaction,
                command.UserId,
                rule,
                cancellationToken);
            if (rule.Materials.Any(
                    material => materialBalances.GetValueOrDefault(material.ItemId) < material.Count))
            {
                await transaction.RollbackAsync(cancellationToken);
                return new UnitPromotionResult(
                    UnitPromotionStatus.InsufficientMaterials,
                    null,
                    null,
                    null,
                    null,
                    null,
                    null);
            }

            var beforeAssets = await playerAssets.ReadInTransactionAsync(
                connection,
                transaction,
                command.UserId,
                lockForUpdate: false,
                cancellationToken);
            await DebitPromotionMaterialsAsync(
                connection,
                transaction,
                command,
                rule,
                cancellationToken);
            afterUnit = await UpdateUnitForPromotionAsync(
                connection,
                transaction,
                command,
                rule,
                cancellationToken);
            var afterAssets = await playerAssets.ReadInTransactionAsync(
                connection,
                transaction,
                command.UserId,
                lockForUpdate: false,
                cancellationToken);
            // The row mapper reads player_units only. Preserve slot detail in both
            // snapshots, otherwise the promotion response clears the client's slots.
            var synonymSlots = await PostgresUnitSynonymSlotStore.ReadUnitInTransactionAsync(
                connection,
                transaction,
                command.UserId,
                command.UnitId,
                cancellationToken);
            beforeUnit = beforeUnit with { SynonymSlots = synonymSlots };
            afterUnit = afterUnit with { SynonymSlots = synonymSlots };
            var responseJson = responseFactory(rule, beforeUnit, afterUnit, beforeAssets, afterAssets);
            if (string.IsNullOrWhiteSpace(responseJson))
            {
                throw new InvalidOperationException(
                    "Unit promotion responses must be stored as non-empty JSON.");
            }

            var completedAtUtc = clock.GetUtcNow().ToUniversalTime();
            await InsertUnitPromotionOperationAsync(
                connection,
                transaction,
                command,
                rule,
                beforeUnit,
                afterUnit,
                responseJson,
                completedAtUtc,
                cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return new UnitPromotionResult(
                UnitPromotionStatus.Completed,
                responseJson,
                beforeUnit,
                afterUnit,
                beforeAssets,
                afterAssets,
                rule);
        }
        catch
        {
            await transaction.RollbackAsync(CancellationToken.None);
            throw;
        }
    }

    public async Task<OrdinaryBattleSkipResult> SkipAsync(
        OrdinaryBattleSkipCommand command,
        CancellationToken cancellationToken)
    {
        OrdinaryBattleSkipPolicy.Validate(command);

        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        try
        {
            await PostgresPlayerAssetLock.AcquireAsync(
                connection,
                transaction,
                command.UserId,
                cancellationToken);
            if (!await LockAuthorizedPlayerAsync(connection, transaction, command, cancellationToken))
            {
                await transaction.RollbackAsync(cancellationToken);
                return new OrdinaryBattleSkipResult(
                    OrdinaryBattleSkipStatus.Unauthorized,
                    null,
                    null);
            }

            var replay = command.OperationId is null
                ? null
                : await ReadOrdinaryBattleSkipOperationAsync(
                    connection,
                    transaction,
                    command.UserId,
                    command.OperationId!,
                    cancellationToken);
            if (replay is not null)
            {
                if (!string.Equals(
                        replay.RequestFingerprint,
                        command.RequestFingerprint,
                        StringComparison.Ordinal))
                {
                    await transaction.RollbackAsync(cancellationToken);
                    return new OrdinaryBattleSkipResult(
                        OrdinaryBattleSkipStatus.Conflict,
                        null,
                        command.PlayerSnapshot);
                }

                await transaction.CommitAsync(cancellationToken);
                return new OrdinaryBattleSkipResult(
                    BattleResponseRetentionPolicy.IsExpiredResponse(replay.ResponseJson)
                        ? OrdinaryBattleSkipStatus.ReplayExpired
                        : OrdinaryBattleSkipStatus.Replayed,
                    BattleResponseRetentionPolicy.IsExpiredResponse(replay.ResponseJson)
                        ? null : replay.ResponseJson,
                    command.PlayerSnapshot);
            }

            var requestedAtUtc = command.RequestedAtUtc.ToUniversalTime();
            var stamina = await LockStaminaAsync(
                connection,
                transaction,
                command.UserId,
                cancellationToken);
            stamina = await ReleaseExpiredReservationsAsync(
                connection,
                transaction,
                command.UserId,
                requestedAtUtc,
                stamina,
                cancellationToken);
            // A login rotates the session. Its abandoned battle can no longer
            // finish, so release it just as StartAsync does before a new battle.
            stamina = await ReleaseOtherSessionReservationsAsync(
                connection,
                transaction,
                command.UserId,
                Fingerprint(command.SessionId),
                requestedAtUtc,
                stamina,
                cancellationToken);
            if (await HasActiveBattleTicketAsync(
                    connection,
                    transaction,
                    command.UserId,
                    cancellationToken))
            {
                await transaction.RollbackAsync(cancellationToken);
                return new OrdinaryBattleSkipResult(
                    OrdinaryBattleSkipStatus.BattleAlreadyActive,
                    null,
                    command.PlayerSnapshot);
            }

            var eventSnapshot = command.EventSnapshot;
            var isAvailable = eventSnapshot is null
                ? mainlineStageLedger?.TryGetCompleteStage(command.StageId, out var stage) == true &&
                  stage?.IsSkip == 1
                : recoveredEventCatalog?.TryGetStage(command.StageId, out var eventStage) == true &&
                  eventStage?.IsSkip == 1 &&
                  eventStage.Cost == eventSnapshot.StaminaCost &&
                  recoveredEventPointCatalog?.TryGetStage(command.StageId, out var eventRule) == true &&
                  eventRule?.EventGroupId == eventSnapshot.EventGroupId &&
                  eventDropCatalog?.TryGetStage(command.StageId, out _) == true;
            if (!isAvailable)
            {
                await transaction.RollbackAsync(cancellationToken);
                return new OrdinaryBattleSkipResult(
                    OrdinaryBattleSkipStatus.StageUnavailable,
                    null,
                    command.PlayerSnapshot);
            }

            var reward = eventSnapshot?.RewardSnapshot ?? BattleSettlementStagePolicy.ResolveRewardSnapshot(
                command.StageId,
                recoveredEventPointCatalog,
                mainlineStageLedger);
            var combatSnapshot = eventSnapshot is null
                ? BattleStageCombatSnapshotPolicy.ResolveMainline(
                    command.StageId,
                    mainlineStageLedger)
                : null;
            var growthCatalog = battleGrowthCatalog;
            if (reward is null ||
                (eventSnapshot is null &&
                 (combatSnapshot is null ||
                  ordinaryMainlineDropCatalog is null ||
                  !ordinaryMainlineDropCatalog.TryGetStage(command.StageId, out _))) ||
                growthCatalog is null ||
                !string.Equals(
                    command.GrowthRevision,
                    BattleGrowthCatalog.RevisionId,
                    StringComparison.Ordinal))
            {
                await transaction.RollbackAsync(cancellationToken);
                return new OrdinaryBattleSkipResult(
                    OrdinaryBattleSkipStatus.StageUnavailable,
                    null,
                    command.PlayerSnapshot);
            }

            var progress = await GetStageProgressForUpdateAsync(
                connection,
                transaction,
                command.UserId,
                command.StageId,
                cancellationToken);
            if (progress is null || !progress.IsCleared || progress.MissionMask != 7)
            {
                await transaction.RollbackAsync(cancellationToken);
                return new OrdinaryBattleSkipResult(
                    OrdinaryBattleSkipStatus.StageNotCleared,
                    null,
                    command.PlayerSnapshot);
            }

            var persistedPlayerGrowth = await LockPlayerGrowthAsync(
                connection,
                transaction,
                command.UserId,
                cancellationToken);
            if (!growthCatalog.TryGetPlayerRank(
                    persistedPlayerGrowth.Rank,
                    out var persistedRank) ||
                persistedRank is null)
            {
                throw new InvalidOperationException(
                    "The ordinary battle skip player's persisted rank is outside the growth catalog.");
            }

            if (stamina.ReservedStamina != 0)
            {
                throw new InvalidOperationException(
                    "An ordinary battle skip cannot inherit a stale stamina reservation.");
            }

            // Rank growth updates the natural recovery cap. Manually restored
            // stamina above that cap remains available until the player spends it.
            stamina = stamina with
            {
                MaxStamina = persistedRank.MaxStamina
            };
            var staminaCostEach = eventSnapshot?.StaminaCost ?? NativeMainlineStaminaCampaignPolicy.Apply(
                BattleSettlementStagePolicy.GetNormalStaminaCost(
                    command.StageId, isCleared: true, mainlineStageLedger),
                command.MainlineCompatibilityTime);
            staminaCostEach = BattleStartMechanismPolicy.StaminaCost(
                staminaCostEach, command.Deck.Select(position => position.UnitId));
            var totalStaminaCost = checked(staminaCostEach * command.SkipCount);
            if (stamina.AvailableStamina < totalStaminaCost)
            {
                await transaction.RollbackAsync(cancellationToken);
                return new OrdinaryBattleSkipResult(
                    OrdinaryBattleSkipStatus.InsufficientStamina,
                    null,
                    command.PlayerSnapshot);
            }

            var beforeAssets = await playerAssets.ReadInTransactionAsync(
                connection,
                transaction,
                command.UserId,
                lockForUpdate: true,
                cancellationToken);
            if (OrdinaryBattleSkipPolicy.GetSkipTicketBalance(beforeAssets) < command.SkipCount)
            {
                await transaction.RollbackAsync(cancellationToken);
                return new OrdinaryBattleSkipResult(
                    OrdinaryBattleSkipStatus.InsufficientSkipTickets,
                    null,
                    command.PlayerSnapshot);
            }

            var frozenDeck = await LockAndReloadUnitSnapshotsAsync(
                connection,
                transaction,
                command.UserId,
                command.Deck,
                cancellationToken);
            if (frozenDeck is null || unitCatalog is not null && !UnitRankEquipmentSlotPolicy.Validate(unitCatalog, frozenDeck))
            {
                await transaction.RollbackAsync(cancellationToken);
                return new OrdinaryBattleSkipResult(
                    OrdinaryBattleSkipStatus.UnitStateUnavailable,
                    null,
                    command.PlayerSnapshot);
            }

            if (!await LockAndValidateEquipmentSnapshotsAsync(
                    connection,
                    transaction,
                    command.UserId,
                    frozenDeck,
                    cancellationToken))
            {
                var equipmentInWarehouse = await AnySnapshotEquipmentInWarehouseAsync(
                    connection,
                    transaction,
                    command.UserId,
                    frozenDeck,
                    cancellationToken);
                await transaction.RollbackAsync(cancellationToken);
                return new OrdinaryBattleSkipResult(
                    equipmentInWarehouse
                        ? OrdinaryBattleSkipStatus.EquipmentInWarehouse
                        : OrdinaryBattleSkipStatus.EquipmentUnavailable,
                    null,
                    command.PlayerSnapshot);
            }

            var authoritativeSkills = await ReadUnitSkillsAsync(
                connection,
                transaction,
                command.UserId,
                lockForUpdate: true,
                cancellationToken);
            var recipientUnitIds = BattleUnitStateSnapshotPolicy.GetOwnedGrowthRecipientIds(frozenDeck);
            var persistedUnits = await LockGrowthUnitsAsync(
                connection,
                transaction,
                command.UserId,
                recipientUnitIds,
                cancellationToken);
            var beforePlayer = command.PlayerSnapshot with
            {
                UserRank = persistedPlayerGrowth.Rank,
                UserExp = persistedPlayerGrowth.Exp,
                Units = persistedUnits
            };

            var operationId = Guid.NewGuid();
            var ticketDebit = OrdinaryBattleSkipPolicy.BuildSkipTicketDebit(
                operationId,
                command.UserId,
                command.StageId,
                command.SkipCount,
                requestedAtUtc);
            var afterAssets = PlayerAssetPolicy.ApplyMutations(
                beforeAssets,
                [new PlayerAssetMutation(
                    ticketDebit.AssortmentType,
                    ticketDebit.AssetId,
                    ticketDebit.Delta)]);
            var currentPlayer = beforePlayer;
            var runs = new List<OrdinaryBattleSkipRunSettlement>(command.SkipCount);
            var rewardEntries = new List<BattleRewardLedgerEntry>();
            var assetEntries = new List<PlayerAssetLedgerEntry> { ticketDebit };
            var beforeEvent = eventSnapshot is null
                ? null
                : await GetEventProgressForUpdateAsync(
                      connection,
                      transaction,
                      command.UserId,
                      LaunchEventMissionCatalog.ResolveMissionFamily(eventSnapshot.EventGroupId),
                      cancellationToken)
                  ?? new PlayerEventProgressState(LaunchEventMissionCatalog.ResolveMissionFamily(eventSnapshot.EventGroupId), 0, 0);
            var currentEvent = beforeEvent;
            for (var index = 0; index < command.SkipCount; index++)
            {
                var dropSnapshot = command.FrozenDeckDropSnapshotFactory?.Invoke(frozenDeck) ?? command.DropSnapshotFactory();
                var dropSnapshotIsComplete = eventSnapshot is null
                    ? ordinaryMainlineDropCatalog is not null &&
                      OrdinaryBattleDropSnapshotPolicy.IsComplete(
                          dropSnapshot,
                          command.StageId,
                          ordinaryMainlineDropCatalog)
                    : eventDropCatalog is not null &&
                      EventBattleDropSnapshotPolicy.IsComplete(
                          dropSnapshot,
                          command.StageId,
                          eventDropCatalog);
                if (!dropSnapshotIsComplete)
                {
                    throw new InvalidOperationException(
                        "The battle skip produced an invalid drop snapshot.");
                }

                var runAtUtc = requestedAtUtc;
                var runDeck = RefreshDeckUnitSnapshots(
                    frozenDeck,
                    currentPlayer,
                    authoritativeSkills);
                var ticket = new BattleTicketSnapshot(
                    Guid.NewGuid(),
                    command.UserId,
                    command.StageId,
                    runDeck,
                    runAtUtc,
                    true,
                    command.RequestFingerprint,
                    null)
                {
                    RequestFingerprint = command.RequestFingerprint,
                    StaminaCost = staminaCostEach,
                    EventGroupId = eventSnapshot is null ? null : LaunchEventMissionCatalog.ResolveMissionFamily(eventSnapshot.EventGroupId),
                    EventPointDelta = eventSnapshot?.EventPointDelta ?? 0,
                    RewardSnapshot = reward,
                    ContentReleaseRevisionId = command.ContentReleaseRevisionId,
                    GrowthRevision = command.GrowthRevision,
                    CombatSnapshot = combatSnapshot,
                    EventCombatSnapshot = eventSnapshot?.CombatSnapshot,
                    DropSnapshot = dropSnapshot
                };
                var growth = BattleGrowthPolicy.Apply(
                    currentPlayer,
                    recipientUnitIds,
                    reward,
                    isFirstClear: false,
                    command.GrowthRevision,
                    growthCatalog,
                    frozenDeck.Select(position => position.UnitId), frozenDeck, unitCatalog: unitCatalog) ?? throw new InvalidOperationException(
                    "The ordinary battle skip did not produce a growth settlement.");
                var runRewardEntries = BuildRepeatRewardLedgerEntries(ticket, runAtUtc);
                var runRewardAssets = runRewardEntries
                    .Where(entry => PlayerAssetPolicy.IsAssetized(entry, mainlineStageLedger, ticket.EventCombatSnapshot))
                    .Select(entry => PlayerAssetPolicy.ToAssetLedgerEntry(entry, mainlineStageLedger, ticket.EventCombatSnapshot))
                    .ToArray();
                var runDropAssets = PlayerAssetPolicy.ToOrdinaryBattleDropLedgerEntries(
                    ticket.TicketId,
                    command.UserId,
                    dropSnapshot,
                    runAtUtc);
                var grantedAssets = BattleStartMechanismPolicy.AddCoinBonus(runRewardAssets.Concat(runDropAssets).ToArray(), ticket.Deck, unitCatalog);
                afterAssets = PlayerAssetPolicy.Apply(afterAssets, grantedAssets);
                currentPlayer = currentPlayer with
                {
                    UserRank = growth.AfterPlayer.Rank,
                    UserExp = growth.AfterPlayer.Exp,
                    Units = growth.AfterUnits
                };
                rewardEntries.AddRange(runRewardEntries);
                assetEntries.AddRange(grantedAssets);
                BattleEventPointSettlement? runEventPointSettlement = null;
                if (currentEvent is not null && eventSnapshot is not null)
                {
                    var afterEvent = currentEvent with
                    {
                        EventPoint = checked(
                            currentEvent.EventPoint + eventSnapshot.EventPointDelta),
                        TotalEventPoint = checked(
                            currentEvent.TotalEventPoint + eventSnapshot.EventPointDelta)
                    };
                    runEventPointSettlement = new BattleEventPointSettlement(
                        LaunchEventMissionCatalog.ResolveMissionFamily(eventSnapshot.EventGroupId),
                        eventSnapshot.EventPointDelta,
                        currentEvent,
                        afterEvent)
                    {
                        BaseReward = eventSnapshot.BaseEventPoint,
                        BonusReward = eventSnapshot.BonusEventPoint
                    };
                    currentEvent = afterEvent;
                }

                runs.Add(new OrdinaryBattleSkipRunSettlement(ticket, growth, grantedAssets)
                {
                    EventPointSettlement = runEventPointSettlement
                });
            }

            if (assetEntries
                    .Select(entry => entry.SourceKey)
                    .Distinct(StringComparer.Ordinal)
                    .Count() != assetEntries.Count)
            {
                throw new InvalidOperationException(
                    "The ordinary battle skip contains duplicate asset sources.");
            }

            var beforeStamina = stamina;
            var afterStamina = new BattleStaminaState(
                runs[^1].Growth.AfterPlayer.MaxStamina,
                stamina.CurrentStamina - totalStaminaCost,
                stamina.ReservedStamina);
            var afterProgress = progress with
            {
                ClearCount = checked(progress.ClearCount + command.SkipCount)
            };
            var settlement = new OrdinaryBattleSkipSettlement(
                operationId,
                command.StageId,
                command.DeckId,
                command.SkipCount,
                progress,
                afterProgress,
                beforeStamina,
                afterStamina,
                beforeAssets,
                afterAssets,
                beforePlayer,
                currentPlayer,
                authoritativeSkills,
                runs)
            {
                EventPointSettlement = beforeEvent is not null && currentEvent is not null
                    ? new BattleEventPointSettlement(
                        beforeEvent.EventGroupId,
                        checked(eventSnapshot!.EventPointDelta * command.SkipCount),
                        beforeEvent,
                        currentEvent)
                    {
                        BaseReward = checked(eventSnapshot.BaseEventPoint * command.SkipCount),
                        BonusReward = checked(eventSnapshot.BonusEventPoint * command.SkipCount)
                    }
                    : null
            };
            var responseJson = command.ResponseFactory(settlement);
            if (string.IsNullOrWhiteSpace(responseJson))
            {
                throw new InvalidOperationException(
                    "Ordinary battle skip responses must be stored as non-empty JSON.");
            }

            var completedAtUtc = clock.GetUtcNow().ToUniversalTime();
            if (completedAtUtc < runs[^1].Ticket.StartedAtUtc)
            {
                completedAtUtc = runs[^1].Ticket.StartedAtUtc;
            }

            await InsertOrdinaryBattleSkipOperationAsync(
                connection,
                transaction,
                operationId,
                command,
                staminaCostEach,
                responseJson,
                requestedAtUtc,
                completedAtUtc,
                cancellationToken);
            await InsertOrdinaryBattleSkipTicketsAsync(
                connection,
                transaction,
                operationId,
                Fingerprint(command.SessionId),
                runs,
                completedAtUtc,
                cancellationToken);
            await PersistOrdinaryBattleSkipGrowthAsync(
                connection,
                transaction,
                runs,
                cancellationToken);
            for (var runIndex = 0; runIndex < runs.Count; runIndex++)
            {
                var run = runs[runIndex];
                await InsertDroppedExpeditionRequestsAsync(
                    connection,
                    transaction,
                    run.Ticket,
                    run.Ticket.StartedAtUtc,
                    cancellationToken);
                await UpsertStageProgressAsync(
                    connection,
                    transaction,
                    command.UserId,
                    command.StageId,
                    progress.MissionMask,
                    run.Ticket.StartedAtUtc,
                    cancellationToken);
                if (run.EventPointSettlement is { } eventPointSettlement)
                {
                    await UpsertEventProgressAsync(
                        connection,
                        transaction,
                        command.UserId,
                        eventPointSettlement.After,
                        run.Ticket.StartedAtUtc,
                        cancellationToken);
                    await InsertEventPointLedgerAsync(
                        connection,
                        transaction,
                        run.Ticket,
                        eventPointSettlement,
                        run.Ticket.StartedAtUtc,
                        cancellationToken);
                }
            }

            await UpdateStaminaStateAsync(
                connection,
                transaction,
                command.UserId,
                afterStamina,
                cancellationToken);
            await InsertRewardLedgerAsync(
                connection,
                transaction,
                rewardEntries,
                cancellationToken);
            if (await playerAssets.InsertLedgerEntriesInTransactionAsync(
                    connection,
                    transaction,
                    assetEntries,
                    ignoreDuplicates: false,
                    cancellationToken) != assetEntries.Count)
            {
                throw new InvalidOperationException(
                    "The ordinary battle skip asset ledger was not inserted exactly once.");
            }

            await transaction.CommitAsync(cancellationToken);
            return new OrdinaryBattleSkipResult(
                OrdinaryBattleSkipStatus.Completed,
                responseJson,
                currentPlayer);
        }
        catch
        {
            await transaction.RollbackAsync(CancellationToken.None);
            throw;
        }
    }

    public async Task ExpireActiveBattleTicketsAsync(
        long userId,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        try
        {
            await PostgresPlayerAssetLock.AcquireAsync(
                connection,
                transaction,
                userId,
                cancellationToken);
            var stamina = await LockStaminaAsync(
                connection,
                transaction,
                userId,
                cancellationToken);
            await ReleaseExpiredReservationsAsync(
                connection,
                transaction,
                userId,
                nowUtc.ToUniversalTime(),
                stamina,
                cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        catch
        {
            await transaction.RollbackAsync(CancellationToken.None);
            throw;
        }
    }

    private static async Task<StoredOrdinaryBattleSkipOperation?>
        ReadOrdinaryBattleSkipOperationAsync(
            NpgsqlConnection connection,
            NpgsqlTransaction transaction,
            long userId,
            string clientOperationId,
            CancellationToken cancellationToken)
    {
        const string sql =
            """
            SELECT request_fingerprint, response_json
            FROM ordinary_battle_skip_operations
            WHERE user_id = @user_id
              AND client_operation_id = @client_operation_id
            FOR UPDATE;
            """;
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("user_id", userId);
        command.Parameters.AddWithValue("client_operation_id", clientOperationId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? new StoredOrdinaryBattleSkipOperation(reader.GetString(0), reader.GetString(1))
            : null;
    }

    private static async Task<bool> HasActiveBattleTicketAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long userId,
        CancellationToken cancellationToken)
    {
        const string sql =
            """
            SELECT 1
            FROM battle_tickets
            WHERE user_id = @user_id
              AND state = 'active'
            LIMIT 1
            FOR UPDATE;
            """;
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("user_id", userId);
        return await command.ExecuteScalarAsync(cancellationToken) is not null;
    }

    private static async Task InsertOrdinaryBattleSkipOperationAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid operationId,
        OrdinaryBattleSkipCommand command,
        int staminaCostEach,
        string responseJson,
        DateTimeOffset createdAtUtc,
        DateTimeOffset completedAtUtc,
        CancellationToken cancellationToken)
    {
        const string sql =
            """
            INSERT INTO ordinary_battle_skip_operations
                (operation_id, user_id, client_operation_id, request_fingerprint,
                 stage_id, deck_id, skip_num, rule_revision, content_release_revision_id,
                 growth_revision, skip_ticket_item_id, stamina_cost_each, response_json,
                 created_at, completed_at)
            VALUES
                (@operation_id, @user_id, @client_operation_id, @request_fingerprint,
                 @stage_id, @deck_id, @skip_num, @rule_revision, @content_release_revision_id,
                 @growth_revision, @skip_ticket_item_id, @stamina_cost_each, @response_json,
                 @created_at, @completed_at);
            """;
        await using var insert = new NpgsqlCommand(sql, connection, transaction);
        insert.Parameters.AddWithValue("operation_id", operationId);
        insert.Parameters.AddWithValue("user_id", command.UserId);
        insert.Parameters.Add("client_operation_id", NpgsqlTypes.NpgsqlDbType.Text).Value =
            command.OperationId is null ? DBNull.Value : command.OperationId;
        insert.Parameters.AddWithValue("request_fingerprint", command.RequestFingerprint);
        insert.Parameters.AddWithValue("stage_id", command.StageId);
        insert.Parameters.AddWithValue("deck_id", command.DeckId);
        insert.Parameters.AddWithValue("skip_num", command.SkipCount);
        insert.Parameters.AddWithValue("rule_revision", OrdinaryBattleSkipPolicy.RuleRevision);
        insert.Parameters.Add("content_release_revision_id", NpgsqlTypes.NpgsqlDbType.Uuid).Value =
            command.ContentReleaseRevisionId is null ? DBNull.Value : command.ContentReleaseRevisionId.Value;
        insert.Parameters.AddWithValue("growth_revision", command.GrowthRevision);
        insert.Parameters.AddWithValue(
            "skip_ticket_item_id",
            OrdinaryBattleSkipPolicy.SkipTicketItemId);
        insert.Parameters.AddWithValue("stamina_cost_each", staminaCostEach);
        insert.Parameters.AddWithValue("response_json", responseJson);
        insert.Parameters.AddWithValue("created_at", createdAtUtc);
        insert.Parameters.AddWithValue("completed_at", completedAtUtc);
        if (await insert.ExecuteNonQueryAsync(cancellationToken) != 1)
        {
            throw new InvalidOperationException(
                "The ordinary battle skip operation was not stored exactly once.");
        }
    }

    private NpgsqlBatchCommand CreateCompletedBattleSkipTicketCommand(
        BattleTicketSnapshot ticket,
        string sessionFingerprint,
        DateTimeOffset completedAtUtc)
    {
        var reward = ticket.RewardSnapshot ?? throw new InvalidOperationException(
            "An ordinary battle skip ticket has no reward snapshot.");
        var isEventTicket = ticket.EventGroupId is not null;
        if (isEventTicket)
        {
            if (ticket.EventPointDelta <= 0 ||
                !EventBattleCombatSnapshotPolicy.IsComplete(
                    ticket.EventCombatSnapshot,
                    ticket.StageId) ||
                ticket.CombatSnapshot is not null ||
                ticket.DropSnapshot is null ||
                eventDropCatalog is null ||
                !EventBattleDropSnapshotPolicy.IsComplete(
                    ticket.DropSnapshot,
                    ticket.StageId,
                    eventDropCatalog))
            {
                throw new InvalidOperationException(
                    "An event battle skip ticket has an invalid frozen snapshot.");
            }
        }
        else if (ticket.EventPointDelta != 0 ||
                 ticket.EventCombatSnapshot is not null ||
                 ticket.CombatSnapshot is null ||
                 ticket.DropSnapshot is null ||
                 ordinaryMainlineDropCatalog is null ||
                 !OrdinaryBattleDropSnapshotPolicy.IsComplete(
                     ticket.DropSnapshot,
                     ticket.StageId,
                     ordinaryMainlineDropCatalog))
        {
            throw new InvalidOperationException(
                "A mainline battle skip ticket has an invalid frozen snapshot.");
        }

        var growthRevision = ticket.GrowthRevision ?? throw new InvalidOperationException(
            "An ordinary battle skip ticket has no growth revision.");
        const string sql =
            """
            INSERT INTO battle_tickets
                (ticket_id, user_id, session_fingerprint, stage_id, deck_json,
                 request_fingerprint, started_at, stamina_cost,
                 event_group_id, event_point_delta, reward_user_exp,
                 first_clear_reward_user_exp, reward_unit_exp, reward_skill_point,
                 content_release_revision_id, growth_revision, combat_snapshot_json,
                 event_combat_snapshot_json, drop_revision, drop_snapshot_json, state,
                 completed_request_fingerprint, completed_response_json, completed_at)
            VALUES
                (@ticket_id, @user_id, @session_fingerprint, @stage_id, @deck_json::jsonb,
                 @request_fingerprint, @started_at, @stamina_cost,
                 @event_group_id, @event_point_delta, @reward_user_exp,
                 @first_clear_reward_user_exp, @reward_unit_exp, @reward_skill_point,
                 @content_release_revision_id, @growth_revision, @combat_snapshot_json::jsonb,
                 @event_combat_snapshot_json::jsonb,
                 @drop_revision, @drop_snapshot_json::jsonb, 'completed',
                 @completed_request_fingerprint, @completed_response_json, @completed_at);
            """;
        var insert = new NpgsqlBatchCommand(sql);
        insert.Parameters.AddWithValue("ticket_id", ticket.TicketId);
        insert.Parameters.AddWithValue("user_id", ticket.UserId);
        insert.Parameters.AddWithValue("session_fingerprint", sessionFingerprint);
        insert.Parameters.AddWithValue("stage_id", ticket.StageId);
        insert.Parameters.AddWithValue("deck_json", JsonSerializer.Serialize(ticket.Deck));
        insert.Parameters.AddWithValue("request_fingerprint", ticket.RequestFingerprint);
        insert.Parameters.AddWithValue("started_at", ticket.StartedAtUtc);
        insert.Parameters.AddWithValue("stamina_cost", ticket.StaminaCost);
        insert.Parameters.Add("event_group_id", NpgsqlTypes.NpgsqlDbType.Integer).Value =
            ticket.EventGroupId is null ? DBNull.Value : ticket.EventGroupId.Value;
        insert.Parameters.AddWithValue("event_point_delta", ticket.EventPointDelta);
        insert.Parameters.AddWithValue("reward_user_exp", reward.UserExperience);
        insert.Parameters.AddWithValue(
            "first_clear_reward_user_exp",
            reward.FirstClearUserExperience);
        insert.Parameters.AddWithValue("reward_unit_exp", reward.UnitExperience);
        insert.Parameters.AddWithValue("reward_skill_point", reward.SkillPoints);
        insert.Parameters.Add("content_release_revision_id", NpgsqlTypes.NpgsqlDbType.Uuid).Value =
            ticket.ContentReleaseRevisionId is null
                ? DBNull.Value
                : ticket.ContentReleaseRevisionId.Value;
        insert.Parameters.AddWithValue("growth_revision", growthRevision);
        insert.Parameters.Add("combat_snapshot_json", NpgsqlTypes.NpgsqlDbType.Text).Value =
            ticket.CombatSnapshot is null
                ? DBNull.Value
                : JsonSerializer.Serialize(
                    ticket.CombatSnapshot,
                    CombatSnapshotJsonOptions);
        insert.Parameters.Add("event_combat_snapshot_json", NpgsqlTypes.NpgsqlDbType.Text).Value =
            ticket.EventCombatSnapshot is null
                ? DBNull.Value
                : JsonSerializer.Serialize(
                    ticket.EventCombatSnapshot,
                    EventCombatSnapshotJsonOptions);
        insert.Parameters.Add("drop_revision", NpgsqlTypes.NpgsqlDbType.Text).Value =
            ticket.DropSnapshot is null ? DBNull.Value : ticket.DropSnapshot.RuleRevision;
        insert.Parameters.Add("drop_snapshot_json", NpgsqlTypes.NpgsqlDbType.Text).Value =
            ticket.DropSnapshot is null
                ? DBNull.Value
                : JsonSerializer.Serialize(
                    ticket.DropSnapshot,
                    DropSnapshotJsonOptions);
        insert.Parameters.AddWithValue(
            "completed_request_fingerprint",
            ticket.CompletedRequestFingerprint!);
        insert.Parameters.AddWithValue("completed_response_json", OrdinarySkipResponseReference);
        insert.Parameters.AddWithValue("completed_at", completedAtUtc);
        return insert;
    }

    private static NpgsqlBatchCommand CreateOrdinaryBattleSkipRunCommand(
        Guid operationId,
        int runIndex,
        Guid ticketId)
    {
        const string sql =
            """
            INSERT INTO ordinary_battle_skip_runs (operation_id, run_index, ticket_id)
            VALUES (@operation_id, @run_index, @ticket_id);
            """;
        var insert = new NpgsqlBatchCommand(sql);
        insert.Parameters.AddWithValue("operation_id", operationId);
        insert.Parameters.AddWithValue("run_index", runIndex);
        insert.Parameters.AddWithValue("ticket_id", ticketId);
        return insert;
    }

    private static IReadOnlyList<BattleRewardLedgerEntry> BuildRepeatRewardLedgerEntries(
        BattleTicketSnapshot ticket,
        DateTimeOffset createdAtUtc)
    {
        var reward = ticket.RewardSnapshot
            ?? throw new InvalidOperationException("The battle skip ticket has no reward snapshot.");
        return
        [
            new BattleRewardLedgerEntry(
                ticket.TicketId,
                ticket.UserId,
                ticket.StageId,
                "stage",
                ticket.StageId,
                FirstNormalStageSettlementPolicy.UserExperienceAssortmentType,
                0,
                reward.UserExperience,
                createdAtUtc),
            new BattleRewardLedgerEntry(
                ticket.TicketId,
                ticket.UserId,
                ticket.StageId,
                "stage",
                ticket.StageId,
                FirstNormalStageSettlementPolicy.UnitExperienceAssortmentType,
                0,
                reward.UnitExperience,
                createdAtUtc),
            new BattleRewardLedgerEntry(
                ticket.TicketId,
                ticket.UserId,
                ticket.StageId,
                "stage",
                ticket.StageId,
                FirstNormalStageSettlementPolicy.SkillPointAssortmentType,
                0,
                reward.SkillPoints,
                createdAtUtc)
        ];
    }

    private static IReadOnlyList<BattleDeckPositionSnapshot> RefreshDeckUnitSnapshots(
        IReadOnlyList<BattleDeckPositionSnapshot> deck,
        PlayerRecord player,
        IReadOnlyList<PlayerUnitSkillRecord> skills)
    {
        var unitsById = player.Units.ToDictionary(unit => unit.UnitId);
        return deck.Select(position =>
        {
            var unit = unitsById[position.UnitId];
            return position with
            {
                UnitState = new BattleUnitStateSnapshot(
                    unit.UnitId,
                    unit.Level,
                    unit.Exp,
                    unit.PromotionLevel,
                    unit.UnitRank,
                    unit.SkillMaxStep)
                {
                    SkillOverrides = skills
                        .Where(skill => skill.UnitId == unit.UnitId)
                        .OrderBy(skill => skill.LearningType)
                        .ThenBy(skill => skill.SkillSlot)
                        .Select(skill => new BattleUnitSkillSnapshot(
                            skill.LearningType,
                            skill.SkillSlot,
                            skill.SkillId,
                            skill.SkillLevel))
                        .ToArray()
                }
            };
        }).ToArray();
    }

    private async Task<NpgsqlConnection> OpenAsync(CancellationToken cancellationToken)
    {
        var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        return connection;
    }

    public async Task<int> CountPreciousCoinRecoveriesAsync(
        long userId,
        DateOnly businessDate,
        CancellationToken cancellationToken)
    {
        // Charges, not requests: the mixed route can buy several in one call, and the
        // client renders the count of charges already spent today.
        const string sql =
            """
            SELECT COALESCE(SUM(precious_coin_count), 0)
            FROM player_stamina_recovery_operations
            WHERE user_id = @user_id
              AND business_date = @business_date
              AND state = 'completed'
              AND precious_coin_count > 0;
            """;
        await using var connection = await OpenAsync(cancellationToken);
        await using var query = new NpgsqlCommand(sql, connection);
        query.Parameters.AddWithValue("user_id", userId);
        query.Parameters.AddWithValue("business_date", businessDate);
        var total = await query.ExecuteScalarAsync(cancellationToken);
        return total is null or DBNull ? 0 : checked((int)Convert.ToInt64(total));
    }

    private static async Task<bool> InsertPendingStaminaRecoveryOperationAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        StaminaRecoveryCommand command,
        CancellationToken cancellationToken)
    {
        const string sql =
            """
            INSERT INTO player_stamina_recovery_operations
                (transaction_id, user_id, operation_id, request_fingerprint,
                 item_id, item_count, is_legacy_operation, state, created_at,
                 precious_coin_count, precious_coin_cost, business_date, recovery_route)
            VALUES
                (@transaction_id, @user_id, @operation_id, @request_fingerprint,
                 @item_id, @item_count, @is_legacy_operation, 'pending', @created_at,
                 @precious_coin_count, @precious_coin_cost, @business_date, @recovery_route)
            ON CONFLICT (user_id, operation_id) DO NOTHING;
            """;
        // A pure precious-coin recovery spends no item, so the journal's item columns
        // are null there. Multi-item plans record their first entry; the full
        // breakdown lives in player_asset_ledger, one row per item.
        var firstItem = command.ItemPlan.Count > 0 ? command.ItemPlan[0] : null;
        await using var insert = new NpgsqlCommand(sql, connection, transaction);
        insert.Parameters.AddWithValue("transaction_id", Guid.NewGuid());
        insert.Parameters.AddWithValue("user_id", command.UserId);
        insert.Parameters.AddWithValue("operation_id", command.OperationId);
        insert.Parameters.AddWithValue("request_fingerprint", command.RequestFingerprint);
        insert.Parameters.Add("item_id", NpgsqlTypes.NpgsqlDbType.Integer).Value =
            firstItem is null ? DBNull.Value : firstItem.ItemId;
        insert.Parameters.Add("item_count", NpgsqlTypes.NpgsqlDbType.Integer).Value =
            firstItem is null ? DBNull.Value : firstItem.ItemCount;
        insert.Parameters.AddWithValue("is_legacy_operation", command.IsLegacyOperation);
        insert.Parameters.AddWithValue("created_at", command.RequestedAtUtc.ToUniversalTime());
        insert.Parameters.AddWithValue("precious_coin_count", command.PreciousCoinCount);
        insert.Parameters.AddWithValue(
            "precious_coin_cost",
            (long)command.PreciousCoinCount * StaminaRecoveryPolicy.PreciousCoinPrice);
        insert.Parameters.AddWithValue(
            "business_date",
            GameBusinessCalendar.GetBusinessDate(command.RequestedAtUtc));
        insert.Parameters.AddWithValue("recovery_route", command.Route);
        return await insert.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    private static async Task<StoredStaminaRecoveryOperation?>
        ReadActiveLegacyStaminaRecoveryAsync(
            NpgsqlConnection connection,
            NpgsqlTransaction transaction,
            long userId,
            string requestFingerprint,
            DateTimeOffset requestedAtUtc,
            CancellationToken cancellationToken)
    {
        const string sql =
            """
            SELECT request_fingerprint, state, item_id, item_count,
                   is_legacy_operation, policy_revision, recovery_amount,
                   restored_stamina, before_max_stamina, before_stamina,
                   before_reserved_stamina, after_max_stamina, after_stamina,
                   after_reserved_stamina, before_assets_json, after_assets_json,
                   response_json, error_code, replay_until
            FROM player_stamina_recovery_operations
            WHERE user_id = @user_id
              AND request_fingerprint = @request_fingerprint
              AND is_legacy_operation
              AND (
                    state = 'pending' OR
                    (state <> 'pending' AND replay_until IS NOT NULL AND
                     replay_until >= @requested_at)
              )
            ORDER BY created_at DESC, transaction_id DESC
            LIMIT 1
            FOR UPDATE;
            """;
        await using var query = new NpgsqlCommand(sql, connection, transaction);
        query.Parameters.AddWithValue("user_id", userId);
        query.Parameters.AddWithValue("request_fingerprint", requestFingerprint);
        query.Parameters.AddWithValue("requested_at", requestedAtUtc.ToUniversalTime());
        await using var reader = await query.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? ReadStaminaRecoveryOperation(reader)
            : null;
    }

    private static async Task<StoredStaminaRecoveryOperation?>
        ReadStaminaRecoveryOperationAsync(
            NpgsqlConnection connection,
            NpgsqlTransaction transaction,
            long userId,
            string operationId,
            CancellationToken cancellationToken)
    {
        const string sql =
            """
            SELECT request_fingerprint, state, item_id, item_count,
                   is_legacy_operation, policy_revision, recovery_amount,
                   restored_stamina, before_max_stamina, before_stamina,
                   before_reserved_stamina, after_max_stamina, after_stamina,
                   after_reserved_stamina, before_assets_json, after_assets_json,
                   response_json, error_code, replay_until
            FROM player_stamina_recovery_operations
            WHERE user_id = @user_id
              AND operation_id = @operation_id
            FOR UPDATE;
            """;
        await using var query = new NpgsqlCommand(sql, connection, transaction);
        query.Parameters.AddWithValue("user_id", userId);
        query.Parameters.AddWithValue("operation_id", operationId);
        await using var reader = await query.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        return ReadStaminaRecoveryOperation(reader);
    }

    private static StoredStaminaRecoveryOperation ReadStaminaRecoveryOperation(
        NpgsqlDataReader reader) =>
        new(
            RequestFingerprint: reader.GetString(0),
            State: reader.GetString(1),
            // Null for a pure precious-coin recovery, which spends no item. Replay
            // answers from the stored response snapshot, so 0 here is inert.
            ItemId: reader.IsDBNull(2) ? 0 : reader.GetInt32(2),
            ItemCount: reader.IsDBNull(3) ? 0 : reader.GetInt32(3),
            BeforeStamina: ReadNullableStamina(reader, 8),
            AfterStamina: ReadNullableStamina(reader, 11),
            BeforeAssets: ReadNullableAssets(reader, 14),
            AfterAssets: ReadNullableAssets(reader, 15),
            ResponseJson: reader.IsDBNull(16) ? null : reader.GetString(16),
            ErrorCode: reader.IsDBNull(17) ? null : reader.GetString(17),
            IsLegacyOperation: reader.GetBoolean(4),
            ReplayUntilUtc: reader.IsDBNull(18)
                ? null
                : reader.GetFieldValue<DateTimeOffset>(18),
            PolicyRevision: reader.IsDBNull(5) ? null : reader.GetString(5),
            RecoveryAmount: reader.IsDBNull(6) ? null : reader.GetInt32(6),
            RestoredStamina: reader.IsDBNull(7) ? null : reader.GetInt32(7));

    private static async Task<StaminaRecoveryResult> CompleteFailureAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        StaminaRecoveryCommand command,
        BattleStaminaState beforeStamina,
        PlayerAssetBalances beforeAssets,
        StaminaRecoveryStatus status,
        string errorCode,
        int? recoveryAmount,
        CancellationToken cancellationToken)
    {
        var responseJson = StaminaRecoveryPolicy.BuildFailureSnapshot(errorCode);
        if (command.IsLegacyOperation)
        {
            const string deleteSql =
                """
                DELETE FROM player_stamina_recovery_operations
                WHERE user_id = @user_id
                  AND operation_id = @operation_id
                  AND request_fingerprint = @request_fingerprint
                  AND state = 'pending';
                """;
            await using var delete = new NpgsqlCommand(deleteSql, connection, transaction);
            delete.Parameters.AddWithValue("user_id", command.UserId);
            delete.Parameters.AddWithValue("operation_id", command.OperationId);
            delete.Parameters.AddWithValue("request_fingerprint", command.RequestFingerprint);
            if (await delete.ExecuteNonQueryAsync(cancellationToken) != 1)
            {
                throw new InvalidOperationException(
                    "The legacy stamina recovery operation could not be released.");
            }
        }
        else
        {
            const string updateSql =
                """
                UPDATE player_stamina_recovery_operations
                SET state = 'failed',
                    error_code = @error_code,
                    policy_revision = @policy_revision,
                    recovery_amount = @recovery_amount,
                    restored_stamina = 0,
                    replay_until = NULL,
                    before_max_stamina = @before_max_stamina,
                    before_stamina = @before_stamina,
                    before_reserved_stamina = @before_reserved_stamina,
                    after_max_stamina = @after_max_stamina,
                    after_stamina = @after_stamina,
                    after_reserved_stamina = @after_reserved_stamina,
                    before_assets_json = @before_assets_json,
                    after_assets_json = @after_assets_json,
                    response_json = @response_json,
                    completed_at = @completed_at
                WHERE user_id = @user_id
                  AND operation_id = @operation_id
                  AND request_fingerprint = @request_fingerprint
                  AND state = 'pending';
                """;
            await using var update = new NpgsqlCommand(updateSql, connection, transaction);
            update.Parameters.AddWithValue("error_code", errorCode);
            update.Parameters.AddWithValue("policy_revision", StaminaRecoveryPolicy.PolicyRevision);
            update.Parameters.Add("recovery_amount", NpgsqlTypes.NpgsqlDbType.Integer).Value =
                recoveryAmount is null ? DBNull.Value : recoveryAmount.Value;
            AddStaminaParameters(update, "before", beforeStamina);
            AddStaminaParameters(update, "after", beforeStamina);
            update.Parameters.AddWithValue(
                "before_assets_json",
                JsonSerializer.Serialize(beforeAssets));
            update.Parameters.AddWithValue(
                "after_assets_json",
                JsonSerializer.Serialize(beforeAssets));
            update.Parameters.AddWithValue("response_json", responseJson);
            update.Parameters.AddWithValue("completed_at", command.RequestedAtUtc.ToUniversalTime());
            update.Parameters.AddWithValue("user_id", command.UserId);
            update.Parameters.AddWithValue("operation_id", command.OperationId);
            update.Parameters.AddWithValue("request_fingerprint", command.RequestFingerprint);
            if (await update.ExecuteNonQueryAsync(cancellationToken) != 1)
            {
                throw new InvalidOperationException(
                    "The stamina recovery failure could not be persisted.");
            }
        }

        return new StaminaRecoveryResult(
            status,
            responseJson,
            beforeStamina,
            beforeStamina,
            beforeAssets,
            beforeAssets,
            errorCode);
    }

    private static async Task CompleteStaminaRecoveryOperationAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        StaminaRecoveryCommand command,
        BattleStaminaState beforeStamina,
        BattleStaminaState afterStamina,
        PlayerAssetBalances beforeAssets,
        PlayerAssetBalances afterAssets,
        string responseJson,
        int recoveryAmount,
        int restoredStamina,
        CancellationToken cancellationToken)
    {
        const string sql =
            """
            UPDATE player_stamina_recovery_operations
            SET state = 'completed',
                policy_revision = @policy_revision,
                recovery_amount = @recovery_amount,
                restored_stamina = @restored_stamina,
                replay_until = @replay_until,
                before_max_stamina = @before_max_stamina,
                before_stamina = @before_stamina,
                before_reserved_stamina = @before_reserved_stamina,
                after_max_stamina = @after_max_stamina,
                after_stamina = @after_stamina,
                after_reserved_stamina = @after_reserved_stamina,
                before_assets_json = @before_assets_json,
                after_assets_json = @after_assets_json,
                response_json = @response_json,
                completed_at = @completed_at
            WHERE user_id = @user_id
              AND operation_id = @operation_id
              AND request_fingerprint = @request_fingerprint
              AND state = 'pending';
            """;
        await using var update = new NpgsqlCommand(sql, connection, transaction);
        update.Parameters.AddWithValue("policy_revision", StaminaRecoveryPolicy.PolicyRevision);
        update.Parameters.AddWithValue("recovery_amount", recoveryAmount);
        update.Parameters.AddWithValue("restored_stamina", restoredStamina);
        update.Parameters.Add("replay_until", NpgsqlTypes.NpgsqlDbType.TimestampTz).Value =
            command.IsLegacyOperation
                ? command.RequestedAtUtc.ToUniversalTime() + StaminaRecoveryPolicy.LegacyReplayWindow
                : DBNull.Value;
        AddStaminaParameters(update, "before", beforeStamina);
        AddStaminaParameters(update, "after", afterStamina);
        update.Parameters.AddWithValue(
            "before_assets_json",
            JsonSerializer.Serialize(beforeAssets));
        update.Parameters.AddWithValue(
            "after_assets_json",
            JsonSerializer.Serialize(afterAssets));
        update.Parameters.AddWithValue("response_json", responseJson);
        update.Parameters.AddWithValue("completed_at", command.RequestedAtUtc.ToUniversalTime());
        update.Parameters.AddWithValue("user_id", command.UserId);
        update.Parameters.AddWithValue("operation_id", command.OperationId);
        update.Parameters.AddWithValue("request_fingerprint", command.RequestFingerprint);
        if (await update.ExecuteNonQueryAsync(cancellationToken) != 1)
        {
            throw new InvalidOperationException(
                "The stamina recovery operation could not be completed.");
        }
    }

    private static StaminaRecoveryResult ReplayStaminaRecovery(
        StoredStaminaRecoveryOperation stored,
        string requestFingerprint)
    {
        if (!string.Equals(
                stored.RequestFingerprint,
                requestFingerprint,
                StringComparison.Ordinal))
        {
            return RecoveryResult(StaminaRecoveryStatus.Conflict);
        }

        return stored.State switch
        {
            "completed" => new StaminaRecoveryResult(
                StaminaRecoveryStatus.Replayed,
                stored.ResponseJson,
                stored.BeforeStamina,
                stored.AfterStamina,
                stored.BeforeAssets,
                stored.AfterAssets,
                null),
            "failed" => new StaminaRecoveryResult(
                ResolveFailureStatus(stored.ErrorCode),
                stored.ResponseJson,
                stored.BeforeStamina,
                stored.AfterStamina,
                stored.BeforeAssets,
                stored.AfterAssets,
                stored.ErrorCode),
            "pending" => RecoveryResult(StaminaRecoveryStatus.OperationInProgress),
            _ => throw new InvalidOperationException(
                "The persisted stamina recovery operation has an invalid state.")
        };
    }

    private static BattleStaminaState? ReadNullableStamina(
        NpgsqlDataReader reader,
        int startOrdinal)
    {
        if (reader.IsDBNull(startOrdinal) ||
            reader.IsDBNull(startOrdinal + 1) ||
            reader.IsDBNull(startOrdinal + 2))
        {
            return null;
        }

        return new BattleStaminaState(
            reader.GetInt32(startOrdinal),
            reader.GetInt32(startOrdinal + 1),
            reader.GetInt32(startOrdinal + 2));
    }

    private static PlayerAssetBalances? ReadNullableAssets(
        NpgsqlDataReader reader,
        int ordinal)
    {
        if (reader.IsDBNull(ordinal))
        {
            return null;
        }

        return JsonSerializer.Deserialize<PlayerAssetBalances>(
                   reader.GetString(ordinal),
                   new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
               ?? throw new InvalidOperationException(
                   "The stamina recovery asset snapshot could not be read.");
    }

    private static void AddStaminaParameters(
        NpgsqlCommand command,
        string prefix,
        BattleStaminaState stamina)
    {
        command.Parameters.AddWithValue($"{prefix}_max_stamina", stamina.MaxStamina);
        command.Parameters.AddWithValue($"{prefix}_stamina", stamina.CurrentStamina);
        command.Parameters.AddWithValue($"{prefix}_reserved_stamina", stamina.ReservedStamina);
    }

    private static StaminaRecoveryResult RecoveryResult(StaminaRecoveryStatus status) =>
        new(status, null, null, null, null, null, null);

    private static UnitRankUpResult RankUpResult(UnitRankUpStatus status) =>
        new(status, null, null, null, null, null, null, null);

    private static StaminaRecoveryStatus ResolveFailureStatus(string? errorCode) =>
        errorCode switch
        {
            StaminaRecoveryPolicy.ItemNotOwnedErrorCode => StaminaRecoveryStatus.InsufficientItem,
            StaminaRecoveryPolicy.PreciousCoinShortageErrorCode =>
                StaminaRecoveryStatus.InsufficientPreciousCoin,
            StaminaRecoveryPolicy.StaminaFullErrorCode => StaminaRecoveryStatus.StaminaFull,
            StaminaRecoveryPolicy.UnsupportedErrorCode => StaminaRecoveryStatus.Unsupported,
            _ => StaminaRecoveryStatus.Failed
        };

    private static Task<bool> LockAuthorizedPlayerAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        UnitSkillLevelUpCommand command,
        CancellationToken cancellationToken) =>
        LockAuthorizedPlayerAsync(
            connection,
            transaction,
            command.UserId,
            command.AccessToken,
            command.SessionId,
            command.DeviceUuid,
            cancellationToken);

    private static Task<bool> LockAuthorizedPlayerAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        UnitExpItemUseCommand command,
        CancellationToken cancellationToken) =>
        LockAuthorizedPlayerAsync(
            connection,
            transaction,
            command.UserId,
            command.AccessToken,
            command.SessionId,
            command.DeviceUuid,
            cancellationToken);

    private static Task<bool> LockAuthorizedPlayerAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        UnitRankUpCommand command,
        CancellationToken cancellationToken) =>
        LockAuthorizedPlayerAsync(
            connection,
            transaction,
            command.UserId,
            command.AccessToken,
            command.SessionId,
            command.DeviceUuid,
            cancellationToken);

    private static Task<bool> LockAuthorizedPlayerAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        UnitPromotionCommand command,
        CancellationToken cancellationToken) =>
        LockAuthorizedPlayerAsync(
            connection,
            transaction,
            command.UserId,
            command.AccessToken,
            command.SessionId,
            command.DeviceUuid,
            cancellationToken);

    private static Task<bool> LockAuthorizedPlayerAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        StaminaRecoveryCommand command,
        CancellationToken cancellationToken) =>
        LockAuthorizedPlayerAsync(
            connection,
            transaction,
            command.UserId,
            command.AccessToken,
            command.SessionId,
            command.DeviceUuid,
            cancellationToken);

    private static Task<bool> LockAuthorizedPlayerAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        OrdinaryBattleSkipCommand command,
        CancellationToken cancellationToken) =>
        LockAuthorizedPlayerAsync(
            connection,
            transaction,
            command.UserId,
            command.PlayerSnapshot.AccessToken,
            command.SessionId,
            command.PlayerSnapshot.DeviceUuid,
            cancellationToken);

    private static async Task<bool> LockAuthorizedPlayerAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long userId,
        string accessToken,
        string sessionId,
        string deviceUuid,
        CancellationToken cancellationToken)
    {
        const string sql =
            """
            SELECT 1
            FROM players
            WHERE user_id = @user_id
              AND access_token = @access_token
              AND session_id = @session_id
              AND device_uuid = @device_uuid
            FOR UPDATE;
            """;
        await using var query = new NpgsqlCommand(sql, connection, transaction);
        query.Parameters.AddWithValue("user_id", userId);
        query.Parameters.AddWithValue("access_token", accessToken);
        query.Parameters.AddWithValue("session_id", sessionId);
        query.Parameters.AddWithValue("device_uuid", deviceUuid);
        return await query.ExecuteScalarAsync(cancellationToken) is not null;
    }

    private static async Task<PlayerUnitRecord?> LockOwnedUnitForExpItemUseAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long userId,
        int unitId,
        CancellationToken cancellationToken)
    {
        const string sql =
            """
            SELECT
                unit_id,
                got_at,
                level,
                exp,
                promotion_level,
                unit_rank,
                skill_max_step,
                is_view_promotion,
                synonym_max_hp,
                synonym_attack
            FROM player_units
            WHERE user_id = @user_id
              AND unit_id = @unit_id
            FOR UPDATE;
            """;
        await using var query = new NpgsqlCommand(sql, connection, transaction);
        query.Parameters.AddWithValue("user_id", userId);
        query.Parameters.AddWithValue("unit_id", unitId);
        await using var reader = await query.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? ReadPlayerUnit(reader)
            : null;
    }

    private static PlayerUnitRecord ReadPlayerUnit(NpgsqlDataReader reader) =>
        new(
            reader.GetInt32(reader.GetOrdinal("unit_id")),
            reader.GetFieldValue<DateTimeOffset>(reader.GetOrdinal("got_at")),
            reader.GetInt32(reader.GetOrdinal("level")),
            reader.GetInt32(reader.GetOrdinal("exp")),
            reader.GetInt32(reader.GetOrdinal("promotion_level")),
            reader.GetInt32(reader.GetOrdinal("unit_rank")),
            reader.GetInt32(reader.GetOrdinal("skill_max_step")),
            reader.GetBoolean(reader.GetOrdinal("is_view_promotion")),
            reader.GetInt32(reader.GetOrdinal("synonym_max_hp")),
            reader.GetInt32(reader.GetOrdinal("synonym_attack")));

    private static async Task<PlayerUnitSkillRecord?> LockUnitSkillAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        UnitSkillLevelUpCommand command,
        CancellationToken cancellationToken)
    {
        const string selectSql =
            """
            SELECT skill_id, skill_level
            FROM player_unit_skills
            WHERE user_id = @user_id
              AND unit_id = @unit_id
              AND learning_type = @learning_type
              AND skill_slot = @skill_slot
            FOR UPDATE;
            """;
        await using var select = new NpgsqlCommand(selectSql, connection, transaction);
        select.Parameters.AddWithValue("user_id", command.UserId);
        select.Parameters.AddWithValue("unit_id", command.UnitId);
        select.Parameters.AddWithValue("learning_type", command.LearningType);
        select.Parameters.AddWithValue("skill_slot", command.SkillSlot);
        await using var reader = await select.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        return new PlayerUnitSkillRecord(
            command.UnitId,
            command.LearningType,
            command.SkillSlot,
            reader.GetInt32(0),
            reader.GetInt32(1));
    }

    private async Task<long> LockSkillPointBalanceAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long userId,
        CancellationToken cancellationToken)
    {
        var assets = await playerAssets.ReadInTransactionAsync(
            connection,
            transaction,
            userId,
            lockForUpdate: true,
            cancellationToken);
        return assets.SkillPoints;
    }

    private async Task DebitSkillPointsAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        UnitSkillLevelUpBatchCommand command,
        CancellationToken cancellationToken)
    {
        var inserted = await playerAssets.InsertLedgerEntriesInTransactionAsync(
            connection,
            transaction,
            [
                new PlayerAssetLedgerEntry(
                    null,
                    command.UserId,
                    UnitSkillLevelUpProgressionPolicy.BuildAssetSourceKey(
                        command.OperationId),
                    UnitSkillLevelUpProgressionPolicy.Operation,
                    command.AssetSourceId,
                    UnitSkillLevelUpProgressionPolicy.SkillPointAssortmentType,
                    0,
                    -command.TotalSkillPoints,
                    command.RequestedAtUtc)
            ],
            ignoreDuplicates: false,
            cancellationToken);
        if (inserted != 1)
        {
            throw new InvalidOperationException("The skill point debit ledger row could not be inserted.");
        }
    }

    private static async Task WriteUnitSkillLevelAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        UnitSkillLevelUpCommand command,
        PlayerUnitSkillRecord? currentSkill,
        PlayerUnitSkillRecord afterSkill,
        CancellationToken cancellationToken)
    {
        if (currentSkill is null)
        {
            const string insertSql =
                """
                INSERT INTO player_unit_skills
                    (user_id, unit_id, learning_type, skill_slot, skill_id,
                     skill_level, updated_at)
                VALUES
                    (@user_id, @unit_id, @learning_type, @skill_slot, @skill_id,
                     @after_level, @updated_at);
                """;
            await using var insert = new NpgsqlCommand(insertSql, connection, transaction);
            insert.Parameters.AddWithValue("user_id", command.UserId);
            insert.Parameters.AddWithValue("unit_id", command.UnitId);
            insert.Parameters.AddWithValue("learning_type", command.LearningType);
            insert.Parameters.AddWithValue("skill_slot", command.SkillSlot);
            insert.Parameters.AddWithValue("skill_id", command.SkillId);
            insert.Parameters.AddWithValue("after_level", afterSkill.SkillLevel);
            insert.Parameters.AddWithValue("updated_at", command.RequestedAtUtc);
            if (await insert.ExecuteNonQueryAsync(cancellationToken) != 1)
            {
                throw new InvalidOperationException("The unit skill row could not be inserted.");
            }

            return;
        }

        const string sql =
            """
            UPDATE player_unit_skills
            SET skill_level = @after_level,
                updated_at = @updated_at
            WHERE user_id = @user_id
              AND unit_id = @unit_id
              AND learning_type = @learning_type
              AND skill_slot = @skill_slot
              AND skill_id = @skill_id
              AND skill_level = @before_level;
            """;
        await using var update = new NpgsqlCommand(sql, connection, transaction);
        update.Parameters.AddWithValue("user_id", command.UserId);
        update.Parameters.AddWithValue("unit_id", command.UnitId);
        update.Parameters.AddWithValue("learning_type", command.LearningType);
        update.Parameters.AddWithValue("skill_slot", command.SkillSlot);
        update.Parameters.AddWithValue("skill_id", command.SkillId);
        update.Parameters.AddWithValue("before_level", command.BeforeLevel);
        update.Parameters.AddWithValue("after_level", afterSkill.SkillLevel);
        update.Parameters.AddWithValue("updated_at", command.RequestedAtUtc);
        if (await update.ExecuteNonQueryAsync(cancellationToken) != 1)
        {
            throw new InvalidOperationException("The locked unit skill row changed unexpectedly.");
        }
    }

    private static async Task InsertUnitSkillLevelUpOperationAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        UnitSkillLevelUpBatchCommand command,
        string responseJson,
        DateTimeOffset completedAtUtc,
        CancellationToken cancellationToken)
    {
        const string sql =
            """
            INSERT INTO player_unit_skill_level_up_operations
                (transaction_id, user_id, operation_id, request_fingerprint,
                 is_legacy_operation, replay_until, rule_revision,
                 rule_snapshot_json, rule_fingerprint, unit_id, learning_type,
                 skill_slot, skill_id, before_level, after_level, use_skill_pt,
                 entry_count, response_json, created_at)
            VALUES
                (@transaction_id, @user_id, @operation_id, @request_fingerprint,
                 @is_legacy_operation, @replay_until, @rule_revision,
                 @rule_snapshot_json, @rule_fingerprint, @unit_id, @learning_type,
                 @skill_slot, @skill_id, @before_level, @after_level, @use_skill_pt,
                 @entry_count, @response_json, @created_at);
            """;
        await using var insert = new NpgsqlCommand(sql, connection, transaction);
        insert.Parameters.AddWithValue("transaction_id", Guid.NewGuid());
        insert.Parameters.AddWithValue("user_id", command.UserId);
        insert.Parameters.AddWithValue("operation_id", command.OperationId);
        insert.Parameters.AddWithValue("request_fingerprint", command.RequestFingerprint);
        insert.Parameters.AddWithValue("is_legacy_operation", command.IsLegacyOperation);
        insert.Parameters.Add("replay_until", NpgsqlTypes.NpgsqlDbType.TimestampTz).Value =
            command.IsLegacyOperation
                ? completedAtUtc + UnitSkillLevelUpProgressionPolicy.LegacyReplayWindow
                : DBNull.Value;
        insert.Parameters.AddWithValue("rule_revision", UnitSkillLevelUpCatalog.RevisionId);
        insert.Parameters.Add("rule_snapshot_json", NpgsqlTypes.NpgsqlDbType.Jsonb).Value =
            UnitSkillLevelUpBatchPolicy.SerializeRuleSnapshot(command);
        insert.Parameters.AddWithValue(
            "rule_fingerprint",
            UnitSkillLevelUpBatchPolicy.BuildRuleFingerprint(command));
        insert.Parameters.AddWithValue("unit_id", command.UnitId);
        var singleEntry = command.Entries.Count == 1 ? command.Entries[0] : null;
        insert.Parameters.Add("learning_type", NpgsqlTypes.NpgsqlDbType.Integer).Value =
            singleEntry is null ? DBNull.Value : singleEntry.LearningType;
        insert.Parameters.Add("skill_slot", NpgsqlTypes.NpgsqlDbType.Integer).Value =
            singleEntry is null ? DBNull.Value : singleEntry.SkillSlot;
        insert.Parameters.Add("skill_id", NpgsqlTypes.NpgsqlDbType.Integer).Value =
            singleEntry is null ? DBNull.Value : singleEntry.SkillId;
        insert.Parameters.Add("before_level", NpgsqlTypes.NpgsqlDbType.Integer).Value =
            singleEntry is null ? DBNull.Value : singleEntry.BeforeLevel;
        insert.Parameters.Add("after_level", NpgsqlTypes.NpgsqlDbType.Integer).Value =
            singleEntry is null ? DBNull.Value : singleEntry.AfterLevel;
        insert.Parameters.AddWithValue("use_skill_pt", command.TotalSkillPoints);
        insert.Parameters.AddWithValue("entry_count", command.Entries.Count);
        insert.Parameters.AddWithValue("response_json", responseJson);
        insert.Parameters.AddWithValue("created_at", completedAtUtc);
        if (await insert.ExecuteNonQueryAsync(cancellationToken) != 1)
        {
            throw new InvalidOperationException(
                "The unit skill level-up operation could not be inserted.");
        }
    }

    private static async Task<StoredUnitSkillLevelUpOperation?> ReadUnitSkillLevelUpOperationAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long userId,
        string operationId,
        CancellationToken cancellationToken)
    {
        const string sql =
            """
            SELECT request_fingerprint, response_json, is_legacy_operation,
                   created_at, replay_until, rule_snapshot_json::text
            FROM player_unit_skill_level_up_operations
            WHERE user_id = @user_id
              AND operation_id = @operation_id
            FOR UPDATE;
            """;
        await using var query = new NpgsqlCommand(sql, connection, transaction);
        query.Parameters.AddWithValue("user_id", userId);
        query.Parameters.AddWithValue("operation_id", operationId);
        await using var reader = await query.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? ReadUnitSkillLevelUpOperation(reader)
            : null;
    }

    private static async Task<StoredUnitSkillLevelUpOperation?>
        ReadLegacyUnitSkillLevelUpOperationAsync(
            NpgsqlConnection connection,
            NpgsqlTransaction transaction,
            long userId,
            string requestFingerprint,
            DateTimeOffset evaluatedAtUtc,
            CancellationToken cancellationToken)
    {
        const string sql =
            """
            SELECT request_fingerprint, response_json, is_legacy_operation,
                   created_at, replay_until, rule_snapshot_json::text
            FROM player_unit_skill_level_up_operations
            WHERE user_id = @user_id
              AND request_fingerprint = @request_fingerprint
              AND is_legacy_operation
              AND replay_until >= @evaluated_at
            ORDER BY created_at DESC, transaction_id DESC
            LIMIT 1
            FOR UPDATE;
            """;
        await using var query = new NpgsqlCommand(sql, connection, transaction);
        query.Parameters.AddWithValue("user_id", userId);
        query.Parameters.AddWithValue("request_fingerprint", requestFingerprint);
        query.Parameters.AddWithValue("evaluated_at", evaluatedAtUtc);
        await using var reader = await query.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? ReadUnitSkillLevelUpOperation(reader)
            : null;
    }

    private static StoredUnitSkillLevelUpOperation ReadUnitSkillLevelUpOperation(
        NpgsqlDataReader reader)
    {
        return new StoredUnitSkillLevelUpOperation(
            reader.GetString(0),
            reader.GetString(1),
            reader.GetBoolean(2),
            reader.GetFieldValue<DateTimeOffset>(3),
            reader.IsDBNull(4) ? null : reader.GetFieldValue<DateTimeOffset>(4),
            reader.GetString(5));
    }

    private static async Task<string?> ReadSkillTransactionResponseAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long userId,
        string requestFingerprint,
        bool lockForUpdate,
        CancellationToken cancellationToken)
    {
        const string sql =
            """
            SELECT response_json
            FROM player_skill_transactions
            WHERE user_id = @user_id
              AND request_fingerprint = @request_fingerprint
            """;
        await using var query = new NpgsqlCommand(
            string.Concat(sql, lockForUpdate ? " FOR UPDATE;" : ";"),
            connection,
            transaction);
        query.Parameters.AddWithValue("user_id", userId);
        query.Parameters.AddWithValue("request_fingerprint", requestFingerprint);
        return await query.ExecuteScalarAsync(cancellationToken) as string;
    }

    private async Task DebitExpItemsAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        UnitExpItemUseCommand command,
        CancellationToken cancellationToken)
    {
        var ledgerEntries = command.Items
            .Select(line =>
                new PlayerAssetLedgerEntry(
                    null,
                    command.UserId,
                    UnitExpItemProgressionPolicy.BuildAssetSourceKey(
                        command.OperationId,
                        line.ItemId),
                    UnitExpItemProgressionPolicy.Operation,
                    command.UnitId,
                    UnitExpItemProgressionPolicy.ItemAssortmentType,
                    line.ItemId,
                    -line.ItemCount,
                    command.RequestedAtUtc))
            .ToArray();
        var inserted = await playerAssets.InsertLedgerEntriesInTransactionAsync(
            connection,
            transaction,
            ledgerEntries,
            ignoreDuplicates: false,
            cancellationToken);
        if (inserted != ledgerEntries.Length)
        {
            throw new InvalidOperationException("The EXP-item debit ledger rows could not be inserted.");
        }
    }

    private static async Task<PlayerUnitRecord> UpdateUnitForExpItemUseAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long userId,
        PlayerUnitRecord beforeUnit,
        PlayerUnitRecord afterUnit,
        CancellationToken cancellationToken)
    {
        const string sql =
            """
            UPDATE player_units
            SET level = @after_level,
                exp = @after_exp
            WHERE user_id = @user_id
              AND unit_id = @unit_id
              AND level = @before_level
              AND exp = @before_exp
            RETURNING
                unit_id,
                got_at,
                level,
                exp,
                promotion_level,
                unit_rank,
                skill_max_step,
                is_view_promotion,
                synonym_max_hp,
                synonym_attack;
            """;
        await using var update = new NpgsqlCommand(sql, connection, transaction);
        update.Parameters.AddWithValue("user_id", userId);
        update.Parameters.AddWithValue("unit_id", beforeUnit.UnitId);
        update.Parameters.AddWithValue("before_level", beforeUnit.Level);
        update.Parameters.AddWithValue("before_exp", beforeUnit.Exp);
        update.Parameters.AddWithValue("after_level", afterUnit.Level);
        update.Parameters.AddWithValue("after_exp", afterUnit.Exp);
        await using var reader = await update.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            throw new InvalidOperationException("The locked EXP-item unit row changed unexpectedly.");
        }

        return ReadPlayerUnit(reader);
    }

    private static async Task InsertUnitExpItemTransactionAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        UnitExpItemUseCommand command,
        PlayerUnitRecord beforeUnit,
        PlayerUnitRecord afterUnit,
        int creditedExperience,
        string responseJson,
        DateTimeOffset completedAtUtc,
        CancellationToken cancellationToken)
    {
        const string sql =
            """
            INSERT INTO player_unit_exp_item_operations
                (transaction_id, user_id, operation_id, request_fingerprint,
                 is_legacy_operation, replay_until, rule_revision, unit_id,
                 item_lines, credited_exp, before_level, before_exp,
                 after_level, after_exp, response_json, created_at)
            VALUES
                (@transaction_id, @user_id, @operation_id, @request_fingerprint,
                 @is_legacy_operation, @replay_until, @rule_revision, @unit_id,
                 @item_lines::jsonb, @credited_exp, @before_level, @before_exp,
                 @after_level, @after_exp, @response_json, @created_at);
            """;
        await using var insert = new NpgsqlCommand(sql, connection, transaction);
        insert.Parameters.AddWithValue("transaction_id", Guid.NewGuid());
        insert.Parameters.AddWithValue("user_id", command.UserId);
        insert.Parameters.AddWithValue("operation_id", command.OperationId);
        insert.Parameters.AddWithValue("request_fingerprint", command.RequestFingerprint);
        insert.Parameters.AddWithValue("is_legacy_operation", command.IsLegacyOperation);
        insert.Parameters.Add("replay_until", NpgsqlTypes.NpgsqlDbType.TimestampTz).Value =
            command.IsLegacyOperation
                ? completedAtUtc +
                  UnitExpItemProgressionPolicy.LegacyReplayWindow
                : DBNull.Value;
        insert.Parameters.AddWithValue("rule_revision", UnitExpItemProgressionPolicy.Revision);
        insert.Parameters.AddWithValue("unit_id", command.UnitId);
        insert.Parameters.AddWithValue("item_lines", JsonSerializer.Serialize(command.Items));
        insert.Parameters.AddWithValue("credited_exp", creditedExperience);
        insert.Parameters.AddWithValue("before_level", beforeUnit.Level);
        insert.Parameters.AddWithValue("before_exp", beforeUnit.Exp);
        insert.Parameters.AddWithValue("after_level", afterUnit.Level);
        insert.Parameters.AddWithValue("after_exp", afterUnit.Exp);
        insert.Parameters.AddWithValue("response_json", responseJson);
        insert.Parameters.AddWithValue("created_at", completedAtUtc);
        if (await insert.ExecuteNonQueryAsync(cancellationToken) != 1)
        {
            throw new InvalidOperationException("The unit EXP-item transaction could not be inserted.");
        }
    }

    private static async Task<StoredUnitExpItemUseOperation?> ReadUnitExpItemOperationAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long userId,
        string operationId,
        CancellationToken cancellationToken)
    {
        const string sql =
            """
            SELECT request_fingerprint, response_json, is_legacy_operation,
                   created_at, replay_until
            FROM player_unit_exp_item_operations
            WHERE user_id = @user_id
              AND operation_id = @operation_id
            FOR UPDATE;
            """;
        await using var query = new NpgsqlCommand(sql, connection, transaction);
        query.Parameters.AddWithValue("user_id", userId);
        query.Parameters.AddWithValue("operation_id", operationId);
        await using var reader = await query.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? ReadUnitExpItemOperation(reader)
            : null;
    }

    private static async Task<StoredUnitExpItemUseOperation?>
        ReadLegacyUnitExpItemOperationAsync(
            NpgsqlConnection connection,
            NpgsqlTransaction transaction,
            long userId,
            string requestFingerprint,
            DateTimeOffset requestedAtUtc,
            CancellationToken cancellationToken)
    {
        const string sql =
            """
            SELECT request_fingerprint, response_json, is_legacy_operation,
                   created_at, replay_until
            FROM player_unit_exp_item_operations
            WHERE user_id = @user_id
              AND request_fingerprint = @request_fingerprint
              AND is_legacy_operation
              AND replay_until >= @requested_at
            ORDER BY created_at DESC, transaction_id DESC
            LIMIT 1
            FOR UPDATE;
            """;
        await using var query = new NpgsqlCommand(sql, connection, transaction);
        query.Parameters.AddWithValue("user_id", userId);
        query.Parameters.AddWithValue("request_fingerprint", requestFingerprint);
        query.Parameters.AddWithValue("requested_at", requestedAtUtc.ToUniversalTime());
        await using var reader = await query.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? ReadUnitExpItemOperation(reader)
            : null;
    }

    private static StoredUnitExpItemUseOperation ReadUnitExpItemOperation(
        NpgsqlDataReader reader) =>
        new(
            reader.GetString(0),
            reader.GetString(1),
            reader.GetBoolean(2),
            reader.GetFieldValue<DateTimeOffset>(3),
            reader.IsDBNull(4) ? null : reader.GetFieldValue<DateTimeOffset>(4));

    private async Task DebitRankUpMaterialsAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        UnitRankUpCommand command,
        IReadOnlyList<UnitRankUpMaterialDebit> debits,
        CancellationToken cancellationToken)
    {
        var entries = debits
            .OrderBy(debit => debit.ItemId)
            .Select(debit => new PlayerAssetLedgerEntry(
                null,
                command.UserId,
                UnitRankUpProgressionPolicy.BuildMaterialAssetSourceKey(
                    command.OperationId,
                    debit.ItemId),
                UnitRankUpProgressionPolicy.Operation,
                command.UnitId,
                debit.AssortmentType,
                debit.ItemId,
                -debit.Count,
                command.RequestedAtUtc))
            .ToArray();
        var inserted = await playerAssets.InsertLedgerEntriesInTransactionAsync(
            connection,
            transaction,
            entries,
            ignoreDuplicates: false,
            cancellationToken);
        if (inserted != entries.Length)
        {
            throw new InvalidOperationException(
                "The Rank-up material debit ledger rows could not be inserted.");
        }
    }

    private static async Task<PlayerUnitRecord> UpdateUnitForRankUpAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        UnitRankUpCommand command,
        UnitRankUpRule rule,
        CancellationToken cancellationToken)
    {
        const string sql =
            """
            UPDATE player_units
            SET unit_rank = @after_rank
            WHERE user_id = @user_id
              AND unit_id = @unit_id
              AND unit_rank = @before_rank
            RETURNING
                unit_id,
                got_at,
                level,
                exp,
                promotion_level,
                unit_rank,
                skill_max_step,
                is_view_promotion,
                synonym_max_hp,
                synonym_attack;
            """;
        await using var update = new NpgsqlCommand(sql, connection, transaction);
        update.Parameters.AddWithValue("user_id", command.UserId);
        update.Parameters.AddWithValue("unit_id", command.UnitId);
        update.Parameters.AddWithValue("before_rank", rule.BeforeRank);
        update.Parameters.AddWithValue("after_rank", rule.AfterRank);
        await using var reader = await update.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            throw new InvalidOperationException(
                "The locked Rank-up unit row changed unexpectedly.");
        }

        return ReadPlayerUnit(reader);
    }

    private static async Task InsertUnitRankUpOperationAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        UnitRankUpCommand command,
        UnitRankUpRule rule,
        IReadOnlyList<UnitRankUpMaterialDebit> debits,
        PlayerUnitRecord beforeUnit,
        PlayerUnitRecord afterUnit,
        string responseJson,
        DateTimeOffset completedAtUtc,
        CancellationToken cancellationToken)
    {
        const string sql =
            """
            INSERT INTO player_unit_rank_up_operations
                (transaction_id, user_id, operation_id, request_fingerprint,
                 is_legacy_operation, replay_until, rule_revision,
                 rule_snapshot_json, rule_fingerprint, material_debit_json,
                 unit_id, before_rank, after_rank, response_json, created_at)
            VALUES
                (@transaction_id, @user_id, @operation_id, @request_fingerprint,
                 @is_legacy_operation, @replay_until, @rule_revision,
                 @rule_snapshot_json, @rule_fingerprint, @material_debit_json,
                 @unit_id, @before_rank, @after_rank, @response_json, @created_at);
            """;
        await using var insert = new NpgsqlCommand(sql, connection, transaction);
        insert.Parameters.AddWithValue("transaction_id", Guid.NewGuid());
        insert.Parameters.AddWithValue("user_id", command.UserId);
        insert.Parameters.AddWithValue("operation_id", command.OperationId);
        insert.Parameters.AddWithValue("request_fingerprint", command.RequestFingerprint);
        insert.Parameters.AddWithValue("is_legacy_operation", command.IsLegacyOperation);
        insert.Parameters.Add("replay_until", NpgsqlTypes.NpgsqlDbType.TimestampTz).Value =
            command.IsLegacyOperation
                ? completedAtUtc + UnitRankUpProgressionPolicy.LegacyReplayWindow
                : DBNull.Value;
        insert.Parameters.AddWithValue("rule_revision", UnitRankUpCatalog.RevisionId);
        insert.Parameters.Add("rule_snapshot_json", NpgsqlTypes.NpgsqlDbType.Jsonb).Value =
            UnitRankUpProgressionPolicy.SerializeRuleSnapshot(rule);
        insert.Parameters.AddWithValue(
            "rule_fingerprint",
            UnitRankUpProgressionPolicy.BuildRuleFingerprint(rule));
        insert.Parameters.Add("material_debit_json", NpgsqlTypes.NpgsqlDbType.Jsonb).Value =
            UnitRankUpProgressionPolicy.SerializeMaterialDebits(debits);
        insert.Parameters.AddWithValue("unit_id", command.UnitId);
        insert.Parameters.AddWithValue("before_rank", beforeUnit.UnitRank);
        insert.Parameters.AddWithValue("after_rank", afterUnit.UnitRank);
        insert.Parameters.AddWithValue("response_json", responseJson);
        insert.Parameters.AddWithValue("created_at", completedAtUtc);
        if (await insert.ExecuteNonQueryAsync(cancellationToken) != 1)
        {
            throw new InvalidOperationException(
                "The unit Rank-up operation could not be inserted.");
        }
    }

    private static async Task<StoredUnitRankUpOperation?> ReadUnitRankUpOperationAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long userId,
        string operationId,
        CancellationToken cancellationToken)
    {
        const string sql =
            """
            SELECT request_fingerprint, response_json, is_legacy_operation,
                   created_at, replay_until, rule_snapshot_json::text,
                   material_debit_json::text
            FROM player_unit_rank_up_operations
            WHERE user_id = @user_id
              AND operation_id = @operation_id
            FOR UPDATE;
            """;
        await using var query = new NpgsqlCommand(sql, connection, transaction);
        query.Parameters.AddWithValue("user_id", userId);
        query.Parameters.AddWithValue("operation_id", operationId);
        await using var reader = await query.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? ReadUnitRankUpOperation(reader)
            : null;
    }

    private static async Task<StoredUnitRankUpOperation?> ReadLegacyUnitRankUpOperationAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long userId,
        string requestFingerprint,
        DateTimeOffset requestedAtUtc,
        CancellationToken cancellationToken)
    {
        const string sql =
            """
            SELECT request_fingerprint, response_json, is_legacy_operation,
                   created_at, replay_until, rule_snapshot_json::text,
                   material_debit_json::text
            FROM player_unit_rank_up_operations
            WHERE user_id = @user_id
              AND request_fingerprint = @request_fingerprint
              AND is_legacy_operation
              AND replay_until >= @requested_at
            ORDER BY created_at DESC, transaction_id DESC
            LIMIT 1
            FOR UPDATE;
            """;
        await using var query = new NpgsqlCommand(sql, connection, transaction);
        query.Parameters.AddWithValue("user_id", userId);
        query.Parameters.AddWithValue("request_fingerprint", requestFingerprint);
        query.Parameters.AddWithValue("requested_at", requestedAtUtc.ToUniversalTime());
        await using var reader = await query.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? ReadUnitRankUpOperation(reader)
            : null;
    }

    private static StoredUnitRankUpOperation ReadUnitRankUpOperation(NpgsqlDataReader reader)
    {
        var rule = JsonSerializer.Deserialize<UnitRankUpRule>(
            reader.GetString(5),
            RankUpJsonOptions) ?? throw new InvalidOperationException(
            "A stored unit Rank-up operation has no rule snapshot.");
        var debits = JsonSerializer.Deserialize<IReadOnlyList<UnitRankUpMaterialDebit>>(
            reader.GetString(6),
            RankUpJsonOptions) ?? throw new InvalidOperationException(
            "A stored unit Rank-up operation has no material debit snapshot.");
        return new StoredUnitRankUpOperation(
            reader.GetString(0),
            reader.GetString(1),
            reader.GetBoolean(2),
            reader.GetFieldValue<DateTimeOffset>(3),
            reader.IsDBNull(4) ? null : reader.GetFieldValue<DateTimeOffset>(4),
            rule,
            debits);
    }

    private async Task<IReadOnlyDictionary<int, long>> LockPromotionMaterialBalancesAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long userId,
        UnitPromotionRule rule,
        CancellationToken cancellationToken)
    {
        var assets = await playerAssets.ReadInTransactionAsync(
            connection,
            transaction,
            userId,
            lockForUpdate: true,
            cancellationToken);
        var materialIds = rule.Materials
            .Select(material => (long)material.ItemId)
            .ToHashSet();
        return assets.Items
            .Where(item => materialIds.Contains(item.ItemId))
            .ToDictionary(item => checked((int)item.ItemId), item => item.Amount);
    }

    private async Task DebitPromotionMaterialsAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        UnitPromotionCommand command,
        UnitPromotionRule rule,
        CancellationToken cancellationToken)
    {
        var entries = rule.Materials
            .OrderBy(material => material.ItemId)
            .Select(material => new PlayerAssetLedgerEntry(
                null,
                command.UserId,
                UnitPromotionProgressionPolicy.BuildMaterialAssetSourceKey(
                    command.OperationId,
                    material.ItemId),
                UnitPromotionProgressionPolicy.Operation,
                command.UnitId,
                material.AssortmentType,
                material.ItemId,
                -material.Count,
                command.RequestedAtUtc))
            .ToArray();
        var inserted = await playerAssets.InsertLedgerEntriesInTransactionAsync(
            connection,
            transaction,
            entries,
            ignoreDuplicates: false,
            cancellationToken);
        if (inserted != entries.Length)
        {
            throw new InvalidOperationException(
                "The promotion material debit ledger rows could not be inserted.");
        }
    }

    private static async Task<PlayerUnitRecord> UpdateUnitForPromotionAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        UnitPromotionCommand command,
        UnitPromotionRule rule,
        CancellationToken cancellationToken)
    {
        const string sql =
            """
            UPDATE player_units
            SET promotion_level = @after_promotion_level,
                skill_max_step = @skill_max_step
            WHERE user_id = @user_id
              AND unit_id = @unit_id
              AND promotion_level = @before_promotion_level
              AND level >= @minimum_level
              AND unit_rank >= @minimum_rank
            RETURNING
                unit_id,
                got_at,
                level,
                exp,
                promotion_level,
                unit_rank,
                skill_max_step,
                is_view_promotion,
                synonym_max_hp,
                synonym_attack;
            """;
        await using var update = new NpgsqlCommand(sql, connection, transaction);
        update.Parameters.AddWithValue("user_id", command.UserId);
        update.Parameters.AddWithValue("unit_id", command.UnitId);
        update.Parameters.AddWithValue(
            "before_promotion_level",
            rule.BeforePromotionLevel);
        update.Parameters.AddWithValue(
            "after_promotion_level",
            rule.AfterPromotionLevel);
        update.Parameters.AddWithValue(
            "minimum_level",
            rule.MinimumUnitLevel);
        update.Parameters.AddWithValue(
            "minimum_rank",
            rule.MinimumUnitRank);
        update.Parameters.AddWithValue("skill_max_step", rule.SkillMaxStep);
        await using var reader = await update.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            throw new InvalidOperationException(
                "The locked promotion unit row changed unexpectedly.");
        }

        return ReadPlayerUnit(reader);
    }

    private static async Task InsertUnitPromotionOperationAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        UnitPromotionCommand command,
        UnitPromotionRule rule,
        PlayerUnitRecord beforeUnit,
        PlayerUnitRecord afterUnit,
        string responseJson,
        DateTimeOffset completedAtUtc,
        CancellationToken cancellationToken)
    {
        const string sql =
            """
            INSERT INTO player_unit_promotion_operations
                (transaction_id, user_id, operation_id, request_fingerprint,
                 is_legacy_operation, replay_until, rule_revision,
                 rule_snapshot_json, rule_fingerprint, unit_id,
                 before_promotion_level, after_promotion_level, response_json, created_at)
            VALUES
                (@transaction_id, @user_id, @operation_id, @request_fingerprint,
                 @is_legacy_operation, @replay_until, @rule_revision,
                 @rule_snapshot_json, @rule_fingerprint, @unit_id,
                 @before_promotion_level, @after_promotion_level, @response_json, @created_at);
            """;
        await using var insert = new NpgsqlCommand(sql, connection, transaction);
        insert.Parameters.AddWithValue("transaction_id", Guid.NewGuid());
        insert.Parameters.AddWithValue("user_id", command.UserId);
        insert.Parameters.AddWithValue("operation_id", command.OperationId);
        insert.Parameters.AddWithValue("request_fingerprint", command.RequestFingerprint);
        insert.Parameters.AddWithValue("is_legacy_operation", command.IsLegacyOperation);
        insert.Parameters.Add("replay_until", NpgsqlTypes.NpgsqlDbType.TimestampTz).Value =
            command.IsLegacyOperation
                ? completedAtUtc + UnitPromotionProgressionPolicy.LegacyReplayWindow
                : DBNull.Value;
        insert.Parameters.AddWithValue("rule_revision", UnitPromotionCatalog.RevisionId);
        insert.Parameters.Add("rule_snapshot_json", NpgsqlTypes.NpgsqlDbType.Jsonb).Value =
            UnitPromotionProgressionPolicy.SerializeRuleSnapshot(rule);
        insert.Parameters.AddWithValue(
            "rule_fingerprint",
            UnitPromotionProgressionPolicy.BuildRuleFingerprint(rule));
        insert.Parameters.AddWithValue("unit_id", command.UnitId);
        insert.Parameters.AddWithValue("before_promotion_level", beforeUnit.PromotionLevel);
        insert.Parameters.AddWithValue("after_promotion_level", afterUnit.PromotionLevel);
        insert.Parameters.AddWithValue("response_json", responseJson);
        insert.Parameters.AddWithValue("created_at", completedAtUtc);
        if (await insert.ExecuteNonQueryAsync(cancellationToken) != 1)
        {
            throw new InvalidOperationException(
                "The unit Promotion operation could not be inserted.");
        }
    }

    private static async Task<StoredUnitPromotionOperation?> ReadUnitPromotionOperationAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long userId,
        string operationId,
        CancellationToken cancellationToken)
    {
        const string sql =
            """
            SELECT request_fingerprint, response_json, is_legacy_operation,
                   created_at, replay_until, rule_snapshot_json::text
            FROM player_unit_promotion_operations
            WHERE user_id = @user_id
              AND operation_id = @operation_id
            FOR UPDATE;
            """;
        await using var query = new NpgsqlCommand(sql, connection, transaction);
        query.Parameters.AddWithValue("user_id", userId);
        query.Parameters.AddWithValue("operation_id", operationId);
        await using var reader = await query.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? ReadUnitPromotionOperation(reader)
            : null;
    }

    private static async Task<StoredUnitPromotionOperation?> ReadLegacyUnitPromotionOperationAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long userId,
        string requestFingerprint,
        DateTimeOffset requestedAtUtc,
        CancellationToken cancellationToken)
    {
        const string sql =
            """
            SELECT request_fingerprint, response_json, is_legacy_operation,
                   created_at, replay_until, rule_snapshot_json::text
            FROM player_unit_promotion_operations
            WHERE user_id = @user_id
              AND request_fingerprint = @request_fingerprint
              AND is_legacy_operation
              AND replay_until >= @requested_at
            ORDER BY created_at DESC, transaction_id DESC
            LIMIT 1
            FOR UPDATE;
            """;
        await using var query = new NpgsqlCommand(sql, connection, transaction);
        query.Parameters.AddWithValue("user_id", userId);
        query.Parameters.AddWithValue("request_fingerprint", requestFingerprint);
        query.Parameters.AddWithValue("requested_at", requestedAtUtc.ToUniversalTime());
        await using var reader = await query.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? ReadUnitPromotionOperation(reader)
            : null;
    }

    private static StoredUnitPromotionOperation ReadUnitPromotionOperation(
        NpgsqlDataReader reader)
    {
        var rule = JsonSerializer.Deserialize<UnitPromotionRule>(
            reader.GetString(5),
            PromotionJsonOptions) ?? throw new InvalidOperationException(
                "A stored unit Promotion operation has no rule snapshot.");
        return new StoredUnitPromotionOperation(
            reader.GetString(0),
            reader.GetString(1),
            reader.GetBoolean(2),
            reader.GetFieldValue<DateTimeOffset>(3),
            reader.IsDBNull(4) ? null : reader.GetFieldValue<DateTimeOffset>(4),
            rule);
    }

    internal static async Task<IReadOnlyList<PlayerUnitSkillRecord>> ReadUnitSkillsAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction? transaction,
        long userId,
        bool lockForUpdate,
        CancellationToken cancellationToken)
    {
        if (lockForUpdate && transaction is null)
        {
            throw new ArgumentNullException(nameof(transaction));
        }

        const string sql =
            """
            SELECT unit_id, learning_type, skill_slot, skill_id, skill_level
            FROM player_unit_skills
            WHERE user_id = @user_id
            ORDER BY unit_id, learning_type, skill_slot
            """;
        await using var query = new NpgsqlCommand(
            string.Concat(sql, lockForUpdate ? " FOR UPDATE;" : ";"),
            connection,
            transaction);
        query.Parameters.AddWithValue("user_id", userId);
        await using var reader = await query.ExecuteReaderAsync(cancellationToken);
        var records = new List<PlayerUnitSkillRecord>();
        while (await reader.ReadAsync(cancellationToken))
        {
            records.Add(
                new PlayerUnitSkillRecord(
                    reader.GetInt32(0),
                    reader.GetInt32(1),
                    reader.GetInt32(2),
                    reader.GetInt32(3),
                    reader.GetInt32(4)));
        }

        return records;
    }

    /// <summary>
    /// Locks the stamina row and settles natural recovery onto it before any
    /// caller reads or spends it. Every stamina path funnels through here, so
    /// settling at the lock is what makes recovery apply uniformly to reads,
    /// battle costs and item refills without each of them repeating the rule.
    /// </summary>
    private async Task<BattleStaminaState> LockStaminaAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long userId,
        CancellationToken cancellationToken)
    {
        const string insertSql =
            """
            INSERT INTO player_battle_stamina
                (user_id, max_stamina, current_stamina, reserved_stamina)
            VALUES
                (@user_id, @max_stamina, @current_stamina, 0)
            ON CONFLICT (user_id) DO NOTHING;
            """;
        await using (var insert = new NpgsqlCommand(insertSql, connection, transaction))
        {
            insert.Parameters.AddWithValue("user_id", userId);
            insert.Parameters.AddWithValue("max_stamina", FirstNormalStageSettlementPolicy.MaxStamina);
            insert.Parameters.AddWithValue("current_stamina", FirstNormalStageSettlementPolicy.MaxStamina);
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }

        const string selectSql =
            """
            SELECT max_stamina, current_stamina, reserved_stamina, updated_at
            FROM player_battle_stamina
            WHERE user_id = @user_id
            FOR UPDATE;
            """;
        BattleStaminaState locked;
        DateTimeOffset anchorUtc;
        await using (var select = new NpgsqlCommand(selectSql, connection, transaction))
        {
            // Without this binding the @user_id placeholder went unbound and the lock read
            // whichever stamina row the scan happened to reach first, so one player's battle
            // could settle against another player's balance and reservation.
            select.Parameters.AddWithValue("user_id", userId);
            await using var reader = await select.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
            {
                throw new InvalidOperationException("Battle stamina row could not be locked.");
            }

            locked = ReadStamina(reader);
            anchorUtc = reader.GetFieldValue<DateTimeOffset>(3).ToUniversalTime();
        }

        var settlement = StaminaNaturalRecoveryPolicy.Settle(
            locked.CurrentStamina,
            locked.MaxStamina,
            anchorUtc,
            clock.GetUtcNow());
        if (settlement.Stamina == locked.CurrentStamina)
        {
            // Nothing recovered. Leave updated_at alone: rewriting it would
            // discard the partial interval already accumulated and stamina
            // would never refill for a player who polls faster than the
            // recovery interval.
            return locked with { RecoveryElapsedSeconds = settlement.RecoveryElapsedSeconds };
        }

        const string settleSql =
            """
            UPDATE player_battle_stamina
            SET current_stamina = @current_stamina,
                updated_at = @updated_at
            WHERE user_id = @user_id;
            """;
        await using (var settle = new NpgsqlCommand(settleSql, connection, transaction))
        {
            settle.Parameters.AddWithValue("user_id", userId);
            settle.Parameters.AddWithValue("current_stamina", settlement.Stamina);
            settle.Parameters.AddWithValue("updated_at", settlement.AnchorUtc);
            await settle.ExecuteNonQueryAsync(cancellationToken);
        }

        return locked with
        {
            CurrentStamina = settlement.Stamina,
            RecoveryElapsedSeconds = settlement.RecoveryElapsedSeconds
        };
    }

    private static async Task<BattleStaminaState> ReleaseExpiredReservationsAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long userId,
        DateTimeOffset nowUtc,
        BattleStaminaState lockedStamina,
        CancellationToken cancellationToken)
    {
        const string expireSql =
            """
            UPDATE battle_tickets
            SET state = 'expired', expired_at = @expired_at
            WHERE user_id = @user_id
              AND state = 'active'
              AND started_at <= @started_before
            RETURNING stamina_cost;
            """;
        var released = 0;
        await using (var expire = new NpgsqlCommand(expireSql, connection, transaction))
        {
            expire.Parameters.AddWithValue("expired_at", nowUtc);
            expire.Parameters.AddWithValue("user_id", userId);
            expire.Parameters.AddWithValue("started_before", nowUtc - ActiveBattleTicketStore.TicketLifetime);
            await using var reader = await expire.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                released += reader.GetInt32(0);
            }
        }

        if (released == 0)
        {
            return lockedStamina;
        }

        var releasedStamina = lockedStamina with
        {
            ReservedStamina = Math.Max(0, lockedStamina.ReservedStamina - released)
        };
        await UpdateStaminaAsync(
            connection,
            transaction,
            userId,
            releasedStamina.CurrentStamina,
            releasedStamina.ReservedStamina,
            cancellationToken,
            preserveRecoveryAnchor: true);
        return releasedStamina;
    }

    private static async Task<BattleStaminaState> ReleaseOtherSessionReservationsAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long userId,
        string currentSessionFingerprint,
        DateTimeOffset nowUtc,
        BattleStaminaState lockedStamina,
        CancellationToken cancellationToken)
    {
        const string expireSql =
            """
            UPDATE battle_tickets
            SET state = 'expired', expired_at = @expired_at
            WHERE user_id = @user_id
              AND state = 'active'
              AND session_fingerprint <> @session_fingerprint
            RETURNING stamina_cost;
            """;
        var released = 0;
        await using (var expire = new NpgsqlCommand(expireSql, connection, transaction))
        {
            expire.Parameters.AddWithValue("expired_at", nowUtc);
            expire.Parameters.AddWithValue("user_id", userId);
            expire.Parameters.AddWithValue("session_fingerprint", currentSessionFingerprint);
            await using var reader = await expire.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                released += reader.GetInt32(0);
            }
        }

        if (released == 0)
        {
            return lockedStamina;
        }

        var releasedStamina = lockedStamina with
        {
            ReservedStamina = Math.Max(0, lockedStamina.ReservedStamina - released)
        };
        await UpdateStaminaAsync(
            connection,
            transaction,
            userId,
            releasedStamina.CurrentStamina,
            releasedStamina.ReservedStamina,
            cancellationToken,
            preserveRecoveryAnchor: true);
        return releasedStamina;
    }

    private async Task<BattleTicketSnapshot?> GetLatestSessionTicketAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction? transaction,
        long userId,
        string sessionFingerprint,
        bool lockForUpdate,
        CancellationToken cancellationToken)
    {
        var sql =
            """
            SELECT ticket_id, user_id, stage_id, deck_json::text, request_fingerprint,
                   started_at, stamina_cost, state, completed_request_fingerprint,
                   completed_response_json, event_group_id, event_point_delta,
                   reward_user_exp, first_clear_reward_user_exp,
                   reward_unit_exp, reward_skill_point, content_release_revision_id,
                   growth_revision, combat_snapshot_json::text,
                   event_combat_snapshot_json::text,
                   drop_revision, drop_snapshot_json::text
            FROM battle_tickets
            WHERE user_id = @user_id
              AND session_fingerprint = @session_fingerprint
            ORDER BY started_at DESC, ticket_id DESC
            LIMIT 1
            """ + (lockForUpdate ? " FOR UPDATE;" : ";");
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("user_id", userId);
        command.Parameters.AddWithValue("session_fingerprint", sessionFingerprint);
        BattleTicketSnapshot? ticket;
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            ticket = await reader.ReadAsync(cancellationToken) ? ReadTicket(reader) : null;
        }

        return await ResolveOrdinarySkipResponseAsync(
            connection, transaction, ticket, cancellationToken);
    }

    private static async Task<IReadOnlyList<BattleDeckPositionSnapshot>?>
        LockAndReloadUnitSnapshotsAsync(
            NpgsqlConnection connection,
            NpgsqlTransaction transaction,
            long userId,
            IReadOnlyList<BattleDeckPositionSnapshot> deck,
            CancellationToken cancellationToken)
    {
        // Owned-only helper, also used by skip. Borrowed starts go through FreezeBattleStartDeckAsync;
        // keeping this rejection prevents skip from reading a guest without the ordered owner lock.
        if (deck.Count == 0 || deck.Any(position => position.Mercenary is not null))
        {
            return null;
        }

        // Internal callers using the old request shape may omit every state;
        // PostgreSQL still reloads and persists a complete frozen snapshot.
        // A partially populated or malformed snapshot is never accepted.
        var hasUnitState = deck.Any(position => position.UnitState is not null);
        if (hasUnitState && !BattleUnitStateSnapshotPolicy.IsComplete(deck))
        {
            return null;
        }

        var unitIds = deck
            .Select(position => position.UnitId)
            .Distinct()
            .Order()
            .ToArray();
        const string unitSql =
            """
            SELECT unit_id, level, exp, promotion_level, unit_rank, skill_max_step
            FROM player_units
            WHERE user_id = @user_id
              AND unit_id = ANY(@unit_ids)
            ORDER BY unit_id
            FOR UPDATE;
            """;
        var unitStates = new Dictionary<int, BattleUnitStateSnapshot>();
        await using (var unitQuery = new NpgsqlCommand(unitSql, connection, transaction))
        {
            unitQuery.Parameters.AddWithValue("user_id", userId);
            unitQuery.Parameters.AddWithValue("unit_ids", unitIds);
            await using var reader = await unitQuery.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var unitId = reader.GetInt32(0);
                unitStates.Add(
                    unitId,
                    new BattleUnitStateSnapshot(
                        unitId,
                        reader.GetInt32(1),
                        reader.GetInt32(2),
                        reader.GetInt32(3),
                        reader.GetInt32(4),
                        reader.GetInt32(5)));
            }
        }

        if (unitStates.Count != unitIds.Length)
        {
            return null;
        }

        const string skillSql =
            """
            SELECT unit_id, learning_type, skill_slot, skill_id, skill_level
            FROM player_unit_skills
            WHERE user_id = @user_id
              AND unit_id = ANY(@unit_ids)
            ORDER BY unit_id, learning_type, skill_slot
            FOR UPDATE;
            """;
        var skillOverrides = unitIds.ToDictionary(
            unitId => unitId,
            _ => new List<BattleUnitSkillSnapshot>());
        await using (var skillQuery = new NpgsqlCommand(skillSql, connection, transaction))
        {
            skillQuery.Parameters.AddWithValue("user_id", userId);
            skillQuery.Parameters.AddWithValue("unit_ids", unitIds);
            await using var reader = await skillQuery.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var unitId = reader.GetInt32(0);
                if (!skillOverrides.TryGetValue(unitId, out var skills))
                {
                    return null;
                }

                skills.Add(
                    new BattleUnitSkillSnapshot(
                        reader.GetInt32(1),
                        reader.GetInt32(2),
                        reader.GetInt32(3),
                        reader.GetInt32(4)));
            }
        }

        var frozenDeck = deck
            .Select(position => position with
            {
                UnitState = unitStates[position.UnitId] with
                {
                    SkillOverrides = skillOverrides[position.UnitId].ToArray()
                }
            })
            .ToArray();
        return BattleUnitStateSnapshotPolicy.IsComplete(frozenDeck)
            ? frozenDeck
            : null;
    }

    private static async Task<bool> LockAndValidateEquipmentSnapshotsAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long userId,
        IReadOnlyList<BattleDeckPositionSnapshot> deck,
        CancellationToken cancellationToken)
    {
        var expected = deck
            .SelectMany(position => position.Equipments)
            .OrderBy(equipment => equipment.AuthId)
            .ToArray();
        if (expected.Length == 0)
        {
            return true;
        }

        if (expected.Any(equipment =>
                equipment.AuthId <= 0 ||
                equipment.EquipmentId <= 0 ||
                equipment.Level <= 0 ||
                equipment.Exp < 0 ||
                equipment.ExtendedCount < 0 ||
                string.IsNullOrWhiteSpace(equipment.MasterRevision)) ||
            expected.Select(equipment => equipment.AuthId).Distinct().Count() != expected.Length)
        {
            return false;
        }

        const string sql =
            """
            SELECT auth_id, equipment_id, status, level, exp, extended_count
            FROM player_equipments
            WHERE user_id = @user_id
              AND auth_id = ANY(@auth_ids)
              AND sold_at IS NULL
              AND consumed_at IS NULL
              AND warehouse_id IS NULL
            ORDER BY auth_id
            FOR UPDATE;
            """;
        await using var query = new NpgsqlCommand(sql, connection, transaction);
        query.Parameters.AddWithValue("user_id", userId);
        query.Parameters.AddWithValue(
            "auth_ids",
            expected.Select(equipment => equipment.AuthId).ToArray());
        await using var reader = await query.ExecuteReaderAsync(cancellationToken);
        var actual = new List<PlayerEquipmentRecord>(expected.Length);
        while (await reader.ReadAsync(cancellationToken))
        {
            actual.Add(
                new PlayerEquipmentRecord(
                    reader.GetInt32(0),
                    reader.GetInt32(1),
                    reader.GetInt32(2),
                    reader.GetInt32(3),
                    reader.GetInt32(4),
                    reader.GetInt32(5),
                    default));
        }

        return actual.Count == expected.Length && expected.Zip(actual).All(pair =>
            pair.First.AuthId == pair.Second.AuthId &&
            pair.First.EquipmentId == pair.Second.EquipmentId &&
            pair.First.Status == pair.Second.Status &&
            pair.First.Level == pair.Second.Level &&
            pair.First.Exp == pair.Second.Exp &&
            pair.First.ExtendedCount == pair.Second.ExtendedCount);
    }

    private static async Task<bool> AnySnapshotEquipmentInWarehouseAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long userId,
        IReadOnlyList<BattleDeckPositionSnapshot> deck,
        CancellationToken cancellationToken)
    {
        var authIds = deck
            .SelectMany(position => position.Equipments)
            .Select(equipment => equipment.AuthId)
            .Distinct()
            .ToArray();
        if (authIds.Length == 0)
        {
            return false;
        }

        const string sql =
            """
            SELECT 1
            FROM player_equipments
            WHERE user_id = @user_id
              AND auth_id = ANY(@auth_ids)
              AND sold_at IS NULL
              AND consumed_at IS NULL
              AND warehouse_id = 1
            LIMIT 1
            FOR UPDATE;
            """;
        await using var query = new NpgsqlCommand(sql, connection, transaction);
        query.Parameters.AddWithValue("user_id", userId);
        query.Parameters.AddWithValue("auth_ids", authIds);
        return await query.ExecuteScalarAsync(cancellationToken) is not null;
    }

    private static async Task<BattleStageProgressState?> GetStageProgressForUpdateAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long userId,
        int stageId,
        CancellationToken cancellationToken)
    {
        const string sql =
            """
            SELECT stage_id, clear_count, mission_mask
            FROM player_stage_progress
            WHERE user_id = @user_id AND stage_id = @stage_id
            FOR UPDATE;
            """;
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("user_id", userId);
        command.Parameters.AddWithValue("stage_id", stageId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? new BattleStageProgressState(
                reader.GetInt32(0),
                reader.GetInt32(1),
                reader.GetInt32(2))
            : null;
    }

    private static async Task<PlayerEventProgressState?> GetEventProgressForUpdateAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long userId,
        int eventGroupId,
        CancellationToken cancellationToken)
    {
        const string sql =
            """
            SELECT event_group_id, event_point, total_event_point
            FROM player_event_progress
            WHERE user_id = @user_id AND event_group_id = @event_group_id
            FOR UPDATE;
            """;
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("user_id", userId);
        command.Parameters.AddWithValue("event_group_id", eventGroupId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? new PlayerEventProgressState(
                reader.GetInt32(0),
                reader.GetInt64(1),
                reader.GetInt64(2))
            : null;
    }

    private static async Task UpsertEventProgressAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long userId,
        PlayerEventProgressState progress,
        DateTimeOffset updatedAtUtc,
        CancellationToken cancellationToken)
    {
        const string sql =
            """
            INSERT INTO player_event_progress
                (user_id, event_group_id, event_point, total_event_point, updated_at)
            VALUES
                (@user_id, @event_group_id, @event_point, @total_event_point, @updated_at)
            ON CONFLICT (user_id, event_group_id) DO UPDATE SET
                event_point = EXCLUDED.event_point,
                total_event_point = EXCLUDED.total_event_point,
                updated_at = EXCLUDED.updated_at;
            """;
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("user_id", userId);
        command.Parameters.AddWithValue("event_group_id", progress.EventGroupId);
        command.Parameters.AddWithValue("event_point", progress.EventPoint);
        command.Parameters.AddWithValue("total_event_point", progress.TotalEventPoint);
        command.Parameters.AddWithValue("updated_at", updatedAtUtc);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task InsertEventPointLedgerAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        BattleTicketSnapshot ticket,
        BattleEventPointSettlement settlement,
        DateTimeOffset createdAtUtc,
        CancellationToken cancellationToken)
    {
        const string sql =
            """
            INSERT INTO event_point_ledger
                (ticket_id, user_id, event_group_id, stage_id,
                 source_kind, base_points, created_at)
            VALUES
                (@ticket_id, @user_id, @event_group_id, @stage_id,
                 'stage_clear', @base_points, @created_at);
            """;
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("ticket_id", ticket.TicketId);
        command.Parameters.AddWithValue("user_id", ticket.UserId);
        command.Parameters.AddWithValue("event_group_id", settlement.EventGroupId);
        command.Parameters.AddWithValue("stage_id", ticket.StageId);
        command.Parameters.AddWithValue("base_points", settlement.StageReward);
        command.Parameters.AddWithValue("created_at", createdAtUtc);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task UpsertStageProgressAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long userId,
        int stageId,
        int missionMask,
        DateTimeOffset completedAtUtc,
        CancellationToken cancellationToken)
    {
        const string sql =
            """
            INSERT INTO player_stage_progress
                (user_id, stage_id, clear_count, is_cleared, mission_mask,
                 first_cleared_at, last_cleared_at, updated_at)
            VALUES
                (@user_id, @stage_id, 1, TRUE, @mission_mask,
                 @completed_at, @completed_at, @completed_at)
            ON CONFLICT (user_id, stage_id) DO UPDATE SET
                clear_count = player_stage_progress.clear_count + 1,
                is_cleared = TRUE,
                mission_mask = player_stage_progress.mission_mask | EXCLUDED.mission_mask,
                first_cleared_at = COALESCE(player_stage_progress.first_cleared_at, EXCLUDED.first_cleared_at),
                last_cleared_at = EXCLUDED.last_cleared_at,
                updated_at = EXCLUDED.updated_at;
            """;
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("user_id", userId);
        command.Parameters.AddWithValue("stage_id", stageId);
        command.Parameters.AddWithValue("mission_mask", missionMask);
        command.Parameters.AddWithValue("completed_at", completedAtUtc);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task UpsertBatchClearedStageProgressAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long userId,
        int stageId,
        int missionMask,
        DateTimeOffset completedAtUtc,
        CancellationToken cancellationToken)
    {
        const string sql =
            """
            INSERT INTO player_stage_progress
                (user_id, stage_id, clear_count, is_cleared, mission_mask,
                 first_cleared_at, last_cleared_at, updated_at)
            VALUES
                (@user_id, @stage_id, 1, TRUE, @mission_mask,
                 @completed_at, @completed_at, @completed_at)
            ON CONFLICT (user_id, stage_id) DO UPDATE SET
                clear_count = GREATEST(player_stage_progress.clear_count, 1),
                is_cleared = TRUE,
                mission_mask = player_stage_progress.mission_mask | EXCLUDED.mission_mask,
                first_cleared_at = COALESCE(player_stage_progress.first_cleared_at, EXCLUDED.first_cleared_at),
                last_cleared_at = EXCLUDED.last_cleared_at,
                updated_at = EXCLUDED.updated_at;
            """;
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("user_id", userId);
        command.Parameters.AddWithValue("stage_id", stageId);
        command.Parameters.AddWithValue("mission_mask", missionMask);
        command.Parameters.AddWithValue("completed_at", completedAtUtc);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task InsertRewardLedgerAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        IReadOnlyList<BattleRewardLedgerEntry> entries,
        CancellationToken cancellationToken)
    {
        const string sql =
            """
            INSERT INTO battle_reward_ledger
                (ticket_id, user_id, stage_id, source_kind, source_id,
                 assortment_type, asset_id, amount, created_at)
            VALUES
                (@ticket_id, @user_id, @stage_id, @source_kind, @source_id,
                 @assortment_type, @asset_id, @amount, @created_at);
            """;
        foreach (var entry in entries)
        {
            await using var command = new NpgsqlCommand(sql, connection, transaction);
            command.Parameters.AddWithValue("ticket_id", entry.TicketId);
            command.Parameters.AddWithValue("user_id", entry.UserId);
            command.Parameters.AddWithValue("stage_id", entry.StageId);
            command.Parameters.AddWithValue("source_kind", entry.SourceKind);
            command.Parameters.AddWithValue("source_id", entry.SourceId);
            command.Parameters.AddWithValue("assortment_type", entry.AssortmentType);
            command.Parameters.AddWithValue("asset_id", entry.AssetId);
            command.Parameters.AddWithValue("amount", entry.Amount);
            command.Parameters.AddWithValue("created_at", entry.CreatedAtUtc);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    private static async Task InsertDroppedExpeditionRequestsAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        BattleTicketSnapshot ticket,
        DateTimeOffset createdAtUtc,
        CancellationToken cancellationToken)
    {
        var grants = ticket.DropSnapshot?.Grants
            .Where(grant => grant.AnyType == 2202 && !ExpeditionDrawingSelectionPolicy.IsDisabled(grant.AnyType, grant.AnyId))
            .OrderBy(grant => grant.Ordinal)
            .ToArray() ?? [];
        if (grants.Length == 0)
        {
            return;
        }

        if (grants.Any(grant =>
                grant.AnyNum != 1 ||
                grant.ExpeditionRequestId is not int requestId ||
                !ExpeditionRequestCompatibilityPolicy.IsSupported(requestId)))
        {
            throw new InvalidOperationException(
                "The ordinary battle drop contains an unsupported expedition request.");
        }

        const string positionSql =
            "SELECT position FROM player_expeditions WHERE user_id = @user_id " +
            "AND NOT capacity_overflow AND (status IN (20,30,50) OR (status=40 AND is_expired));";
        var occupiedPositions = new HashSet<int>();
        await using (var position = new NpgsqlCommand(positionSql, connection, transaction))
        {
            position.Parameters.AddWithValue("user_id", ticket.UserId);
            await using var positions = await position.ExecuteReaderAsync(cancellationToken);
            while (await positions.ReadAsync(cancellationToken)) occupiedPositions.Add(positions.GetInt32(0));
        }

        const string insertSql =
            """
            INSERT INTO player_expeditions
                (user_id, auth_id, run_id, request_revision, reward_revision,
                 status, position, event_id, request_id, deck_id, strength,
                 order_available_at, received_at, end_at, duration_seconds,
                 reduced_time, is_expired, deck_json, accept_fingerprint,
                 finish_fingerprint, finish_response_json, claimed_at, updated_at,
                 source_ticket_id, source_drop_ordinal, drawing_item_id, activity_deployment_id)
            VALUES
                (@user_id, @auth_id, @run_id, @request_revision, NULL,
                 20, @position, @event_id, @request_id, 0, 0,
                 @order_deadline, @created_at, @end_at, @duration_seconds,
                 0, FALSE, '[]', NULL,
                 NULL, NULL, NULL, @created_at,
                 @source_ticket_id, @source_drop_ordinal, @drawing_item_id, @activity_deployment_id);
            """;
        foreach (var grant in grants)
        {
            var requestId = grant.ExpeditionRequestId!.Value;
            var eventDrawing = RedWhiteExpeditionRewards.Supports(requestId);
            var activity = ticket.EventCombatSnapshot;
            if (eventDrawing && (ticket.EventGroupId != 4 ||
                activity?.ActivityDeploymentId is null || activity.ActivityEndsAtUtc is null))
                throw new InvalidOperationException("Red-white battle drawing has no frozen activity window.");
            var deadline = ExpeditionOfferExpiryPolicy.Deadline(createdAtUtc);
            if (eventDrawing && activity!.ActivityEndsAtUtc!.Value < deadline)
                deadline = activity.ActivityEndsAtUtc.Value;
            var durationSeconds =
                ExpeditionRequestCompatibilityPolicy.ResolveDurationSeconds(requestId);
            var authId = await NextExpeditionAuthIdAsync(
                connection,
                transaction,
                ticket.UserId,
                cancellationToken);
            await using var insert = new NpgsqlCommand(insertSql, connection, transaction);
            insert.Parameters.AddWithValue("user_id", ticket.UserId);
            insert.Parameters.AddWithValue("auth_id", authId);
            insert.Parameters.AddWithValue("run_id", Guid.NewGuid());
            insert.Parameters.AddWithValue(
                "request_revision",
                ExpeditionRequestCompatibilityPolicy.Revision);
            insert.Parameters.AddWithValue("position", ExpeditionDiscardPolicy.TakeFreePosition(occupiedPositions));
            insert.Parameters.AddWithValue("event_id", eventDrawing ? 42 : PermanentExpeditionPolicy.EventId);
            insert.Parameters.AddWithValue("request_id", requestId);
            insert.Parameters.AddWithValue("created_at", createdAtUtc.ToUniversalTime());
            insert.Parameters.AddWithValue("order_deadline", deadline);
            insert.Parameters.Add("activity_deployment_id", NpgsqlTypes.NpgsqlDbType.Uuid).Value =
                eventDrawing ? activity!.ActivityDeploymentId!.Value : DBNull.Value;
            insert.Parameters.AddWithValue(
                "end_at",
                createdAtUtc.ToUniversalTime().AddSeconds(durationSeconds));
            insert.Parameters.AddWithValue("duration_seconds", durationSeconds);
            insert.Parameters.AddWithValue("source_ticket_id", ticket.TicketId);
            insert.Parameters.AddWithValue("source_drop_ordinal", grant.Ordinal);
            insert.Parameters.AddWithValue("drawing_item_id", grant.AnyId);
            if (await insert.ExecuteNonQueryAsync(cancellationToken) != 1)
            {
                throw new InvalidOperationException(
                    "The battle expedition request was not created exactly once.");
            }
        }
        await PostgresExpeditionStore.RefreshDrawingCapacityAsync(
            connection, transaction, ticket.UserId, createdAtUtc, cancellationToken);
    }

    private static async Task<long> NextExpeditionAuthIdAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long userId,
        CancellationToken cancellationToken)
    {
        while (true)
        {
            await using var command = new NpgsqlCommand(
                "SELECT nextval('player_expedition_auth_id_seq');",
                connection,
                transaction);
            var authId = Convert.ToInt64(
                await command.ExecuteScalarAsync(cancellationToken),
                System.Globalization.CultureInfo.InvariantCulture);
            if (authId is < 1 or > int.MaxValue)
            {
                throw new InvalidOperationException(
                    "The expedition auth_id sequence exceeds the Unity Int32 range.");
            }

            if (authId == PermanentExpeditionPolicy.ResolveAuthId(userId))
            {
                continue;
            }

            await using var existing = new NpgsqlCommand(
                "SELECT EXISTS (SELECT 1 FROM player_expeditions " +
                "WHERE user_id = @user_id AND auth_id = @auth_id);",
                connection,
                transaction);
            existing.Parameters.AddWithValue("user_id", userId);
            existing.Parameters.AddWithValue("auth_id", authId);
            if (!Convert.ToBoolean(
                    await existing.ExecuteScalarAsync(cancellationToken),
                    System.Globalization.CultureInfo.InvariantCulture))
            {
                return authId;
            }
        }
    }

    private static IReadOnlyList<BattleRewardLedgerEntry> BuildRewardLedgerEntries(
        BattleTicketSnapshot ticket,
        bool isFirstClear,
        int newlyCompletedMask,
        bool allMissionsNewlyCompleted,
        DateTimeOffset createdAtUtc)
    {
        var reward = ticket.RewardSnapshot
            ?? throw new InvalidOperationException("The battle ticket has no reward snapshot.");
        var entries = new List<BattleRewardLedgerEntry>
        {
            new(
                ticket.TicketId,
                ticket.UserId,
                ticket.StageId,
                "stage",
                ticket.StageId,
                FirstNormalStageSettlementPolicy.UserExperienceAssortmentType,
                0,
                reward.UserExperience,
                createdAtUtc),
            new(
                ticket.TicketId,
                ticket.UserId,
                ticket.StageId,
                "stage",
                ticket.StageId,
                FirstNormalStageSettlementPolicy.UnitExperienceAssortmentType,
                0,
                reward.UnitExperience,
                createdAtUtc),
            new(
                ticket.TicketId,
                ticket.UserId,
                ticket.StageId,
                "stage",
                ticket.StageId,
                FirstNormalStageSettlementPolicy.SkillPointAssortmentType,
                0,
                reward.SkillPoints,
                createdAtUtc)
        };
        if (isFirstClear)
        {
            entries.Add(new BattleRewardLedgerEntry(
                ticket.TicketId,
                ticket.UserId,
                ticket.StageId,
                "first_clear",
                ticket.StageId,
                FirstNormalStageSettlementPolicy.UserExperienceAssortmentType,
                0,
                reward.FirstClearUserExperience,
                createdAtUtc));
        }

        AddMissionRewardEntries(
            entries,
            ticket,
            newlyCompletedMask,
            allMissionsNewlyCompleted,
            createdAtUtc);
        // The training stage has genuinely zero experience and skill rewards;
        // reward intents and asset ledgers contain only positive grants.
        return entries.Where(entry => entry.Amount > 0).ToArray();
    }

    private static void AddMissionRewardEntries(
        ICollection<BattleRewardLedgerEntry> entries,
        BattleTicketSnapshot ticket,
        int newlyCompletedMask,
        bool allMissionsNewlyCompleted,
        DateTimeOffset createdAtUtc)
    {
        if (ticket.EventCombatSnapshot is { MissionRewards: not null } frozenMissions)
        {
            foreach (var entry in EventBattleCombatSnapshotPolicy.BuildMissionRewardEntries(
                frozenMissions, ticket.TicketId, ticket.UserId, newlyCompletedMask,
                allMissionsNewlyCompleted, createdAtUtc)) entries.Add(entry);
            return;
        }

        if ((newlyCompletedMask & 1) != 0)
        {
            entries.Add(new BattleRewardLedgerEntry(
                ticket.TicketId,
                ticket.UserId,
                ticket.StageId,
                "mission",
                FirstNormalStageSettlementPolicy.VictoryMissionId,
                FirstNormalStageSettlementPolicy.FreePreciousCoinAssortmentType,
                0,
                FirstNormalStageSettlementPolicy.VictoryMissionRewardAmount,
                createdAtUtc));
        }

        if ((newlyCompletedMask & (1 << 1)) != 0)
        {
            entries.Add(new BattleRewardLedgerEntry(
                ticket.TicketId,
                ticket.UserId,
                ticket.StageId,
                "mission",
                FirstNormalStageSettlementPolicy.ThreeSurvivorsMissionId,
                FirstNormalStageSettlementPolicy.OrdinaryCoinAssortmentType,
                0,
                FirstNormalStageSettlementPolicy.ThreeSurvivorsMissionRewardAmount,
                createdAtUtc));
        }

        if ((newlyCompletedMask & (1 << 2)) != 0)
        {
            entries.Add(new BattleRewardLedgerEntry(
                ticket.TicketId,
                ticket.UserId,
                ticket.StageId,
                "mission",
                FirstNormalStageSettlementPolicy.FourSurvivorsMissionId,
                FirstNormalStageSettlementPolicy.ItemAssortmentType,
                FirstNormalStageSettlementPolicy.FourSurvivorsMissionRewardItemId,
                FirstNormalStageSettlementPolicy.FourSurvivorsMissionRewardAmount,
                createdAtUtc));
        }

        if (allMissionsNewlyCompleted)
        {
            entries.Add(new BattleRewardLedgerEntry(
                ticket.TicketId,
                ticket.UserId,
                ticket.StageId,
                "mission_all",
                ticket.StageId,
                FirstNormalStageSettlementPolicy.FreePreciousCoinAssortmentType,
                0,
                FirstNormalStageSettlementPolicy.AllMissionsRewardAmount,
                createdAtUtc));
        }
    }

    private static async Task<(int Rank, int Exp)> LockPlayerGrowthAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long userId,
        CancellationToken cancellationToken)
    {
        const string sql =
            """
            SELECT user_rank, user_exp
            FROM players
            WHERE user_id = @user_id
            FOR UPDATE;
            """;
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("user_id", userId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            throw new InvalidOperationException("The battle player growth row does not exist.");
        }

        return (reader.GetInt32(0), reader.GetInt32(1));
    }

    private static async Task<IReadOnlyList<PlayerUnitRecord>> LockGrowthUnitsAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long userId,
        IReadOnlyCollection<int> unitIds,
        CancellationToken cancellationToken)
    {
        if (unitIds.Count == 0)
        {
            throw new InvalidOperationException(
                "A growth-enabled battle must contain at least one player unit.");
        }

        const string sql =
            """
            SELECT unit_id, got_at, level, exp, promotion_level, unit_rank,
                   skill_max_step, is_view_promotion, synonym_max_hp, synonym_attack
            FROM player_units
            WHERE user_id = @user_id
            ORDER BY unit_id
            FOR UPDATE;
            """;
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("user_id", userId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var units = new List<PlayerUnitRecord>();
        while (await reader.ReadAsync(cancellationToken))
        {
            units.Add(ReadPlayerUnit(reader));
        }

        var ownedUnitIds = units.Select(unit => unit.UnitId).ToHashSet();
        if (unitIds.Any(unitId => !ownedUnitIds.Contains(unitId)))
        {
            throw new InvalidOperationException(
                "A battle growth recipient is no longer owned by the player.");
        }

        return units;
    }

    private static async Task PersistGrowthAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        BattleTicketSnapshot ticket,
        BattleGrowthSettlement growth,
        DateTimeOffset createdAtUtc,
        CancellationToken cancellationToken)
    {
        const string updatePlayerSql =
            """
            UPDATE players
            SET user_rank = @after_rank,
                user_exp = @after_exp
            WHERE user_id = @user_id
              AND user_rank = @before_rank
              AND user_exp = @before_exp;
            """;
        await using (var updatePlayer = new NpgsqlCommand(
                         updatePlayerSql,
                         connection,
                         transaction))
        {
            updatePlayer.Parameters.AddWithValue("after_rank", growth.AfterPlayer.Rank);
            updatePlayer.Parameters.AddWithValue("after_exp", growth.AfterPlayer.Exp);
            updatePlayer.Parameters.AddWithValue("user_id", ticket.UserId);
            updatePlayer.Parameters.AddWithValue("before_rank", growth.BeforePlayer.Rank);
            updatePlayer.Parameters.AddWithValue("before_exp", growth.BeforePlayer.Exp);
            if (await updatePlayer.ExecuteNonQueryAsync(cancellationToken) != 1)
            {
                throw new InvalidOperationException(
                    "The locked player growth row changed unexpectedly.");
            }
        }

        const string updateUnitSql =
            """
            UPDATE player_units
            SET level = @after_level,
                exp = @after_exp
            WHERE user_id = @user_id
              AND unit_id = @unit_id
              AND level = @before_level
              AND exp = @before_exp;
            """;
        foreach (var change in growth.Units)
        {
            await using var updateUnit = new NpgsqlCommand(
                updateUnitSql,
                connection,
                transaction);
            updateUnit.Parameters.AddWithValue("after_level", change.After.Level);
            updateUnit.Parameters.AddWithValue("after_exp", change.After.Exp);
            updateUnit.Parameters.AddWithValue("user_id", ticket.UserId);
            updateUnit.Parameters.AddWithValue("unit_id", change.Before.UnitId);
            updateUnit.Parameters.AddWithValue("before_level", change.Before.Level);
            updateUnit.Parameters.AddWithValue("before_exp", change.Before.Exp);
            if (await updateUnit.ExecuteNonQueryAsync(cancellationToken) != 1)
            {
                throw new InvalidOperationException(
                    "A locked battle unit growth row changed unexpectedly.");
            }
        }

        const string insertPlayerLedgerSql =
            """
            INSERT INTO battle_player_growth_ledger
                (ticket_id, user_id, growth_revision, before_rank, before_exp,
                 after_rank, after_exp, before_max_stamina, after_max_stamina,
                 user_exp_delta, created_at)
            VALUES
                (@ticket_id, @user_id, @growth_revision, @before_rank, @before_exp,
                 @after_rank, @after_exp, @before_max_stamina, @after_max_stamina,
                 @user_exp_delta, @created_at);
            """;
        await using (var insertPlayerLedger = new NpgsqlCommand(
                         insertPlayerLedgerSql,
                         connection,
                         transaction))
        {
            insertPlayerLedger.Parameters.AddWithValue("ticket_id", ticket.TicketId);
            insertPlayerLedger.Parameters.AddWithValue("user_id", ticket.UserId);
            insertPlayerLedger.Parameters.AddWithValue("growth_revision", growth.Revision);
            insertPlayerLedger.Parameters.AddWithValue("before_rank", growth.BeforePlayer.Rank);
            insertPlayerLedger.Parameters.AddWithValue("before_exp", growth.BeforePlayer.Exp);
            insertPlayerLedger.Parameters.AddWithValue("after_rank", growth.AfterPlayer.Rank);
            insertPlayerLedger.Parameters.AddWithValue("after_exp", growth.AfterPlayer.Exp);
            insertPlayerLedger.Parameters.AddWithValue(
                "before_max_stamina",
                growth.BeforePlayer.MaxStamina);
            insertPlayerLedger.Parameters.AddWithValue(
                "after_max_stamina",
                growth.AfterPlayer.MaxStamina);
            insertPlayerLedger.Parameters.AddWithValue(
                "user_exp_delta",
                growth.AfterPlayer.Exp - growth.BeforePlayer.Exp);
            insertPlayerLedger.Parameters.AddWithValue("created_at", createdAtUtc);
            await insertPlayerLedger.ExecuteNonQueryAsync(cancellationToken);
        }

        const string insertUnitLedgerSql =
            """
            INSERT INTO battle_unit_growth_ledger
                (ticket_id, user_id, unit_id, growth_revision, before_level,
                 before_exp, after_level, after_exp, unit_exp_delta, created_at)
            VALUES
                (@ticket_id, @user_id, @unit_id, @growth_revision, @before_level,
                 @before_exp, @after_level, @after_exp, @unit_exp_delta, @created_at);
            """;
        foreach (var change in growth.Units)
        {
            await using var insertUnitLedger = new NpgsqlCommand(
                insertUnitLedgerSql,
                connection,
                transaction);
            insertUnitLedger.Parameters.AddWithValue("ticket_id", ticket.TicketId);
            insertUnitLedger.Parameters.AddWithValue("user_id", ticket.UserId);
            insertUnitLedger.Parameters.AddWithValue("unit_id", change.Before.UnitId);
            insertUnitLedger.Parameters.AddWithValue("growth_revision", growth.Revision);
            insertUnitLedger.Parameters.AddWithValue("before_level", change.Before.Level);
            insertUnitLedger.Parameters.AddWithValue("before_exp", change.Before.Exp);
            insertUnitLedger.Parameters.AddWithValue("after_level", change.After.Level);
            insertUnitLedger.Parameters.AddWithValue("after_exp", change.After.Exp);
            insertUnitLedger.Parameters.AddWithValue(
                "unit_exp_delta",
                change.CreditedExperience);
            insertUnitLedger.Parameters.AddWithValue("created_at", createdAtUtc);
            await insertUnitLedger.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    private static async Task UpdateStaminaStateAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long userId,
        BattleStaminaState stamina,
        CancellationToken cancellationToken)
    {
        const string sql =
            """
            UPDATE player_battle_stamina
            SET max_stamina = @max_stamina,
                current_stamina = @current_stamina,
                reserved_stamina = @reserved_stamina,
                updated_at = NOW()
            WHERE user_id = @user_id;
            """;
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("max_stamina", stamina.MaxStamina);
        command.Parameters.AddWithValue("current_stamina", stamina.CurrentStamina);
        command.Parameters.AddWithValue("reserved_stamina", stamina.ReservedStamina);
        command.Parameters.AddWithValue("user_id", userId);
        if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
        {
            throw new InvalidOperationException("Battle stamina row could not be updated.");
        }
    }

    private static async Task UpdateStaminaAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long userId,
        int currentStamina,
        int reservedStamina,
        CancellationToken cancellationToken,
        bool preserveRecoveryAnchor = false)
    {
        // `updated_at` is the natural-recovery anchor, not a bookkeeping column.
        // Releasing a reservation does not change current_stamina, so the
        // interval already accumulated toward the next point must survive: a
        // caller that only moved reserved_stamina passes
        // preserveRecoveryAnchor: true and leaves the anchor untouched.
        const string sql =
            """
            UPDATE player_battle_stamina
            SET current_stamina = @current_stamina,
                reserved_stamina = @reserved_stamina,
                updated_at = CASE WHEN @preserve_anchor THEN updated_at ELSE NOW() END
            WHERE user_id = @user_id;
            """;
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("current_stamina", currentStamina);
        command.Parameters.AddWithValue("reserved_stamina", reservedStamina);
        command.Parameters.AddWithValue("preserve_anchor", preserveRecoveryAnchor);
        command.Parameters.AddWithValue("user_id", userId);
        if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
        {
            throw new InvalidOperationException("Battle stamina row could not be updated.");
        }
    }

    private BattleTicketSnapshot ReadTicket(NpgsqlDataReader reader)
    {
        var deckJson = reader.GetString(3);
        var deck = JsonSerializer.Deserialize<BattleDeckPositionSnapshot[]>(deckJson, DeckJsonOptions)
            ?? throw new InvalidOperationException("Battle ticket deck snapshot could not be read.");
        var state = reader.GetString(7);
        var eventCombatSnapshot = ReadEventCombatSnapshot(reader, 19, reader.GetInt32(2));
        return new BattleTicketSnapshot(
            reader.GetGuid(0),
            reader.GetInt64(1),
            reader.GetInt32(2),
            deck,
            reader.GetFieldValue<DateTimeOffset>(5),
            string.Equals(state, "completed", StringComparison.Ordinal) ||
                string.Equals(state, "defeated", StringComparison.Ordinal),
            reader.IsDBNull(8) ? null : reader.GetString(8),
            reader.IsDBNull(9) ? null : reader.GetString(9))
        {
            StaminaCost = reader.GetInt32(6),
            RequestFingerprint = reader.GetString(4),
            EventGroupId = reader.IsDBNull(10) ? null : reader.GetInt32(10),
            EventPointDelta = reader.GetInt32(11),
            RewardSnapshot = ReadRewardSnapshot(reader, 12,
                eventCombatSnapshot?.MissionRewards is not null && !reader.IsDBNull(17)),
            ContentReleaseRevisionId = reader.IsDBNull(16) ? null : reader.GetGuid(16),
            GrowthRevision = reader.IsDBNull(17) ? null : reader.GetString(17),
            CombatSnapshot = ReadCombatSnapshot(reader, 18, reader.GetInt32(2)),
            EventCombatSnapshot = eventCombatSnapshot,
            DropSnapshot = ReadDropSnapshot(reader, 20, 21, reader.GetInt32(2)),
            IsExpired = string.Equals(state, "expired", StringComparison.Ordinal)
        };
    }

    private static BattleStageCombatSnapshot? ReadCombatSnapshot(
        NpgsqlDataReader reader,
        int ordinal,
        int expectedStageId)
    {
        if (reader.IsDBNull(ordinal))
        {
            return null;
        }

        var snapshot = JsonSerializer.Deserialize<BattleStageCombatSnapshot>(
            reader.GetString(ordinal),
            CombatSnapshotJsonOptions) ?? throw new InvalidOperationException(
            "Battle ticket combat snapshot could not be read.");
        if (!BattleStageCombatSnapshotPolicy.IsComplete(snapshot, expectedStageId))
        {
            throw new InvalidOperationException(
                "Battle ticket combat snapshot is incomplete.");
        }

        return snapshot;
    }

    private static EventBattleCombatSnapshot? ReadEventCombatSnapshot(
        NpgsqlDataReader reader,
        int ordinal,
        int expectedStageId)
    {
        if (reader.IsDBNull(ordinal))
        {
            return null;
        }

        var snapshot = JsonSerializer.Deserialize<EventBattleCombatSnapshot>(
            reader.GetString(ordinal),
            EventCombatSnapshotJsonOptions) ?? throw new InvalidOperationException(
            "Battle ticket event combat snapshot could not be read.");
        if (!EventBattleCombatSnapshotPolicy.IsComplete(snapshot, expectedStageId))
        {
            throw new InvalidOperationException(
                "Battle ticket event combat snapshot is incomplete.");
        }

        return snapshot;
    }

    private OrdinaryBattleDropSnapshot? ReadDropSnapshot(
        NpgsqlDataReader reader,
        int revisionOrdinal,
        int snapshotOrdinal,
        int expectedStageId)
    {
        if (reader.IsDBNull(revisionOrdinal) && reader.IsDBNull(snapshotOrdinal))
        {
            return null;
        }

        if (reader.IsDBNull(revisionOrdinal) || reader.IsDBNull(snapshotOrdinal))
        {
            throw new InvalidOperationException(
                "Battle ticket ordinary-drop revision and snapshot are incomplete.");
        }

        var revision = reader.GetString(revisionOrdinal);
        var snapshot = JsonSerializer.Deserialize<OrdinaryBattleDropSnapshot>(
            reader.GetString(snapshotOrdinal),
            DropSnapshotJsonOptions) ?? throw new InvalidOperationException(
            "Battle ticket ordinary-drop snapshot could not be read.");
        var isOrdinarySnapshot = ordinaryMainlineDropCatalog is not null &&
            OrdinaryBattleDropSnapshotPolicy.IsComplete(
                snapshot,
                expectedStageId,
                ordinaryMainlineDropCatalog);
        var isEventSnapshot = eventDropCatalog is not null &&
            EventBattleDropSnapshotPolicy.IsComplete(
                snapshot,
                expectedStageId,
                eventDropCatalog);
        if (!string.Equals(revision, snapshot.RuleRevision, StringComparison.Ordinal) ||
            (!isOrdinarySnapshot && !isEventSnapshot))
        {
            throw new InvalidOperationException(
                "Battle ticket drop snapshot is incomplete.");
        }

        return snapshot;
    }

    private static BattleStageRewardSnapshot? ReadRewardSnapshot(
        NpgsqlDataReader reader,
        int startOrdinal,
        bool hasFrozenMissionRewards = false)
    {
        var userExperience = reader.GetInt32(startOrdinal);
        var firstClearUserExperience = reader.GetInt32(startOrdinal + 1);
        var unitExperience = reader.GetInt32(startOrdinal + 2);
        var skillPoints = reader.GetInt32(startOrdinal + 3);
        if (userExperience == 0 &&
            firstClearUserExperience == 0 &&
            unitExperience == 0 &&
            skillPoints == 0)
        {
            // A new training ticket deliberately freezes zero growth. Old
            // tickets without the optional mission payload retain null semantics.
            return hasFrozenMissionRewards ? new BattleStageRewardSnapshot(0, 0, 0, 0) : null;
        }

        if (userExperience <= 0 ||
            firstClearUserExperience <= 0 ||
            unitExperience <= 0 ||
            skillPoints <= 0)
        {
            throw new InvalidOperationException("Battle ticket reward snapshot is incomplete.");
        }

        return new BattleStageRewardSnapshot(
            userExperience,
            firstClearUserExperience,
            unitExperience,
            skillPoints);
    }

    private static BattleStaminaState ReadStamina(NpgsqlDataReader reader) =>
        new(reader.GetInt32(0), reader.GetInt32(1), reader.GetInt32(2));

    private static string Fingerprint(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
}
