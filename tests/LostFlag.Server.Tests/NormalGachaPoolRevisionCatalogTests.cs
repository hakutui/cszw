using LostFlag.Server.Application;
using LostFlag.Server.Configuration;
using LostFlag.Server.Storage;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class NormalGachaPoolRevisionCatalogTests
{
    private static readonly DateTimeOffset LegacyContentTime =
        new(2026, 4, 23, 13, 59, 59, TimeSpan.FromHours(9));

    [Fact]
    public void ListReturnsUniqueChronologicalImmutableRevisions()
    {
        var revisions = CreateCatalog().List();

        Assert.Equal(41, revisions.Count);
        Assert.Equal(revisions.Count, revisions.Select(revision => revision.Id).Distinct().Count());
        Assert.Equal(
            revisions.Select(revision => revision.ContentTime).OrderBy(contentTime => contentTime),
            revisions.Select(revision => revision.ContentTime));
        Assert.All(revisions, revision =>
        {
            Assert.InRange(revision.Id.Length, 1, 120);
            Assert.All(revision.Id, character => Assert.InRange((int)character, 0, 0x7f));
        });

        var mutableRevisions = Assert.IsAssignableFrom<IList<NormalGachaPoolRevision>>(revisions);
        Assert.Throws<NotSupportedException>(() => mutableRevisions.Add(revisions[0]));

        var first = revisions[0];
        var mutablePrizes = Assert.IsAssignableFrom<IList<NormalGachaPrize>>(first.Prizes);
        Assert.Throws<NotSupportedException>(() => mutablePrizes.Add(first.Prizes[0]));

        var mutableTierCounts = Assert.IsAssignableFrom<IDictionary<NormalGachaPrizeTier, int>>(
            first.TierCounts);
        Assert.Throws<NotSupportedException>(() =>
            mutableTierCounts[NormalGachaPrizeTier.CharacterThreeStar] = 0);
    }

    [Fact]
    public void FirstAndFinalRevisionsHaveExpectedCumulativePrizeCounts()
    {
        var revisions = CreateCatalog().List();
        var first = revisions[0];
        var final = revisions[^1];

        Assert.Equal(new DateTimeOffset(2018, 8, 1, 0, 0, 0, TimeSpan.FromHours(9)), first.ContentTime);
        Assert.Equal(44, first.PrizeCount);
        Assert.Equal(5, first.TierCounts[NormalGachaPrizeTier.CharacterThreeStar]);
        Assert.Equal(6, first.TierCounts[NormalGachaPrizeTier.CharacterTwoStar]);
        Assert.Equal(9, first.TierCounts[NormalGachaPrizeTier.CharacterOneStar]);
        Assert.Equal(7, first.TierCounts[NormalGachaPrizeTier.EquipmentThreeStar]);
        Assert.Equal(8, first.TierCounts[NormalGachaPrizeTier.EquipmentTwoStar]);
        Assert.Equal(9, first.TierCounts[NormalGachaPrizeTier.EquipmentOneStar]);

        Assert.Equal(new DateTimeOffset(2025, 11, 1, 15, 0, 0, TimeSpan.FromHours(9)), final.ContentTime);
        Assert.Equal(NormalGachaPrizeCatalog.ExpectedPrizeCount, final.PrizeCount);
        Assert.Equal(new[] { 45, 6, 9, 65, 67, 9 }, final.TierCounts.Values);
    }

    [Fact]
    public void LegacyRevisionMapsToTheFullPoolAtItsHistoricalContentTime()
    {
        var catalog = CreateCatalog();

        Assert.True(catalog.TryGet(NormalGachaPoolRevisionCatalog.LegacyRevision, out var revision));

        Assert.NotNull(revision);
        Assert.Equal(NormalGachaPoolRevisionCatalog.LegacyRevision, revision.Id);
        Assert.Equal(LegacyContentTime, revision.ContentTime);
        Assert.Equal(NormalGachaPrizeCatalog.ExpectedPrizeCount, revision.PrizeCount);
        Assert.Equal(new[] { 45, 6, 9, 65, 67, 9 }, revision.TierCounts.Values);
        Assert.Equal(GachaOptions.AlphaRevision, NormalGachaPoolRevisionCatalog.LegacyRevision);
        Assert.Equal(NormalGachaAlphaPolicy.PoolRevision, NormalGachaPoolRevisionCatalog.LegacyRevision);
    }

    [Fact]
    public void UnknownRevisionIsRejected()
    {
        var catalog = CreateCatalog();

        Assert.False(catalog.TryGet("lostflag-normal-gacha-master-57201/unknown", out var revision));
        Assert.Null(revision);

        var exception = Assert.Throws<InvalidOperationException>(
            () => catalog.Require("lostflag-normal-gacha-master-57201/unknown"));
        Assert.Contains("not available", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void EveryListedRevisionContainsAllSixPrizeTiers()
    {
        var requiredTiers = Enum.GetValues<NormalGachaPrizeTier>();

        Assert.All(CreateCatalog().List(), revision =>
        {
            Assert.Equal(requiredTiers.Length, revision.TierCounts.Count);
            Assert.All(requiredTiers, tier => Assert.True(revision.TierCounts[tier] > 0));
        });
    }

    private static NormalGachaPoolRevisionCatalog CreateCatalog()
    {
        var contentRoot = Path.Combine(FindProjectRoot(), "src", "LostFlag.Server");
        return new NormalGachaPoolRevisionCatalog(
            NormalGachaPrizeCatalog.LoadFromContentRoot(contentRoot));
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
}
