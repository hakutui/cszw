using System.Data;
using LostFlag.Server.Application;
using Microsoft.Extensions.Configuration;
using Npgsql;

namespace LostFlag.Server.Storage;

internal sealed class PostgresMercenaryDirectoryStore : IMercenaryDirectoryStore
{
    private readonly string connectionString;
    private readonly FriendSocialLimits limits;
    private readonly AlphaPlayableUnitCatalog unitCatalog;

    public PostgresMercenaryDirectoryStore(
        IConfiguration configuration,
        FriendSocialLimits limits,
        AlphaPlayableUnitCatalog unitCatalog)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(limits);
        ArgumentNullException.ThrowIfNull(unitCatalog);
        if (limits.RecommendationLimit <= 0) throw new ArgumentOutOfRangeException(nameof(limits));
        connectionString = configuration.GetConnectionString("LostFlag")
            ?? throw new InvalidOperationException("ConnectionStrings:LostFlag is required.");
        this.limits = limits;
        this.unitCatalog = unitCatalog;
    }

    public Task<MercenaryDirectorySnapshot> ReadAsync(FriendSession session, CancellationToken cancellationToken) =>
        ReadAsync(session, null, cancellationToken);

    public Task<MercenaryDirectorySnapshot> ReadOwnersAsync(FriendSession session, IReadOnlyList<long> ownerIds,
        CancellationToken cancellationToken) => ReadAsync(session, ownerIds, cancellationToken);

    private async Task<MercenaryDirectorySnapshot> ReadAsync(
        FriendSession session,
        IReadOnlyList<long>? ownerIds,
        CancellationToken cancellationToken)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(
            IsolationLevel.RepeatableRead, cancellationToken);
        if (!await PostgresFriendSocialStore.IsAuthenticatedAsync(
                connection, transaction, session, cancellationToken))
        {
            await transaction.RollbackAsync(CancellationToken.None);
            return new MercenaryDirectorySnapshot(false, []);
        }

        IReadOnlyList<FriendPublicUser> owners;
        if (ownerIds is not null)
        {
            // Exact profile/list targets must not depend on the recommendation limit.
            // Apply the same self/friend/public visibility and mutual block rules.
            owners = await PostgresFriendSocialStore.ReadPublicUsersAsync(connection, transaction, session.UserId,
                "player.user_id = ANY(@owner_ids) AND (player.user_id=@actor_user_id OR " +
                "(NOT COALESCE(relationship.low_user_blocked,FALSE) AND NOT COALESCE(relationship.high_user_blocked,FALSE) " +
                "AND (COALESCE(relationship.is_friend,FALSE) OR COALESCE(settings.profile_settings,0)=0)))",
                command => command.Parameters.AddWithValue("owner_ids", ownerIds.Distinct().ToArray()),
                "player.user_id", null, cancellationToken);
        }
        else
        {
            var friends = await ReadVisibleOwnersAsync(connection, transaction, session.UserId, friendsOnly: true, cancellationToken);
            var publicOwners = await ReadVisibleOwnersAsync(connection, transaction, session.UserId, friendsOnly: false, cancellationToken);
            owners = friends.Concat(publicOwners).ToArray();
        }
        var entries = await ReadEntriesAsync(connection, transaction, owners, unitCatalog, cancellationToken);
        if (ownerIds is not null)
        {
            await transaction.CommitAsync(cancellationToken);
            return new MercenaryDirectorySnapshot(true, entries);
        }

        var uses = await PostgresMercenaryRewards.ReadUsesAsync(
            connection, transaction, session.UserId, entries, cancellationToken);
        var expedition = await ReadExpeditionUsesAsync(connection, transaction, session.UserId, entries, uses, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new MercenaryDirectorySnapshot(true, entries) { UseCounts = expedition.Uses, ExpeditionUses = expedition.Active };
    }

    private static async Task<(IReadOnlyList<MercenaryUseCount> Uses, IReadOnlyList<ExpeditionMercenaryUse> Active)>
        ReadExpeditionUsesAsync(NpgsqlConnection c, NpgsqlTransaction t, long borrower,
            IReadOnlyList<MercenaryDirectoryEntry> entries, IReadOnlyList<MercenaryUseCount> normal, CancellationToken ct)
    {
        var counts = normal.ToDictionary(u => (u.OwnerUserId, u.MercenaryId));
        var visible = entries.SelectMany(e => e.Supports).ToDictionary(s => (s.OwnerUserId, s.MercenaryId));
        var ownerIds = entries.Select(entry => entry.Owner.UserId).Distinct().ToArray();
        var active = new List<ExpeditionMercenaryUse>();
        await using (var q = new NpgsqlCommand("SELECT owner_user_id,mercenary_id,use_count,last_used_at " +
            "FROM mercenary_directory_use_stats WHERE borrower_user_id=@borrower AND kind='expedition' " +
            "AND owner_user_id=ANY(@owners);", c, t))
        {
            q.Parameters.AddWithValue("borrower", borrower);
            q.Parameters.AddWithValue("owners", ownerIds);
            await using var r = await q.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                var key = (r.GetInt64(0), r.GetInt32(1));
                if (!visible.TryGetValue(key, out var current)) continue;
                counts.TryGetValue(key, out var prior);
                // Native matches owner+slot, NOT auth: changing the support cannot erase cooldown.
                counts[key] = new(key.Item1, key.Item2, current.AuthId, checked((prior?.UseCount ?? 0) + r.GetInt64(2)))
                    { LastExpeditionAt = r.GetFieldValue<DateTimeOffset>(3) };
            }
        }
        await using (var q = new NpgsqlCommand("SELECT owner_user_id,mercenary_id,auth_id FROM mercenary_expedition_uses " +
            "WHERE borrower_user_id=@borrower AND settled_at IS NULL ORDER BY owner_user_id,mercenary_id;", c, t))
        {
            q.Parameters.AddWithValue("borrower", borrower);
            await using var r = await q.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct)) active.Add(new(r.GetInt64(0), r.GetInt32(1), r.GetInt32(2)));
        }
        await using (var q = new NpgsqlCommand("""
            SELECT u.owner_user_id,u.mercenary_id,SUM(u.use_count)::bigint,MAX(u.last_used_at) FILTER(WHERE u.kind='raid'),
                MAX(u.last_used_at) FILTER(WHERE u.kind='ruin') FROM mercenary_directory_use_stats u
            WHERE u.borrower_user_id=@borrower AND u.owner_user_id=ANY(@owners) AND u.kind IN ('raid','ruin','totalwar')
            GROUP BY u.owner_user_id,u.mercenary_id;
            """, c, t))
        {
            q.Parameters.AddWithValue("borrower", borrower);
            q.Parameters.AddWithValue("owners", ownerIds);
            await using var r = await q.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                var key = (r.GetInt64(0), r.GetInt32(1));
                if (!visible.TryGetValue(key, out var current)) continue;
                counts.TryGetValue(key, out var prior);
                counts[key] = new(key.Item1,key.Item2,current.AuthId,checked((prior?.UseCount ?? 0)+r.GetInt64(2)))
                {
                    LastExpeditionAt=prior?.LastExpeditionAt,
                    LastRaidAt=r.IsDBNull(3) ? null : r.GetFieldValue<DateTimeOffset>(3),
                    LastRuinAt=r.IsDBNull(4) ? null : r.GetFieldValue<DateTimeOffset>(4)
                };
            }
        }
        return (counts.Values.OrderBy(u => u.OwnerUserId).ThenBy(u => u.MercenaryId).ToArray(), active);
    }

    private async Task<IReadOnlyList<FriendPublicUser>> ReadVisibleOwnersAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long viewerUserId,
        bool friendsOnly,
        CancellationToken cancellationToken)
    {
        const string hasSupport = "EXISTS (SELECT 1 FROM player_mercenary_supports support " +
                                  "WHERE support.user_id = player.user_id)";
        if (friendsOnly)
        {
            return await PostgresFriendSocialStore.ReadPublicUsersAsync(
                connection,
                transaction,
                viewerUserId,
                $"player.user_id <> @actor_user_id AND relationship.is_friend " +
                $"AND NOT relationship.low_user_blocked AND NOT relationship.high_user_blocked AND {hasSupport}",
                configure: null,
                orderBy: "player.user_id",
                limitClause: null,
                cancellationToken: cancellationToken);
        }

        return await PostgresFriendSocialStore.ReadPublicUsersAsync(
            connection,
            transaction,
            viewerUserId,
            $"player.user_id <> @actor_user_id AND COALESCE(settings.profile_settings, 0) = 0 " +
            $"AND (relationship.low_user_id IS NULL OR " +
            $"(NOT relationship.low_user_blocked AND NOT relationship.high_user_blocked " +
            $"AND NOT relationship.is_friend)) AND {hasSupport}",
            command => command.Parameters.AddWithValue("directory_limit", limits.RecommendationLimit),
            orderBy: "player.last_login_at DESC NULLS LAST, player.user_id",
            limitClause: "LIMIT @directory_limit",
            cancellationToken: cancellationToken);
    }

    private static async Task<IReadOnlyList<StoredSupport>> ReadSupportsAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        IReadOnlyList<FriendPublicUser> owners,
        CancellationToken cancellationToken, bool currentRevisionOnly = false)
    {
        if (owners.Count == 0) return [];
        var sql =
            "SELECT support.user_id, support.mercenary_id, support.auth_id, support.unit_id, " +
            "gear.slot, gear.equipment_auth_id " +
            "FROM player_mercenary_supports support " +
            "LEFT JOIN player_mercenary_support_equipments gear " +
            "ON gear.user_id = support.user_id AND gear.mercenary_id = support.mercenary_id " +
            "WHERE support.user_id = ANY(@owner_ids) " +
            (currentRevisionOnly ? "AND support.revision = @support_revision " : "") +
            "ORDER BY support.user_id, support.mercenary_id, gear.slot;";
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("owner_ids", owners.Select(owner => owner.UserId).ToArray());
        if (currentRevisionOnly) command.Parameters.AddWithValue("support_revision", MercenarySupportPolicy.Revision);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var supports = new Dictionary<(long OwnerUserId, int MercenaryId), StoredSupport>();
        while (await reader.ReadAsync(cancellationToken))
        {
            var key = (reader.GetInt64(0), reader.GetInt32(1));
            if (!supports.TryGetValue(key, out var support))
            {
                support = new StoredSupport(key.Item1, key.Item2, reader.GetInt32(2), reader.GetInt32(3));
                supports.Add(key, support);
            }

            if (!reader.IsDBNull(4)) support.Equipments.Add(new StoredEquipment(reader.GetInt32(4), reader.GetInt32(5)));
        }

        return supports.Values.OrderBy(item => item.OwnerUserId).ThenBy(item => item.MercenaryId).ToArray();
    }

    private static async Task<Dictionary<(long OwnerUserId, int UnitId), PlayerUnitRecord>> ReadUnitsAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        IReadOnlyList<StoredSupport> supports,
        CancellationToken cancellationToken)
    {
        var result = new Dictionary<(long, int), PlayerUnitRecord>();
        if (supports.Count == 0) return result;
        const string sql =
            "SELECT user_id, unit_id, got_at, level, exp, promotion_level, unit_rank, skill_max_step, " +
            "is_view_promotion, synonym_max_hp, synonym_attack " +
            "FROM player_units WHERE user_id = ANY(@owner_ids) AND unit_id = ANY(@unit_ids);";
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("owner_ids", supports.Select(item => item.OwnerUserId).Distinct().ToArray());
        command.Parameters.AddWithValue("unit_ids", supports.Select(item => item.UnitId).Distinct().ToArray());
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            result.Add((reader.GetInt64(0), reader.GetInt32(1)), new PlayerUnitRecord(
                reader.GetInt32(1), reader.GetFieldValue<DateTimeOffset>(2), reader.GetInt32(3),
                reader.GetInt32(4), reader.GetInt32(5), reader.GetInt32(6), reader.GetInt32(7),
                reader.GetBoolean(8), reader.GetInt32(9), reader.GetInt32(10)));
        }

        return result;
    }

    private static async Task<Dictionary<(long OwnerUserId, int UnitId), IReadOnlyList<PlayerUnitSkillRecord>>> ReadSkillsAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        IReadOnlyList<StoredSupport> supports,
        CancellationToken cancellationToken)
    {
        var result = new Dictionary<(long, int), IReadOnlyList<PlayerUnitSkillRecord>>();
        if (supports.Count == 0) return result;
        const string sql =
            "SELECT user_id, unit_id, learning_type, skill_slot, skill_id, skill_level " +
            "FROM player_unit_skills WHERE user_id = ANY(@owner_ids) AND unit_id = ANY(@unit_ids) " +
            "ORDER BY user_id, unit_id, learning_type, skill_slot;";
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("owner_ids", supports.Select(item => item.OwnerUserId).Distinct().ToArray());
        command.Parameters.AddWithValue("unit_ids", supports.Select(item => item.UnitId).Distinct().ToArray());
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var grouped = new Dictionary<(long, int), List<PlayerUnitSkillRecord>>();
        while (await reader.ReadAsync(cancellationToken))
        {
            var key = (reader.GetInt64(0), reader.GetInt32(1));
            if (!grouped.TryGetValue(key, out var unitSkills)) grouped.Add(key, unitSkills = []);
            unitSkills.Add(new PlayerUnitSkillRecord(
                key.Item2, reader.GetInt32(2), reader.GetInt32(3), reader.GetInt32(4), reader.GetInt32(5)));
        }

        foreach (var (key, unitSkills) in grouped) result.Add(key, unitSkills);
        return result;
    }

    private static async Task<Dictionary<(long OwnerUserId, int AuthId), PlayerEquipmentRecord>> ReadEquipmentsAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        IReadOnlyList<StoredSupport> supports,
        CancellationToken cancellationToken)
    {
        var result = new Dictionary<(long, int), PlayerEquipmentRecord>();
        var gears = supports.SelectMany(item => item.Equipments.Select(gear => (item.OwnerUserId, gear.AuthId))).ToArray();
        if (gears.Length == 0) return result;
        const string sql =
            "SELECT user_id, auth_id, equipment_id, status, level, exp, extended_count, got_at " +
            "FROM player_equipments WHERE user_id = ANY(@owner_ids) AND auth_id = ANY(@auth_ids) " +
            "AND sold_at IS NULL AND consumed_at IS NULL AND consumed_by_enhancement_id IS NULL " +
            "AND consumed_by_enhancement_v2_id IS NULL AND consumed_by_extension_id IS NULL " +
            "AND warehouse_id IS NULL;";
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("owner_ids", gears.Select(item => item.OwnerUserId).Distinct().ToArray());
        command.Parameters.AddWithValue("auth_ids", gears.Select(item => item.AuthId).Distinct().ToArray());
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            result.Add((reader.GetInt64(0), reader.GetInt32(1)), new PlayerEquipmentRecord(
                reader.GetInt32(1), reader.GetInt32(2), reader.GetInt32(3), reader.GetInt32(4),
                reader.GetInt32(5), reader.GetInt32(6), reader.GetFieldValue<DateTimeOffset>(7)));
        }

        return result;
    }

    // The rescue flow authenticates the acceptor and resolves the real requester
    // from its locked commission. Do not impersonate a requester session or open
    // another transaction while holding the commission lock.
    internal static async Task<IReadOnlyList<MercenaryDirectoryEntry>> ReadRescueOwnersAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, long requester, long[] ownerIds,
        AlphaPlayableUnitCatalog unitCatalog, CancellationToken cancellationToken)
    {
        if (ownerIds.Length == 0) return [];
        var owners = await PostgresFriendSocialStore.ReadPublicUsersAsync(connection, transaction, requester,
            "player.user_id = ANY(@owner_ids) AND player.user_id <> @actor_user_id AND " +
            "NOT COALESCE(relationship.low_user_blocked,FALSE) AND NOT COALESCE(relationship.high_user_blocked,FALSE) " +
            "AND (COALESCE(relationship.is_friend,FALSE) OR COALESCE(settings.profile_settings,0)=0)",
            command => command.Parameters.AddWithValue("owner_ids", ownerIds),
            "player.user_id", null, cancellationToken);
        return await ReadEntriesAsync(connection, transaction, owners, unitCatalog, cancellationToken, currentRevisionOnly: true);
    }

    private static async Task<List<MercenaryDirectoryEntry>> ReadEntriesAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, IReadOnlyList<FriendPublicUser> owners,
        AlphaPlayableUnitCatalog unitCatalog, CancellationToken cancellationToken, bool currentRevisionOnly = false)
    {
        var supports = await ReadSupportsAsync(connection, transaction, owners, cancellationToken, currentRevisionOnly);
        var units = await ReadUnitsAsync(connection, transaction, supports, cancellationToken);
        var skills = await ReadSkillsAsync(connection, transaction, supports, cancellationToken);
        var equipments = await ReadEquipmentsAsync(connection, transaction, supports, cancellationToken);

        var entries = new List<MercenaryDirectoryEntry>();
        foreach (var owner in owners)
        {
            var snapshots = new List<MercenaryUnitSnapshot>();
            foreach (var support in supports.Where(item => item.OwnerUserId == owner.UserId))
            {
                if (!units.TryGetValue((support.OwnerUserId, support.UnitId), out var unit) ||
                    !UnitRankEquipmentSlotPolicy.TryGetAllowedSlotCount(
                        unitCatalog, support.UnitId, unit.UnitRank, out var slotCount) ||
                    support.Equipments.Any(gear => gear.Slot > slotCount ||
                        !equipments.TryGetValue((support.OwnerUserId, gear.AuthId), out _)))
                {
                    continue;
                }

                var unitSkills = skills.TryGetValue((support.OwnerUserId, support.UnitId), out var storedSkills)
                    ? storedSkills
                    : [];
                snapshots.Add(new MercenaryUnitSnapshot(
                    support.OwnerUserId,
                    support.MercenaryId,
                    support.AuthId,
                    unit,
                    unitSkills,
                    support.Equipments
                        .OrderBy(gear => gear.Slot)
                        .Select(gear => new MercenaryEquipmentSnapshot(
                            gear.Slot, equipments[(support.OwnerUserId, gear.AuthId)]))
                        .ToArray()));
            }

            if (snapshots.Count > 0) entries.Add(new MercenaryDirectoryEntry(owner, snapshots));
        }

        return entries;
    }

    private sealed class StoredSupport(long ownerUserId, int mercenaryId, int authId, int unitId)
    {
        public long OwnerUserId { get; } = ownerUserId;
        public int MercenaryId { get; } = mercenaryId;
        public int AuthId { get; } = authId;
        public int UnitId { get; } = unitId;
        public List<StoredEquipment> Equipments { get; } = [];
    }

    private sealed record StoredEquipment(int Slot, int AuthId);
}
