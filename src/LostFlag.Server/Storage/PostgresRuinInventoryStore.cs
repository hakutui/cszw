using System.Globalization;
using System.Text.Json.Nodes;
using Npgsql;

namespace LostFlag.Server.Storage;

/// <summary>Per-synonym state. <c>Status</c> is the client's UserSynonymResponseData.status.</summary>
internal sealed record PlayerSynonymState(int Status, DateTimeOffset GotAt);

/// <summary>Per-treasure state. The owned count lives in player_asset_balances, not here.</summary>
internal sealed record PlayerTreasureState(DateTimeOffset GotAt);

/// <summary>Per-module state. <c>CurrentLevel</c> 0 means the module is owned but not activated.</summary>
internal sealed record PlayerArtifactModuleState(int CurrentLevel, DateTimeOffset GotAt);

/// <summary>
/// The extra state behind the client's <c>user_synonyms</c>, <c>user_treasures</c> and
/// <c>user_artifact_modules</c> common response fields.
/// </summary>
internal sealed record PlayerRuinInventoryState(
    IReadOnlyDictionary<long, PlayerSynonymState> Synonyms,
    IReadOnlyDictionary<long, PlayerTreasureState> Treasures,
    IReadOnlyDictionary<long, PlayerArtifactModuleState> ArtifactModules)
{
    public static PlayerRuinInventoryState Empty { get; } = new(
        new Dictionary<long, PlayerSynonymState>(),
        new Dictionary<long, PlayerTreasureState>(),
        new Dictionary<long, PlayerArtifactModuleState>());
}

/// <summary>
/// Reads and records the 0117 state tables that back the three ruin-sourced inventories.
/// </summary>
/// <remarks>
/// <para>
/// Quantities are deliberately NOT stored here. <c>player_asset_balances</c> stays the single
/// source of truth for how many of each the player owns — AssortmentTypeID 2601 Synonym,
/// 2602 SynonymWithSlotUnlockItem, 10201 Treasure and 10101 ArtifactModule all land there
/// through the ordinary <see cref="PlayerAssetPolicy"/> path the ruin reward flow already uses.
/// These tables only carry what a balance row cannot express: acquisition time, synonym status
/// and artifact module level. <c>player_treasures.item_num</c> and
/// <c>player_artifact_modules.stock_num</c> therefore stay at their 0 default and are never read;
/// projecting from them instead of the balances would create a second, divergent count.
/// </para>
/// <para>
/// Every write is a state row whose <c>got_at</c> only ever records the first acquisition.
/// Replays and later grants refresh <c>updated_at</c> alone.
/// </para>
/// </remarks>
internal sealed class PostgresRuinInventoryStore(IConfiguration configuration)
{
    /// <summary>AssortmentTypeID.Synonym — the bare synonym granted by opening a treasure.</summary>
    public const int SynonymAssortmentType = 2601;

    /// <summary>AssortmentTypeID.SynonymWithSlotUnlockItem — the ruin exploration drop.</summary>
    public const int SynonymWithSlotAssortmentType = 2602;

    /// <summary>AssortmentTypeID.Treasure.</summary>
    public const int TreasureAssortmentType = 10201;

    /// <summary>AssortmentTypeID.ArtifactModule — the client calls these exploration skills.</summary>
    public const int ArtifactModuleAssortmentType = 10101;

    // Shipped 7.4.0 UserSynonymData.get_IsObtained (0x239f1e4) tests status == 1.
    private const int DefaultSynonymStatus = 1;

    private readonly string connectionString = configuration.GetConnectionString("LostFlag")
        ?? throw new InvalidOperationException("ConnectionStrings:LostFlag is required.");

