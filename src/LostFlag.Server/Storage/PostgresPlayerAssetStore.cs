using System.Text.Json;
using Npgsql;

namespace LostFlag.Server.Storage;

public sealed partial class PostgresPlayerAssetStore(IConfiguration configuration) :
    IPlayerAssetTransactionStore
{
    private sealed record StoredPlayerAssetTransaction(
        string RequestFingerprint,
        PlayerAssetBalances BeforeAssets,
        PlayerAssetBalances AfterAssets,
        string ResponseJson);

    private static readonly JsonSerializerOptions SnapshotJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly string connectionString =
        configuration.GetConnectionString("LostFlag")
        ?? throw new InvalidOperationException("ConnectionStrings:LostFlag is required.");

    public async Task InitializeAsync(CancellationToken cancellationToken)
    {
        const string readinessSql =
            """
            SELECT ledger_id, user_id, source_key, ticket_id, source_kind,
                   source_id, assortment_type, asset_id, delta, created_at
            FROM player_asset_ledger LIMIT 0;
            SELECT user_id, assortment_type, asset_id, amount, updated_at
            FROM player_asset_balances LIMIT 0;
            SELECT transaction_id, user_id, operation_key, request_fingerprint,
                   source_kind, source_id, before_assets_json, after_assets_json,
                   response_json, created_at
            FROM player_asset_transactions LIMIT 0;
            """;
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(readinessSql, connection);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<PlayerAssetBalances> GetAssetsAsync(
        long userId,
        CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        return await ReadInTransactionAsync(
            connection,
            transaction: null,
            userId,
            lockForUpdate: false,
            cancellationToken);
    }

    public async Task<PlayerAssetTransactionResult> TransactAsync(
        PlayerAssetTransactionCommand command,
        CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var result = await TransactInTransactionAsync(
            connection,
            transaction,
            command,
            cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return result;
    }

    internal async Task<PlayerAssetTransactionResult> TransactInTransactionAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        PlayerAssetTransactionCommand command,
        CancellationToken cancellationToken)
    {
        PlayerAssetPolicy.ValidateTransaction(command);
        await PostgresPlayerAssetLock.AcquireAsync(
            connection,
            transaction,
            command.UserId,
            cancellationToken);

        var stored = await ReadTransactionAsync(
            connection,
            transaction,
            command.UserId,
            command.OperationKey,
            cancellationToken);
        if (stored is not null)
        {
            var replayed = string.Equals(
                stored.RequestFingerprint,
                command.RequestFingerprint,
                StringComparison.Ordinal);
            return new PlayerAssetTransactionResult(
                replayed
                    ? PlayerAssetTransactionStatus.Replayed
                    : PlayerAssetTransactionStatus.Conflict,
                stored.BeforeAssets,
                stored.AfterAssets,
                replayed ? stored.ResponseJson : null);
        }

        var before = await ReadInTransactionAsync(
            connection,
            transaction,
            command.UserId,
            lockForUpdate: true,
            cancellationToken);
        var mutations = PlayerAssetPolicy.ResolveMutations(command, before);
        PlayerAssetBalances after;
        try
        {
            after = PlayerAssetPolicy.ApplyMutations(before, mutations);
        }
        catch (InvalidOperationException)
        {
            return new PlayerAssetTransactionResult(
                PlayerAssetTransactionStatus.InsufficientBalance,
                before,
                before,
                null);
        }

        var responseJson = PlayerAssetPolicy.CreateResponse(command, before, after);
        var completedCommand = command with { ResponseJson = responseJson };
        var createdAtUtc = command.CreatedAtUtc.ToUniversalTime();
        var entries = mutations
            .Select((mutation, index) => new PlayerAssetLedgerEntry(
                null,
                command.UserId,
                $"asset_transaction:{command.OperationKey}:{index}",
                command.SourceKind,
                command.SourceId,
                mutation.AssortmentType,
                mutation.AssetId,
                mutation.Delta,
                createdAtUtc))
            .ToArray();
        await InsertLedgerEntriesInTransactionAsync(
            connection,
            transaction,
            entries,
            ignoreDuplicates: false,
            cancellationToken);
        await InsertTransactionAsync(
            connection,
            transaction,
            completedCommand,
            before,
            after,
            createdAtUtc,
            cancellationToken);
        return new PlayerAssetTransactionResult(
            PlayerAssetTransactionStatus.Completed,
            before,
            after,
            responseJson);
    }

    internal async Task<IReadOnlyList<PlayerAssetLedgerEntry>> ListLedgerAsync(
        long userId,
        CancellationToken cancellationToken)
    {
        const string sql =
            """
            SELECT ticket_id, user_id, source_key, source_kind, source_id,
                   assortment_type, asset_id, delta, created_at
            FROM player_asset_ledger
            WHERE user_id = @user_id
            ORDER BY created_at, ledger_id;
            """;
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("user_id", userId);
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

    internal async Task<int> InsertLedgerEntriesInTransactionAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        IReadOnlyList<PlayerAssetLedgerEntry> entries,
        bool ignoreDuplicates,
        CancellationToken cancellationToken)
    {
        var insertSql =
            """
            INSERT INTO player_asset_ledger
                (user_id, source_key, ticket_id, source_kind, source_id,
                 assortment_type, asset_id, delta, created_at)
            VALUES
                (@user_id, @source_key, @ticket_id, @source_kind, @source_id,
                 @assortment_type, @asset_id, @delta, @created_at)
            """ +
            (ignoreDuplicates
                ? " ON CONFLICT (user_id, source_key) DO NOTHING RETURNING ledger_id;"
                : " RETURNING ledger_id;");
        const string creditBalanceSql =
            """
            INSERT INTO player_asset_balances
                (user_id, assortment_type, asset_id, amount, updated_at)
            VALUES
                (@user_id, @assortment_type, @asset_id, @amount, @updated_at)
            ON CONFLICT (user_id, assortment_type, asset_id) DO UPDATE SET
                amount = player_asset_balances.amount + EXCLUDED.amount,
                updated_at = EXCLUDED.updated_at;
            """;
        const string debitBalanceSql =
            """
            UPDATE player_asset_balances
            SET amount = amount + @amount,
                updated_at = @updated_at
            WHERE user_id = @user_id
              AND assortment_type = @assortment_type
              AND asset_id = @asset_id
              AND amount >= -@amount
            RETURNING amount;
            """;

        var insertedCount = 0;
        foreach (var entry in entries)
        {
            await using var insert = new NpgsqlCommand(insertSql, connection, transaction);
            insert.Parameters.AddWithValue("user_id", entry.UserId);
            insert.Parameters.AddWithValue("source_key", entry.SourceKey);
            insert.Parameters.Add("ticket_id", NpgsqlTypes.NpgsqlDbType.Uuid).Value =
                entry.TicketId is null ? DBNull.Value : entry.TicketId.Value;
            insert.Parameters.AddWithValue("source_kind", entry.SourceKind);
            insert.Parameters.AddWithValue("source_id", entry.SourceId);
            insert.Parameters.AddWithValue("assortment_type", entry.AssortmentType);
            insert.Parameters.AddWithValue("asset_id", entry.AssetId);
            insert.Parameters.AddWithValue("delta", entry.Delta);
            insert.Parameters.AddWithValue("created_at", entry.CreatedAtUtc);
            var insertedLedgerId = await insert.ExecuteScalarAsync(cancellationToken);
            if (insertedLedgerId is null or DBNull)
            {
                continue;
            }

            insertedCount++;
            var mutationSql = entry.Delta > 0 ? creditBalanceSql : debitBalanceSql;
            await using var balance = new NpgsqlCommand(mutationSql, connection, transaction);
            balance.Parameters.AddWithValue("user_id", entry.UserId);
            balance.Parameters.AddWithValue("assortment_type", entry.AssortmentType);
            balance.Parameters.AddWithValue("asset_id", entry.AssetId);
            balance.Parameters.AddWithValue("amount", entry.Delta);
            balance.Parameters.AddWithValue("updated_at", entry.CreatedAtUtc);
            var changedBalance = entry.Delta > 0
                ? await balance.ExecuteNonQueryAsync(cancellationToken)
                : await balance.ExecuteScalarAsync(cancellationToken) is null ? 0 : 1;
            if (changedBalance != 1)
            {
                throw new InvalidOperationException(
                    "The player asset balance mutation could not be applied.");
            }
        }

        return insertedCount;
    }

    internal async Task<PlayerAssetBalances> ReadInTransactionAsync(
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

        var sql =
            """
            SELECT assortment_type, asset_id, amount
            FROM player_asset_balances
            WHERE user_id = @user_id
            ORDER BY assortment_type, asset_id
            """ + (lockForUpdate ? " FOR UPDATE;" : ";");
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("user_id", userId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        long skillPoints = 0;
        long ordinaryCoin = 0;
        long freeCoin = 0;
        long paidCoin = 0;
        var items = new List<PlayerAssetItemBalance>();
        var growthEquipments = new List<PlayerAssetGrowthEquipmentBalance>();
        var ruinAssets = new List<PlayerAssetRuinBalance>();
        long minigamePoint = 0;
        long conquestPoint = 0;
        long rescuePoint = 0;
        long dust = 0;
        long gachaReductionPoint = 0;
        while (await reader.ReadAsync(cancellationToken))
        {
            var assortmentType = reader.GetInt32(0);
            var assetId = reader.GetInt64(1);
            var amount = reader.GetInt64(2);
            switch (assortmentType)
            {
                case FirstNormalStageSettlementPolicy.SkillPointAssortmentType when assetId == 0:
                    skillPoints = amount;
                    break;
                case FirstNormalStageSettlementPolicy.OrdinaryCoinAssortmentType when assetId == 0:
                    ordinaryCoin = amount;
                    break;
                case FirstNormalStageSettlementPolicy.FreePreciousCoinAssortmentType when assetId == 0:
                    freeCoin = amount;
                    break;
                case PlayerAssetPolicy.PaidPreciousCoinAssortmentType when assetId == 0:
                    paidCoin = amount;
                    break;
                case FirstNormalStageSettlementPolicy.ItemAssortmentType:
                    if (amount > 0)
                    {
                        items.Add(new PlayerAssetItemBalance(assetId, amount));
                    }

                    break;
                case PlayerAssetPolicy.GrowthEquipmentAssortmentType
                    when PlayerAssetPolicy.IsSupported(assortmentType, assetId):
                    if (amount > int.MaxValue)
                    {
                        throw new InvalidOperationException(
                            $"Growth equipment balance {assetId} exceeds Int32.MaxValue.");
                    }

                    growthEquipments.Add(new PlayerAssetGrowthEquipmentBalance(
                        assetId,
                        checked((int)amount)));
                    break;
                case PlayerAssetPolicy.MinigamePointAssortmentType when assetId == 0:
                    minigamePoint = amount;
                    break;
                case PlayerAssetPolicy.ConquestPointAssortmentType when assetId == 0:
                    conquestPoint = amount;
                    break;
                case PlayerAssetPolicy.RescuePointAssortmentType when assetId == 0:
                    if (amount > int.MaxValue) throw new InvalidOperationException("Rescue points exceed native Int32 capacity.");
                    rescuePoint = amount;
                    break;
                case PlayerAssetPolicy.DustAssortmentType when assetId == 0:
                    if (amount > int.MaxValue) throw new InvalidOperationException("Mikuji points exceed native Int32 capacity.");
                    dust = amount;
                    break;
                case PlayerAssetPolicy.GachaReductionPointAssortmentType when assetId == 0:
                    if (amount > int.MaxValue) throw new InvalidOperationException("Tube jade exceeds native Int32 capacity.");
                    gachaReductionPoint = amount;
                    break;
                case 10000 or 10101 or 10201 or 2601 or 2602 when PlayerAssetPolicy.IsSupported(assortmentType, assetId):
                    if (amount > int.MaxValue) throw new InvalidOperationException("Ruin asset exceeds native Int32 capacity.");
                    if (amount > 0) ruinAssets.Add(new(assortmentType, assetId, amount));
                    break;
                default:
                    throw new InvalidOperationException(
                        $"Unsupported player asset balance {assortmentType}/{assetId}.");
            }
        }

        return new PlayerAssetBalances(skillPoints, ordinaryCoin, freeCoin, items)
        {
            PaidCoin = paidCoin,
            GrowthEquipments = growthEquipments,
            RuinAssets = ruinAssets,
            MinigamePoint = minigamePoint,
            ConquestPoint = conquestPoint,
            RescuePoint = rescuePoint,
            Dust = dust,
            GachaReductionPoint = gachaReductionPoint
        };
    }

    private static async Task<StoredPlayerAssetTransaction?> ReadTransactionAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long userId,
        string operationKey,
        CancellationToken cancellationToken)
    {
        const string sql =
            """
            SELECT request_fingerprint, before_assets_json, after_assets_json, response_json
            FROM player_asset_transactions
            WHERE user_id = @user_id AND operation_key = @operation_key
            FOR UPDATE;
            """;
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("user_id", userId);
        command.Parameters.AddWithValue("operation_key", operationKey);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        return new StoredPlayerAssetTransaction(
            reader.GetString(0),
            DeserializeAssets(reader.GetString(1)),
            DeserializeAssets(reader.GetString(2)),
            reader.GetString(3));
    }

    private static async Task InsertTransactionAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        PlayerAssetTransactionCommand command,
        PlayerAssetBalances before,
        PlayerAssetBalances after,
        DateTimeOffset createdAtUtc,
        CancellationToken cancellationToken)
    {
        const string sql =
            """
            INSERT INTO player_asset_transactions
                (transaction_id, user_id, operation_key, request_fingerprint,
                 source_kind, source_id, before_assets_json, after_assets_json,
                 response_json, created_at)
            VALUES
                (@transaction_id, @user_id, @operation_key, @request_fingerprint,
                 @source_kind, @source_id, @before_assets_json, @after_assets_json,
                 @response_json, @created_at);
            """;
        await using var insert = new NpgsqlCommand(sql, connection, transaction);
        insert.Parameters.AddWithValue("transaction_id", Guid.NewGuid());
        insert.Parameters.AddWithValue("user_id", command.UserId);
        insert.Parameters.AddWithValue("operation_key", command.OperationKey);
        insert.Parameters.AddWithValue("request_fingerprint", command.RequestFingerprint);
        insert.Parameters.AddWithValue("source_kind", command.SourceKind);
        insert.Parameters.AddWithValue("source_id", command.SourceId);
        insert.Parameters.AddWithValue(
            "before_assets_json",
            JsonSerializer.Serialize(before, SnapshotJsonOptions));
        insert.Parameters.AddWithValue(
            "after_assets_json",
            JsonSerializer.Serialize(after, SnapshotJsonOptions));
        insert.Parameters.AddWithValue("response_json", command.ResponseJson);
        insert.Parameters.AddWithValue("created_at", createdAtUtc);
        if (await insert.ExecuteNonQueryAsync(cancellationToken) != 1)
        {
            throw new InvalidOperationException("The player asset transaction could not be stored.");
        }
    }

    private static PlayerAssetBalances DeserializeAssets(string json)
    {
        var assets = JsonSerializer.Deserialize<PlayerAssetBalances>(json, SnapshotJsonOptions)
            ?? throw new InvalidOperationException(
                "The player asset transaction balance snapshot could not be read.");
        return assets with
        {
            GrowthEquipments = assets.GrowthEquipments ?? []
        };
    }

    private async Task<NpgsqlConnection> OpenAsync(CancellationToken cancellationToken)
    {
        var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        return connection;
    }
}
