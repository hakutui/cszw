using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class UnitPromotionCatalogTests
{
    [Fact]
    public void LoadCoversEveryPlayableUnitAndPromotionTransition()
    {
        var playable = AlphaPlayableUnitCatalog.LoadFromContentRoot(ServerContentRoot);
        var catalog = UnitPromotionCatalog.LoadFromContentRoot(ServerContentRoot, playable);

        Assert.Equal(UnitPromotionCatalog.ExpectedPlayableUnitCount, catalog.Units.Count);
        Assert.Equal(UnitPromotionCatalog.ExpectedTransitionCount, catalog.Counts.Transitions);
        Assert.Equal(120, catalog.Units.Count(unit => unit.MaximumPromotionLevel == 10));
        Assert.Equal(125, catalog.Units.Count(unit => unit.MaximumPromotionLevel == 15));

        Assert.True(catalog.TryResolve(201, 0, out var firstMinagi));
        Assert.Equal((0, 1, 0, 1, 2),
            (firstMinagi!.BeforePromotionLevel,
             firstMinagi.AfterPromotionLevel,
             firstMinagi.MinimumUnitRank,
             firstMinagi.MinimumUnitLevel,
             firstMinagi.SkillMaxStep));
        Assert.Equal(
            new[] { (4000201, 1), (4000301, 1), (4000601, 2) },
            firstMinagi.Materials.Select(material => (material.ItemId, material.Count)));

        Assert.True(catalog.TryResolve(101, 14, out var finalAkuta));
        Assert.Equal((14, 15, 3, 3),
            (finalAkuta!.BeforePromotionLevel,
             finalAkuta.AfterPromotionLevel,
             finalAkuta.MinimumUnitRank,
             finalAkuta.SkillMaxStep));
        Assert.False(catalog.TryResolve(101, 15, out _));
    }

    [Fact]
    public void LoadRejectsAnUnapprovedSourceRevision()
    {
        var root = LoadCanonicalJson();
        root["source_revision"]!["package_version"] = "invalid";
        using var fixture = new CatalogFixture(root);

        var exception = Assert.Throws<InvalidOperationException>(
            () => UnitPromotionCatalog.Load(fixture.Path, LoadPlayableCatalog()));

        Assert.Contains("source revision", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void LoadRejectsANonContiguousTransition()
    {
        var root = LoadCanonicalJson();
        root["units"]![0]!["transitions"]![1]!["before_promotion_level"] = 0;
        using var fixture = new CatalogFixture(root);

        var exception = Assert.Throws<InvalidOperationException>(
            () => UnitPromotionCatalog.Load(fixture.Path, LoadPlayableCatalog()));

        Assert.Contains("transition rule", exception.Message, StringComparison.Ordinal);
    }

    private static AlphaPlayableUnitCatalog LoadPlayableCatalog() =>
        AlphaPlayableUnitCatalog.LoadFromContentRoot(ServerContentRoot);

    private static JsonObject LoadCanonicalJson() =>
        JsonNode.Parse(File.ReadAllText(
            Path.Combine(ServerContentRoot, "Content", UnitPromotionCatalog.FileName)))!.AsObject();

    private static string ServerContentRoot =>
        Path.Combine(FindProjectRoot(), "src", "LostFlag.Server");

    private static string FindProjectRoot(
        [System.Runtime.CompilerServices.CallerFilePath] string sourcePath = "")
    {
        foreach (var startingDirectory in new[]
                 {
                     Path.GetDirectoryName(sourcePath)!,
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
                "lost-flag-unit-promotion-catalog-tests",
                Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            Path = System.IO.Path.Combine(root, UnitPromotionCatalog.FileName);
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
