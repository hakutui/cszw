namespace LostFlag.Server.Application;

internal static class UnitRankEquipmentSlotPolicy
{
    internal static bool Validate(AlphaPlayableUnitCatalog catalog, IReadOnlyList<BattleDeckPositionSnapshot> deck)
    {
        var participants = deck.Select(position => position.UnitId).ToArray();
        return deck.All(position => position.UnitState is { } state &&
            TryGetAllowedSlotCount(catalog, position.UnitId, state.UnitRank, out var slots,
                BattleStartMechanismPolicy.ReceivesPotential(position.UnitId, participants, catalog)) &&
            position.Equipments.All(equipment => equipment.Slot >= 1 && equipment.Slot <= slots));
    }

    public static bool TryGetAllowedSlotCount(
        AlphaPlayableUnitCatalog unitCatalog,
        int unitId,
        int unitRank,
        out int slotCount,
        bool releasePotential = false)
    {
        ArgumentNullException.ThrowIfNull(unitCatalog);
        if (!unitCatalog.TryGetUnit(unitId, out _))
        {
            slotCount = 0;
            return false;
        }

        // The recovered 7.4.0 unit_ranks Master has the same equipment-slot
        // progression for every one of the 245 playable catalog units.
        slotCount = unitRank switch
        {
            1 or 2 or 3 => 1,
            4 or 5 => 2,
            _ => 0
        };
        if (slotCount == 0) return false;
        if (releasePotential) slotCount = 2;
        // Native UnitDataHelper.GetEquipmentSlotNumAgainstUnitRank (0x22c5dd8)
        // adds units.equipment_numbers to the rank allowance.
        slotCount += BattleStartMechanismPolicy.AdditionalEquipmentSlots(unitId, unitCatalog);
        return true;
    }
}
