using System.Text.Json.Nodes;
using LostFlag.Server.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.FileProviders;
using Xunit;

namespace LostFlag.Server.Tests;

/// <summary>
/// Every expectation in this file was measured against the shipped snapshot
/// before it was written. The artifact data is unusually uniform — one rarity
/// group, every module capped at level 50, and growth_effect_value equal to
/// basic_effect_value on all 135 rows — so the assertions lean on whole-table
/// invariants and only spot-check the two modules that sit at opposite ends of
/// the table's shape.
/// </summary>
public sealed class RecoveredArtifactCatalogTests
{
    [Fact]
    public void LoadsEveryRecoveredTableAndPassesValidation()
    {
        var catalog = new RecoveredArtifactCatalog(LoadRoot());

        Assert.Equal(135, catalog.Modules.Count);

        var rarities = new Dictionary<int, int>();
        foreach (var row in catalog.Modules)
        {
            var moduleId = long.Parse(row["id"]!.ToString());
            Assert.True(catalog.HasModule(moduleId));
            var definition = catalog.Resolve(moduleId);
            Assert.Equal(moduleId, definition.Id);
            Assert.Equal(0, definition.RarityGroupId);
            Assert.Equal(50, definition.MaxLevel);
            rarities[definition.Rarity] = rarities.GetValueOrDefault(definition.Rarity) + 1;
        }

        Assert.Equal(
            new Dictionary<int, int> { [1] = 10, [2] = 16, [3] = 39, [4] = 27, [5] = 43 },
            rarities);
    }

    [Fact]
    public void ConstructsFromTheContentRootTheWayProductionDoes()
    {
        var catalog = new RecoveredArtifactCatalog(
            new TestWebHostEnvironment(ServerContentRoot));

        Assert.Equal(135, catalog.Modules.Count);
        Assert.Equal("基礎向上 #01", catalog.Resolve(10101101L).Name);
    }

    [Fact]
    public void ResolvesTheBaselineModuleWithItsRarityPricing()
    {
        var catalog = new RecoveredArtifactCatalog(LoadRoot());
        var definition = catalog.Resolve(10101101L);

        Assert.Equal(10101101L, definition.Id);
        Assert.Equal("基礎向上 #01", definition.Name);
        Assert.Equal(0, definition.RuinId);
        Assert.False(definition.DisableRuinPointUsage);
        Assert.Equal(0, definition.RarityGroupId);
        Assert.Equal(0, definition.LevelGroupId);
        Assert.Equal(1, definition.Rarity);
        Assert.Equal(21, definition.EffectType);
        Assert.Equal(0L, definition.EffectId);
        Assert.Equal(11, definition.EffectTargetType);
        Assert.Equal(400L, definition.BasicEffectValue);
        Assert.Equal(400L, definition.GrowthEffectValue);
        Assert.Equal(50, definition.MaxLevel);

        // Pricing is joined in from module_rarities, not stored on the module.
        Assert.Equal(8L, definition.ActivateUsePoint);
        Assert.Equal(8L, definition.ExchangePoint);
    }

    [Fact]
    public void ResolvesTheRuinUnlockModuleThatDisablesPointUsage()
    {
        var catalog = new RecoveredArtifactCatalog(LoadRoot());
        var definition = catalog.Resolve(71701116L);

        Assert.Equal("深層解放 #傷那", definition.Name);
        Assert.Equal(122, definition.RuinId);
        Assert.True(definition.DisableRuinPointUsage);
        Assert.Equal(1, definition.LevelGroupId);
        Assert.Equal(5, definition.Rarity);
        Assert.Equal(51, definition.EffectType);
        Assert.Equal(0, definition.EffectTargetType);
        Assert.Equal(1L, definition.BasicEffectValue);
        Assert.Equal(1L, definition.GrowthEffectValue);
        Assert.Equal(600L, definition.ActivateUsePoint);
        Assert.Equal(600L, definition.ExchangePoint);
    }

