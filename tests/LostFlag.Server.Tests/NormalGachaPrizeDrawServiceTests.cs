using LostFlag.Server.Application;
using LostFlag.Server.Storage;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class NormalGachaPrizeDrawServiceTests
{
    private static readonly DateTimeOffset LatestContentTime =
        new(2026, 4, 23, 13, 59, 59, TimeSpan.FromHours(9));

    [Fact]
    public void SingleDrawUsesOfficialTierAndPrizeWeights()
    {
        var firstRandom = new SequenceRandomSource(0, 0);
        var first = Assert.Single(CreateService(firstRandom).Draw(
            NormalGachaAlphaPolicy.SingleDrawButtonId,
            RevisionAt(LatestContentTime)));

        Assert.Equal(10001001, first.SourcePrizeId);
        Assert.Equal(NormalGachaAlphaPrizeKind.Unit, first.PrizeKind);
        Assert.Equal(3, first.Rarity);
        Assert.Equal(801, first.CharacterVariationId);
        Assert.Equal(2102, first.AwardAnyType);
        firstRandom.AssertConsumed();

        var lastRandom = new SequenceRandomSource(99, 8);
        var last = Assert.Single(CreateService(lastRandom).Draw(
            NormalGachaAlphaPolicy.SingleDrawButtonId,
            RevisionAt(LatestContentTime)));

        Assert.Equal(10001044, last.SourcePrizeId);
        Assert.Equal(NormalGachaAlphaPrizeKind.Equipment, last.PrizeKind);
        Assert.Equal(1, last.Rarity);
        Assert.Equal(11009, last.EquipmentId);
        Assert.Equal(2501, last.AwardAnyType);
        lastRandom.AssertConsumed();
    }

    [Fact]
    public void TenDrawUsesGuaranteedGroupOnlyForTheLastDraw()
    {
        var rolls = new List<int>();
        for (var index = 0; index < 9; index++)
        {
            rolls.Add(99);
            rolls.Add(0);
        }

        rolls.Add(999);
        rolls.Add(0);
        var random = new SequenceRandomSource(rolls.ToArray());

        var result = CreateService(random).Draw(
            NormalGachaAlphaPolicy.TenDrawButtonId,
            RevisionAt(LatestContentTime));

        Assert.Equal(10, result.Count);
        Assert.All(result.Take(9), prize =>
        {
            Assert.Equal(NormalGachaAlphaPrizeKind.Equipment, prize.PrizeKind);
            Assert.Equal(1, prize.Rarity);
        });
        Assert.Equal(NormalGachaAlphaPrizeKind.Equipment, result[9].PrizeKind);
        Assert.Equal(2, result[9].Rarity);
        random.AssertConsumed();
    }

    [Fact]
    public void DrawExcludesPrizesOutsideTheirMasterPeriod()
    {
        var random = new SequenceRandomSource(54, int.MaxValue);

        var prize = Assert.Single(CreateService(random).Draw(
            NormalGachaAlphaPolicy.SingleDrawButtonId,
            RevisionAt(new DateTimeOffset(2024, 11, 1, 14, 59, 59, TimeSpan.FromHours(9)))));

        Assert.Equal(NormalGachaAlphaPrizeKind.Equipment, prize.PrizeKind);
        Assert.Equal(2, prize.Rarity);
        Assert.True(prize.EquipmentId < 21058);
        random.AssertConsumed();
    }

    [Fact]
    public void DrawRejectsAnOutOfRangeRandomSource()
    {
        var exception = Assert.Throws<InvalidOperationException>(
            () => CreateService(new SequenceRandomSource(100)).Draw(
                NormalGachaAlphaPolicy.SingleDrawButtonId,
                RevisionAt(LatestContentTime)));

        Assert.Contains("out-of-range", exception.Message, StringComparison.Ordinal);
    }

    private static NormalGachaPrizeDrawService CreateService(INormalGachaRandomSource random)
    {
        var contentRoot = Path.Combine(FindProjectRoot(), "src", "LostFlag.Server");
        return new NormalGachaPrizeDrawService(
            NormalGachaPrizeCatalog.LoadFromContentRoot(contentRoot),
            AlphaPlayableUnitCatalog.LoadFromContentRoot(contentRoot),
            random);
    }

    private static NormalGachaPoolRevision RevisionAt(DateTimeOffset contentTime)
    {
        var contentRoot = Path.Combine(FindProjectRoot(), "src", "LostFlag.Server");
        return new NormalGachaPoolRevisionCatalog(
                NormalGachaPrizeCatalog.LoadFromContentRoot(contentRoot))
            .List()
            .Last(revision => revision.ContentTime <= contentTime);
    }

    private static string FindProjectRoot()
    {
        foreach (var startingDirectory in new[]
                 {
                     AppContext.BaseDirectory,
                     Directory.GetCurrentDirectory()
                 })
        {
            for (var directory = new DirectoryInfo(startingDirectory);
                 directory is not null;
                 directory = directory.Parent)
            {
                if (File.Exists(Path.Combine(
                        directory.FullName,
                        "src",
                        "LostFlag.Server",
                        "LostFlag.Server.csproj")))
                {
                    return directory.FullName;
                }
            }
        }

        throw new DirectoryNotFoundException("Could not locate the Lost Flag project root.");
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
