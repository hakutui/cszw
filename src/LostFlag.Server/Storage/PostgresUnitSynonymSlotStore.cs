using Npgsql;

namespace LostFlag.Server.Storage;

/// <summary>
/// One row of <c>player_unit_synonym_slots</c>, shaped like the client's
/// <c>UserUnitSynonymResponseData</c>.
/// </summary>
/// <remarks>
/// <see cref="SynonymId"/> 0 means the slot is unlocked but carries no synonym. The slot still
/// contributes its <see cref="MaxHp"/> and <see cref="Attack"/> in that state — the recovered
/// Master <c>synonyms</c> table has no numeric column at all, so the parameters come from the slot
/// level alone and never from which synonym is equipped.
/// </remarks>
public sealed record PlayerUnitSynonymSlot(int Slot, int Level, int SynonymId, int MaxHp, int Attack);

/// <summary>
/// Reads and writes the per-slot synonym detail behind the client's <c>user_units[].synonyms</c>
/// array.
/// </summary>
/// <remarks>
/// <para>
/// <c>player_units.synonym_max_hp</c> and <c>player_units.synonym_attack</c> stay the aggregate the
/// battle math reads (<c>NativeUnitParameterCalculator</c>); this table is the detail the UI needs
/// to draw each individual slot. Every write path therefore ends in
/// <see cref="SyncAggregateInTransactionAsync"/> so the two can never drift.
/// </para>
/// </remarks>
internal sealed class PostgresUnitSynonymSlotStore(IConfiguration configuration)
{
    private readonly string connectionString = configuration.GetConnectionString("LostFlag")
        ?? throw new InvalidOperationException("ConnectionStrings:LostFlag is required.");