    [Fact]
    public void LevelGroupOneIsExactlyTheSixteenRuinUnlockModules()
    {
        var catalog = new RecoveredArtifactCatalog(LoadRoot());

        var ruinUnlocks = catalog.Modules
            .Select(row => catalog.Resolve(long.Parse(row["id"]!.ToString())))
            .Where(definition => definition.LevelGroupId == 1)
            .ToArray();

        Assert.Equal(16, ruinUnlocks.Length);
        // The level group, the rarity and the ruin-point flag all move together
        // on this snapshot — no module sets one without the others.
        Assert.All(ruinUnlocks, definition =>
        {
            Assert.Equal(5, definition.Rarity);
            Assert.True(definition.DisableRuinPointUsage);
            Assert.NotEqual(0, definition.RuinId);
        });
        Assert.Equal(71701101L, ruinUnlocks.Min(definition => definition.Id));
        Assert.Equal(71701116L, ruinUnlocks.Max(definition => definition.Id));
    }

    [Fact]
    public void EffectValueGrowsOneStepPerLevelAndEqualsBasicTimesLevel()
    {
        var catalog = new RecoveredArtifactCatalog(LoadRoot());
        var baseline = catalog.Resolve(10101101L);

        Assert.Equal(400L, catalog.EffectValue(baseline, 1));
        Assert.Equal(800L, catalog.EffectValue(baseline, 2));
        Assert.Equal(20000L, catalog.EffectValue(baseline, 50));

        var ruinUnlock = catalog.Resolve(71701116L);
        Assert.Equal(1L, catalog.EffectValue(ruinUnlock, 1));
        Assert.Equal(2L, catalog.EffectValue(ruinUnlock, 2));
        Assert.Equal(50L, catalog.EffectValue(ruinUnlock, 50));

        // growth_effect_value equals basic_effect_value on all 135 rows, which
        // collapses the ladder to a plain multiple. If a future snapshot breaks
        // that, this is the assertion that says so.
        foreach (var row in catalog.Modules)
        {
            var definition = catalog.Resolve(long.Parse(row["id"]!.ToString()));
            Assert.Equal(definition.BasicEffectValue, definition.GrowthEffectValue);
            for (var level = 1; level <= definition.MaxLevel; level++)
            {
                Assert.Equal(definition.BasicEffectValue * level, catalog.EffectValue(definition, level));
            }
        }
    }

    [Fact]
    public void EffectValueAndUpgradeCostRejectLevelsOutsideTheModuleRange()
    {
        var catalog = new RecoveredArtifactCatalog(LoadRoot());
        var definition = catalog.Resolve(10101101L);

        foreach (var level in new[] { 0, -1, 51 })
        {
            Assert.Contains(
                "levels run 1..50",
                Assert.Throws<ArgumentOutOfRangeException>(
                    () => catalog.EffectValue(definition, level)).Message,
                StringComparison.Ordinal);
            Assert.Contains(
                "levels run 1..50",
                Assert.Throws<ArgumentOutOfRangeException>(
                    () => catalog.UpgradeCost(definition, level)).Message,
                StringComparison.Ordinal);
        }
    }

    [Fact]
    public void UpgradeCostReadsTheLevelGroupLadder()
    {
        var catalog = new RecoveredArtifactCatalog(LoadRoot());
        var baseline = catalog.Resolve(10101101L);

        Assert.Equal(
            [0L, 1L, 2L, 2L, 3L, 3L, 3L, 5L],
            Enumerable.Range(1, 8).Select(level => catalog.UpgradeCost(baseline, level)));
        Assert.Equal(233L, catalog.UpgradeCost(baseline, 50));
        Assert.Equal(
            3231L,
            Enumerable.Range(1, 50).Sum(level => catalog.UpgradeCost(baseline, level)));

        // level_group 1 differs from level_group 0 in exactly one place: it
        // charges a duplicate module at level 1, where group 0 charges nothing.
        var ruinUnlock = catalog.Resolve(71701116L);
        Assert.Equal(1L, catalog.UpgradeCost(ruinUnlock, 1));
        Assert.Equal(1L, catalog.UpgradeCost(ruinUnlock, 50));
        Assert.Equal(50L, Enumerable.Range(1, 50).Sum(level => catalog.UpgradeCost(ruinUnlock, level)));

        var rarityFiveInGroupZero = catalog.Modules
            .Select(row => catalog.Resolve(long.Parse(row["id"]!.ToString())))
            .First(definition => definition is { LevelGroupId: 0, Rarity: 5 });
        Assert.Equal(0L, catalog.UpgradeCost(rarityFiveInGroupZero, 1));
    }

