using System.Text.Json;
using System.Text.Json.Nodes;
using LostFlag.Server.Storage;
using Npgsql;

namespace LostFlag.Server.Application;

// Private server state is frozen after ownership validation, before dispatch.
// It never comes from a result request and never travels in native deck payloads.
internal sealed record BattleMechanismSnapshot(int ExperienceBasisPoints, int CoinBasisPoints,
    int TimeExtensionMilliseconds, bool AdditionalRewardSlot)
{
    internal const string Field = "_server_battle_mechanisms_v1";

    internal static async Task FreezeAsync(NpgsqlConnection c, NpgsqlTransaction t, long user,
        JsonObject deck, JsonObject? guest, CancellationToken ct, AlphaPlayableUnitCatalog? catalog = null)
    {
        var player = await PostgresPlayerStore.ReadInTransactionAsync(c, t, user, ct);
        var skills = await PostgresBattleSettlementStore.ReadUnitSkillsAsync(c, t, user, false, ct);
        var equipments = await PostgresPlayerEquipmentStore.ReadEquipmentsAsync(c, t, user, ct);
        var positions = BuildOwned(deck, player, skills, equipments).ToList();
        foreach (var borrowed in deck["positions"]!.AsArray().OfType<JsonObject>()
                     .Select(p => p["mercenary"]).OfType<JsonObject>())
            positions.Add(BuildGuest(borrowed));
        if (guest is not null) positions.Add(BuildGuest(guest));
        deck[Field] = JsonSerializer.SerializeToNode(new BattleMechanismSnapshot(
            BattleStartMechanismPolicy.ExperienceBasisPoints(positions, catalog),
            BattleStartMechanismPolicy.CoinBasisPoints(positions, catalog),
            BattleStartMechanismPolicy.TimeExtensionMilliseconds(positions, catalog),
            BattleStartMechanismPolicy.HasAdditionalRewardSlot(positions, catalog)));
    }

    internal static IEnumerable<BattleDeckPositionSnapshot> BuildOwned(JsonObject deck, PlayerRecord player,
        IReadOnlyList<PlayerUnitSkillRecord> skills, IReadOnlyList<PlayerEquipmentRecord> equipments)
    {
        foreach (var position in deck["positions"]!.AsArray().OfType<JsonObject>())
        {
            if (position["mercenary"] is JsonObject) continue;
            var id = Number(position, "unit_id");
            if (id == 0) continue;
            var unit = player.Units.Single(row => row.UnitId == id);
            yield return new(Number(position, "pos"), id)
            {
                UnitState = new(id, unit.Level, unit.Exp, unit.PromotionLevel, unit.UnitRank, unit.SkillMaxStep)
                { SkillOverrides = skills.Where(row => row.UnitId == id).Select(row =>
                    new BattleUnitSkillSnapshot(row.LearningType, row.SkillSlot, row.SkillId, row.SkillLevel)).ToArray() },
                Equipments = position["equipments"]!.AsArray().OfType<JsonObject>()
                    .Where(row => Number(row, "auth_id") > 0).Select(row =>
                    {
                        var item = equipments.Single(item => item.AuthId == Number(row, "auth_id"));
                        return Equipment(Number(row, "slot"), item.AuthId, item.EquipmentId, item.ExtendedCount);
                    }).ToArray()
            };
        }
    }

    internal static BattleDeckPositionSnapshot BuildGuest(JsonObject guest)
    {
        var info = guest["mercenary_info"]!.AsObject();
        var id = Number(info, "unit_id");
        return new(Number(guest, "pos"), id)
        {
            Mercenary = new(Number(guest, "user_id"), Number(guest, "mercenary_id"),
                Number(guest, "auth_id"), "battle-mechanisms/v1"),
            UnitState = new(id, Number(info, "level"), 0, Number(info, "promotion_level"),
                Number(info, "unit_rank"), Number(info, "skill_max_step"))
            { SkillOverrides = info["skills"]!.AsArray().OfType<JsonObject>().Select(row =>
                new BattleUnitSkillSnapshot(0, Number(row, "slot"), Number(row, "skill_id"), Number(row, "skill_level"))).ToArray() },
            Equipments = info["equipments"]!.AsArray().OfType<JsonObject>()
                .Where(row => Number(row, "equipment_id") > 0).Select(row =>
                    Equipment(Number(row, "slot"), Number(row, "slot"), Number(row, "equipment_id"),
                        Number(row, "extended_count"))).ToArray()
        };
    }

    private static BattleDeckEquipmentSnapshot Equipment(int slot, int auth, int id, int extended) => new(slot, auth)
    { EquipmentId = id, ExtendedCount = extended, SkillIds = BattleStartMechanismPolicy.EquipmentSkillIds(id) };

    internal static BattleMechanismSnapshot? Read(JsonObject deck) =>
        deck[Field]?.Deserialize<BattleMechanismSnapshot>();

    internal static void RemovePrivateState(JsonNode? node)
    {
        if (node is JsonObject obj)
        {
            obj.Remove(Field);
            foreach (var value in obj.Select(row => row.Value).ToArray()) RemovePrivateState(value);
        }
        else if (node is JsonArray array)
            foreach (var value in array) RemovePrivateState(value);
    }

    private static int Number(JsonObject obj, string key) =>
        int.Parse(obj[key]!.ToString(), System.Globalization.CultureInfo.InvariantCulture);
}