    public async Task<PlayerRuinInventoryState> ReadAsync(long userId, CancellationToken cancellationToken)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        return await ReadInTransactionAsync(connection, transaction: null, userId, cancellationToken);
    }

    internal static async Task<PlayerRuinInventoryState> ReadInTransactionAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction? transaction,
        long userId,
        CancellationToken cancellationToken)
    {
        var synonyms = new Dictionary<long, PlayerSynonymState>();
        var treasures = new Dictionary<long, PlayerTreasureState>();
        var modules = new Dictionary<long, PlayerArtifactModuleState>();

        await using (var command = Command(
            connection,
            transaction,
            "SELECT synonym_id,status,got_at FROM player_synonyms WHERE user_id=@u ORDER BY synonym_id;",
            ("u", userId)))
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                synonyms[reader.GetInt32(0)] = new(
                    reader.GetInt32(1),
                    reader.GetFieldValue<DateTimeOffset>(2));
            }
        }

        await using (var command = Command(
            connection,
            transaction,
            "SELECT treasure_id,got_at FROM player_treasures WHERE user_id=@u ORDER BY treasure_id;",
            ("u", userId)))
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                treasures[reader.GetInt32(0)] = new(reader.GetFieldValue<DateTimeOffset>(1));
            }
        }

        await using (var command = Command(
            connection,
            transaction,
            "SELECT artifact_module_id,current_level,got_at FROM player_artifact_modules " +
            "WHERE user_id=@u ORDER BY artifact_module_id;",
            ("u", userId)))
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                modules[reader.GetInt64(0)] = new(
                    reader.GetInt32(1),
                    reader.GetFieldValue<DateTimeOffset>(2));
            }
        }

        return new(synonyms, treasures, modules);
    }

    internal static async Task<JsonObject> BuildStatusAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, long userId,
        PlayerAssetBalances balance, CancellationToken cancellationToken)
    {
        var current = balance.RuinAssets.Where(asset => asset.AssortmentType == 10000)
            .Sum(asset => asset.Amount);
        await using var command = Command(connection, transaction,
            "SELECT COALESCE(SUM(delta),0)::bigint FROM player_asset_ledger " +
            "WHERE user_id=@u AND assortment_type=10000 AND delta>0;", ("u", userId));
        var total = (long)(await command.ExecuteScalarAsync(cancellationToken))!;
        return new JsonObject
        {
            ["ruin_point"] = current.ToString(CultureInfo.InvariantCulture),
            ["total_ruin_point"] = total.ToString(CultureInfo.InvariantCulture)
        };
    }

    /// <summary>
    /// Records the state rows for the ruin-sourced assets in <paramref name="grants"/>.
    /// Callers pass the same mutation list they hand to the asset transaction, in the same
    /// database transaction, so a state row can never outlive the balance that justifies it.
    /// </summary>
    internal static async Task RecordGrantsAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long userId,
        IEnumerable<PlayerAssetMutation> grants,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        foreach (var grant in grants.Where(grant => grant.Delta > 0))
        {
            var sql = grant.AssortmentType switch
            {
                SynonymAssortmentType or SynonymWithSlotAssortmentType =>
                    "INSERT INTO player_synonyms (user_id,synonym_id,status,got_at,updated_at) " +
                    "VALUES (@u,@id,@status,@now,@now) " +
                    "ON CONFLICT (user_id,synonym_id) DO UPDATE SET status=EXCLUDED.status,updated_at=GREATEST(player_synonyms.updated_at,EXCLUDED.updated_at);",
                TreasureAssortmentType =>
                    "INSERT INTO player_treasures (user_id,treasure_id,got_at,updated_at) " +
                    "VALUES (@u,@id,@now,@now) " +
                    "ON CONFLICT (user_id,treasure_id) DO UPDATE SET updated_at=GREATEST(player_treasures.updated_at,EXCLUDED.updated_at);",
                ArtifactModuleAssortmentType =>
                    "INSERT INTO player_artifact_modules (user_id,artifact_module_id,got_at,updated_at) " +
                    "VALUES (@u,@id,@now,@now) " +
                    "ON CONFLICT (user_id,artifact_module_id) DO UPDATE SET updated_at=GREATEST(player_artifact_modules.updated_at,EXCLUDED.updated_at);",
                _ => null
            };
            if (sql is null)
            {
                continue;
            }

            await using var command = Command(connection, transaction, sql, ("u", userId), ("id", grant.AssetId), ("now", now));
            if (grant.AssortmentType is SynonymAssortmentType or SynonymWithSlotAssortmentType)
            {
                command.Parameters.AddWithValue("status", DefaultSynonymStatus);
            }

            await command.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    private static NpgsqlCommand Command(
        NpgsqlConnection connection,
        NpgsqlTransaction? transaction,
        string sql,
        params (string Name, object Value)[] values)
    {
        var command = new NpgsqlCommand(sql, connection, transaction);
        foreach (var (name, value) in values)
        {
            command.Parameters.AddWithValue(name, value);
        }

        return command;
    }
}
