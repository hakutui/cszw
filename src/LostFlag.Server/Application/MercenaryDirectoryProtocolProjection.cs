using System.Globalization;
using System.Text.Json.Nodes;
using LostFlag.Server.Storage;

namespace LostFlag.Server.Application;

internal static class MercenaryDirectoryProtocolProjection
{
    public static JsonObject BuildInfo(MercenaryUnitSnapshot support, int totalPower, AlphaPlayableUnitCatalog? catalog = null)
    {
        ArgumentNullException.ThrowIfNull(support);
        if (totalPower <= 0)
        {
            throw new ArgumentException("Total power must be positive.", nameof(totalPower));
        }

        if (support.Unit is null || support.Skills is null || support.Equipments is null)
        {
            throw new ArgumentException("Mercenary support snapshot is incomplete.", nameof(support));
        }

        var skills = ValidateAndOrderSkills(support);
        var equipments = ValidateAndOrderEquipments(support);
        var passiveSkillLevelSum = 0;
        var projectedSkills = new JsonArray();
        foreach (var skill in skills)
        {
            if (skill.SkillSlot == UnitSkillLevelUpCatalog.BasePassiveSlot ||
                skill.SkillSlot == UnitSkillLevelUpCatalog.RankPassiveSlot)
            {
                passiveSkillLevelSum = checked(passiveSkillLevelSum + skill.SkillLevel);
            }

            projectedSkills.Add(
                new JsonObject
                {
                    ["slot"] = ToString(skill.SkillSlot),
                    ["skill_id"] = ToString(skill.SkillId),
                    ["skill_level"] = ToString(skill.SkillLevel)
                });
        }

        var projectedEquipments = new JsonArray();
        // Native guest initialization consumes array positions, including empty
        // slots; it does not use row.slot to restore gaps. Its maximum includes
        // units.equipment_numbers even when those extra positions are empty.
        // Missing trailing rows take a default constructor without a master cache.
        var nativeSlotCount = 2 + BattleStartMechanismPolicy.AdditionalEquipmentSlots(support.Unit.UnitId, catalog);
        var slotCount = Math.Max(nativeSlotCount, equipments.Count == 0 ? 0 : equipments[^1].Slot);
        for (var slot = 1; slot <= slotCount; slot++)
        {
            var equipment = equipments.FirstOrDefault(item => item.Slot == slot);
            projectedEquipments.Add(
                new JsonObject
                {
                    ["slot"] = ToString(slot),
                    ["equipment_id"] = ToString(equipment?.Equipment.EquipmentId ?? 0),
                    ["level"] = ToString(equipment?.Equipment.Level ?? 0),
                    ["extended_count"] = ToString(equipment?.Equipment.ExtendedCount ?? 0),
                    // Equipment base growth is native-client work. This scope has no ornament storage.
                    ["additional_parameters"] = new JsonObject
                    {
                        ["max_hp"] = "0",
                        ["attack"] = "0"
                    },
                    ["skills"] = new JsonArray()
                });
        }

        return new JsonObject
        {
            ["total_power"] = ToString(totalPower),
            ["unit_id"] = ToString(support.Unit.UnitId),
            ["level"] = ToString(support.Unit.Level),
            ["unit_rank"] = ToString(support.Unit.UnitRank),
            ["promotion_level"] = ToString(support.Unit.PromotionLevel),
            ["is_view_promotion"] = support.Unit.IsViewPromotion ? "1" : "0",
            ["skill_level_sum"] = ToString(passiveSkillLevelSum),
            ["skill_max_step"] = ToString(support.Unit.SkillMaxStep),
            ["synonym_max_hp"] = ToString(support.Unit.SynonymMaxHp),
            ["synonym_attack"] = ToString(support.Unit.SynonymAttack),
            ["equipments"] = projectedEquipments,
            ["skills"] = projectedSkills,
            ["synonyms"] = new JsonArray()
        };
    }

    private static IReadOnlyList<PlayerUnitSkillRecord> ValidateAndOrderSkills(
        MercenaryUnitSnapshot support)
    {
        var slots = new HashSet<int>();
        foreach (var skill in support.Skills)
        {
            if (skill is null ||
                skill.UnitId != support.Unit.UnitId ||
                skill.LearningType != UnitSkillLevelUpCatalog.LearningType ||
                !IsSupportedSkillSlot(skill.SkillSlot) ||
                skill.SkillId <= 0 ||
                skill.SkillLevel <= 0 ||
                !slots.Add(skill.SkillSlot))
            {
                throw new ArgumentException("Mercenary support skills are inconsistent.", nameof(support));
            }
        }

        return support.Skills.OrderBy(skill => skill.SkillSlot).ToArray();
    }

    private static IReadOnlyList<MercenaryEquipmentSnapshot> ValidateAndOrderEquipments(
        MercenaryUnitSnapshot support)
    {
        var slots = new HashSet<int>();
        foreach (var snapshot in support.Equipments)
        {
            if (snapshot is null ||
                snapshot.Slot is < 1 or > 4 ||
                snapshot.Equipment is null ||
                snapshot.Equipment.EquipmentId <= 0 ||
                snapshot.Equipment.Level <= 0 ||
                snapshot.Equipment.ExtendedCount < 0 ||
                !slots.Add(snapshot.Slot))
            {
                throw new ArgumentException("Mercenary support equipment is inconsistent.", nameof(support));
            }
        }

        return support.Equipments.OrderBy(snapshot => snapshot.Slot).ToArray();
    }

    private static bool IsSupportedSkillSlot(int slot) =>
        slot == UnitSkillLevelUpCatalog.ActiveSlot ||
        slot == UnitSkillLevelUpCatalog.BasePassiveSlot ||
        slot == UnitSkillLevelUpCatalog.RankPassiveSlot;

    private static string ToString(int value) => value.ToString(CultureInfo.InvariantCulture);
}
