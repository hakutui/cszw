using LostFlag.Server.Application;
using LostFlag.Server.Protocol;
using Npgsql;

namespace LostFlag.Server.Storage;

internal static class PostgresDeckOwnershipValidator
{
    // Caller holds the player asset lock; validation and deck writes share its transaction.
    internal static async Task ValidateAsync(NpgsqlConnection c, NpgsqlTransaction t, long userId,
        IReadOnlyList<PlayerDeckRecord> decks, AlphaPlayableUnitCatalog catalog, CancellationToken ct,
        IReadOnlyDictionary<int, int>? verifiedGuests = null)
    {
        var ranks = new Dictionary<int, int>();
        foreach (var unitId in decks.SelectMany(d => d.Positions).Select(p => p.UnitId).Distinct().Order())
        {
            await using var query = new NpgsqlCommand(
                "SELECT unit_rank FROM player_units WHERE user_id=@user_id AND unit_id=@unit_id FOR UPDATE;", c, t);
            query.Parameters.AddWithValue("user_id", userId);
            query.Parameters.AddWithValue("unit_id", unitId);
            if (await query.ExecuteScalarAsync(ct) is not int rank)
                throw Error("deck_unit_not_owned", "编队角色不属于当前玩家，请重新编队。");
            ranks.Add(unitId, rank);
        }
        foreach (var deck in decks)
        {
            var participants = deck.Positions.Select(p => p.UnitId).ToList();
            if (verifiedGuests?.TryGetValue(deck.DeckId, out var guest) == true) participants.Add(guest);
            foreach (var position in deck.Positions)
                if (!UnitRankEquipmentSlotPolicy.TryGetAllowedSlotCount(catalog, position.UnitId,
                        ranks[position.UnitId], out var slots,
                        BattleStartMechanismPolicy.ReceivesPotential(position.UnitId, participants, catalog)) ||
                    position.Equipments.Any(g => g.Slot < 1 || g.Slot > slots))
                    throw Error("invalid_deck_equipment_slot", "角色当前 Rank 尚未开放所选装备槽位。");
        }
        foreach (var gear in decks.SelectMany(d => d.Positions).SelectMany(p => p.Equipments).OrderBy(g => g.AuthId))
        {
            await using var query = new NpgsqlCommand(
                "SELECT warehouse_id FROM player_equipments WHERE user_id=@user_id AND auth_id=@auth_id " +
                "AND sold_at IS NULL AND consumed_at IS NULL AND consumed_by_enhancement_id IS NULL " +
                "AND consumed_by_enhancement_v2_id IS NULL AND consumed_by_extension_id IS NULL FOR UPDATE;", c, t);
            query.Parameters.AddWithValue("user_id", userId);
            query.Parameters.AddWithValue("auth_id", gear.AuthId);
            var warehouse = await query.ExecuteScalarAsync(ct);
            if (warehouse is null) throw Error("deck_equipment_not_owned", "所选装备已不存在或不属于当前玩家。");
            if (warehouse is not DBNull) throw Error("deck_equipment_in_warehouse", "请先将编队所用装备从仓库取出。");
        }
    }

    private static ProtocolException Error(string code, string message) => new(code, message);
}