    [Fact]
    public void EveryModuleHasACompleteLadderUpToItsMaxLevel()
    {
        var catalog = new RecoveredArtifactCatalog(LoadRoot());

        var readLevels = 0;
        foreach (var row in catalog.Modules)
        {
            var definition = catalog.Resolve(long.Parse(row["id"]!.ToString()));
            for (var level = 1; level <= definition.MaxLevel; level++)
            {
                Assert.True(catalog.UpgradeCost(definition, level) >= 0L);
                readLevels++;
            }
        }

        Assert.Equal(6750, readLevels);
    }

    [Fact]
    public void RarityPricingIsSharedAcrossTheSingleRarityGroup()
    {
        var catalog = new RecoveredArtifactCatalog(LoadRoot());

        var pricing = new Dictionary<int, long>();
        foreach (var row in catalog.Modules)
        {
            var definition = catalog.Resolve(long.Parse(row["id"]!.ToString()));
            // exchange_point mirrors activate_use_point on every rarity row.
            Assert.Equal(definition.ActivateUsePoint, definition.ExchangePoint);
            if (pricing.TryGetValue(definition.Rarity, out var known))
            {
                Assert.Equal(known, definition.ActivateUsePoint);
            }
            else
            {
                pricing[definition.Rarity] = definition.ActivateUsePoint;
            }
        }

        Assert.Equal(
            new Dictionary<int, long> { [1] = 8L, [2] = 36L, [3] = 100L, [4] = 250L, [5] = 600L },
            pricing);
    }

    [Fact]
    public void ReportsUnknownIdsInsteadOfReturningEmptyResults()
    {
        var catalog = new RecoveredArtifactCatalog(LoadRoot());

        Assert.False(catalog.HasModule(999999L));
        Assert.Contains(
            "has no module 999999",
            Assert.Throws<KeyNotFoundException>(() => catalog.Resolve(999999L)).Message,
            StringComparison.Ordinal);
        Assert.Contains(
            "has no module 0",
            Assert.Throws<KeyNotFoundException>(() => catalog.Resolve(0L)).Message,
            StringComparison.Ordinal);
    }

