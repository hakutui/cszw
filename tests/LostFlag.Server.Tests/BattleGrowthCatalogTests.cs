using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class BattleGrowthCatalogTests
{
    [Fact]
    public void LoadFromContentRootProjectsTheOfficial41802GrowthLandmarks()
    {
        var catalog = BattleGrowthCatalog.LoadFromContentRoot(ServerContentRoot);

        Assert.Equal(BattleGrowthCatalog.RevisionId, "battle-growth-41802");
        Assert.Equal(BattleGrowthCatalog.ExpectedUnitLevelCount, catalog.UnitLevels.Count);
        Assert.Equal(BattleGrowthCatalog.ExpectedPlayerRankCount, catalog.PlayerRanks.Count);
        Assert.Equal("41802", catalog.SourceRevision.UnitLevels.PackageVersion);
        Assert.Equal("41802", catalog.SourceRevision.UserRanks.PackageVersion);

        Assert.True(catalog.TryGetUnitLevel(1, out var levelOne));
        Assert.True(catalog.TryGetUnitLevel(2, out var levelTwo));
        Assert.True(catalog.TryGetUnitLevel(3, out var levelThree));
        Assert.True(catalog.TryGetUnitLevel(50, out var levelFifty));
        Assert.True(catalog.TryGetUnitLevel(150, out var levelOneFifty));
        Assert.Equal(0, levelOne!.CumulativeExp);
        Assert.Equal(24, levelTwo!.CumulativeExp);
        Assert.Equal(48, levelThree!.CumulativeExp);
        Assert.Equal(95064, levelFifty!.CumulativeExp);
        Assert.Equal(34066483, levelOneFifty!.CumulativeExp);

        Assert.True(catalog.TryGetPlayerRank(1, out var rankOne));
        Assert.True(catalog.TryGetPlayerRank(2, out var rankTwo));
        Assert.True(catalog.TryGetPlayerRank(31, out var rankThirtyOne));
        Assert.True(catalog.TryGetPlayerRank(150, out var rankOneFifty));
        Assert.Equal((0L, 40), (rankOne!.CumulativeExp, rankOne.MaxStamina));
        Assert.Equal((1000L, 42), (rankTwo!.CumulativeExp, rankTwo.MaxStamina));
        Assert.Equal((145000L, 100), (rankThirtyOne!.CumulativeExp, rankThirtyOne.MaxStamina));
        Assert.Equal((62584000L, 338), (rankOneFifty!.CumulativeExp, rankOneFifty.MaxStamina));
    }

    [Fact]
    public void LoadRejectsAnUnapprovedSourceRevision()
    {
        var root = LoadCanonicalJson();
        root["source_revision"]!["unit_levels"]!["package_version"] = "invalid";

        using var fixture = new CatalogFixture(root);

        var exception = Assert.Throws<InvalidOperationException>(
            () => BattleGrowthCatalog.Load(fixture.Path));

        Assert.Contains("source revision", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void LoadRejectsNonContiguousUnitLevels()
    {
        var root = LoadCanonicalJson();
        root["unit_levels"]![2]!["level"] = 4;

        using var fixture = new CatalogFixture(root);

        var exception = Assert.Throws<InvalidOperationException>(
            () => BattleGrowthCatalog.Load(fixture.Path));

        Assert.Contains("contiguous", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void LoadRejectsNonMonotonicPlayerExperience()
    {
        var root = LoadCanonicalJson();
        root["player_ranks"]![2]!["cumulative_exp"] = 1000;

        using var fixture = new CatalogFixture(root);

        var exception = Assert.Throws<InvalidOperationException>(
            () => BattleGrowthCatalog.Load(fixture.Path));

        Assert.Contains("cumulative EXP", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void LoadRejectsArtifactDriftEvenWhenTheGrowthRowsRemainValid()
    {
        var root = LoadCanonicalJson();
        var levels = root["unit_levels"]!.AsArray();
        var precedingExp = levels[98]!["cumulative_exp"]!.GetValue<long>();
        levels[99]!["cumulative_exp"] = precedingExp + 1;

        using var fixture = new CatalogFixture(root);

        var exception = Assert.Throws<InvalidOperationException>(
            () => BattleGrowthCatalog.Load(fixture.Path));

        Assert.Contains("immutable artifact", exception.Message, StringComparison.Ordinal);
    }

    private static string ServerContentRoot => Path.Combine(FindProjectRoot(), "src", "LostFlag.Server");

    private static JsonObject LoadCanonicalJson() =>
        JsonNode.Parse(File.ReadAllText(
            Path.Combine(ServerContentRoot, "Content", BattleGrowthCatalog.FileName)))!.AsObject();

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

    private sealed class CatalogFixture : IDisposable
    {
        private readonly string root;

        public CatalogFixture(JsonObject document)
        {
            root = System.IO.Path.Combine(
                System.IO.Path.GetTempPath(),
                "lost-flag-battle-growth-catalog-tests",
                Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            Path = System.IO.Path.Combine(root, BattleGrowthCatalog.FileName);
            File.WriteAllText(Path, document.ToJsonString());
        }

        public string Path { get; }

        public void Dispose()
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }
}
