using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using Npgsql;

namespace LostFlag.Server.Storage;

internal sealed partial class PostgresBattleSettlementStore
{
    // StartAsync owns the transaction and has acquired the ordered borrower/owner locks.
    // Snapshot resolution itself has no usage/reward side effects. Start/finish record those only
    // after the corresponding ticket transition succeeds in the same transaction.
    private async Task<IReadOnlyList<BattleDeckPositionSnapshot>?> FreezeBattleStartDeckAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long userId,
        int stageId,
        IReadOnlyList<BattleDeckPositionSnapshot> deck,
        CancellationToken cancellationToken)
    {
        var guest = deck.SingleOrDefault(position => position.Mercenary is not null);
        if (guest is null)
        {
            return await LockAndReloadUnitSnapshotsAsync(
                connection, transaction, userId, deck, cancellationToken);
        }

        if (unitCatalog is null || equipmentCatalog is null || deck.Count > 9 ||
            deck.Any(position => position.Position is < 1 or > 9) ||
            deck.Select(position => position.Position).Distinct().Count() != deck.Count)
        {
            return null;
        }

        var rescue = deck.Select(position => position.RescueCompletion).SingleOrDefault(identity => identity is not null);
        var support = rescue is null
            ? await PostgresMercenaryBorrowSnapshotLoader.LoadAsync(
                connection, transaction, userId, guest.Mercenary!, guest.UnitId, unitCatalog, cancellationToken)
            : await LoadRescueMercenaryAsync(connection, transaction, userId, stageId, guest, rescue, cancellationToken);
        if (support is null || !UnitRankEquipmentSlotPolicy.TryGetAllowedSlotCount(
                unitCatalog, support.Unit.UnitId, support.Unit.UnitRank, out var allowedSlotCount) ||
            support.Equipments.Any(equipment => equipment.Slot < 1 || equipment.Slot > allowedSlotCount) ||
            support.Equipments.Select(equipment => equipment.Slot).Distinct().Count() != support.Equipments.Count)
            return null;

        var ownedDeck = deck.Where(position => position.Mercenary is null).ToArray();
        var ownedSnapshots = ownedDeck.Length == 0
            ? []
            : await LockAndReloadUnitSnapshotsAsync(
                connection, transaction, userId, ownedDeck, cancellationToken);
        if (ownedSnapshots is null) return null;

        var gear = new List<BattleDeckEquipmentSnapshot>(support.Equipments.Count);
        foreach (var selected in support.Equipments.OrderBy(equipment => equipment.Slot))
        {
            var equipment = selected.Equipment;
            var master = equipmentCatalog.FindBattleMasterItem(equipment.EquipmentId);
            if (master is null || equipment.Level <= 0 || equipment.Exp < 0 || equipment.ExtendedCount < 0)
                return null;

            gear.Add(new BattleDeckEquipmentSnapshot(selected.Slot, equipment.AuthId)
            {
                EquipmentId = equipment.EquipmentId,
                Status = equipment.Status,
                Level = equipment.Level,
                Exp = equipment.Exp,
                ExtendedCount = equipment.ExtendedCount,
                MasterRevision = master.MasterRevision,
                BasicMaxHp = master.BasicMaxHp,
                BasicAttack = master.BasicAttack,
                GrowthMaxHp = master.GrowthMaxHp,
                GrowthAttack = master.GrowthAttack,
                SkillIds = master.SkillIds.ToArray()
            });
        }

        var unit = support.Unit;
        var frozenGuest = new BattleDeckPositionSnapshot(guest.Position, unit.UnitId)
        {
            Mercenary = guest.Mercenary,
            RescueCompletion = guest.RescueCompletion,
            UnitState = new BattleUnitStateSnapshot(
                unit.UnitId, unit.Level, unit.Exp, unit.PromotionLevel, unit.UnitRank, unit.SkillMaxStep)
            {
                IsViewPromotion = unit.IsViewPromotion,
                SynonymMaxHp = unit.SynonymMaxHp,
                SynonymAttack = unit.SynonymAttack,
                SkillOverrides = support.Skills.Select(skill => new BattleUnitSkillSnapshot(
                    skill.LearningType, skill.SkillSlot, skill.SkillId, skill.SkillLevel)).ToArray()
            },
            Equipments = gear.ToArray()
        };
        var frozen = ownedSnapshots.Append(frozenGuest).OrderBy(position => position.Position).ToArray();
        return BattleUnitStateSnapshotPolicy.IsComplete(frozen) ? frozen : null;
    }

    private static async Task<MercenaryUnitSnapshot?> LoadRescueMercenaryAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, long userId, int stageId,
        BattleDeckPositionSnapshot guest, RescueCompletionSnapshot rescue, CancellationToken cancellationToken)
    {
        if (!rescue.IsAssured || guest.Mercenary is not { } identity ||
            identity.OwnerUserId <= 0 || identity.OwnerUserId == userId || identity.MercenaryId is < 1 or > MercenarySupportPolicy.SlotCount ||
            identity.AuthId <= 0 || !string.Equals(identity.RuleRevision, PostgresMercenaryBorrowSnapshotLoader.Revision, StringComparison.Ordinal))
            return null;
        await using var command = new NpgsqlCommand(
            "SELECT requester_snapshot::text,acceptor_snapshot::text FROM player_rescue_requests " +
            "WHERE auth_id=@auth AND requester_user_id=@user AND accepted_user_id=@helper AND status=3 " +
            "AND reward_committed AND target_battle_category=1 AND target_battle_id=@stage;", connection, transaction);
        command.Parameters.AddWithValue("auth", rescue.RequestAuthId);
        command.Parameters.AddWithValue("user", userId);
        command.Parameters.AddWithValue("helper", rescue.AcceptUserId);
        command.Parameters.AddWithValue("stage", stageId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken) || reader.IsDBNull(1)) return null;
        try
        {
            var requester = JsonNode.Parse(reader.GetString(0))!.AsObject();
            var accepted = JsonNode.Parse(reader.GetString(1))!.AsObject();
            var winner = (accepted["decks"] as JsonArray)?.OfType<JsonObject>().SingleOrDefault(row =>
                Number(row["deck_id"]) == Number(accepted["active_deck_id"]));
            var position = (winner?["positions"] as JsonArray)?.OfType<JsonObject>().SingleOrDefault(row => Number(row["pos"]) == guest.Position);
            if (position?["mercenary"] is not JsonObject frozen ||
                Number(frozen["user_id"]) != identity.OwnerUserId || Number(frozen["mercenary_id"]) != identity.MercenaryId ||
                Number(frozen["auth_id"]) != identity.AuthId || Number(frozen["mercenary_info"]?["unit_id"]) != guest.UnitId) return null;
            // These typed copies came from the directory at request publication, never from the battle body.
            return (requester["mercenary_snapshots"] as JsonArray)?.Select(row => row?.Deserialize<MercenaryUnitSnapshot>())
                .SingleOrDefault(row => row is not null && row.OwnerUserId == identity.OwnerUserId && row.MercenaryId == identity.MercenaryId &&
                    row.AuthId == identity.AuthId && row.Unit.UnitId == guest.UnitId);
        }
        catch (JsonException) { return null; }

        static long Number(JsonNode? value) => long.TryParse(value?.ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? number : -1;
    }
}