    [Fact]
    public void ConstructionRejectsBrokenReferencesAndGaps()
    {
        var noLevels = LoadRoot();
        noLevels["modules"]!.AsArray()[0]!.AsObject()["max_level"] = "0";
        Assert.Contains(
            "module 10101101 has max_level 0",
            Assert.Throws<InvalidOperationException>(
                () => new RecoveredArtifactCatalog(noLevels)).Message,
            StringComparison.Ordinal);

        var beyondTheLadder = LoadRoot();
        beyondTheLadder["modules"]!.AsArray()[0]!.AsObject()["max_level"] = "51";
        Assert.Contains(
            "module 10101101 is missing level 51 in group 0 rarity 1",
            Assert.Throws<InvalidOperationException>(
                () => new RecoveredArtifactCatalog(beyondTheLadder)).Message,
            StringComparison.Ordinal);

        var unknownLevelGroup = LoadRoot();
        unknownLevelGroup["modules"]!.AsArray()[0]!.AsObject()["level_group_id"] = "9";
        Assert.Contains(
            "module 10101101 is missing level 1 in group 9 rarity 1",
            Assert.Throws<InvalidOperationException>(
                () => new RecoveredArtifactCatalog(unknownLevelGroup)).Message,
            StringComparison.Ordinal);

        var unknownRarityGroup = LoadRoot();
        unknownRarityGroup["modules"]!.AsArray()[0]!.AsObject()["rarity_group_id"] = "9";
        Assert.Contains(
            "module 10101101 references unknown rarity 1 in group 9",
            Assert.Throws<InvalidOperationException>(
                () => new RecoveredArtifactCatalog(unknownRarityGroup)).Message,
            StringComparison.Ordinal);

        var negativePricing = LoadRoot();
        negativePricing["module_rarities"]!.AsArray()[0]!.AsObject()["activate_use_point"] = "-1";
        Assert.Contains(
            "module rarity 1 has a negative activation cost",
            Assert.Throws<InvalidOperationException>(
                () => new RecoveredArtifactCatalog(negativePricing)).Message,
            StringComparison.Ordinal);

        var duplicateModule = LoadRoot();
        var modules = duplicateModule["modules"]!.AsArray();
        modules.Add(modules[0]!.DeepClone());
        Assert.Contains(
            "duplicate id 10101101",
            Assert.Throws<InvalidOperationException>(
                () => new RecoveredArtifactCatalog(duplicateModule)).Message,
            StringComparison.Ordinal);

        // The level and rarity tables are keyed by a composite, so their
        // duplicate check reports the tuple rather than an id.
        var duplicateLevel = LoadRoot();
        var levels = duplicateLevel["module_levels"]!.AsArray();
        levels.Add(levels[0]!.DeepClone());
        Assert.Contains(
            "module levels contain duplicate row (0, 1, 1)",
            Assert.Throws<InvalidOperationException>(
                () => new RecoveredArtifactCatalog(duplicateLevel)).Message,
            StringComparison.Ordinal);

        var duplicateRarity = LoadRoot();
        var raritiesArray = duplicateRarity["module_rarities"]!.AsArray();
        raritiesArray.Add(raritiesArray[0]!.DeepClone());
        Assert.Contains(
            "module rarities contain duplicate row (0, 1)",
            Assert.Throws<InvalidOperationException>(
                () => new RecoveredArtifactCatalog(duplicateRarity)).Message,
            StringComparison.Ordinal);

        var noModules = LoadRoot();
        noModules["modules"] = new JsonArray();
        Assert.Contains(
            "contains no modules",
            Assert.Throws<InvalidOperationException>(
                () => new RecoveredArtifactCatalog(noModules)).Message,
            StringComparison.Ordinal);

        var missingTable = LoadRoot();
        missingTable.Remove("module_levels");
        Assert.Contains(
            "snapshot is missing module_levels",
            Assert.Throws<InvalidOperationException>(
                () => new RecoveredArtifactCatalog(missingTable)).Message,
            StringComparison.Ordinal);
    }

    [Fact]
    public void PublishedRowsAreCopiesSoCallersCannotMutateTheSnapshot()
    {
        var catalog = new RecoveredArtifactCatalog(LoadRoot());

        catalog.Modules[0]["max_level"] = "999";
        catalog.Resolve(10101101L).Row["rarity"] = "999";

        Assert.Equal("50", catalog.Modules[0]["max_level"]!.ToString());
        Assert.Equal(1, catalog.Resolve(10101101L).Rarity);
        Assert.Equal(50, catalog.Resolve(10101101L).MaxLevel);
    }

    private static string ServerContentRoot =>
        Path.Combine(FindProjectRoot(), "src", "LostFlag.Server");

    private static JsonObject LoadRoot() =>
        JsonNode.Parse(File.ReadAllText(Path.Combine(
            ServerContentRoot, "Content", RecoveredArtifactCatalog.FileName)))!.AsObject();

    private static string FindProjectRoot()
    {
        foreach (var startingDirectory in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            for (var directory = new DirectoryInfo(startingDirectory);
                 directory is not null;
                 directory = directory.Parent)
            {
                if (File.Exists(Path.Combine(
                        directory.FullName, "src", "LostFlag.Server", "LostFlag.Server.csproj")))
                {
                    return directory.FullName;
                }
            }
        }

        throw new DirectoryNotFoundException("Could not locate the Lost Flag project root.");
    }

    private sealed class TestWebHostEnvironment(string contentRootPath) : IWebHostEnvironment
    {
        public string ApplicationName { get; set; } = "LostFlag.Server.Tests";

        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();

        public string ContentRootPath { get; set; } = contentRootPath;

        public string EnvironmentName { get; set; } = "Testing";

        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();

        public string WebRootPath { get; set; } = contentRootPath;
    }
}
