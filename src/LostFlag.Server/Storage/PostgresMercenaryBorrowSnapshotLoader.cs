using LostFlag.Server.Application;
using Npgsql;

namespace LostFlag.Server.Storage;

// Resolves the owner-owned support selected by a battle ticket inside that ticket's transaction.
internal static class PostgresMercenaryBorrowSnapshotLoader
{
    public const string Revision = "mercenary-borrow-snapshot-local/v1";

    /// <summary>
    /// The caller MUST acquire these locks before any asset or row lock. Always locking the lower
    /// user ID first prevents a borrower transaction from appending its owner lock in the opposite order.
    /// </summary>
    public static async Task AcquirePlayerLocksAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long borrowerUserId,
        long ownerUserId,
        CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(borrowerUserId);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(ownerUserId);
        if (borrowerUserId == ownerUserId)
        {
            throw new ArgumentException("Borrower and owner must be different players.", nameof(ownerUserId));
        }

        await PostgresPlayerAssetLock.AcquireAsync(
            connection, transaction, Math.Min(borrowerUserId, ownerUserId), cancellationToken);
        await PostgresPlayerAssetLock.AcquireAsync(
            connection, transaction, Math.Max(borrowerUserId, ownerUserId), cancellationToken);
    }

    // The caller authenticates and acquires both player locks first; this method never owns the transaction.
    public static async Task<MercenaryUnitSnapshot?> LoadAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long borrowerUserId,
        BattleMercenaryIdentitySnapshot identity,
        int expectedUnitId,
        AlphaPlayableUnitCatalog unitCatalog,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(transaction);
        ArgumentNullException.ThrowIfNull(unitCatalog);
        if (identity is null || borrowerUserId <= 0 || identity.OwnerUserId <= 0 ||
            identity.OwnerUserId == borrowerUserId || identity.MercenaryId is < 1 or > MercenarySupportPolicy.SlotCount ||
            identity.AuthId <= 0 || expectedUnitId <= 0 ||
            !string.Equals(identity.RuleRevision, Revision, StringComparison.Ordinal) ||
            !unitCatalog.TryGetUnit(expectedUnitId, out _))
        {
            return null;
        }

        if (!await IsVisibleAsync(connection, transaction, borrowerUserId, identity.OwnerUserId, cancellationToken))
        {
            return null;
        }

        var support = await ReadSupportAsync(connection, transaction, identity, expectedUnitId, cancellationToken);
        if (support is null || !UnitRankEquipmentSlotPolicy.TryGetAllowedSlotCount(
                unitCatalog, expectedUnitId, support.Unit.UnitRank, out var allowedSlotCount) ||
            support.Gear.Any(gear => gear.Slot > allowedSlotCount))
        {
            return null;
        }

        var equipment = await ReadEquipmentAsync(
            connection, transaction, identity.OwnerUserId, support.Gear, cancellationToken);
        if (equipment is null)
        {
            return null;
        }

        var skills = await ReadSkillsAsync(connection, transaction, identity.OwnerUserId, expectedUnitId, cancellationToken);
        return new MercenaryUnitSnapshot(
            identity.OwnerUserId,
            identity.MercenaryId,
            identity.AuthId,
            support.Unit,
            skills,
            support.Gear.Select(gear => new MercenaryEquipmentSnapshot(gear.Slot, equipment[gear.AuthId])).ToArray());
    }

    private static async Task<bool> IsVisibleAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long borrowerUserId,
        long ownerUserId,
        CancellationToken cancellationToken)
    {
        const string where =
            "player.user_id = @owner_user_id AND player.user_id <> @actor_user_id AND " +
            "NOT COALESCE(relationship.low_user_blocked, FALSE) AND " +
            "NOT COALESCE(relationship.high_user_blocked, FALSE) AND " +
            "(COALESCE(relationship.is_friend, FALSE) OR COALESCE(settings.profile_settings, 0) = 0)";
        var owners = await PostgresFriendSocialStore.ReadPublicUsersAsync(
            connection,
            transaction,
            borrowerUserId,
            where,
            command => command.Parameters.AddWithValue("owner_user_id", ownerUserId),
            orderBy: null,
            limitClause: null,
            cancellationToken);
        return owners.Count == 1;
    }

    private static async Task<StoredSupport?> ReadSupportAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        BattleMercenaryIdentitySnapshot identity,
        int expectedUnitId,
        CancellationToken cancellationToken)
    {
        const string sql =
            "SELECT support.auth_id, unit.unit_id, unit.got_at, unit.level, unit.exp, unit.promotion_level, " +
            "unit.unit_rank, unit.skill_max_step, unit.is_view_promotion, unit.synonym_max_hp, unit.synonym_attack, " +
            "gear.slot, gear.equipment_auth_id " +
            "FROM player_mercenary_supports AS support " +
            "JOIN player_units AS unit ON unit.user_id = support.user_id AND unit.unit_id = support.unit_id " +
            "LEFT JOIN player_mercenary_support_equipments AS gear " +
            "ON gear.user_id = support.user_id AND gear.mercenary_id = support.mercenary_id " +
            "WHERE support.user_id = @owner_user_id AND support.mercenary_id = @mercenary_id " +
            "AND support.auth_id = @auth_id AND support.unit_id = @unit_id " +
            "AND support.revision = @support_revision ORDER BY gear.slot;";
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("owner_user_id", identity.OwnerUserId);
        command.Parameters.AddWithValue("mercenary_id", identity.MercenaryId);
        command.Parameters.AddWithValue("auth_id", identity.AuthId);
        command.Parameters.AddWithValue("unit_id", expectedUnitId);
        command.Parameters.AddWithValue("support_revision", MercenarySupportPolicy.Revision);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);

        StoredSupport? result = null;
        var slots = new HashSet<int>();
        var authIds = new HashSet<int>();
        while (await reader.ReadAsync(cancellationToken))
        {
            result ??= new StoredSupport(new PlayerUnitRecord(
                reader.GetInt32(1), reader.GetFieldValue<DateTimeOffset>(2), reader.GetInt32(3),
                reader.GetInt32(4), reader.GetInt32(5), reader.GetInt32(6), reader.GetInt32(7),
                reader.GetBoolean(8), reader.GetInt32(9), reader.GetInt32(10)));
            if (reader.IsDBNull(11)) continue;
            var slot = reader.GetInt32(11);
            var authId = reader.GetInt32(12);
            if (slot is < 1 or > 4 || authId <= 0 || !slots.Add(slot) || !authIds.Add(authId)) return null;
            result.Gear.Add(new PlayerDeckEquipmentRecord(slot, authId));
        }

        return result;
    }

    private static async Task<IReadOnlyList<PlayerUnitSkillRecord>> ReadSkillsAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long ownerUserId,
        int unitId,
        CancellationToken cancellationToken)
    {
        const string sql =
            "SELECT learning_type, skill_slot, skill_id, skill_level FROM player_unit_skills " +
            "WHERE user_id = @owner_user_id AND unit_id = @unit_id " +
            "ORDER BY learning_type, skill_slot;";
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("owner_user_id", ownerUserId);
        command.Parameters.AddWithValue("unit_id", unitId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var skills = new List<PlayerUnitSkillRecord>();
        while (await reader.ReadAsync(cancellationToken))
        {
            skills.Add(new PlayerUnitSkillRecord(
                unitId, reader.GetInt32(0), reader.GetInt32(1), reader.GetInt32(2), reader.GetInt32(3)));
        }

        return skills;
    }

    private static async Task<Dictionary<int, PlayerEquipmentRecord>?> ReadEquipmentAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long ownerUserId,
        IReadOnlyList<PlayerDeckEquipmentRecord> gear,
        CancellationToken cancellationToken)
    {
        if (gear.Count == 0) return [];
        const string sql =
            "SELECT auth_id, equipment_id, status, level, exp, extended_count, got_at FROM player_equipments " +
            "WHERE user_id = @owner_user_id AND auth_id = ANY(@auth_ids) " +
            "AND sold_at IS NULL AND consumed_at IS NULL AND consumed_by_enhancement_id IS NULL " +
            "AND consumed_by_enhancement_v2_id IS NULL AND consumed_by_extension_id IS NULL " +
            "AND warehouse_id IS NULL;";
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("owner_user_id", ownerUserId);
        command.Parameters.AddWithValue("auth_ids", gear.Select(item => item.AuthId).ToArray());
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var equipment = new Dictionary<int, PlayerEquipmentRecord>();
        while (await reader.ReadAsync(cancellationToken))
        {
            var authId = reader.GetInt32(0);
            if (reader.GetInt32(1) <= 0 || !equipment.TryAdd(authId, new PlayerEquipmentRecord(
                    authId, reader.GetInt32(1), reader.GetInt32(2), reader.GetInt32(3),
                    reader.GetInt32(4), reader.GetInt32(5), reader.GetFieldValue<DateTimeOffset>(6))))
            {
                return null;
            }
        }

        return equipment.Count == gear.Count ? equipment : null;
    }

    private sealed class StoredSupport(PlayerUnitRecord unit)
    {
        public PlayerUnitRecord Unit { get; } = unit;
        public List<PlayerDeckEquipmentRecord> Gear { get; } = [];
    }
}
