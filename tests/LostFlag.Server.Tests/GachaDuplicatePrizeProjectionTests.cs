using System.Globalization;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Storage;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class GachaDuplicatePrizeProjectionTests
{
    [Fact]
    public void DuplicateKeepsCharacterFanAndLinksOnlyTheCreditedCommonMaterial()
    {
        // Unit ID deliberately differs from character variation: native type
        // 2102 resolves the variation for the fan, not the stored unit row.
        var acquisition = Duplicate(0, 701) with { UnitId = 42 };
        var prizes = GachaFlowService.BuildNormalPrizes([acquisition]);

        Assert.Equal(2, prizes.Count);
        var character = Assert.Single(VisiblePrizes(prizes));
        Assert.Equal("2102", S(character, "any_type"));
        Assert.Equal("701", S(character, "any_id"));
        Assert.Equal("1", S(character, "any_num"));
        Assert.Equal("0", S(character, "added_num"));
        Assert.Equal("1", S(character, "is_exchanged_to_item"));
        Assert.Equal("0", S(character, "is_exchanged_from_unit"));
        Assert.Equal("0", S(character, "is_first_time"));
        Assert.Equal(acquisition.SourcePrizeId.ToString(CultureInfo.InvariantCulture),
            S(character, "gacha_prize_id"));

        var item = Assert.Single(Exchanges(prizes));
        AssertCommonExchange(character, item);
        Assert.Equal("0", S(item, "is_exchanged_to_item"));
        Assert.Equal("1", S(item, "is_exchanged_from_unit"));
        Assert.Equal("1", S(item, "added_num"));
        Assert.Equal("0", S(item, "is_first_time"));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(10)]
    public void RepeatedSameCharacterStillHasExactlyOneVisibleFanPerDraw(int drawCount)
    {
        var acquisitions = Enumerable.Range(0, drawCount)
            .Select(index => Duplicate(index, 701)).Reverse().ToArray();
        var prizes = GachaFlowService.BuildNormalPrizes(acquisitions);
        var visible = VisiblePrizes(prizes);
        var exchanges = Exchanges(prizes);

        Assert.Equal(drawCount * 2, prizes.Count);
        Assert.Equal(drawCount, visible.Length);
        Assert.Equal(drawCount, exchanges.Length);
        Assert.Equal(Enumerable.Range(1, drawCount).Select(value => value.ToString(CultureInfo.InvariantCulture)),
            visible.Select(prize => S(prize, "sort_no")));
        Assert.Equal(drawCount, visible.Select(prize => S(prize, "uq")).Distinct().Count());
        foreach (var item in exchanges)
        {
            var character = Assert.Single(visible, prize => S(prize, "uq") == S(item, "original_uq"));
            AssertCommonExchange(character, item);
            Assert.Equal("701", S(character, "any_id"));
        }
    }

    [Fact]
    public void ExchangeCannotAttachToMirrorWithAuthIdEqualToCharacterDrawNumber()
    {
        var mirror = new NormalGachaAlphaPrizeAcquisition(
            0, 10_001_037, 1, null, null, 2, 11_001,
            NormalGachaAlphaAcquisitionKind.Equipment, 2501, 11_001, 1, null);
        var newUnit = new NormalGachaAlphaPrizeAcquisition(
            3, 10_001_003, 3, 901, 901, null, null,
            NormalGachaAlphaAcquisitionKind.Unit, 2102, 901, 1, null);
        var prizes = GachaFlowService.BuildNormalPrizes([
            mirror, Duplicate(1, 701), Duplicate(2, 1801), newUnit
        ]);
        var visible = VisiblePrizes(prizes);

        Assert.Equal(4, visible.Length);
        Assert.Equal("2501", S(visible[0], "any_type"));
        Assert.Equal("2", S(visible[0], "uq"));
        Assert.Equal("1", S(visible[0], "is_first_time"));
        Assert.Equal("901", S(visible[3], "any_id"));
        Assert.Equal("1", S(visible[3], "is_first_time"));
        Assert.Equal("0", S(visible[3], "is_exchanged_to_item"));
        foreach (var item in Exchanges(prizes))
        {
            var character = Assert.Single(visible, prize => S(prize, "uq") == S(item, "original_uq"));
            AssertCommonExchange(character, item);
            Assert.Equal("2102", S(character, "any_type"));
            Assert.NotEqual("-1", S(character, "uq"));
        }
        Assert.Equal(new[] { "701", "1801" },
            visible.Where(prize => S(prize, "is_exchanged_to_item") == "1").Select(prize => S(prize, "any_id")));
    }

    // Native 7.4.0 CreatePrizeInfoArrayFrom (RVA 0x1f8dbdc) partitions
    // by Int32.TryParse(original_uq), not by prize count or exchange flags.
    // ExchangeWith (0x1f94d10) attaches the item without replacing Type/Id.
    internal static JsonObject[] VisiblePrizes(JsonArray prizes) => prizes
        .Select(prize => prize!.AsObject())
        .Where(prize => !int.TryParse(S(prize, "original_uq"), out _)).ToArray();

    internal static JsonObject[] Exchanges(JsonArray prizes) => prizes
        .Select(prize => prize!.AsObject())
        .Where(prize => int.TryParse(S(prize, "original_uq"), out _)).ToArray();

    internal static void AssertCommonExchange(JsonObject character, JsonObject item, int expectedAmount = 1)
    {
        Assert.Equal(S(character, "uq"), S(item, "original_uq"));
        Assert.Equal(S(character, "sort_no"), S(item, "sort_no"));
        Assert.Equal(S(character, "gacha_prize_id"), S(item, "gacha_prize_id"));
        Assert.Equal("2201", S(item, "any_type"));
        Assert.Equal("2000001", S(item, "any_id"));
        Assert.Equal(expectedAmount.ToString(System.Globalization.CultureInfo.InvariantCulture), S(item, "any_num"));
    }

    private static NormalGachaAlphaPrizeAcquisition Duplicate(int index, int variationId) => new(
        index, 10_001_001 + index, 3, variationId, variationId, null, null,
        NormalGachaAlphaAcquisitionKind.DuplicateSegment, 2201,
        UnitRankUpCatalog.CommonMaterialItemId, 1, NormalGachaAlphaPolicy.DuplicateSegmentConversionPolicy);

    private static string S(JsonObject node, string name) => node[name]!.GetValue<string>();
}
