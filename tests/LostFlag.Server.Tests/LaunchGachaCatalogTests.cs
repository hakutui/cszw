using LostFlag.Server.Application;
using LostFlag.Server.Storage;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class LaunchGachaCatalogTests
{
    private static readonly string ServerContentRoot = FindServerContentRoot();
    private static readonly LaunchGachaCatalog Catalog =
        LaunchGachaCatalog.LoadFromContentRoot(ServerContentRoot);

    public static IEnumerable<object[]> PoolFacts =>
    [
        [30001, 47, new[] { 701, 1801 }],
        [30002, 46, new[] { 901 }],
        [30003, 50, new[] { 901, 1401 }],
        [30008, 50, new[] { 6101 }],
        [30009, 52, new[] { 5901, 6101 }],
        [30011, 53, new[] { 4801 }],
        [30012, 55, new[] { 4801, 5801 }],
        [30019, 61, new[] { 5601 }],
        [30020, 62, new[] { 6001 }]
    ];

    public static IEnumerable<object[]> OfficialButtonFacts =>
        new[] { 10001 }
            .Concat(LaunchGachaCatalog.PoolIds)
            .SelectMany(poolId => new[]
            {
                new object[] { poolId * 100 + 1, 1, 300 },
                new object[] { poolId * 100 + 2, 10, 3000 }
            });

    [Theory]
    [MemberData(nameof(PoolFacts))]
    public void NineLaunchPoolsKeepVerifiedMasterMemberCountsAndUpUnits(
        int poolId,
        int expectedPrizeCount,
        int[] expectedPickupVariationIds)
    {
        var pool = Assert.IsType<LaunchGachaPool>(Catalog.Find(poolId));

        Assert.Equal(expectedPrizeCount, pool.Boxes.SelectMany(box => box.Prizes).Count());
        Assert.Equal(expectedPickupVariationIds, pool.PickupCharacterVariationIds.Order());
        Assert.Equal(poolId, pool.ToRevision().PoolId);
        Assert.Equal(pool.PoolRevision, pool.ToRevision().Id);
        Assert.Equal(expectedPrizeCount, pool.ToRevision().PrizeCount);
    }

    [Theory]
    [MemberData(nameof(OfficialButtonFacts))]
    public void TwentyApprovedButtonsKeepTheSharedOneAndTenDrawSettlementPolicy(
        int buttonId,
        int expectedDrawCount,
        int expectedFreeJewelCost)
    {
        var button = NormalGachaAlphaPolicy.GetButton(buttonId);

        Assert.Equal(expectedDrawCount, button.DrawCount);
        Assert.Equal(expectedFreeJewelCost, button.FreePreciousCoinCost);
    }

    [Theory]
    [InlineData(1000104)]
    [InlineData(3000200)]
    [InlineData(3000203)]
    [InlineData(3000401)]
    [InlineData(3002101)]
    public void UnsupportedGachaButtonsFailClosed(int buttonId)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => NormalGachaAlphaPolicy.GetButton(buttonId));
    }

    [Theory]
    [InlineData(30019)]
    [InlineData(30020)]
    public void NineBoxPoolsKeepTheVerifiedUpRateBoxSequence(int poolId)
    {
        var pool = Assert.IsType<LaunchGachaPool>(Catalog.Find(poolId));

        Assert.Equal(
            new[]
            {
                "CharacterThreeStar:6",
                "CharacterThreeStar:14",
                "CharacterTwoStar:80",
                "CharacterOneStar:300",
                "EquipmentThreeStar:8",
                "EquipmentThreeStar:22",
                "EquipmentTwoStar:30",
                "EquipmentTwoStar:90",
                "EquipmentOneStar:450"
            },
            pool.Boxes.Select(box => $"{box.Tier}:{box.LotWeight}"));
        Assert.Equal(9, pool.Boxes.Count);
    }

    [Fact]
    public void FirstLaunchPoolUsesItsSixNativeBoxWeightsWithoutATenthDrawGuarantee()
    {
        var pool = Assert.IsType<LaunchGachaPool>(Catalog.Find(30001));
        var legacyPool = Assert.IsType<LaunchGachaPool>(Catalog.Find(30002));

        Assert.Equal(
            new[]
            {
                "CharacterThreeStar:3",
                "CharacterTwoStar:8",
                "CharacterOneStar:29",
                "EquipmentThreeStar:4",
                "EquipmentTwoStar:12",
                "EquipmentOneStar:44"
            },
            pool.Boxes.Select(box => $"{box.Tier}:{box.LotWeight}"));
        Assert.True(pool.UsesNativeBoxWeights);
        Assert.False(pool.GuaranteesMinimumTwoStarOnLastTenDraw);
        Assert.False(legacyPool.UsesNativeBoxWeights);
        Assert.True(legacyPool.GuaranteesMinimumTwoStarOnLastTenDraw);
    }

    [Fact]
    public void FirstLaunchPoolDrawsDirectlyFromNativeBoxesAndAllowsOneStarOnTheTenthRoll()
    {
        var pool = Assert.IsType<LaunchGachaPool>(Catalog.Find(30001));

        foreach (var (boxRoll, boxIndex) in new[] { (0, 0), (3, 1), (40, 3) })
        {
            var random = new SequenceRandomSource(boxRoll, 0);
            var roll = Assert.Single(CreateDrawService(random).Draw(3000101, pool.ToRevision()));
            Assert.Equal(pool.Boxes[boxIndex].Prizes[0].GachaPrizeId, roll.SourcePrizeId);
            random.AssertConsumed();
        }

        var tenDrawRandom = new SequenceRandomSource(
            Enumerable.Repeat(new[] { 99, 0 }, 10).SelectMany(values => values).ToArray());
        var tenDraw = CreateDrawService(tenDrawRandom).Draw(3000102, pool.ToRevision());

        Assert.Equal(10, tenDraw.Count);
        Assert.All(tenDraw, roll => Assert.Equal(1, roll.Rarity));
        tenDrawRandom.AssertConsumed();
    }

    [Fact]
    public void NineBoxDrawUsesTheSelectedBoxAndGuaranteesAtLeastTwoStarsOnTheTenthRoll()
    {
        var pool = Assert.IsType<LaunchGachaPool>(Catalog.Find(30019));

        var firstBoxRandom = new SequenceRandomSource(0, 0, 0);
        var firstBoxRoll = Assert.Single(CreateDrawService(firstBoxRandom).Draw(3001901, pool.ToRevision()));
        Assert.Equal(pool.Boxes[0].Prizes[0].GachaPrizeId, firstBoxRoll.SourcePrizeId);
        firstBoxRandom.AssertConsumed();

        var secondBoxRandom = new SequenceRandomSource(0, 6, 0);
        var secondBoxRoll = Assert.Single(CreateDrawService(secondBoxRandom).Draw(3001901, pool.ToRevision()));
        Assert.Equal(pool.Boxes[1].Prizes[0].GachaPrizeId, secondBoxRoll.SourcePrizeId);
        secondBoxRandom.AssertConsumed();

        var tenDrawValues = Enumerable.Repeat(new[] { 99, 0, 0 }, 9)
            .SelectMany(values => values)
            .Append(999)
            .Append(0)
            .Append(0)
            .ToArray();
        var tenDrawRandom = new SequenceRandomSource(tenDrawValues);
        var tenDraw = CreateDrawService(tenDrawRandom).Draw(3001902, pool.ToRevision());

        Assert.Equal(10, tenDraw.Count);
        Assert.All(tenDraw.Take(9), roll => Assert.Equal(1, roll.Rarity));
        Assert.InRange(tenDraw[9].Rarity, 2, 3);
        tenDrawRandom.AssertConsumed();
    }

    [Fact]
    public void LaunchPoolsAndPvMappingsShareTheSamePoolRevisionAndUpSet()
    {
        var presentation = GachaPresentationCatalog.LoadFromContentRoot(ServerContentRoot);

        Catalog.ValidatePresentation(presentation);
        foreach (var pool in Catalog.Pools)
        {
            Assert.True(presentation.TryGet(pool.PoolId, pool.PoolRevision, out var pvPool));
            Assert.Equal(pool.PickupCharacterVariationIds.Order(), pvPool.PickupCharacterVariationIds.Order());
        }
    }

    [Fact]
    public void LaunchDrawRejectsAButtonFromAnotherPool()
    {
        var pool = Assert.IsType<LaunchGachaPool>(Catalog.Find(30002));

        var exception = Assert.Throws<InvalidOperationException>(
            () => CreateDrawService(new SequenceRandomSource()).Draw(3000301, pool.ToRevision()));

        Assert.Contains("pool differ", exception.Message, StringComparison.Ordinal);
    }

    private static NormalGachaPrizeDrawService CreateDrawService(INormalGachaRandomSource random) =>
        new(
            NormalGachaPrizeCatalog.LoadFromContentRoot(ServerContentRoot),
            AlphaPlayableUnitCatalog.LoadFromContentRoot(ServerContentRoot),
            random);

    [Fact]
    public void Festival90010RetainsPreparedPickupsAndWeightsAndUsesNativeSafeIds()
    {
        var pool = Assert.IsType<LaunchGachaPool>(Catalog.Find(90010));
        Assert.Equal(new[] { 4701, 7601, 8901 }, pool.PickupCharacterVariationIds.Order());
        Assert.Equal(1000, pool.Boxes.Sum(b => b.LotWeight));
        Assert.Equal(10, pool.Boxes.Single(b => b.Prizes.All(p => p.AnyType == 2102 && p.PickupType == 1)).LotWeight);
        Assert.Equal(15, pool.Boxes.Single(b => b.Prizes.All(p => p.AnyType == 2501 && p.PickupType == 1)).LotWeight);
        Assert.All(pool.Boxes.SelectMany(b => b.Prizes), p => Assert.InRange(p.GachaPrizeId, 1, int.MaxValue));
        Assert.Equal(300, NormalGachaAlphaPolicy.GetButton(9001001).FreePreciousCoinCost);
        Assert.Equal(3000, NormalGachaAlphaPolicy.GetButton(9001002).FreePreciousCoinCost);
        var presentation = GachaPresentationCatalog.LoadFromContentRoot(ServerContentRoot);
        Catalog.ValidatePresentation(presentation);
    }

    [Fact]
    public void Festival90010UsesEveryOrdinaryBoxAndThePreparedTenthDrawGuarantee()
    {
        var pool = Assert.IsType<LaunchGachaPool>(Catalog.Find(90010));
        var position = 0;
        foreach (var box in pool.Boxes)
        {
            var random = new SequenceRandomSource(position, 0);
            var roll = Assert.Single(CreateDrawService(random).Draw(9001001, pool.ToRevision()));
            Assert.Equal(box.Prizes[0].GachaPrizeId, roll.SourcePrizeId);
            random.AssertConsumed();
            position += box.LotWeight;
        }
        var values = Enumerable.Repeat(new[] { 999, 0 }, 9).SelectMany(x => x).Concat(new[] { 999, 0 }).ToArray();
        var tenRandom = new SequenceRandomSource(values);
        var ten = CreateDrawService(tenRandom).Draw(9001002, pool.ToRevision());
        Assert.All(ten.Take(9), p => Assert.Equal(1, p.Rarity));
        Assert.Equal(2, ten[9].Rarity);
        tenRandom.AssertConsumed();
    }

    private static string FindServerContentRoot()
    {
        foreach (var startingDirectory in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            for (var directory = new DirectoryInfo(startingDirectory); directory is not null; directory = directory.Parent)
            {
                var contentRoot = Path.Combine(directory.FullName, "src", "LostFlag.Server");
                if (File.Exists(Path.Combine(contentRoot, "Content", LaunchGachaCatalog.FileName)))
                {
                    return contentRoot;
                }
            }
        }

        throw new DirectoryNotFoundException("Could not locate the Lost Flag server content root.");
    }

    private sealed class SequenceRandomSource(params int[] values) : INormalGachaRandomSource
    {
        private readonly Queue<int> values = new(values);

        public int GetInt32(int exclusiveUpperBound)
        {
            if (values.Count == 0)
            {
                throw new InvalidOperationException("The deterministic random sequence is exhausted.");
            }

            var value = values.Dequeue();
            return value == int.MaxValue ? exclusiveUpperBound - 1 : value;
        }

        public void AssertConsumed() => Assert.Empty(values);
    }
}
