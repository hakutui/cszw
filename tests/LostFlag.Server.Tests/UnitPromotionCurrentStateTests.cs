using System.Text.Json;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Storage;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class UnitPromotionCurrentStateTests
{
    [Fact]
    public void ZeroLevelRowsAreExplicitForAll245UnitsAndDoNotAliasFirstTransition()
    {
        var (units, ranks, promotions) = Load();
        var calculator = new NativeUnitParameterCalculator(units, ranks, promotions);
        Assert.Equal(245, promotions.Units.Count);
        foreach (var unit in promotions.Units)
        {
            Assert.True(promotions.TryGetCurrentState(unit.UnitId, 0, out var zero));
            Assert.NotNull(zero);
            Assert.Equal(unit.UnitId * 100, zero!.SourceId);
            Assert.Equal(0, zero.PromotionLevel);
            Assert.InRange(zero.AdditionalMaxHp, 60, 540);
            Assert.InRange(zero.AdditionalAttack, 6, 54);
            Assert.True(promotions.TryResolve(unit.UnitId, 0, out var firstTransition));
            Assert.Equal(1, firstTransition!.AfterPromotionLevel);
            Assert.NotEqual(zero.SourceId, firstTransition.SourceId);
            Assert.True(units.TryGetUnit(unit.UnitId, out var master));
            Assert.True(ranks.TryGetState(unit.UnitId, 1, out var rank));
            var expected = NativeUnitParameterCalculator.CalculateCore(master!.BasicStats,
                master.GrowthStats, master.GrowthLevel, 1, rank!.StatAdditions,
                zero.AdditionalMaxHp, zero.AdditionalAttack, 0, 0);
            Assert.True(calculator.TryCalculate(new PlayerUnitRecord(unit.UnitId,
                DateTimeOffset.UnixEpoch, 1, 0, 0, 1, 0, false, 0, 0), out var actual));
            Assert.Equal(expected, actual);
        }
    }

    [Fact]
    public void NonzeroCurrentStateIsTheExactDestinationTotalWithoutAddingZeroOrPriorRows()
    {
        var (_, _, promotions) = Load();
        foreach (var unit in promotions.Units)
        foreach (var level in Enumerable.Range(1, unit.MaximumPromotionLevel))
        {
            Assert.True(promotions.TryGetCurrentState(unit.UnitId, level, out var state));
            Assert.True(promotions.TryResolve(unit.UnitId, level - 1, out var transition));
            Assert.Equal((transition!.SourceId, level, transition.SkillMaxStep,
                transition.AdditionalMaxHp, transition.AdditionalAttack,
                transition.AdditionalDefense, transition.AdditionalSkillStepMaxLevel,
                transition.AdditionalSkillPassiveMaxLevel),
                (state!.SourceId, state.PromotionLevel, state.SkillMaxStep,
                state.AdditionalMaxHp, state.AdditionalAttack, state.AdditionalDefense,
                state.AdditionalSkillStepMaxLevel, state.AdditionalSkillPassiveMaxLevel));
        }
        Assert.True(promotions.TryGetCurrentState(101, 0, out var zero));
        Assert.True(promotions.TryGetCurrentState(101, 1, out var one));
        Assert.True(promotions.TryGetCurrentState(101, 2, out var two));
        Assert.Equal((300, 30, 750, 75, 1200, 120),
            (zero!.AdditionalMaxHp, zero.AdditionalAttack, one!.AdditionalMaxHp,
            one.AdditionalAttack, two!.AdditionalMaxHp, two.AdditionalAttack));
        Assert.False(promotions.TryGetCurrentState(101, -1, out _));
        Assert.False(promotions.TryGetCurrentState(101, 16, out _));
        Assert.False(promotions.TryGetCurrentState(999999, 0, out _));
    }

    [Fact]
    public void NewMercenaryProjectionIncludesZeroLevelBonusAndStoredV1ParametersStayFrozen()
    {
        var (units, ranks, promotions) = Load();
        var calculator = new NativeUnitParameterCalculator(units, ranks, promotions);
        var unit = new PlayerUnitRecord(101, DateTimeOffset.UnixEpoch, 1, 0, 0, 1, 0, false, 0, 0);
        var support = new MercenaryUnitSnapshot(21, 1, 43, unit, [], []);
        var skills = UnitSkillLevelUpCatalog.LoadFromContentRoot(ContentRoot, units);
        var info = MercenaryDirectoryStrengthProjection.BuildInfo(support, calculator, skills);
        Assert.Equal("96", info["total_power"]!.GetValue<string>());

        const string oldJson = """
            {"BaseMaxHp":180,"BaseAttack":18,"NetMaxHp":180,"NetAttack":18,"Revision":"native-unit-net-740/v1;units_57202;unit-ranks_57201;unit-promotions_57201"}
            """;
        var frozen = JsonSerializer.Deserialize<NativeUnitParameters>(oldJson)!;
        Assert.True(calculator.TryCalculate(unit, out var current));
        Assert.Equal((480L, 48, NativeUnitParameterCalculator.Revision),
            (current!.NetMaxHp, current.NetAttack, current.Revision));
        Assert.Equal((180L, 18), (frozen.NetMaxHp, frozen.NetAttack));
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(oldJson),
            JsonNode.Parse(JsonSerializer.Serialize(frozen))));
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("source")]
    [InlineData("unit")]
    [InlineData("level")]
    [InlineData("hp")]
    public void CatalogRejectsMissingOrInvalidZeroLevelSourceRows(string mutation)
    {
        var (units, _, _) = Load();
        var root = JsonNode.Parse(File.ReadAllText(Path.Combine(ContentRoot,
            "Content", UnitPromotionCatalog.FileName)))!;
        var unit = root["units"]![0]!;
        if (mutation == "missing") unit.AsObject().Remove("zero_level_state");
        else
        {
            var row = unit["zero_level_state"]!;
            row[mutation switch { "source" => "source_id", "unit" => "unit_id",
                "level" => "promotion_level", _ => "additional_max_hp" }] = -1;
        }
        var path = Path.Combine(Path.GetTempPath(), "promotion-zero-" + Guid.NewGuid() + ".json");
        try
        {
            File.WriteAllText(path, root.ToJsonString());
            var error = Assert.Throws<InvalidOperationException>(() => UnitPromotionCatalog.Load(path, units));
            Assert.Contains("zero-level state", error.Message, StringComparison.Ordinal);
        }
        finally { File.Delete(path); }
    }

    private static (AlphaPlayableUnitCatalog, UnitRankUpCatalog, UnitPromotionCatalog) Load()
    {
        var units = AlphaPlayableUnitCatalog.LoadFromContentRoot(ContentRoot);
        return (units, UnitRankUpCatalog.LoadFromContentRoot(ContentRoot, units),
            UnitPromotionCatalog.LoadFromContentRoot(ContentRoot, units));
    }

    private static string ContentRoot => FindContentRoot();
    private static string FindContentRoot([System.Runtime.CompilerServices.CallerFilePath] string sourcePath = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(sourcePath)!, "../../src/LostFlag.Server"));
}
