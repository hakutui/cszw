using System.Text.Json;
using LostFlag.Server.Application;
using Npgsql;
using NpgsqlTypes;

namespace LostFlag.Server.Storage;

/// <summary>
/// PostgreSQL-only Normal Alpha settlement. Duplicate conversion is the local,
/// non-official alpha-v1 policy recorded on every converted draw.
/// </summary>
internal sealed class PostgresNormalGachaAlphaStore : INormalGachaAlphaStore
{
    private const string OperationRoute = "gacha/play";

    private sealed record StoredOrder(
        string RequestFingerprint,
        DateTimeOffset RequestedAtUtc,
        DateTimeOffset ReplayUntilUtc,
        string SettlementJson,
        string ResponseJson);

    private static readonly JsonSerializerOptions SnapshotJsonOptions = new(JsonSerializerDefaults.Web);
    private readonly string connectionString;
    private readonly AlphaPlayableUnitCatalog catalog;
    private readonly NormalGachaPoolRevisionCatalog poolRevisions;
    private readonly PostgresPlayerAssetStore assetSettlements;
    private readonly UnitSkillLevelUpCatalog skillCatalog;
    private readonly TubeJadePolicy tubeJade;

    public PostgresNormalGachaAlphaStore(
        IConfiguration configuration,
        AlphaPlayableUnitCatalog catalog,
        NormalGachaPoolRevisionCatalog poolRevisions,
        PostgresPlayerAssetStore assetSettlements,
        UnitSkillLevelUpCatalog? skillCatalog = null)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        this.catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
        this.poolRevisions = poolRevisions ?? throw new ArgumentNullException(nameof(poolRevisions));
        this.assetSettlements = assetSettlements ??
            throw new ArgumentNullException(nameof(assetSettlements));
        this.skillCatalog = skillCatalog ?? UnitSkillLevelUpCatalog.EmbeddedDefault;
        tubeJade = new(configuration);
        connectionString = configuration.GetConnectionString("LostFlag") ??
            throw new InvalidOperationException("ConnectionStrings:LostFlag is required.");
    }

    public string ProviderName => "Postgres";

    public async Task<NormalGachaAlphaSettlementResult?> ReplayAsync(
        NormalGachaReplayRequest request, CancellationToken cancellationToken)
    {
        var button = NormalGachaAlphaPolicy.GetButton(request.ButtonId);
        if (request.UserId <= 0 || request.RequestedAtUtc.Offset != TimeSpan.Zero)
            throw new ArgumentException("Invalid gacha replay request.");
        await using var connection = await OpenAsync(cancellationToken);
        // Successful operation snapshots are immutable. This read deliberately precedes
        // current publication/catalog checks; retired content must remain replayable.
        const string operationSql =
            """
            SELECT o.state, o.request_fingerprint, o.response_json, o.error_code,
                   g.settlement_json
            FROM player_operations o
            LEFT JOIN LATERAL (
                SELECT settlement_json FROM normal_gacha_alpha_orders g
                WHERE g.user_id = o.user_id AND
                    (g.operation_id = o.operation_id OR
                     (g.operation_id IS NULL AND g.request_fingerprint = o.request_fingerprint
                      AND g.response_json = o.response_json))
                ORDER BY g.created_at DESC, g.order_id DESC LIMIT 1
            ) g ON true
            WHERE o.user_id = @user_id AND o.route = 'gacha/play' AND o.operation_id = @operation_id;
            """;
        const string windowSql =
            """
            SELECT 'completed', request_fingerprint, response_json, NULL::text, settlement_json
            FROM normal_gacha_alpha_orders
            WHERE user_id = @user_id AND button_id = @button_id
                AND operation_id IS NULL AND requested_at <= @now AND replay_until >= @now
            ORDER BY requested_at DESC, order_id DESC LIMIT 1;
            """;
        await using var query = new NpgsqlCommand(request.OperationId is null ? windowSql : operationSql, connection);
        query.Parameters.AddWithValue("user_id", request.UserId);
        query.Parameters.AddWithValue("button_id", request.ButtonId);
        query.Parameters.AddWithValue("now", request.RequestedAtUtc);
        query.Parameters.Add("operation_id", NpgsqlDbType.Text).Value = (object?)request.OperationId ?? DBNull.Value;
        await using var reader = await query.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;
        var state = reader.GetString(0);
        if (state == "pending") return new(NormalGachaAlphaSettlementStatus.Unavailable, null, null);
        if (!reader.IsDBNull(4))
        {
            var settlement = JsonSerializer.Deserialize<NormalGachaAlphaSettlement>(reader.GetString(4), SnapshotJsonOptions)
                ?? throw new InvalidOperationException("Missing gacha settlement snapshot.");
            if (settlement.UserId != request.UserId || settlement.ButtonId != request.ButtonId ||
                settlement.PoolId != request.ButtonId / 100 || settlement.FreePreciousCoinCost != button.FreePreciousCoinCost ||
                (request.PoolRevision is not null && request.PoolRevision != settlement.PoolRevision))
                return new(NormalGachaAlphaSettlementStatus.Conflict, null, null);
            return new(NormalGachaAlphaSettlementStatus.Replayed, settlement, reader.GetString(2));
        }
        // Historical insufficient-balance operations have no order row. Their
        // original fingerprint still contains the requested button identity.
        var fingerprint = reader.GetString(1);
        var marker = $":button:{request.ButtonId}";
        if (!(fingerprint.EndsWith(marker, StringComparison.Ordinal) || fingerprint.Contains(marker + ":", StringComparison.Ordinal)))
            return new(NormalGachaAlphaSettlementStatus.Conflict, null, null);
        return state == "failed" && !reader.IsDBNull(3) && reader.GetString(3) == NormalGachaAlphaPolicy.InsufficientBalanceErrorCode
            ? new(NormalGachaAlphaSettlementStatus.InsufficientBalance, null, reader.GetString(2))
            : new(NormalGachaAlphaSettlementStatus.Conflict, null, null);
    }

    public async Task InitializeAsync(CancellationToken cancellationToken)
    {
        const string readinessSql =
            """
            SELECT order_id, user_id, pool_id, pool_revision, request_fingerprint
            FROM normal_gacha_alpha_orders LIMIT 0;
            SELECT ledger_id, order_id, user_id, pool_revision, draw_index, prize_kind
            FROM normal_gacha_alpha_prize_ledger LIMIT 0;
            SELECT auth_id, user_id, equipment_id
            FROM player_equipments LIMIT 0;
            SELECT user_id, pool_id, mirror_misses, character_misses
            FROM player_gacha_pickup_pity LIMIT 0;
            """;

        await using var connection = await OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(readinessSql, connection);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<NormalGachaAlphaSettlementResult> SettleAsync(
        NormalGachaAlphaSettleCommand command,
        CancellationToken cancellationToken)
    {
        NormalGachaAlphaPolicy.ValidateCommand(command);
        var button = NormalGachaAlphaPolicy.GetButton(command.ButtonId);

        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        try
        {
            if (command.OperationId is not null)
            {
                var operation = await PostgresPlayerOperationStore.ClaimAsync(
                    connection,
                    transaction,
                    command.UserId,
                    OperationRoute,
                    command.OperationId,
                    command.RequestFingerprint,
                    command.RequestedAtUtc,
                    cancellationToken);
                switch (operation.Status)
                {
                    case PostgresPlayerOperationClaimStatus.Replayed:
                        await transaction.CommitAsync(cancellationToken);
                        var replay = await ReplayAsync(new NormalGachaReplayRequest(command.UserId,
                            command.ButtonId, command.OperationId, command.RequestedAtUtc, command.PoolRevision),
                            cancellationToken) ?? throw new InvalidOperationException("Lost gacha operation snapshot.");
                        return replay with { Settlement = null };
                    case PostgresPlayerOperationClaimStatus.Failed
                        when operation.ErrorCode == NormalGachaAlphaPolicy.InsufficientBalanceErrorCode:
                        await transaction.CommitAsync(cancellationToken);
                        return new NormalGachaAlphaSettlementResult(
                            NormalGachaAlphaSettlementStatus.InsufficientBalance,
                            null,
                            operation.ResponseJson);
                    case PostgresPlayerOperationClaimStatus.Conflict:
                        await transaction.CommitAsync(cancellationToken);
                        return new NormalGachaAlphaSettlementResult(
                            NormalGachaAlphaSettlementStatus.Conflict,
                            null,
                            null);
                    case PostgresPlayerOperationClaimStatus.InProgress:
                        await transaction.CommitAsync(cancellationToken);
                        return new NormalGachaAlphaSettlementResult(
                            NormalGachaAlphaSettlementStatus.Unavailable,
                            null,
                            null);
                    case PostgresPlayerOperationClaimStatus.Started:
                        break;
                    default:
                        throw new InvalidOperationException(
                            "The Normal Alpha gacha operation claim has an invalid state.");
                }
            }

            await PostgresPlayerAssetLock.AcquireAsync(
                connection,
                transaction,
                command.UserId,
                cancellationToken);

            if (command.OperationId is null)
            {
                var stored = await ReadReplayForUpdateAsync(
                    connection,
                    transaction,
                    command.UserId,
                    command.RequestFingerprint,
                    command.RequestedAtUtc,
                    cancellationToken);
                if (stored is not null)
                {
                    await transaction.CommitAsync(cancellationToken);
                    var replay = Replay(stored);
                    var snapshot = replay.Settlement!;
                    return snapshot.PoolId == command.PoolId && snapshot.ButtonId == command.ButtonId &&
                        snapshot.PoolRevision == command.PoolRevision && snapshot.FreePreciousCoinCost == button.FreePreciousCoinCost
                        ? replay : new(NormalGachaAlphaSettlementStatus.Conflict, null, null);
                }
            }

            var poolRevision = poolRevisions.Require(command.PoolRevision);
            if (poolRevision.PoolId != command.PoolId)
                throw new ArgumentException("Gacha revision and pool differ.");
            var drawPrizes = NormalGachaAlphaPolicy.ResolveDrawPrizes(command);
            GachaPitySnapshot? pity = null;
            if (command.EnablePickupPity)
            {
                var before = await ReadPityAsync(connection, transaction, command.UserId, GachaPickupPity.CounterKey(command), cancellationToken);
                var draw = GachaPickupPity.ApplyCommand(poolRevision, before, drawPrizes, command);
                drawPrizes = draw.Prizes;
                pity = draw.Snapshot;
            }
            var settlementCommand = command with
            {
                DrawPrizes = drawPrizes,
                DrawPrizesFactory = null
            };
            ValidatePoolPrizes(settlementCommand, poolRevision);

            var orderId = Guid.NewGuid();
            var orderKey = orderId.ToString("N");
            var acquisitions = await PlanAcquisitionsAsync(
                connection,
                transaction,
                settlementCommand,
                cancellationToken);
            await using var readTime = new NpgsqlCommand("SELECT clock_timestamp();", connection, transaction);
            var settledAt = new DateTimeOffset(((DateTime)(await readTime.ExecuteScalarAsync(cancellationToken))!).ToUniversalTime());
            var jade = tubeJade.Calculate(command.UserId, command.RequestedAtUtc, settledAt, poolRevision, drawPrizes, acquisitions);
            var mutations = NormalGachaAlphaPolicy.BuildAssetMutations(button, acquisitions).ToList();
            if (jade is { Amount: > 0 }) mutations.Add(new(TubeJadePolicy.CurrencyType, 0, jade.Amount));
            var assetTransaction = await assetSettlements.TransactInTransactionAsync(
                connection,
                transaction,
                new PlayerAssetTransactionCommand(
                    settlementCommand.UserId,
                    NormalGachaAlphaPolicy.BuildAssetOperationKey(orderId),
                    settlementCommand.RequestFingerprint,
                    "normal_gacha_master_57201_v1",
                    settlementCommand.PoolId,
                    mutations,
                    JsonSerializer.Serialize(new
                    {
                        order_key = orderKey,
                        pool_revision = settlementCommand.PoolRevision
                    }),
                    settlementCommand.RequestedAtUtc),
                cancellationToken);
            if (assetTransaction.Status == PlayerAssetTransactionStatus.InsufficientBalance)
            {
                if (settlementCommand.OperationId is not null)
                {
                    var failureResponse = NormalGachaAlphaPolicy.BuildInsufficientBalanceFailureResponse();
                    await PostgresPlayerOperationStore.FailAsync(
                        connection,
                        transaction,
                        settlementCommand.UserId,
                        OperationRoute,
                        settlementCommand.OperationId,
                        settlementCommand.RequestFingerprint,
                        failureResponse,
                        NormalGachaAlphaPolicy.InsufficientBalanceErrorCode,
                        settlementCommand.RequestedAtUtc,
                        cancellationToken);
                    await transaction.CommitAsync(cancellationToken);
                    return new NormalGachaAlphaSettlementResult(
                        NormalGachaAlphaSettlementStatus.InsufficientBalance,
                        null,
                        failureResponse);
                }

                await transaction.RollbackAsync(cancellationToken);
                return new NormalGachaAlphaSettlementResult(
                    NormalGachaAlphaSettlementStatus.InsufficientBalance,
                    null,
                    null);
            }

            if (assetTransaction.Status != PlayerAssetTransactionStatus.Completed)
            {
                throw new InvalidOperationException(
                    "Normal Alpha gacha asset settlement was not completed for a new order.");
            }

            await InsertNewUnitsAsync(
                connection,
                transaction,
                settlementCommand.UserId,
                acquisitions,
                settlementCommand.RequestedAtUtc,
                cancellationToken);
            acquisitions = await InsertEquipmentInstancesAsync(
                connection,
                transaction,
                settlementCommand.UserId,
                acquisitions,
                settlementCommand.RequestedAtUtc,
                cancellationToken);

            var settlement = new NormalGachaAlphaSettlement(
                settlementCommand.UserId,
                settlementCommand.PoolId,
                settlementCommand.PoolRevision,
                button.ButtonId,
                button.FreePreciousCoinCost,
                settlementCommand.RequestedAtUtc,
                assetTransaction.BeforeAssets,
                assetTransaction.AfterAssets,
                acquisitions,
                pity,
                jade);
            var responseJson = settlementCommand.ResponseFactory(settlement);
            ValidateResponseJson(responseJson);

            if (pity is not null)
                await WritePityAsync(connection, transaction, command.UserId, GachaPickupPity.CounterKey(command),
                    pity.After, command.RequestedAtUtc, cancellationToken);

            await InsertOrderAsync(
                connection,
                transaction,
                orderId,
                orderKey,
                settlementCommand,
                settlement,
                responseJson,
                cancellationToken);
            await InsertPrizeLedgerAsync(
                connection,
                transaction,
                orderId,
                settlementCommand.UserId,
                settlementCommand.PoolRevision,
                acquisitions,
                settlementCommand.RequestedAtUtc,
                cancellationToken);

            if (settlementCommand.OperationId is not null)
            {
                await PostgresPlayerOperationStore.CompleteAsync(
                    connection,
                    transaction,
                    settlementCommand.UserId,
                    OperationRoute,
                    settlementCommand.OperationId,
                    settlementCommand.RequestFingerprint,
                    responseJson,
                    settlementCommand.RequestedAtUtc,
                    cancellationToken);
            }

            await transaction.CommitAsync(cancellationToken);
            return new NormalGachaAlphaSettlementResult(
                NormalGachaAlphaSettlementStatus.Completed,
                settlement,
                responseJson);
        }
        catch
        {
            await transaction.RollbackAsync(CancellationToken.None);
            throw;
        }
    }

    private static async Task<GachaPityState> ReadPityAsync(NpgsqlConnection connection,
        NpgsqlTransaction transaction, long userId, int poolId, CancellationToken cancellationToken)
    {
        // The existing per-player transaction lock also protects a not-yet-created row.
        await using var query = new NpgsqlCommand("""
            SELECT mirror_misses, character_misses FROM player_gacha_pickup_pity
            WHERE user_id = @user_id AND pool_id = @pool_id;
            """, connection, transaction);
        query.Parameters.AddWithValue("user_id", userId);
        query.Parameters.AddWithValue("pool_id", poolId);
        await using var reader = await query.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? new(reader.GetInt32(0), reader.GetInt32(1)) : new();
    }

    private static async Task WritePityAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        long userId, int poolId, GachaPityState state, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var query = new NpgsqlCommand("""
            INSERT INTO player_gacha_pickup_pity(user_id, pool_id, mirror_misses, character_misses, updated_at)
            VALUES (@user_id, @pool_id, @mirror, @character, @now)
            ON CONFLICT (user_id, pool_id) DO UPDATE SET mirror_misses = EXCLUDED.mirror_misses,
                character_misses = EXCLUDED.character_misses, updated_at = EXCLUDED.updated_at;
            """, connection, transaction);
        query.Parameters.AddWithValue("user_id", userId);
        query.Parameters.AddWithValue("pool_id", poolId);
        query.Parameters.AddWithValue("mirror", state.MirrorMisses);
        query.Parameters.AddWithValue("character", state.CharacterMisses);
        query.Parameters.AddWithValue("now", now);
        await query.ExecuteNonQueryAsync(cancellationToken);
    }

    private static NormalGachaAlphaSettlementResult Replay(StoredOrder stored)
    {
        var settlement = JsonSerializer.Deserialize<NormalGachaAlphaSettlement>(
            stored.SettlementJson,
            SnapshotJsonOptions) ?? throw new InvalidOperationException(
                "The Normal Alpha gacha settlement snapshot could not be read.");
        return new NormalGachaAlphaSettlementResult(
            NormalGachaAlphaSettlementStatus.Replayed,
            settlement,
            stored.ResponseJson);
    }

    private async Task<IReadOnlyList<NormalGachaAlphaPrizeAcquisition>> PlanAcquisitionsAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        NormalGachaAlphaSettleCommand command,
        CancellationToken cancellationToken)
    {
        var drawPrizes = command.DrawPrizes
            ?? throw new InvalidOperationException("A settled Normal Alpha command has no draw prizes.");
        var uniqueUnitIds = drawPrizes
            .Where(prize => prize.PrizeKind == NormalGachaAlphaPrizeKind.Unit)
            .Select(prize => prize.UnitId)
            .Distinct()
            .ToArray();
        var uniqueEquipmentIds = drawPrizes
            .Where(prize => prize.PrizeKind == NormalGachaAlphaPrizeKind.Equipment)
            .Select(prize => prize.EquipmentId)
            .Distinct()
            .ToArray();
        const string unitSql =
            """
            SELECT unit_id
            FROM player_units
            WHERE user_id = @user_id
              AND unit_id = ANY(@unit_ids)
            FOR UPDATE;
            """;
        var ownedUnitIds = new HashSet<int>();
        if (uniqueUnitIds.Length > 0)
        {
            await using var query = new NpgsqlCommand(unitSql, connection, transaction);
            query.Parameters.AddWithValue("user_id", command.UserId);
            query.Parameters.Add("unit_ids", NpgsqlDbType.Array | NpgsqlDbType.Integer).Value =
                uniqueUnitIds;
            await using var reader = await query.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                ownedUnitIds.Add(reader.GetInt32(0));
            }
        }

        // Receipt history survives selling, consuming, and moving a mirror.
        // Settlement already holds the player's asset lock before planning.
        const string equipmentSql =
            """
            SELECT DISTINCT equipment_id
            FROM player_equipments
            WHERE user_id = @user_id
              AND equipment_id = ANY(@equipment_ids);
            """;
        var acquiredEquipmentIds = new HashSet<int>();
        if (uniqueEquipmentIds.Length > 0)
        {
            await using var query = new NpgsqlCommand(equipmentSql, connection, transaction);
            query.Parameters.AddWithValue("user_id", command.UserId);
            query.Parameters.Add(
                "equipment_ids",
                NpgsqlDbType.Array | NpgsqlDbType.Integer).Value = uniqueEquipmentIds;
            await using var reader = await query.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                acquiredEquipmentIds.Add(reader.GetInt32(0));
            }
        }

        var acquisitions = new List<NormalGachaAlphaPrizeAcquisition>(drawPrizes.Count);
        for (var index = 0; index < drawPrizes.Count; index++)
        {
            var prize = drawPrizes[index];
            if (prize.PrizeKind == NormalGachaAlphaPrizeKind.Equipment)
            {
                acquisitions.Add(new NormalGachaAlphaPrizeAcquisition(
                    index,
                    prize.SourcePrizeId,
                    prize.Rarity,
                    null,
                    null,
                    null,
                    prize.EquipmentId,
                    NormalGachaAlphaAcquisitionKind.Equipment,
                    prize.AwardAnyType,
                    prize.AwardAnyId,
                    prize.AwardAmount,
                    null)
                {
                    IsFirstAcquisition = acquiredEquipmentIds.Add(prize.EquipmentId)
                });
                continue;
            }

            if (!catalog.TryGetUnit(prize.UnitId, out var unit) || unit is null ||
                unit.CharacterVariationId != prize.CharacterVariationId)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(command),
                    $"Unit prize {prize.SourcePrizeId} is not in the approved playable-unit catalog.");
            }

            acquisitions.Add(ownedUnitIds.Add(prize.UnitId)
                ? NormalGachaAlphaPolicy.NewUnit(index, prize, unit)
                : NormalGachaAlphaPolicy.DuplicateSegment(index, prize, unit));
        }

        return acquisitions;
    }

    private async Task InsertNewUnitsAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long userId,
        IReadOnlyList<NormalGachaAlphaPrizeAcquisition> acquisitions,
        DateTimeOffset gotAtUtc,
        CancellationToken cancellationToken)
    {
        const string sql =
            """
            INSERT INTO player_units
                (user_id, unit_id, got_at, level, exp, promotion_level, unit_rank,
                 skill_max_step, is_view_promotion, synonym_max_hp, synonym_attack)
            VALUES
                (@user_id, @unit_id, @got_at, 1, 0, 0, @unit_rank, @skill_max_step, FALSE, 0, 0)
            ON CONFLICT (user_id, unit_id) DO NOTHING
            RETURNING unit_rank;
            """;
        foreach (var acquisition in acquisitions.Where(
                     value => value.Kind == NormalGachaAlphaAcquisitionKind.Unit))
        {
            if (!catalog.TryGetUnit(acquisition.UnitId!.Value, out var unit) || unit is null)
            {
                throw new InvalidOperationException(
                    "A Normal Alpha gacha acquisition lost its catalog unit.");
            }

            await using var insert = new NpgsqlCommand(sql, connection, transaction);
            insert.Parameters.AddWithValue("user_id", userId);
            insert.Parameters.AddWithValue("unit_id", acquisition.UnitId!.Value);
            insert.Parameters.AddWithValue("got_at", gotAtUtc);
            insert.Parameters.AddWithValue("unit_rank", unit.BasicRank);
            insert.Parameters.AddWithValue("skill_max_step", CompatibilityPlayerDefaults.StarterSkillMaxStep);
            var persistedRank = await insert.ExecuteScalarAsync(cancellationToken);
            if (persistedRank is null)
            {
                throw new InvalidOperationException(
                    "A Normal Alpha gacha unit changed ownership during settlement.");
            }

            await InsertInitialSkillsAsync(
                connection,
                transaction,
                userId,
                unit,
                Convert.ToInt32(persistedRank),
                gotAtUtc,
                skillCatalog,
                cancellationToken);
        }
    }

    private static async Task<IReadOnlyList<NormalGachaAlphaPrizeAcquisition>>
        InsertEquipmentInstancesAsync(
            NpgsqlConnection connection,
            NpgsqlTransaction transaction,
            long userId,
            IReadOnlyList<NormalGachaAlphaPrizeAcquisition> acquisitions,
            DateTimeOffset gotAtUtc,
            CancellationToken cancellationToken)
    {
        var materialized = new NormalGachaAlphaPrizeAcquisition[acquisitions.Count];
        for (var index = 0; index < acquisitions.Count; index++)
        {
            var acquisition = acquisitions[index];
            if (acquisition.Kind != NormalGachaAlphaAcquisitionKind.Equipment)
            {
                materialized[index] = acquisition;
                continue;
            }

            var equipment = await PostgresPlayerEquipmentStore.InsertAsync(
                connection,
                transaction,
                userId,
                acquisition.EquipmentId!.Value,
                gotAtUtc,
                cancellationToken);
            materialized[index] = acquisition with { EquipmentAuthId = equipment.AuthId, PostedToPresentbox = equipment.WarehouseId is not null };
        }

        return materialized;
    }

    internal static async Task InsertInitialSkillsAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long userId,
        AlphaPlayableUnit unit,
        int unitRank,
        DateTimeOffset updatedAtUtc,
        UnitSkillLevelUpCatalog skillCatalog,
        CancellationToken cancellationToken)
    {
        const string sql =
            """
            INSERT INTO player_unit_skills
                (user_id, unit_id, learning_type, skill_slot, skill_id, skill_level, updated_at)
            VALUES
                (@user_id, @unit_id, 0, @skill_slot, @skill_id, 1, @updated_at);
            """;
        for (var slot = 1; slot <= 2; slot++)
        {
            await using var insert = new NpgsqlCommand(sql, connection, transaction);
            insert.Parameters.AddWithValue("user_id", userId);
            insert.Parameters.AddWithValue("unit_id", unit.UnitId);
            insert.Parameters.AddWithValue("skill_slot", slot);
            insert.Parameters.AddWithValue("skill_id", unit.SkillIds[slot - 1]);
            insert.Parameters.AddWithValue("updated_at", updatedAtUtc);
            if (await insert.ExecuteNonQueryAsync(cancellationToken) != 1)
            {
                throw new InvalidOperationException(
                    "A Normal Alpha gacha unit skill could not be initialized.");
            }
        }

        await PostgresUnitRankPassivePersistence.EnsureAsync(
            connection,
            transaction,
            userId,
            unit.UnitId,
            unitRank,
            updatedAtUtc,
            skillCatalog,
            cancellationToken);
    }

    private static async Task InsertOrderAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid orderId,
        string orderKey,
        NormalGachaAlphaSettleCommand command,
        NormalGachaAlphaSettlement settlement,
        string responseJson,
        CancellationToken cancellationToken)
    {
        const string sql =
            """
            INSERT INTO normal_gacha_alpha_orders
                (order_id, user_id, pool_id, order_key, button_id, request_fingerprint, operation_id,
                 requested_at, replay_until, draw_prizes_json, pool_revision, settlement_json,
                 response_json, created_at)
            VALUES
                (@order_id, @user_id, @pool_id, @order_key, @button_id, @request_fingerprint, @operation_id,
                 @requested_at, @replay_until, @draw_prizes_json, @pool_revision, @settlement_json,
                 @response_json, @created_at);
            """;
        await using var insert = new NpgsqlCommand(sql, connection, transaction);
        insert.Parameters.AddWithValue("order_id", orderId);
        insert.Parameters.AddWithValue("user_id", command.UserId);
        insert.Parameters.AddWithValue("order_key", orderKey);
        insert.Parameters.AddWithValue("pool_id", command.PoolId);
        insert.Parameters.Add("operation_id", NpgsqlDbType.Text).Value = (object?)command.OperationId ?? DBNull.Value;
        insert.Parameters.AddWithValue("button_id", command.ButtonId);
        insert.Parameters.AddWithValue("request_fingerprint", command.RequestFingerprint);
        insert.Parameters.AddWithValue("requested_at", command.RequestedAtUtc);
        insert.Parameters.AddWithValue(
            "replay_until",
            command.RequestedAtUtc + NormalGachaAlphaPolicy.ReplayWindow);
        insert.Parameters.Add("draw_prizes_json", NpgsqlDbType.Jsonb).Value =
            JsonSerializer.Serialize(command.DrawPrizes, SnapshotJsonOptions);
        insert.Parameters.AddWithValue("pool_revision", command.PoolRevision);
        insert.Parameters.AddWithValue(
            "settlement_json",
            JsonSerializer.Serialize(settlement, SnapshotJsonOptions));
        insert.Parameters.AddWithValue("response_json", responseJson);
        insert.Parameters.AddWithValue("created_at", command.RequestedAtUtc);
        if (await insert.ExecuteNonQueryAsync(cancellationToken) != 1)
        {
            throw new InvalidOperationException("The Normal Alpha gacha order could not be stored.");
        }
    }

    private static async Task InsertPrizeLedgerAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid orderId,
        long userId,
        string poolRevision,
        IReadOnlyList<NormalGachaAlphaPrizeAcquisition> acquisitions,
        DateTimeOffset createdAtUtc,
        CancellationToken cancellationToken)
    {
        const string sql =
            """
            INSERT INTO normal_gacha_alpha_prize_ledger
                (order_id, user_id, pool_revision, draw_index, source_prize_id, prize_kind, rarity,
                 unit_id, character_variation_id, equipment_auth_id, equipment_id,
                 award_any_type, award_any_id, award_amount, conversion_policy, created_at)
            VALUES
                (@order_id, @user_id, @pool_revision, @draw_index, @source_prize_id, @prize_kind, @rarity,
                 @unit_id, @character_variation_id, @equipment_auth_id, @equipment_id,
                 @award_any_type, @award_any_id, @award_amount, @conversion_policy, @created_at);
            """;
        foreach (var acquisition in acquisitions)
        {
            await using var insert = new NpgsqlCommand(sql, connection, transaction);
            insert.Parameters.AddWithValue("order_id", orderId);
            insert.Parameters.AddWithValue("user_id", userId);
            insert.Parameters.AddWithValue("pool_revision", poolRevision);
            insert.Parameters.AddWithValue("draw_index", acquisition.DrawIndex);
            insert.Parameters.AddWithValue("source_prize_id", acquisition.SourcePrizeId);
            insert.Parameters.AddWithValue(
                "prize_kind",
                acquisition.Kind switch
                {
                    NormalGachaAlphaAcquisitionKind.Unit => "unit",
                    NormalGachaAlphaAcquisitionKind.DuplicateSegment => "duplicate_segment",
                    NormalGachaAlphaAcquisitionKind.Equipment => "equipment",
                    _ => throw new InvalidOperationException("Unknown gacha acquisition kind.")
                });
            insert.Parameters.AddWithValue("rarity", acquisition.Rarity);
            insert.Parameters.Add("unit_id", NpgsqlDbType.Integer).Value =
                (object?)acquisition.UnitId ?? DBNull.Value;
            insert.Parameters.Add("character_variation_id", NpgsqlDbType.Integer).Value =
                (object?)acquisition.CharacterVariationId ?? DBNull.Value;
            insert.Parameters.Add("equipment_auth_id", NpgsqlDbType.Integer).Value =
                (object?)acquisition.EquipmentAuthId ?? DBNull.Value;
            insert.Parameters.Add("equipment_id", NpgsqlDbType.Integer).Value =
                (object?)acquisition.EquipmentId ?? DBNull.Value;
            insert.Parameters.AddWithValue("award_any_type", acquisition.AwardAnyType);
            insert.Parameters.AddWithValue("award_any_id", acquisition.AwardAnyId);
            insert.Parameters.AddWithValue("award_amount", acquisition.AwardAmount);
            insert.Parameters.Add("conversion_policy", NpgsqlDbType.Text).Value =
                (object?)acquisition.DuplicateConversionPolicy ?? DBNull.Value;
            insert.Parameters.AddWithValue("created_at", createdAtUtc);
            if (await insert.ExecuteNonQueryAsync(cancellationToken) != 1)
            {
                throw new InvalidOperationException(
                    "The normal gacha prize ledger could not be stored.");
            }
        }
    }

    private static void ValidatePoolPrizes(
        NormalGachaAlphaSettleCommand command,
        NormalGachaPoolRevision revision)
    {
        var prizesById = revision.Prizes.ToDictionary(prize => prize.GachaPrizeId);
        foreach (var draw in command.DrawPrizes
                     ?? throw new InvalidOperationException(
                         "A settled Normal Alpha command has no draw prizes."))
        {
            if (!prizesById.TryGetValue(draw.SourcePrizeId, out var prize) ||
                draw.AwardAnyType != prize.AnyType ||
                draw.AwardAnyId != prize.AnyId ||
                draw.AwardAmount != prize.AnyNum ||
                draw.Rarity != TierRarity(prize.Tier))
            {
                throw new ArgumentOutOfRangeException(
                    nameof(command),
                    $"Prize {draw.SourcePrizeId} is not part of pool revision {revision.Id}.");
            }
        }
    }

    private static int TierRarity(NormalGachaPrizeTier tier) =>
        tier switch
        {
            NormalGachaPrizeTier.CharacterThreeStar or
            NormalGachaPrizeTier.EquipmentThreeStar => 3,
            NormalGachaPrizeTier.CharacterTwoStar or
            NormalGachaPrizeTier.EquipmentTwoStar => 2,
            NormalGachaPrizeTier.CharacterOneStar or
            NormalGachaPrizeTier.EquipmentOneStar => 1,
            _ => throw new ArgumentOutOfRangeException(nameof(tier), tier, "Unknown normal gacha tier.")
        };

    private static async Task<StoredOrder?> ReadReplayForUpdateAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long userId,
        string requestFingerprint,
        DateTimeOffset requestedAtUtc,
        CancellationToken cancellationToken)
    {
        const string sql =
            """
            SELECT request_fingerprint, requested_at, replay_until, settlement_json, response_json
            FROM normal_gacha_alpha_orders
            WHERE user_id = @user_id
              AND request_fingerprint = @request_fingerprint
              AND requested_at <= @requested_at + @replay_window
              AND replay_until >= @requested_at
            ORDER BY requested_at DESC, order_id DESC
            LIMIT 1
            FOR UPDATE;
            """;
        await using var query = new NpgsqlCommand(sql, connection, transaction);
        query.Parameters.AddWithValue("user_id", userId);
        query.Parameters.AddWithValue("request_fingerprint", requestFingerprint);
        query.Parameters.AddWithValue("requested_at", requestedAtUtc);
        query.Parameters.AddWithValue("replay_window", NormalGachaAlphaPolicy.ReplayWindow);
        await using var reader = await query.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? new StoredOrder(
                reader.GetString(0),
                reader.GetFieldValue<DateTimeOffset>(1),
                reader.GetFieldValue<DateTimeOffset>(2),
                reader.GetString(3),
                reader.GetString(4))
            : null;
    }

    private async Task<NpgsqlConnection> OpenAsync(CancellationToken cancellationToken)
    {
        var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        return connection;
    }

    private static void ValidateResponseJson(string responseJson)
    {
        if (string.IsNullOrWhiteSpace(responseJson))
        {
            throw new ArgumentException("A complete Normal Alpha gacha response snapshot is required.");
        }

        try
        {
            using var _ = JsonDocument.Parse(responseJson);
        }
        catch (JsonException exception)
        {
            throw new ArgumentException(
                "The Normal Alpha gacha response snapshot must be valid JSON.",
                nameof(responseJson),
                exception);
        }
    }
}
