using LostFlag.Server.Application;
using LostFlag.Server.Storage;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class NativeUnitParameterCalculatorTests
{
    [Fact]
    public void CurrentRankAndPromotionRowsAreNotCumulativeAndSynonymsFollowRatio()
    {
        var calculator = CreateCalculator(out _);
        Assert.True(calculator.TryCalculate(Unit(101, 50, 2, 2) with
            { SynonymMaxHp = 123, SynonymAttack = 45 }, out var result));
        // units57202: growth9000/900 at50; Rank2:+300/30,ratio13000; promotion2:+1200/120.
        Assert.Equal((9000L, 900, 13773L, 1410),
            (result!.BaseMaxHp, result.BaseAttack, result.NetMaxHp, result.NetAttack));
        Assert.Equal(NativeUnitParameterCalculator.Revision, result.Revision);
        Assert.True(calculator.TryCalculate(Unit(101, 1, 1, 0), out result));
        // Explicit level-zero Master row adds 300 HP / 30 attack.
        Assert.Equal((180L, 18, 480L, 48),
            (result!.BaseMaxHp, result.BaseAttack, result.NetMaxHp, result.NetAttack));
    }

    [Fact]
    public void NativeCorePreservesIntegerHpFloatAttackAndDoubleRankRounding()
    {
        var result = NativeUnitParameterCalculator.CalculateCore(
            new(7, 9, 0), new(11, 13, 0), 3, 2, new(5, 7, 0, 13579), 11, 13, 3, 4);
        Assert.Equal((14L, 17, 43L, 54),
            (result.BaseMaxHp, result.BaseAttack, result.NetMaxHp, result.NetAttack));
        result = NativeUnitParameterCalculator.CalculateCore(
            new(0, 0, 0), new(16777217, 16777217, 0), 1, 1, new(0, 0, 0, 10000), 0, 0, 0, 0);
        Assert.Equal(16777217L, result.BaseMaxHp);
        Assert.Equal(16777216, result.BaseAttack); // native float32 conversion, NOT double/int division
        result = NativeUnitParameterCalculator.CalculateCore(
            new(7, 9, 0), new(11, 13, 0), 0, 1, new(0, 0, 0, 10000), 0, 0, 0, 0);
        Assert.Equal((7L, 9), (result.NetMaxHp, result.NetAttack));
    }

    [Fact]
    public void All245UnitsResolveEveryRankAndMaximumCurrentPromotion()
    {
        var calculator = CreateCalculator(out var promotions);
        Assert.Equal(245, promotions.Units.Count);
        foreach (var unit in promotions.Units)
        foreach (var rank in Enumerable.Range(1, 5))
        foreach (var level in new[] { 1, 50, 100 })
        foreach (var promotion in new[] { 0, unit.MaximumPromotionLevel })
        {
            Assert.True(calculator.TryCalculate(Unit(unit.UnitId, level, rank, promotion), out var result));
            Assert.True(result!.NetMaxHp > 0);
            Assert.True(result.NetAttack >= 0);
        }
    }

    [Theory]
    [InlineData(999999, 1, 1, 0)]
    [InlineData(101, 0, 1, 0)]
    [InlineData(101, 1, 0, 0)]
    [InlineData(101, 1, 6, 0)]
    [InlineData(101, 1, 1, -1)]
    [InlineData(101, 1, 1, 16)]
    public void UnknownOrOutOfCatalogStateDoesNotProduceParameters(int id, int level, int rank, int promotion)
    {
        var calculator = CreateCalculator(out _);
        Assert.False(calculator.TryCalculate(Unit(id, level, rank, promotion), out var result));
        Assert.Null(result);
    }

    private static PlayerUnitRecord Unit(int id, int level, int rank, int promotion) =>
        new(id, DateTimeOffset.UnixEpoch, level, 0, promotion, rank, 0, false, 0, 0);

    private static NativeUnitParameterCalculator CreateCalculator(out UnitPromotionCatalog promotions,
        [System.Runtime.CompilerServices.CallerFilePath] string sourcePath = "")
    {
        var root = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(sourcePath)!, "../../src/LostFlag.Server"));
        var units = AlphaPlayableUnitCatalog.LoadFromContentRoot(root);
        var ranks = UnitRankUpCatalog.LoadFromContentRoot(root, units);
        promotions = UnitPromotionCatalog.LoadFromContentRoot(root, units);
        return new NativeUnitParameterCalculator(units, ranks, promotions);
    }
}
