using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class EquipmentProgressionCatalogTests
{
    [Theory]
    [InlineData(1, 0, 0, 0)]
    [InlineData(1, 1, 0, 0)]
    [InlineData(1, 2, 0, 0)]
    [InlineData(1, 3, 1, 0)]
    [InlineData(1, 4, 1, 0)]
    [InlineData(2, 0, 1, 0)]
    [InlineData(2, 1, 1, 0)]
    [InlineData(2, 2, 1, 0)]
    [InlineData(2, 3, 1, 1)]
    [InlineData(2, 4, 2, 1)]
    [InlineData(3, 0, 1, 1)]
    [InlineData(3, 1, 1, 1)]
    [InlineData(3, 2, 2, 1)]
    [InlineData(3, 3, 2, 1)]
    [InlineData(3, 4, 2, 2)]
    [InlineData(3, 5, 2, 2)]
    public void DeserializesEveryNativeTraitUnlockAndUpgradeStep(
        int rarity, int extendedCount, int firstLevel, int secondLevel)
    {
        var catalog = EquipmentProgressionCatalog.LoadFromContentRoot(ServerContentRoot);
        var step = Assert.Single(catalog.ExtendSteps, item =>
            item.Rarity == rarity && item.ExtendedCount == extendedCount);

        Assert.Equal((firstLevel, secondLevel), (step.SkillLevel1, step.SkillLevel2));
    }

    [Fact]
    public void LoadCoversEveryOrdinaryEquipmentAndOfficialGrowthState()
    {
        var catalog = EquipmentProgressionCatalog.LoadFromContentRoot(ServerContentRoot);

        Assert.Equal(472, catalog.Equipments.Count);
        Assert.Equal(250, catalog.Levels.Count);
        Assert.Equal(16, catalog.ExtendSteps.Count);
        Assert.Equal(482_460, catalog.Levels[^1].CumulativeExp);

        var levelTwo = catalog.Resolve(11_001, 1, 1, 0, 0, 24);
        Assert.Equal(EquipmentEnhancementRuleResolutionStatus.Resolved, levelTwo.Status);
        Assert.Equal(
            (2, 24, 10, 24, 0L),
            (levelTwo.Rule!.AfterLevel,
                levelTwo.Rule.AfterExp,
                levelTwo.Rule.LevelCap,
                levelTwo.Rule.AppliedExp,
                levelTwo.Rule.OverflowExp));

        var partialLevel = catalog.Resolve(11_001, 1, 1, 10, 0, 24);
        Assert.Equal(EquipmentEnhancementRuleResolutionStatus.Resolved, partialLevel.Status);
        Assert.Equal((2, 34), (partialLevel.Rule!.AfterLevel, partialLevel.Rule.AfterExp));

        var truncated = catalog.Resolve(31_384, 3, 49, 30_996, 4, 5_000);
        Assert.Equal(EquipmentEnhancementRuleResolutionStatus.Resolved, truncated.Status);
        Assert.Equal(
            (50, 32_460, 1_464, 3_536L),
            (truncated.Rule!.AfterLevel,
                truncated.Rule.AfterExp,
                truncated.Rule.AppliedExp,
                truncated.Rule.OverflowExp));

        Assert.Equal(
            EquipmentEnhancementRuleResolutionStatus.TargetAtLevelCap,
            catalog.Resolve(21_001, 2, 15, 2_208, 0, 90).Status);
        Assert.Equal(
            EquipmentEnhancementRuleResolutionStatus.UnsupportedTargetState,
            catalog.Resolve(11_001, 1, 2, 23, 0, 24).Status);
        Assert.Equal(
            EquipmentEnhancementRuleResolutionStatus.UnsupportedEquipment,
            catalog.Resolve(91_001, 1, 1, 0, 0, 24).Status);
    }

    [Fact]
    public void LoadRejectsChangedExpScheduleAndBrokenEquipmentCoverage()
    {
        var root = LoadCanonicalJson();
        root["equipment_levels"]![48]!["cumulative_exp"] = 30_997;
        using (var fixture = new CatalogFixture(root))
        {
            Assert.Throws<InvalidOperationException>(
                () => EquipmentProgressionCatalog.Load(fixture.Path));
        }

        root = LoadCanonicalJson();
        root["normal_equipments"]![0]!["rarity"] = 3;
        using var coverageFixture = new CatalogFixture(root);
        Assert.Throws<InvalidOperationException>(
            () => EquipmentProgressionCatalog.Load(coverageFixture.Path));
    }

    [Fact]
    public void ExtensionRuleSupportsTargetCountsAndFreezesEveryCrossedStage()
    {
        var catalog = EquipmentProgressionCatalog.LoadFromContentRoot(ServerContentRoot);

        var single = catalog.ResolveExtension(11_001, 1, 1, 0, 0, 1, 2, 0);
        Assert.Equal(EquipmentExtensionRuleResolutionStatus.Resolved, single.Status);
        Assert.Equal(
            (0, 1, 10, 15, 2, 0, 0),
            (single.Rule!.BeforeExtendedCount,
                single.Rule.AfterExtendedCount,
                single.Rule.BeforeLevelCap,
                single.Rule.AfterLevelCap,
                single.Rule.RequiredMaterialCount,
                single.Rule.RequiredGrowthMaterialCount,
                single.Rule.GoldCost));

        var multi = catalog.ResolveExtension(11_001, 1, 1, 0, 0, 4, 23, 0);
        Assert.Equal(EquipmentExtensionRuleResolutionStatus.Resolved, multi.Status);
        Assert.Equal(4, multi.Rule!.Steps.Count);
        Assert.Equal([2, 3, 6, 12], multi.Rule.Steps.Select(step => step.MaterialCount));
        Assert.Equal(30, multi.Rule.AfterLevelCap);
    }

    [Fact]
    public void ExtensionRuleRequiresGrowthMaterialForTheFinalThreeStarStage()
    {
        var catalog = EquipmentProgressionCatalog.LoadFromContentRoot(ServerContentRoot);

        Assert.Equal(
            EquipmentExtensionRuleResolutionStatus.GrowthMaterialRequired,
            catalog.ResolveExtension(31_001, 3, 50, 32_460, 4, 5, 1, 0).Status);

        var resolved = catalog.ResolveExtension(31_001, 3, 50, 32_460, 4, 5, 0, 1);
        Assert.Equal(EquipmentExtensionRuleResolutionStatus.Resolved, resolved.Status);
        Assert.Equal(1, resolved.Rule!.RequiredGrowthMaterialCount);
        Assert.True(Assert.Single(resolved.Rule.Steps).GrowthMaterialOnly);
        Assert.Equal(250, resolved.Rule.AfterLevelCap);
    }

    [Fact]
    public void ExtensionRuleRejectsBadCountsStatesAndCappedTargets()
    {
        var catalog = EquipmentProgressionCatalog.LoadFromContentRoot(ServerContentRoot);

        Assert.Equal(
            EquipmentExtensionRuleResolutionStatus.MaterialCountMismatch,
            catalog.ResolveExtension(21_001, 2, 1, 0, 0, 1, 0, 0).Status);
        Assert.Equal(
            EquipmentExtensionRuleResolutionStatus.InvalidTargetExtendedCount,
            catalog.ResolveExtension(21_001, 2, 1, 0, 0, 5, 1, 0).Status);
        Assert.Equal(
            EquipmentExtensionRuleResolutionStatus.UnsupportedTargetState,
            catalog.ResolveExtension(21_001, 2, 16, 2_208, 0, 1, 1, 0).Status);
        Assert.Equal(
            EquipmentExtensionRuleResolutionStatus.TargetAtExtendCap,
            catalog.ResolveExtension(21_001, 2, 40, 19_440, 4, 5, 1, 0).Status);
    }

    private static JsonObject LoadCanonicalJson() =>
        JsonNode.Parse(File.ReadAllText(
            Path.Combine(
                ServerContentRoot,
                "Content",
                EquipmentProgressionCatalog.FileName)))!.AsObject();

    private static string ServerContentRoot =>
        Path.Combine(FindProjectRoot(), "src", "LostFlag.Server");

    private static string FindProjectRoot()
    {
        foreach (var startingDirectory in new[]
                 {
                     Environment.GetEnvironmentVariable("LOSTFLAG_TEST_REPOSITORY_PATH") ?? AppContext.BaseDirectory,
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

        throw new DirectoryNotFoundException(
            "Could not locate the Lost Flag project root.");
    }

    private sealed class CatalogFixture : IDisposable
    {
        private readonly string root;

        public CatalogFixture(JsonObject document)
        {
            root = System.IO.Path.Combine(
                System.IO.Path.GetTempPath(),
                "lost-flag-equipment-progression-catalog",
                Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            Path = System.IO.Path.Combine(root, EquipmentProgressionCatalog.FileName);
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
