using System.Globalization;
using System.Text.Json.Nodes;
using LostFlag.Server.Storage;

namespace LostFlag.Server.Application;

public sealed class EquipmentProtocolProjection
{
    private readonly EquipmentProgressionCatalog progression;
    private readonly IReadOnlyDictionary<int, IReadOnlyList<long>> skillsByEquipment;
    private readonly IReadOnlyDictionary<int, EquipmentBattleMasterItem> parametersByEquipment;
    private readonly IReadOnlyDictionary<int, int> maximumLevels;
    private readonly IReadOnlyDictionary<int, int> rarities;

    public EquipmentProtocolProjection(
        EquipmentCatalogService catalog,
        EquipmentProgressionCatalog progression)
    {
        this.progression = progression;
        rarities = progression.Equipments.ToDictionary(item => item.EquipmentId, item => item.Rarity);
        parametersByEquipment = progression.Equipments.ToDictionary(item => item.EquipmentId,
            item => catalog.FindBattleMasterItem(item.EquipmentId)
                ?? throw new InvalidOperationException($"Equipment {item.EquipmentId} has no parameter Master."));
        maximumLevels = progression.ExtendSteps.GroupBy(step => step.Rarity)
            .ToDictionary(group => group.Key, group => group.Max(step => step.LevelLimit));
        skillsByEquipment = progression.Equipments.ToDictionary(
            item => item.EquipmentId,
            item => catalog.FindBattleMasterItem(item.EquipmentId)?.SkillIds
                ?? throw new InvalidOperationException($"Equipment {item.EquipmentId} has no skill Master."));
        if (skillsByEquipment.Values.Any(skills => skills.Count is < 1 or > 2 ||
                skills.Any(id => id <= 0 || id > int.MaxValue) ||
                skills.Distinct().Count() != skills.Count))
        {
            throw new InvalidOperationException("Equipment skill slots are invalid.");
        }
    }

    public JsonObject Build(PlayerEquipmentRecord equipment) =>
        PlayerEquipmentProtocolProjection.Build(equipment, BuildSkills, BuildParameters);

    public JsonArray Build(IReadOnlyList<PlayerEquipmentRecord> equipments) =>
        PlayerEquipmentProtocolProjection.Build(equipments, BuildSkills, BuildParameters);

    public JsonArray BuildWarehouse(
        long userId, int warehouseId, IReadOnlyList<PlayerEquipmentRecord> equipments) =>
        PlayerEquipmentProtocolProjection.BuildWarehouse(userId, warehouseId, equipments, BuildSkills, BuildParameters);

    public JsonArray BuildDelta(
        PlayerEquipmentRecord updated, IEnumerable<PlayerEquipmentRecord> removed) =>
        PlayerEquipmentProtocolProjection.BuildDelta(updated, removed, BuildSkills, BuildParameters);

    public JsonArray BuildDelta(
        IReadOnlyList<PlayerEquipmentRecord> remaining, IEnumerable<PlayerEquipmentRecord> removed) =>
        PlayerEquipmentProtocolProjection.BuildDelta(remaining, removed, BuildSkills, BuildParameters);

    private JsonObject BuildParameters(PlayerEquipmentRecord equipment) =>
        BuildParameters(equipment.EquipmentId, equipment.Level);

    internal JsonObject BuildParameters(int equipmentId, int level)
    {
        var parameters = (MaxHp: 0, Attack: 0);
        if (parametersByEquipment.TryGetValue(equipmentId, out var master))
        {
            var rarity = rarities[equipmentId];
            parameters = NativeEquipmentParameterCalculator.Calculate(master, rarity,
                maximumLevels[rarity], level);
        }
        return new JsonObject
        {
            ["max_hp"] = parameters.MaxHp.ToString(CultureInfo.InvariantCulture),
            ["attack"] = parameters.Attack.ToString(CultureInfo.InvariantCulture)
        };
    }

    private JsonArray BuildSkills(PlayerEquipmentRecord equipment)
    {
        var result = new JsonArray();
        if (!skillsByEquipment.TryGetValue(equipment.EquipmentId, out var skills))
        {
            return result;
        }
        var step = progression.FindExtendStep(equipment.EquipmentId, equipment.ExtendedCount)
            ?? throw new InvalidOperationException("Equipment has an unsupported breakthrough state.");
        // EquipmentStatusPropertyManager.SetData hides missing response slots.
        // Ordinary battle passives are initialized separately from Master.
        // Historical ranking decks use their own ornament-only projection.
        for (var index = 0; index < skills.Count; index++)
        {
            result.Add(new JsonObject
            {
                ["slot"] = (index + 1).ToString(CultureInfo.InvariantCulture),
                ["skill_id"] = skills[index].ToString(CultureInfo.InvariantCulture),
                ["skill_level"] = (index == 0 ? step.SkillLevel1 : step.SkillLevel2)
                    .ToString(CultureInfo.InvariantCulture)
            });
        }
        return result;
    }
}