    public async Task<IReadOnlyDictionary<int, IReadOnlyList<PlayerUnitSynonymSlot>>> ReadAsync(
        long userId,
        CancellationToken cancellationToken)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        return await ReadInTransactionAsync(connection, transaction: null, userId, cancellationToken);
    }

    internal static async Task<IReadOnlyDictionary<int, IReadOnlyList<PlayerUnitSynonymSlot>>>
        ReadInTransactionAsync(
            NpgsqlConnection connection,
            NpgsqlTransaction? transaction,
            long userId,
            CancellationToken cancellationToken)
    {
        var units = new Dictionary<int, List<PlayerUnitSynonymSlot>>();
        await using (var command = Command(
            connection,
            transaction,
            "SELECT unit_id,slot,level,synonym_id,max_hp,attack FROM player_unit_synonym_slots " +
            "WHERE user_id=@u ORDER BY unit_id,slot;",
            ("u", userId)))
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                var unitId = reader.GetInt32(0);
                if (!units.TryGetValue(unitId, out var slots))
                {
                    slots = [];
                    units[unitId] = slots;
                }

                slots.Add(new(
                    reader.GetInt32(1),
                    reader.GetInt32(2),
                    reader.GetInt32(3),
                    reader.GetInt32(4),
                    reader.GetInt32(5)));
            }
        }

        return units.ToDictionary(
            pair => pair.Key,
            pair => (IReadOnlyList<PlayerUnitSynonymSlot>)pair.Value);
    }

    internal static async Task<IReadOnlyList<PlayerUnitSynonymSlot>> ReadUnitInTransactionAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long userId,
        int unitId,
        CancellationToken cancellationToken)
    {
        var slots = new List<PlayerUnitSynonymSlot>();
        await using var command = Command(
            connection,
            transaction,
            "SELECT slot,level,synonym_id,max_hp,attack FROM player_unit_synonym_slots " +
            "WHERE user_id=@u AND unit_id=@unit ORDER BY slot;",
            ("u", userId),
            ("unit", unitId));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            slots.Add(new(
                reader.GetInt32(0),
                reader.GetInt32(1),
                reader.GetInt32(2),
                reader.GetInt32(3),
                reader.GetInt32(4)));
        }

        return slots;
    }

    /// <summary>
    /// True when the player owns the unit. The slot table has a composite foreign key onto
    /// <c>player_units</c>, so checking first turns a raw constraint violation into a readable
    /// protocol error.
    /// </summary>
    internal static async Task<bool> OwnsUnitInTransactionAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long userId,
        int unitId,
        CancellationToken cancellationToken)
    {
        await using var command = Command(
            connection,
            transaction,
            "SELECT 1 FROM player_units WHERE user_id=@u AND unit_id=@unit;",
            ("u", userId),
            ("unit", unitId));
        return await command.ExecuteScalarAsync(cancellationToken) is not null;
    }

    /// <summary>Inserts a freshly unlocked slot. Does nothing when the slot already exists.</summary>
    internal static async Task<bool> UnlockInTransactionAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long userId,
        int unitId,
        int slot,
        int level,
        int maxHp,
        int attack,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        await using var command = Command(
            connection,
            transaction,
            "INSERT INTO player_unit_synonym_slots " +
            "(user_id,unit_id,slot,level,synonym_id,max_hp,attack,unlocked_at,updated_at) " +
            "VALUES (@u,@unit,@slot,@level,0,@hp,@atk,@now,@now) " +
            "ON CONFLICT (user_id,unit_id,slot) DO NOTHING;",
            ("u", userId),
            ("unit", unitId),
            ("slot", slot),
            ("level", level),
            ("hp", maxHp),
            ("atk", attack),
            ("now", now));
        return await command.ExecuteNonQueryAsync(cancellationToken) > 0;
    }

    /// <summary>Rewrites a slot's level and rolled parameters after a level up or a reroll.</summary>
    internal static async Task SetParametersInTransactionAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long userId,
        int unitId,
        int slot,
        int level,
        int maxHp,
        int attack,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        await using var command = Command(
            connection,
            transaction,
            // GREATEST keeps the table's updated_at >= unlocked_at check satisfied even when the
            // compatibility clock steps backwards across an event window change.
            "UPDATE player_unit_synonym_slots " +
            "SET level=@level,max_hp=@hp,attack=@atk,updated_at=GREATEST(@now,unlocked_at) " +
            "WHERE user_id=@u AND unit_id=@unit AND slot=@slot;",
            ("u", userId),
            ("unit", unitId),
            ("slot", slot),
            ("level", level),
            ("hp", maxHp),
            ("atk", attack),
            ("now", now));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>Equips (or, with 0, clears) the synonym sitting in a slot.</summary>
    internal static async Task SetSynonymInTransactionAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long userId,
        int unitId,
        int slot,
        int synonymId,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        await using var command = Command(
            connection,
            transaction,
            "UPDATE player_unit_synonym_slots " +
            "SET synonym_id=@synonym,updated_at=GREATEST(@now,unlocked_at) " +
            "WHERE user_id=@u AND unit_id=@unit AND slot=@slot;",
            ("u", userId),
            ("unit", unitId),
            ("slot", slot),
            ("synonym", synonymId),
            ("now", now));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>
    /// Recomputes <c>player_units.synonym_max_hp</c> and <c>synonym_attack</c> from the unit's
    /// slot rows. Call this after every mutation: the aggregate is what the battle parameter
    /// calculator and every existing <c>user_units</c> projection read.
    /// </summary>
    internal static async Task SyncAggregateInTransactionAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long userId,
        int unitId,
        CancellationToken cancellationToken)
    {
        await using var command = Command(
            connection,
            transaction,
            "UPDATE player_units SET " +
            "synonym_max_hp=(SELECT COALESCE(SUM(max_hp),0)::int FROM player_unit_synonym_slots " +
            "                WHERE user_id=@u AND unit_id=@unit)," +
            "synonym_attack=(SELECT COALESCE(SUM(attack),0)::int FROM player_unit_synonym_slots " +
            "                WHERE user_id=@u AND unit_id=@unit) " +
            "WHERE user_id=@u AND unit_id=@unit;",
            ("u", userId),
            ("unit", unitId));
        await command.ExecuteNonQueryAsync(cancellationToken);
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
