using Npgsql;
using System.Globalization;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Protocol;

namespace LostFlag.Server.Storage;

internal sealed partial class PostgresExpeditionStore(
    IConfiguration configuration,
    PostgresPlayerAssetStore? playerAssetStore = null,
    AlphaPlayableUnitCatalog? expeditionUnitCatalog = null,
    NativeUnitParameterCalculator? mercenaryParameters = null,
    UnitSkillLevelUpCatalog? mercenarySkills = null,
    BattleGrowthCatalog? growthCatalog = null,
    Func<int, int>? expeditionDropRandom = null,
    EquipmentProtocolProjection? expeditionEquipment = null,
    RecoveredSynonymCatalog? expeditionSynonyms = null,
    EquipmentProgressionCatalog? expeditionProgression = null) : IExpeditionStore
{
    private const string StateColumns =
        "user_id, auth_id, run_id, request_revision, reward_revision, status, " +
        "position, event_id, request_id, deck_id, strength, order_available_at, " +
        "received_at, end_at, duration_seconds, reduced_time, is_expired, deck_json, " +
        "accept_fingerprint, finish_fingerprint, finish_response_json, " +
        "source_ticket_id, source_drop_ordinal, drawing_item_id, " +
        "(SELECT m.mercenary_json::text FROM mercenary_expedition_uses m " +
        "WHERE m.run_id=player_expeditions.run_id AND m.borrower_user_id=player_expeditions.user_id), activity_deployment_id, source_mission_claim_id, source_expedition_auth_id, source_specialized_reward_key";

    private readonly string connectionString =
        configuration.GetConnectionString("LostFlag")
        ?? throw new InvalidOperationException("ConnectionStrings:LostFlag is required.");
    private readonly PostgresPlayerAssetStore playerAssets =
        playerAssetStore ?? new PostgresPlayerAssetStore(configuration);
    private readonly bool enableDailyBorrowLimit =
        configuration.GetValue<bool>("Mercenary:EnableDailyBorrowLimit", true);

    public string ProviderName => "Postgres";

    public async Task InitializeAsync(CancellationToken cancellationToken)
    {
        var readinessSql = $"SELECT {StateColumns} FROM player_expeditions LIMIT 0;";
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(readinessSql, connection);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<ExpeditionRequestState?> GetAsync(
        long userId,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken) =>
        (await ListAsync(userId, nowUtc, cancellationToken)).FirstOrDefault();

    public Task<IReadOnlyList<ExpeditionRequestState>> ListAsync(
        long userId,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken) =>
        RefreshAndReadAsync(userId, nowUtc, acknowledge: false, cancellationToken);

    private async Task<IReadOnlyList<ExpeditionRequestState>> RefreshAndReadAsync(
        long userId, DateTimeOffset nowUtc, bool acknowledge, CancellationToken cancellationToken,
        bool includePermanentOffer = true)
    {
        nowUtc = nowUtc.ToUniversalTime();
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await PostgresPlayerAssetLock.AcquireAsync(connection, transaction, userId, cancellationToken);
        await LockUserAsync(connection, transaction, userId, cancellationToken);
        if (acknowledge)
        {
            // The native popup acknowledges expired requests as one group. Only
            // clearing the seven projected rows made each hidden overflow batch
            // immediately reopen the popup in the check_expired success callback.
            // Clear all pending notices before discovering newly expired offers.
            await using var ack = new NpgsqlCommand("UPDATE player_expeditions SET is_expired=FALSE,updated_at=@now " +
                "WHERE user_id=@user_id AND status=40 AND is_expired;", connection, transaction);
            ack.Parameters.AddWithValue("user_id", userId);
            ack.Parameters.AddWithValue("now", nowUtc);
            await ack.ExecuteNonQueryAsync(cancellationToken);
        }
        await RefreshAsync(connection, transaction, userId, nowUtc, cancellationToken);
        var states = await ReadActiveForUpdateAsync(connection, transaction, userId, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return states;
    }

    public async Task<ExpeditionAcceptResult> AcceptAsync(
        ExpeditionAcceptCommand command,
        CancellationToken cancellationToken)
    {
        PermanentExpeditionRewardPolicy.RequireAvailableRevision(command.RewardRevision);
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await LockExpeditionParticipantsAsync(connection, transaction, command.UserId,
            command.Mercenary is null ? [] : [command.Mercenary], cancellationToken);
        await LockUserAsync(connection, transaction, command.UserId, cancellationToken);
        if (command.NativeSession is { } nativeSession)
            await PostgresExpeditionDeckStore.AuthorizeAsync(connection, transaction, nativeSession, cancellationToken);
        await RefreshAsync(connection, transaction, command.UserId, command.AcceptedAtUtc, cancellationToken);
        var result = await AcceptInTransactionAsync(connection, transaction, command, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return result;
    }

    private async Task<ExpeditionAcceptResult> AcceptInTransactionAsync(NpgsqlConnection connection,
        NpgsqlTransaction transaction, ExpeditionAcceptCommand command, CancellationToken cancellationToken)
    {
        var acceptedAtUtc = command.AcceptedAtUtc.ToUniversalTime();
        var permanentAuthId = PermanentExpeditionPolicy.ResolveAuthId(command.UserId);
        var existing = await ReadForUpdateAsync(
            connection,
            transaction,
            command.UserId,
            command.AuthId,
            cancellationToken);
        ExpeditionOfferExpiryPolicy.RequireAvailable(existing, acceptedAtUtc);
        ExpeditionDiscardPolicy.RequireNotDiscarded(existing);
        if (existing is not null &&
            existing.Status is ExpeditionLifecycleStatus.Running or ExpeditionLifecycleStatus.Claimable)
        {
            if (existing.AcceptFingerprint == command.RequestFingerprint)
            {
                return new ExpeditionAcceptResult(existing, true);
            }

            throw new ExpeditionStateException(
                "expedition_already_active",
                "The selected expedition request is already active.");
        }

        if (command.AuthId == permanentAuthId || existing?.DrawingItemId == 13_000_001)
            throw new ExpeditionStateException("expedition_not_found", "该远征已关闭，请刷新远征列表。");

        if (existing is { Status: ExpeditionLifecycleStatus.Claimed } &&
            (existing.SourceTicketId is not null || command.AuthId != permanentAuthId))
        {
            throw new ExpeditionStateException(
                "expedition_request_claimed",
                "The selected expedition request has already been claimed.");
        }

        if (existing is null && command.AuthId != permanentAuthId)
        {
            throw new ExpeditionStateException(
                "expedition_not_found",
                "The expedition request was not found for this player.");
        }

        // The user/asset locks cover both this count and the eventual insert.
        // Existing successful requests return above, including old seven-party replays.
        ExpeditionDiscardPolicy.RequireDispatchCapacity(
            await ReadActiveForUpdateAsync(connection, transaction, command.UserId, cancellationToken));
        var deckJson = command.DeckJson;
        var requestId = existing?.RequestId ?? PermanentExpeditionPolicy.RequestId;
        var strength = (long)ExpeditionRequestCompatibilityPolicy.ResolveRecommendedStrength(requestId);
        string? mercenaryJson = null;
        if (command.Mercenary is not null && command.NativeSession is null)
            throw new ProtocolException("unsupported_expedition_mercenary", "支援借用需要持久化的登录会话。");
        if (command.NativeSession is not null)
        {
            var catalog = expeditionUnitCatalog ?? throw new InvalidOperationException("Expedition unit catalog is required.");
            if (command.Mercenary is { } guest)
                mercenaryJson = await FreezeExpeditionMercenaryAsync(connection, transaction,
                    command.UserId, guest, acceptedAtUtc, cancellationToken);
            IReadOnlyDictionary<int, int>? verifiedGuests = mercenaryJson is null ? null :
                new Dictionary<int, int> { [command.DeckId] = int.Parse(
                    JsonNode.Parse(mercenaryJson)!["mercenary_info"]!["unit_id"]!.ToString(),
                    System.Globalization.CultureInfo.InvariantCulture) };
            await PostgresExpeditionDeckStore.SaveInTransactionAsync(connection, transaction, command.UserId,
                command.NativeDeckUpdates, catalog, cancellationToken, verifiedGuests);
            var saved = await PostgresExpeditionDeckStore.ReadAsync(connection, command.UserId, cancellationToken, transaction);
            var selected = saved.SingleOrDefault(d => d.DeckId == command.DeckId);
            if (selected is null)
                throw new ProtocolException("invalid_expedition_deck", "请先为远征队伍选择角色。")
                {
                    DiagnosticRule = "expedition_deck.saved_deck_missing"
                };
            ExpeditionMercenaryPolicy.ValidateParty(selected, command.Mercenary);
            // Reload and validate saved inputs under the asset lock, even when the
            // native request has no dirty deck entries. Never use normal decks.
            if (command.NativeDeckUpdates.All(d => d.DeckId != command.DeckId))
                await PostgresExpeditionDeckStore.SaveInTransactionAsync(connection, transaction, command.UserId,
                    [selected], catalog, cancellationToken, verifiedGuests);
            await using var occupied = new NpgsqlCommand(
                "SELECT EXISTS(SELECT 1 FROM player_expeditions e, jsonb_array_elements(e.deck_json::jsonb) d, " +
                "jsonb_array_elements(d->'positions') p WHERE e.user_id=@user_id AND e.status IN (30,50) " +
                "AND (p->>'unit_id')::int=ANY(@units));", connection, transaction);
            occupied.Parameters.AddWithValue("user_id", command.UserId);
            occupied.Parameters.AddWithValue("units", selected.Positions.Select(p => p.UnitId).ToArray());
            if (await occupied.ExecuteScalarAsync(cancellationToken) is true)
                throw new ProtocolException("expedition_unit_active", "所选角色正在其他远征中，请先领奖或更换角色。");
            deckJson = DeckFlowService.BuildUserDecks(new[] { selected }).ToJsonString();
            var frozenDecks = JsonNode.Parse(deckJson)!.AsArray();
            await BattleMechanismSnapshot.FreezeAsync(connection, transaction, command.UserId,
                frozenDecks[0]!.AsObject(), mercenaryJson is null ? null : JsonNode.Parse(mercenaryJson)!.AsObject(),
                cancellationToken, catalog);
            if (PermanentExpeditionDrops.Supports(requestId))
                strength = (await ExpeditionStrengthSnapshot.FreezeAsync(connection, transaction, command.UserId,
                    requestId, frozenDecks[0]!.AsObject(), mercenaryJson is null ? null : JsonNode.Parse(mercenaryJson)!.AsObject(),
                    mercenaryParameters ?? throw new InvalidOperationException("Missing expedition parameters."),
                    mercenarySkills ?? throw new InvalidOperationException("Missing expedition skills."),
                    expeditionEquipment ?? throw new InvalidOperationException("Missing expedition equipment projection."),
                    expeditionSynonyms ?? throw new InvalidOperationException("Missing expedition synonyms."),
                    expeditionProgression ?? throw new InvalidOperationException("Missing expedition mirror progression."),
                    cancellationToken)).Strength;
            deckJson = frozenDecks.ToJsonString();
        }

        var durationSeconds = existing?.DurationSeconds ??
            ExpeditionRequestCompatibilityPolicy.ResolveDurationSeconds(requestId);
        var runId = existing is { Status: ExpeditionLifecycleStatus.Before }
            ? existing.RunId
            : Guid.NewGuid();
        var state = new ExpeditionRequestState(
            command.UserId,
            command.AuthId,
            runId,
            existing?.RequestRevision ?? PermanentExpeditionRewardPolicy.RewardComponentRevision,
            command.RewardRevision,
            ExpeditionLifecycleStatus.Running,
            existing?.Position ?? PermanentExpeditionPolicy.Position,
            existing?.EventId ?? PermanentExpeditionPolicy.EventId,
            requestId,
            command.DeckId,
            strength,
            existing?.OrderAvailableAtUtc ?? acceptedAtUtc,
            acceptedAtUtc,
            acceptedAtUtc.AddSeconds(durationSeconds),
            durationSeconds,
            0,
            false,
            deckJson,
            command.RequestFingerprint,
            null,
            null,
            existing?.SourceTicketId,
            existing?.SourceDropOrdinal,
            existing?.DrawingItemId,
            mercenaryJson)
        {
            ActivityDeploymentId = existing?.ActivityDeploymentId,
            SourceMissionClaimId = existing?.SourceMissionClaimId,
            SourceExpeditionAuthId = existing?.SourceExpeditionAuthId,
            SourceSpecializedRewardKey = existing?.SourceSpecializedRewardKey
        };

        const string upsert =
            """
            INSERT INTO player_expeditions
                (user_id, auth_id, run_id, request_revision, reward_revision, status,
                 position, event_id, request_id, deck_id, strength, order_available_at,
                 received_at, end_at, duration_seconds, reduced_time, is_expired, deck_json,
                 accept_fingerprint, finish_fingerprint, finish_response_json, claimed_at,
                 updated_at, source_ticket_id, source_drop_ordinal, drawing_item_id,
                 activity_deployment_id,source_mission_claim_id,source_expedition_auth_id,source_specialized_reward_key)
            VALUES
                (@user_id, @auth_id, @run_id, @request_revision, @reward_revision, @status,
                 @position, @event_id, @request_id, @deck_id, @strength, @order_available_at,
                 @received_at, @end_at, @duration_seconds, @reduced_time, @is_expired, @deck_json,
                 @accept_fingerprint, NULL, NULL, NULL, @updated_at,
                 @source_ticket_id, @source_drop_ordinal, @drawing_item_id,
                 @activity_deployment_id,@source_mission_claim_id,@source_expedition_auth_id,@source_specialized_reward_key)
            ON CONFLICT (user_id, auth_id) DO UPDATE SET
                run_id = EXCLUDED.run_id,
                request_revision = EXCLUDED.request_revision,
                reward_revision = EXCLUDED.reward_revision,
                status = EXCLUDED.status,
                position = EXCLUDED.position,
                event_id = EXCLUDED.event_id,
                request_id = EXCLUDED.request_id,
                deck_id = EXCLUDED.deck_id,
                strength = EXCLUDED.strength,
                order_available_at = EXCLUDED.order_available_at,
                received_at = EXCLUDED.received_at,
                end_at = EXCLUDED.end_at,
                duration_seconds = EXCLUDED.duration_seconds,
                reduced_time = EXCLUDED.reduced_time,
                is_expired = EXCLUDED.is_expired,
                deck_json = EXCLUDED.deck_json,
                accept_fingerprint = EXCLUDED.accept_fingerprint,
                finish_fingerprint = NULL,
                finish_response_json = NULL,
                claimed_at = NULL,
                updated_at = EXCLUDED.updated_at,
                source_ticket_id = EXCLUDED.source_ticket_id,
                source_drop_ordinal = EXCLUDED.source_drop_ordinal,
                drawing_item_id = EXCLUDED.drawing_item_id,
                activity_deployment_id = EXCLUDED.activity_deployment_id,
                source_mission_claim_id = EXCLUDED.source_mission_claim_id,
                source_expedition_auth_id = EXCLUDED.source_expedition_auth_id,
                source_specialized_reward_key = EXCLUDED.source_specialized_reward_key;
            """;
        await using (var insert = new NpgsqlCommand(upsert, connection, transaction))
        {
            AddStateParameters(insert, state);
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }

        if (command.Mercenary is { } borrowed)
            await RecordExpeditionBorrowAsync(connection, transaction, state, borrowed, cancellationToken);
        return new ExpeditionAcceptResult(state, false);
    }

    public async Task<ExpeditionRequestState?> CheckExpiredAsync(
        long userId,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken) =>
        (await CheckExpiredListAsync(userId, nowUtc, cancellationToken)).FirstOrDefault();

    public Task<IReadOnlyList<ExpeditionRequestState>> CheckExpiredListAsync(
        long userId,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken,
        bool includePermanentOffer = true) =>
        RefreshAndReadAsync(userId, nowUtc, acknowledge: true, cancellationToken, includePermanentOffer);

    public async Task<ExpeditionFinishResult> FinishAsync(
        ExpeditionFinishCommand command,
        CancellationToken cancellationToken)
    {
        var finishedAtUtc = command.FinishedAtUtc.ToUniversalTime();
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await PostgresPlayerAssetLock.AcquireAsync(
            connection,
            transaction,
            command.UserId,
            cancellationToken);
        await LockUserAsync(connection, transaction, command.UserId, cancellationToken);
        await RefreshAsync(connection, transaction, command.UserId, finishedAtUtc, cancellationToken);
        var result = await FinishInTransactionAsync(connection, transaction, command, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return result;
    }

    private async Task<ExpeditionFinishResult> FinishInTransactionAsync(NpgsqlConnection connection,
        NpgsqlTransaction transaction, ExpeditionFinishCommand command, CancellationToken cancellationToken)
    {
        var finishedAtUtc = command.FinishedAtUtc.ToUniversalTime();
        var state = await ReadForUpdateAsync(
            connection,
            transaction,
            command.UserId,
            command.AuthId,
            cancellationToken);
        if (state is null)
        {
            throw new ExpeditionStateException(
                "expedition_not_found",
                "The expedition request was not found.");
        }

        if (state.Status == ExpeditionLifecycleStatus.Before)
        {
            throw new ExpeditionStateException(
                "expedition_not_started",
                "The expedition request has not been accepted.");
        }

        ExpeditionDiscardPolicy.RequireNotDiscarded(state);

        if (state.Status == ExpeditionLifecycleStatus.Claimed)
        {
            if (state.FinishFingerprint == command.RequestFingerprint &&
                state.FinishResponseJson is not null)
            {
                return new ExpeditionFinishResult(state, true, state.FinishResponseJson);
            }

            throw new ExpeditionStateException(
                "expedition_finish_replay_conflict",
                "The expedition finish request does not match the stored result.");
        }

        PermanentExpeditionRewardPolicy.RequireMatchingRevision(
            state.RewardRevision,
            command.RewardRevision);
        if (state.Status == ExpeditionLifecycleStatus.Running && finishedAtUtc < state.EndAtUtc)
        {
            throw new ExpeditionStateException(
                "expedition_not_ready",
                "The expedition duration has not elapsed.");
        }

        var runId = state.RunId == Guid.Empty ? Guid.NewGuid() : state.RunId;
        var fixedReward = PermanentExpeditionRewardPolicy.ResolveFixedReward(state.RequestId);
        var successType = PermanentExpeditionDrops.Supports(state.RequestId)
            ? ExpeditionStrengthSnapshot.Read(state)?.SuccessType ?? 1 : 1;
        var extraRewards = PermanentExpeditionDrops.Supports(state.RequestId)
            ? PermanentExpeditionDrops.Roll(state.RequestId, successType, expeditionDropRandom)
            : RedWhiteExpeditionRewards.Supports(state.RequestId)
                ? RedWhiteExpeditionRewards.Roll(state.RequestId) : [];
        if (PermanentExpeditionDrops.Supports(state.RequestId))
            extraRewards = await GrantPermanentExpeditionDrawingsAsync(connection, transaction,
                state, runId, extraRewards, finishedAtUtc, cancellationToken);
        var baseGrants = PermanentExpeditionRewardPolicy
            .CreateGrants(command.UserId, runId, finishedAtUtc, state.RequestId)
            .Concat(extraRewards.Select((r, i) => (Reward: r, Ordinal: i))
                .Where(r => r.Reward.AnyType != 2202)
                .Select(r => new PlayerAssetLedgerEntry(null, command.UserId,
                    $"expedition:{runId:D}:drop:{r.Ordinal}", "expedition", state.RequestId,
                    r.Reward.AnyType, r.Reward.AnyId, r.Reward.Amount, finishedAtUtc))).ToArray();
        var mechanisms = JsonNode.Parse(state.DeckJson)!.AsArray().OfType<JsonObject>()
            .Select(BattleMechanismSnapshot.Read).FirstOrDefault(value => value is not null);
        var grants = BattleStartMechanismPolicy.AddCoinBonus(baseGrants, mechanisms?.CoinBasisPoints ?? 0);
        var eventPoints = await SettleEventExpeditionAsync(connection, transaction, state, extraRewards, finishedAtUtc, cancellationToken);
        var beforeAssets = await playerAssets.ReadInTransactionAsync(
            connection,
            transaction,
            command.UserId,
            lockForUpdate: true,
            cancellationToken);
        var insertedGrants = await playerAssets.InsertLedgerEntriesInTransactionAsync(
            connection,
            transaction,
            grants,
            ignoreDuplicates: true,
            cancellationToken);
        if (insertedGrants != grants.Length)
        {
            throw new InvalidOperationException(
                "The expedition reward ledger is already settled without a stored claim response.");
        }

        var afterAssets = await playerAssets.ReadInTransactionAsync(
            connection,
            transaction,
            command.UserId,
            lockForUpdate: true,
            cancellationToken);
        var completed = state with
        {
            RunId = runId,
            Status = ExpeditionLifecycleStatus.Claimed,
            IsExpired = true
        };
        var remaining = await ReadActiveForUpdateAsync(
            connection,
            transaction,
            command.UserId,
            command.AuthId,
            cancellationToken);
        var growth = await SettleDispatchedUnitGrowthAsync(
            connection,
            transaction,
            command.UserId,
            state.DeckJson,
            state.MercenaryJson,
            fixedReward.UnitExp,
            cancellationToken);
        var responseJson = command.ResponseFactory(
            new ExpeditionSettlementOutcome(
                completed,
                beforeAssets,
                afterAssets,
                grants,
                remaining)
            {
                BeforeUnits = growth.BeforeUnits,
                AfterUnits = growth.AfterUnits,
                CreditedUnitExp = growth.CreditedExp,
                BoostUnitExp = growth.BoostExp,
                ExtraRewards = eventPoints.Rewards,
                SuccessType = successType,
                EventPoints = eventPoints.Settlement,
                EventPointsDiscarded = eventPoints.Discarded
            });
        if (string.IsNullOrWhiteSpace(responseJson))
        {
            throw new InvalidOperationException(
                "Expedition settlement responses must be stored as non-empty JSON.");
        }

        const string finishSql =
            """
            UPDATE player_expeditions
            SET run_id = @run_id,
                status = 60,
                is_expired = TRUE,
                finish_fingerprint = @finish_fingerprint,
                finish_response_json = @finish_response_json,
                claimed_at = @claimed_at,
                updated_at = @updated_at
            WHERE user_id = @user_id AND auth_id = @auth_id;
            """;
        await using (var finish = new NpgsqlCommand(finishSql, connection, transaction))
        {
            finish.Parameters.AddWithValue("user_id", command.UserId);
            finish.Parameters.AddWithValue("auth_id", command.AuthId);
            finish.Parameters.AddWithValue("run_id", runId);
            finish.Parameters.AddWithValue("finish_fingerprint", command.RequestFingerprint);
            finish.Parameters.AddWithValue("finish_response_json", responseJson);
            finish.Parameters.AddWithValue("claimed_at", finishedAtUtc);
            finish.Parameters.AddWithValue("updated_at", finishedAtUtc);
            if (await finish.ExecuteNonQueryAsync(cancellationToken) != 1)
            {
                throw new InvalidOperationException("The expedition request completion was lost.");
            }
        }

        await RebalanceDrawingCapacityAsync(connection, transaction, command.UserId, finishedAtUtc, cancellationToken);
        await SettleExpeditionBorrowAsync(connection, transaction, command.UserId, runId, finishedAtUtc, cancellationToken);
        return new ExpeditionFinishResult(
            completed with
            {
                FinishFingerprint = command.RequestFingerprint,
                FinishResponseJson = responseJson
            },
            false,
            responseJson);
    }

    private readonly record struct ExpeditionUnitGrowth(
        IReadOnlyList<PlayerUnitRecord> BeforeUnits,
        IReadOnlyList<PlayerUnitRecord> AfterUnits,
        int CreditedExp,
        int BoostExp);

    /// <summary>
    /// Credits expedition_requests.reward_unit_exp to every party member that the player
    /// actually owns. The settlement used to publish only the coin reward, so the result
    /// screen showed "Exp +0" for all five units and nothing was ever persisted.
    /// Borrowed mercenaries are not in player_units and are skipped: their growth belongs
    /// to the lender, not the borrower.
    /// </summary>
    private async Task<ExpeditionUnitGrowth> SettleDispatchedUnitGrowthAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long userId,
        string deckJson,
        string? mercenaryJson,
        int rewardUnitExp,
        CancellationToken cancellationToken)
    {
        if (growthCatalog is null)
        {
            // No catalog configured: publish the roster unchanged rather than inventing
            // growth the store cannot persist.
            return new ExpeditionUnitGrowth([], [], 0, 0);
        }

        var unitIds = ReadDeckUnitIds(deckJson);
        if (unitIds.Count == 0)
        {
            return new ExpeditionUnitGrowth([], [], 0, 0);
        }

        var participants = unitIds.ToList();
        if (mercenaryJson is not null &&
            TryReadUnitId(JsonNode.Parse(mercenaryJson)?["mercenary_info"]?["unit_id"], out var guestUnitId))
            participants.Add(guestUnitId);
        var mechanism = JsonNode.Parse(deckJson)!.AsArray().OfType<JsonObject>()
            .Select(BattleMechanismSnapshot.Read).FirstOrDefault(value => value is not null);
        var boostExp = mechanism is null ? HakuExperienceBonusPolicy.Boost(rewardUnitExp, participants)
            : BattleStartMechanismPolicy.Boost(rewardUnitExp, mechanism.ExperienceBasisPoints);

        var playerRank = await ReadPlayerRankAsync(
            connection,
            transaction,
            userId,
            cancellationToken);
        var before = new List<PlayerUnitRecord>();
        var after = new List<PlayerUnitRecord>();
        var credited = 0;
        foreach (var unitId in unitIds)
        {
            var unit = await LockOwnedUnitAsync(
                connection,
                transaction,
                userId,
                unitId,
                cancellationToken);
            if (unit is null)
            {
                continue;
            }

            var change = BattleGrowthPolicy.ApplyUnitGrowth(
                unit,
                checked(rewardUnitExp + boostExp),
                playerRank,
                growthCatalog);
            before.Add(change.Before);
            credited = Math.Max(credited, change.CreditedExperience);
            after.Add(change.CreditedExperience == 0
                ? change.Before
                : await UpdateUnitGrowthAsync(
                    connection,
                    transaction,
                    userId,
                    change.Before,
                    change.After,
                    cancellationToken));
        }

        return new ExpeditionUnitGrowth(before, after, credited, boostExp);
    }

    /// <summary>
    /// Extracts the dispatched unit ids from the frozen deck snapshot. The snapshot is the
    /// protocol projection, so unit_id is a decimal string; tolerate a raw number too.
    /// </summary>
    private static IReadOnlyList<int> ReadDeckUnitIds(string deckJson)
    {
        var unitIds = new List<int>();
        if (string.IsNullOrWhiteSpace(deckJson) ||
            JsonNode.Parse(deckJson) is not JsonArray decks)
        {
            return unitIds;
        }

        foreach (var deckNode in decks)
        {
            if (deckNode is not JsonObject deck ||
                deck["positions"] is not JsonArray positions)
            {
                continue;
            }

            foreach (var positionNode in positions)
            {
                if (positionNode is JsonObject position &&
                    TryReadUnitId(position["unit_id"], out var unitId) &&
                    !unitIds.Contains(unitId))
                {
                    unitIds.Add(unitId);
                }
            }
        }

        return unitIds;
    }

    private static bool TryReadUnitId(JsonNode? node, out int unitId)
    {
        unitId = 0;
        if (node is not JsonValue value)
        {
            return false;
        }

        if (value.TryGetValue<string>(out var text))
        {
            return int.TryParse(
                text,
                NumberStyles.None,
                CultureInfo.InvariantCulture,
                out unitId) && unitId > 0;
        }

        return value.TryGetValue(out unitId) && unitId > 0;
    }

    private static async Task<int> ReadPlayerRankAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long userId,
        CancellationToken cancellationToken)
    {
        const string sql = "SELECT user_rank FROM players WHERE user_id = @user_id;";
        await using var query = new NpgsqlCommand(sql, connection, transaction);
        query.Parameters.AddWithValue("user_id", userId);
        return await query.ExecuteScalarAsync(cancellationToken) is int rank
            ? rank
            : throw new InvalidOperationException(
                "The expedition owner has no persisted player rank.");
    }

    private static async Task<PlayerUnitRecord?> LockOwnedUnitAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long userId,
        int unitId,
        CancellationToken cancellationToken)
    {
        const string sql =
            """
            SELECT unit_id, got_at, level, exp, promotion_level, unit_rank,
                   skill_max_step, is_view_promotion, synonym_max_hp, synonym_attack
            FROM player_units
            WHERE user_id = @user_id AND unit_id = @unit_id
            FOR UPDATE;
            """;
        await using var query = new NpgsqlCommand(sql, connection, transaction);
        query.Parameters.AddWithValue("user_id", userId);
        query.Parameters.AddWithValue("unit_id", unitId);
        await using var reader = await query.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? ReadExpeditionUnit(reader)
            : null;
    }

    private static async Task<PlayerUnitRecord> UpdateUnitGrowthAsync(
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
            RETURNING unit_id, got_at, level, exp, promotion_level, unit_rank,
                      skill_max_step, is_view_promotion, synonym_max_hp, synonym_attack;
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
            throw new InvalidOperationException(
                "The locked expedition unit row changed unexpectedly.");
        }

        return ReadExpeditionUnit(reader);
    }

    private static PlayerUnitRecord ReadExpeditionUnit(NpgsqlDataReader reader) =>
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

    public async Task<ExpeditionUseItemsResult> UseItemsAsync(
        ExpeditionUseItemsCommand command,
        CancellationToken cancellationToken)
    {
        var entered = System.Diagnostics.Stopwatch.GetTimestamp();
        ExpeditionItemUsePolicy.Validate(command);
        var usedAtUtc = command.UsedAtUtc.ToUniversalTime();
        var operationId = ExpeditionItemUsePolicy.ResolveOperationId(
            command.ClientOperationId,
            command.RequestFingerprint);
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await PostgresPlayerAssetLock.AcquireAsync(
            connection,
            transaction,
            command.UserId,
            cancellationToken);
        await LockUserAsync(connection, transaction, command.UserId, cancellationToken);

        if (command.ClientOperationId is null)
        {
            var legacyNow = usedAtUtc + System.Diagnostics.Stopwatch.GetElapsedTime(entered);
            var current = await ReadSelectedForUpdateAsync(connection, transaction, command.UserId,
                command.Items.Select(item => item.AuthId).ToArray(), cancellationToken);
            if (current.Count != command.Items.Count)
                throw new ExpeditionStateException("expedition_item_use_request_not_found", "找不到该玩家的远征请求。");
            var prefix = ExpeditionItemUsePolicy.LegacyRunPrefix(current);
            operationId = prefix + Guid.NewGuid().ToString("N");
            await using var recent = new NpgsqlCommand("""
                SELECT response_json FROM player_operations
                WHERE user_id=@user_id AND route=@route AND state='completed'
                  AND operation_id LIKE @prefix
                  AND request_fingerprint=@fingerprint
                  AND updated_at BETWEEN @earliest AND @requested_at
                ORDER BY updated_at DESC LIMIT 1 FOR UPDATE;
                """, connection, transaction);
            recent.Parameters.AddWithValue("user_id", command.UserId);
            recent.Parameters.AddWithValue("route", ExpeditionItemUsePolicy.OperationRoute);
            recent.Parameters.AddWithValue("fingerprint", command.RequestFingerprint);
            recent.Parameters.AddWithValue("prefix", prefix + "%");
            recent.Parameters.AddWithValue("earliest", legacyNow - ExpeditionItemUsePolicy.LegacyReplayWindow);
            recent.Parameters.AddWithValue("requested_at", legacyNow);
            if (await recent.ExecuteScalarAsync(cancellationToken) is string previous)
            {
                await transaction.CommitAsync(cancellationToken);
                return new ExpeditionUseItemsResult(previous, true);
            }
        }
        var assetOperationKey = ExpeditionItemUsePolicy.BuildAssetOperationKey(operationId);

        var operation = await PostgresPlayerOperationStore.ClaimAsync(
            connection,
            transaction,
            command.UserId,
            ExpeditionItemUsePolicy.OperationRoute,
            operationId,
            command.RequestFingerprint,
            usedAtUtc,
            cancellationToken);
        switch (operation.Status)
        {
            case PostgresPlayerOperationClaimStatus.Replayed:
                await transaction.CommitAsync(cancellationToken);
                return new ExpeditionUseItemsResult(operation.ResponseJson!, true);
            case PostgresPlayerOperationClaimStatus.Failed:
                await transaction.CommitAsync(cancellationToken);
                throw new ExpeditionStateException(
                    operation.ErrorCode ?? "expedition_item_use_failed",
                    "远征加速操作已失败，不能作为成功结果重放。");
            case PostgresPlayerOperationClaimStatus.Conflict:
                await transaction.CommitAsync(cancellationToken);
                throw new ExpeditionStateException(
                    "expedition_item_use_replay_conflict",
                    "同一操作编号的远征加速请求不一致。");
            case PostgresPlayerOperationClaimStatus.InProgress:
                await transaction.CommitAsync(cancellationToken);
                throw new ExpeditionStateException(
                    "expedition_item_use_in_progress",
                    "远征加速操作正在处理中。");
            case PostgresPlayerOperationClaimStatus.Started:
                break;
            default:
                throw new InvalidOperationException(
                    "The expedition item use operation has an unsupported state.");
        }

        var selectedStates = await ReadSelectedForUpdateAsync(
            connection,
            transaction,
            command.UserId,
            command.Items.Select(selection => selection.AuthId).ToArray(),
            cancellationToken);
        var selectedByAuthId = selectedStates.ToDictionary(state => state.AuthId);
        var updatedByAuthId = new Dictionary<long, ExpeditionRequestState>(command.Items.Count);
        foreach (var selection in command.Items)
        {
            if (!selectedByAuthId.TryGetValue(selection.AuthId, out var state))
            {
                throw new ExpeditionStateException(
                    "expedition_item_use_request_not_found",
                    "找不到该玩家的远征请求。");
            }

            updatedByAuthId.Add(
                selection.AuthId,
                ExpeditionItemUsePolicy.Apply(
                    state,
                    selection.ItemId,
                    selection.Amount,
                    usedAtUtc));
        }

        var debits = ExpeditionItemUsePolicy.BuildDebits(command.Items);
        var beforeAssets = await playerAssets.ReadInTransactionAsync(
            connection,
            transaction,
            command.UserId,
            lockForUpdate: true,
            cancellationToken);
        PlayerAssetBalances afterAssets;
        try
        {
            afterAssets = PlayerAssetPolicy.ApplyMutations(beforeAssets, debits);
        }
        catch (InvalidOperationException)
        {
            throw new ExpeditionStateException(
                "expedition_item_use_insufficient_item",
                "远征加速道具数量不足。");
        }

        var projectedRequests = (await ReadActiveForUpdateAsync(
                connection,
                transaction,
                command.UserId,
                cancellationToken))
            .Select(state => updatedByAuthId.GetValueOrDefault(state.AuthId, state))
            .ToArray();
        var responseJson = command.ResponseFactory(
            new ExpeditionItemUseOutcome(projectedRequests, beforeAssets, afterAssets));
        if (string.IsNullOrWhiteSpace(responseJson))
        {
            throw new InvalidOperationException("远征加速响应必须是非空 JSON。");
        }

        var assetResult = await playerAssets.TransactInTransactionAsync(
            connection,
            transaction,
            new PlayerAssetTransactionCommand(
                command.UserId,
                assetOperationKey,
                command.RequestFingerprint,
                "expedition_item_use",
                command.Items[0].ItemId,
                debits,
                responseJson,
                usedAtUtc),
            cancellationToken);
        switch (assetResult.Status)
        {
            case PlayerAssetTransactionStatus.Completed:
                break;
            case PlayerAssetTransactionStatus.InsufficientBalance:
                throw new ExpeditionStateException(
                    "expedition_item_use_insufficient_item",
                    "远征加速道具数量不足。");
            case PlayerAssetTransactionStatus.Replayed:
            case PlayerAssetTransactionStatus.Conflict:
                throw new InvalidOperationException(
                    "The expedition item use asset transaction has an unexpected operation state.");
            default:
                throw new InvalidOperationException(
                    "The expedition item use asset transaction has an unsupported state.");
        }

        foreach (var state in updatedByAuthId.Values)
        {
            await UpdateItemUseStateAsync(
                connection,
                transaction,
                state,
                usedAtUtc,
                cancellationToken);
        }

        await PostgresPlayerOperationStore.CompleteAsync(
            connection,
            transaction,
            command.UserId,
            ExpeditionItemUsePolicy.OperationRoute,
            operationId,
            command.RequestFingerprint,
            responseJson,
            command.ClientOperationId is null ? usedAtUtc + System.Diagnostics.Stopwatch.GetElapsedTime(entered) : usedAtUtc,
            cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new ExpeditionUseItemsResult(responseJson, false);
    }

    private async Task<ExpeditionRequestState?> ReadForUpdateAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long userId,
        long authId,
        CancellationToken cancellationToken)
    {
        var sql =
            $"SELECT {StateColumns} FROM player_expeditions " +
            "WHERE user_id = @user_id AND auth_id = @auth_id AND NOT capacity_overflow FOR UPDATE;";
        await using var query = new NpgsqlCommand(sql, connection, transaction);
        query.Parameters.AddWithValue("user_id", userId);
        query.Parameters.AddWithValue("auth_id", authId);
        await using var reader = await query.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadState(reader) : null;
    }

    private async Task<IReadOnlyList<ExpeditionRequestState>> ReadSelectedForUpdateAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long userId,
        IReadOnlyList<long> authIds,
        CancellationToken cancellationToken)
    {
        var sql =
            $"SELECT {StateColumns} FROM player_expeditions " +
            "WHERE user_id = @user_id AND auth_id = ANY(@auth_ids) AND NOT capacity_overflow " +
            "ORDER BY auth_id FOR UPDATE;";
        await using var query = new NpgsqlCommand(sql, connection, transaction);
        query.Parameters.AddWithValue("user_id", userId);
        query.Parameters.AddWithValue("auth_ids", authIds.ToArray());
        await using var reader = await query.ExecuteReaderAsync(cancellationToken);
        var states = new List<ExpeditionRequestState>();
        while (await reader.ReadAsync(cancellationToken))
        {
            states.Add(ReadState(reader));
        }

        return states;
    }

    internal static async Task<IReadOnlyList<ExpeditionRequestState>> ReadActiveForUpdateAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long userId,
        CancellationToken cancellationToken)
    {
        var sql =
            $"SELECT {StateColumns} FROM player_expeditions " +
            $"WHERE user_id = @user_id AND ({VisibleStatePredicate}) ORDER BY position, auth_id FOR UPDATE;";
        await using var query = new NpgsqlCommand(sql, connection, transaction);
        query.Parameters.AddWithValue("user_id", userId);
        query.Parameters.AddWithValue("permanent_auth", PermanentExpeditionPolicy.ResolveAuthId(userId));
        await using var reader = await query.ExecuteReaderAsync(cancellationToken);
        var states = new List<ExpeditionRequestState>();
        while (await reader.ReadAsync(cancellationToken))
        {
            states.Add(ReadState(reader));
        }

        return states;
    }

    private async Task<IReadOnlyList<ExpeditionRequestState>> ReadActiveForUpdateAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long userId,
        long excludedAuthId,
        CancellationToken cancellationToken)
    {
        var sql =
            $"SELECT {StateColumns} FROM player_expeditions " +
            $"WHERE user_id = @user_id AND auth_id <> @auth_id AND ({VisibleStatePredicate}) " +
            "ORDER BY position, auth_id FOR UPDATE;";
        await using var query = new NpgsqlCommand(sql, connection, transaction);
        query.Parameters.AddWithValue("user_id", userId);
        query.Parameters.AddWithValue("auth_id", excludedAuthId);
        query.Parameters.AddWithValue("permanent_auth", PermanentExpeditionPolicy.ResolveAuthId(userId));
        await using var reader = await query.ExecuteReaderAsync(cancellationToken);
        var states = new List<ExpeditionRequestState>();
        while (await reader.ReadAsync(cancellationToken))
        {
            states.Add(ReadState(reader));
        }

        return states;
    }

    private static async Task UpdateItemUseStateAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        ExpeditionRequestState state,
        DateTimeOffset updatedAtUtc,
        CancellationToken cancellationToken)
    {
        const string sql =
            """
            UPDATE player_expeditions
            SET status = @status,
                end_at = @end_at,
                reduced_time = @reduced_time,
                is_expired = @is_expired,
                updated_at = @updated_at
            WHERE user_id = @user_id AND auth_id = @auth_id;
            """;
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("user_id", state.UserId);
        command.Parameters.AddWithValue("auth_id", state.AuthId);
        command.Parameters.AddWithValue("status", (int)state.Status);
        command.Parameters.AddWithValue("end_at", state.EndAtUtc.ToUniversalTime());
        command.Parameters.AddWithValue("reduced_time", state.ReducedTime);
        command.Parameters.AddWithValue("is_expired", state.IsExpired);
        command.Parameters.AddWithValue("updated_at", updatedAtUtc.ToUniversalTime());
        if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
        {
            throw new InvalidOperationException("The expedition item use update was lost.");
        }
    }

    private static ExpeditionRequestState ReadState(NpgsqlDataReader reader) =>
        new(
            reader.GetInt64(0),
            reader.GetInt64(1),
            reader.IsDBNull(2) ? Guid.Empty : reader.GetGuid(2),
            reader.GetString(3),
            reader.IsDBNull(4) ? null : reader.GetString(4),
            (ExpeditionLifecycleStatus)reader.GetInt32(5),
            reader.GetInt32(6),
            reader.GetInt32(7),
            reader.GetInt32(8),
            reader.GetInt32(9),
            reader.GetInt64(10),
            reader.GetFieldValue<DateTimeOffset>(11),
            reader.GetFieldValue<DateTimeOffset>(12),
            reader.GetFieldValue<DateTimeOffset>(13),
            reader.GetInt32(14),
            reader.GetInt32(15),
            reader.GetBoolean(16),
            reader.GetString(17),
            reader.IsDBNull(18) ? null : reader.GetString(18),
            reader.IsDBNull(19) ? null : reader.GetString(19),
            reader.IsDBNull(20) ? null : reader.GetString(20),
            reader.IsDBNull(21) ? null : reader.GetGuid(21),
            reader.IsDBNull(22) ? null : reader.GetInt32(22),
            reader.IsDBNull(23) ? null : reader.GetInt64(23),
            reader.IsDBNull(24) ? null : reader.GetString(24))
        {
            ActivityDeploymentId = reader.IsDBNull(25) ? null : reader.GetGuid(25),
            SourceMissionClaimId = reader.IsDBNull(26) ? null : reader.GetGuid(26),
            SourceExpeditionAuthId = reader.IsDBNull(27) ? null : reader.GetInt64(27),
            SourceSpecializedRewardKey = reader.IsDBNull(28) ? null : reader.GetString(28)
        };

    private static void AddStateParameters(NpgsqlCommand command, ExpeditionRequestState state)
    {
        command.Parameters.Add("activity_deployment_id", NpgsqlTypes.NpgsqlDbType.Uuid).Value = (object?)state.ActivityDeploymentId ?? DBNull.Value;
        command.Parameters.Add("source_mission_claim_id", NpgsqlTypes.NpgsqlDbType.Uuid).Value = (object?)state.SourceMissionClaimId ?? DBNull.Value;
        command.Parameters.Add("source_expedition_auth_id", NpgsqlTypes.NpgsqlDbType.Bigint).Value = (object?)state.SourceExpeditionAuthId ?? DBNull.Value;
        command.Parameters.Add("source_specialized_reward_key", NpgsqlTypes.NpgsqlDbType.Text).Value = (object?)state.SourceSpecializedRewardKey ?? DBNull.Value;
        command.Parameters.AddWithValue("user_id", state.UserId);
        command.Parameters.AddWithValue("auth_id", state.AuthId);
        command.Parameters.AddWithValue("run_id", state.RunId);
        command.Parameters.AddWithValue("request_revision", state.RequestRevision);
        command.Parameters.Add("reward_revision", NpgsqlTypes.NpgsqlDbType.Text).Value =
            state.RewardRevision is null ? DBNull.Value : state.RewardRevision;
        command.Parameters.AddWithValue("status", (int)state.Status);
        command.Parameters.AddWithValue("position", state.Position);
        command.Parameters.AddWithValue("event_id", state.EventId);
        command.Parameters.AddWithValue("request_id", state.RequestId);
        command.Parameters.AddWithValue("deck_id", state.DeckId);
        command.Parameters.AddWithValue("strength", state.Strength);
        command.Parameters.AddWithValue(
            "order_available_at",
            state.OrderAvailableAtUtc.ToUniversalTime());
        command.Parameters.AddWithValue("received_at", state.ReceivedAtUtc.ToUniversalTime());
        command.Parameters.AddWithValue("end_at", state.EndAtUtc.ToUniversalTime());
        command.Parameters.AddWithValue("duration_seconds", state.DurationSeconds);
        command.Parameters.AddWithValue("reduced_time", state.ReducedTime);
        command.Parameters.AddWithValue("is_expired", state.IsExpired);
        command.Parameters.AddWithValue("deck_json", state.DeckJson);
        command.Parameters.Add("accept_fingerprint", NpgsqlTypes.NpgsqlDbType.Text).Value =
            state.AcceptFingerprint is null ? DBNull.Value : state.AcceptFingerprint;
        command.Parameters.AddWithValue("updated_at", state.ReceivedAtUtc.ToUniversalTime());
        command.Parameters.Add("source_ticket_id", NpgsqlTypes.NpgsqlDbType.Uuid).Value =
            state.SourceTicketId is null ? DBNull.Value : state.SourceTicketId.Value;
        command.Parameters.Add("source_drop_ordinal", NpgsqlTypes.NpgsqlDbType.Integer).Value =
            state.SourceDropOrdinal is null ? DBNull.Value : state.SourceDropOrdinal.Value;
        command.Parameters.Add("drawing_item_id", NpgsqlTypes.NpgsqlDbType.Bigint).Value =
            state.DrawingItemId is null ? DBNull.Value : state.DrawingItemId.Value;
    }

    private static async Task RefreshAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long userId,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken)
    {
        await PostgresPresentboxStore.SetClockAsync(connection, transaction, nowUtc, cancellationToken);
        const string sql =
            """
            UPDATE player_present_inbox i SET state='expired'
            FROM player_expedition_presents p JOIN player_expeditions e
                ON e.user_id=p.user_id AND e.auth_id=p.expedition_auth_id
            WHERE p.user_id=@user_id AND p.released_at IS NULL AND i.slot_id=p.slot_id
                AND i.state='pending' AND e.status=20 AND e.drawing_item_id=13000001;

            UPDATE player_expeditions SET status=40, is_expired=FALSE, updated_at=@now
            WHERE user_id=@user_id AND status=20 AND
                (drawing_item_id=13000001 OR (auth_id=@permanent AND request_id=1 AND drawing_item_id IS NULL));

            UPDATE player_expeditions
            SET request_revision = @revision, order_available_at = @grace_deadline, updated_at = @now
            WHERE user_id = @user_id AND status = 20 AND drawing_item_id IS NOT NULL
                AND request_revision = @legacy_revision;

            UPDATE player_expeditions e
            SET order_available_at = LEAST(e.order_available_at,d.ends_at,COALESCE(d.retired_at,d.ends_at)),updated_at=@now
            FROM event_release_deployments d
            WHERE e.user_id=@user_id AND e.status=20 AND e.event_id=42 AND e.activity_deployment_id=d.deployment_id
                AND e.order_available_at > LEAST(d.ends_at,COALESCE(d.retired_at,d.ends_at));

            UPDATE player_expeditions
            SET status = 40, is_expired = NOT capacity_overflow, updated_at = @now
            WHERE user_id = @user_id AND status = 20 AND drawing_item_id IS NOT NULL
                AND request_revision = @revision AND order_available_at <= @now;

            UPDATE player_expeditions
            SET status = 50,
                is_expired = FALSE,
                updated_at = @now
            WHERE user_id = @user_id AND status = 30 AND end_at <= @now;
            """;
        await using var refresh = new NpgsqlCommand(sql, connection, transaction);
        refresh.Parameters.AddWithValue("user_id", userId);
        refresh.Parameters.AddWithValue("permanent", PermanentExpeditionPolicy.ResolveAuthId(userId));
        refresh.Parameters.AddWithValue("now", nowUtc.ToUniversalTime());
        refresh.Parameters.AddWithValue("revision", ExpeditionRequestCompatibilityPolicy.Revision);
        refresh.Parameters.AddWithValue("legacy_revision", ExpeditionOfferExpiryPolicy.LegacyRevision);
        refresh.Parameters.AddWithValue("grace_deadline", ExpeditionOfferExpiryPolicy.Deadline(nowUtc));
        await refresh.ExecuteNonQueryAsync(cancellationToken);
        await RebalanceDrawingCapacityAsync(connection, transaction, userId, nowUtc, cancellationToken);
    }

    private static async Task LockUserAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long userId,
        CancellationToken cancellationToken)
    {
        const string sql = "SELECT pg_advisory_xact_lock(@user_id);";
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("user_id", userId);
        await command.ExecuteScalarAsync(cancellationToken);
    }

    private async Task<NpgsqlConnection> OpenAsync(CancellationToken cancellationToken)
    {
        var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        return connection;
    }
}
