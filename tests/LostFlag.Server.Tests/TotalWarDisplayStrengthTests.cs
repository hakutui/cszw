using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Storage;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class TotalWarDisplayStrengthTests
{
    [Fact]
    public void FrozenSkillsUseNativeTypesAndDoNotFillMissingRows()
    {
        var definitions = UnitSkillLevelUpCatalog.EmbeddedDefault.Units.Single(u => u.UnitId == 16004).Skills;
        var active = definitions.Single(s => s.MasterType == 1).SkillId;
        var passive = definitions.First(s => s.MasterType == 2).SkillId;
        var unit = Unit();
        Assert.Equal(15, Strength(unit));
        unit["skills"] = new JsonArray(Skill(active, 2), Skill(passive, 3), Skill(0, 99), Skill(active, 4));
        // Active rows replace the previous active skill; passives sum, unknown types skip.
        Assert.Equal(85, Strength(unit));
    }

    [Fact]
    public void MirrorAdditionalHpFloorsPerMirrorAndOnlyAdditionalSkillsEnterStrength()
    {
        var mirrors = new JsonArray(Mirror(9), Mirror(9));
        Assert.Equal(15, Strength(Unit(), mirrors));
        Assert.Equal(16, Strength(Unit(), new JsonArray(Mirror(18))));
        mirrors[0]!["skills"] = new JsonArray(new JsonObject { ["id"] = "0", ["level"] = "5" });
        Assert.Equal(65, Strength(Unit(), mirrors));
    }

    [Fact]
    public void EventStatsAreFlooredBeforeHpContributionAndDoNotAffectOtherPeriods()
    {
        Assert.Equal(23, Strength(Unit(), period: 1)); // floor(109*1.5)/10 + floor(5*1.5)
        Assert.Equal(15, Strength(Unit(), period: 2));
    }

    private static long Strength(JsonObject unit, JsonArray? mirrors = null, int period = 0) =>
        SpecializedGameplayFlowService.TotalWarDisplayStrength(new(109, 5, 109, 5, "test"), unit,
            mirrors ?? new JsonArray(), TotalWarEventBoostCatalog.Load(), period);
    private static JsonObject Unit() => new() { ["unit_id"] = "16004", ["skills"] = new JsonArray() };
    private static JsonObject Skill(int id, int level) => new()
        { ["skill_id"] = id.ToString(), ["skill_level"] = level.ToString() };
    private static JsonObject Mirror(int hp) => new()
    {
        ["equipment_id"] = "30001", ["level"] = "50", ["extended_count"] = "4",
        ["additional_parameters"] = new JsonObject { ["max_hp"] = hp.ToString(), ["attack"] = "0" },
        ["skills"] = new JsonArray()
    };
}
