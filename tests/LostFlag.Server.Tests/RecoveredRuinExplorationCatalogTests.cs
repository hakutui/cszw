using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.FileProviders;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class RecoveredRuinExplorationCatalogTests
{
    [Fact]
    public void All2240LevelsAcross28RuinsAndEveryPlayableAllyHaveSourcedOpeningInputs()
    {
        var environment = new TestWebHostEnvironment(ServerContentRoot);
        var catalog = new RecoveredRuinExplorationCatalog(environment);
        var units = AlphaPlayableUnitCatalog.LoadFromContentRoot(ServerContentRoot);
        var openings = new RuinPrologueCatalog(environment, units);
        var starter = new PlayerDeckRecord(1, [new PlayerDeckPositionRecord(1, 201)]);
        var levels = 0;
        foreach (var ruin in catalog.Ruins.Select(row => int.Parse(row["id"]!.GetValue<string>())))
        for (var level = 1; level <= catalog.MaximumLevel(ruin); level++)
        {
            levels++;
            var definition = catalog.Resolve(ruin, level);
            Assert.NotEmpty(definition.Enemies);
            Assert.NotEmpty(definition.EnemySkills);
            var response = openings.Build(starter, 201, definition);
            Assert.NotNull(response["prologues"]!["ally"]);
            Assert.NotNull(response["prologues"]!["enemy"]);
            Assert.NotEmpty(definition.FirstRewards);
            Assert.NotEmpty(definition.FixedRewards);
            Assert.NotEmpty(RecoveredRuinExplorationCatalog.Roll(definition, 1, _ => 0));
        }
        Assert.Equal(2240, levels);
        var first = catalog.Resolve(1, 1);
        foreach (var unit in units.Units)
        {
            var response = openings.Build(new PlayerDeckRecord(1, [new PlayerDeckPositionRecord(1, unit.UnitId)]), unit.UnitId, first);
            Assert.Equal(unit.UnitId.ToString(), response["prologues"]!["ally"]!["unit_id"]!.GetValue<string>());
            Assert.True(int.Parse(response["prologues"]!["ally"]!["prologue_performance_id"]!.GetValue<string>()) > 0);
        }
    }

    [Fact]
    public void LoadsAllRawRuinsAndPreservesTheFirstPermanentZoneFacts()
    {
        var catalog = new RecoveredRuinExplorationCatalog(
            new TestWebHostEnvironment(ServerContentRoot));

        Assert.Equal(28, catalog.Ruins.Count);
        var definition = catalog.Resolve(1, 1);

        Assert.Equal(101, definition.ZoneId);
        Assert.Equal(6, definition.MaxStack);
        Assert.Equal(4, definition.PickCount);
        Assert.Equal(1, definition.MinLevel);
        Assert.Equal(9, definition.MaxLevel);
        var originalName = definition.Ruin["name"]!.GetValue<string>();
        Assert.False(string.IsNullOrWhiteSpace(originalName));
        Assert.Equal(
            new PlayerAssetMutation(10000, 0, 100),
            Assert.Single(definition.FirstRewards));
        Assert.Equal(
            new PlayerAssetMutation(10000, 0, 10),
            Assert.Single(definition.FixedRewards));
        Assert.Equal(13, definition.Drops.Count);
        Assert.Contains(
            definition.Drops,
            drop => drop == new RuinDrop(10000, 0, 3, 100, 0));
        Assert.Contains(
            definition.Drops,
            drop => drop == new RuinDrop(2201, 4001102, 3, 20, 22));

        definition.Ruin["name"] = "mutated";
        Assert.Equal(
            originalName,
            catalog.Resolve(1, 1).Ruin["name"]!.GetValue<string>());
    }

    [Fact]
    public void RollUsesFixedRewardsAndInjectedWeightedChoices()
    {
        var catalog = new RecoveredRuinExplorationCatalog(LoadRoot());
        var definition = catalog.Resolve(1, 1);
        var choices = new List<int>();

        var grants = RecoveredRuinExplorationCatalog.Roll(
            definition,
            cycles: 2,
            choose: upperBound =>
            {
                choices.Add(upperBound);
                return 0;
            });

        Assert.Equal(8, choices.Count);
        Assert.All(choices, upperBound => Assert.True(upperBound > 0));
        Assert.Equal(
            [
                new PlayerAssetMutation(2201, 4001102, 24),
                new PlayerAssetMutation(10000, 0, 20)
            ],
            grants);
    }

    [Fact]
    public void FrozenBonusAddsDrawsEachCycleWithoutMultiplyingFixedRewards()
    {
        var definition = new RecoveredRuinExplorationCatalog(LoadRoot()).Resolve(112, 1) with
        {
            FixedRewards = [new PlayerAssetMutation(10000, 0, 10)],
            Drops = [new RuinDrop(10000, 0, 2, 1, 1)]
        };
        var frozen = RuinExplorationBonusPolicy.Freeze(definition, [10403, 18002, 21001, 21101]);
        var draws = 0;
        var grants = RecoveredRuinExplorationCatalog.Roll(frozen, 2, upperBound =>
        {
            Assert.True(upperBound > 0);
            draws++;
            return 0;
        });

        Assert.Null(definition.BonusPickCount);
        Assert.Equal(4, frozen.BonusPickCount);
        Assert.Equal((definition.PickCount + 4) * 2, draws);
        Assert.Equal(new PlayerAssetMutation(10000, 0, 20 + draws * 2), Assert.Single(grants));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(0)]
    [InlineData(4)]
    public void RollAcceptsOldMissingBonusZeroAndTheLocalCompatibilityCeiling(int? bonus)
    {
        var definition = new RecoveredRuinExplorationCatalog(LoadRoot()).Resolve(101, 1) with
        {
            BonusPickCount = bonus
        };
        var draws = 0;
        RecoveredRuinExplorationCatalog.Roll(definition, 1, _ => { draws++; return 0; });
        Assert.Equal(definition.PickCount + (bonus ?? 0), draws);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(5)]
    public void RollRejectsInvalidSavedBonusBeforeChoosingAnyDrop(int bonus)
    {
        var definition = new RecoveredRuinExplorationCatalog(LoadRoot()).Resolve(101, 1) with
        {
            BonusPickCount = bonus
        };
        var draws = 0;
        Assert.Throws<ArgumentException>(() => RecoveredRuinExplorationCatalog.Roll(
            definition, 1, _ => { draws++; return 0; }));
        Assert.Equal(0, draws);
    }

    [Fact]
    public void RejectsMissingEnemyReferenceAndNoncontiguousZones()
    {
        var missingEnemy = LoadRoot();
        missingEnemy["enemy_decks"]!.AsArray()[0]!.AsObject()["enemy_id_1"] = "999999999";

        var missingEnemyException = Assert.Throws<InvalidOperationException>(
            () => new RecoveredRuinExplorationCatalog(missingEnemy));
        Assert.Contains("missing enemy", missingEnemyException.Message, StringComparison.Ordinal);

        var noncontiguous = LoadRoot();
        noncontiguous["level_zones"]!.AsArray()[1]!.AsObject()["level_start"] = "11";

        var zoneException = Assert.Throws<InvalidOperationException>(
            () => new RecoveredRuinExplorationCatalog(noncontiguous));
        Assert.Contains("not contiguous", zoneException.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ResolveRejectsOutOfScopeAndMissingRecoveredLevels()
    {
        var catalog = new RecoveredRuinExplorationCatalog(LoadRoot());

        Assert.Throws<ArgumentOutOfRangeException>(() => catalog.Resolve(7, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => catalog.Resolve(1, 0));

        var exception = Assert.Throws<InvalidOperationException>(
            () => catalog.Resolve(1, 61));
        Assert.Contains("no recovered exploration level zone", exception.Message, StringComparison.Ordinal);
    }

    private static string ServerContentRoot =>
        Path.Combine(FindProjectRoot(), "src", "LostFlag.Server");

    private static JsonObject LoadRoot() =>
        JsonNode.Parse(File.ReadAllText(Path.Combine(
            ServerContentRoot,
            "Content",
            RecoveredRuinExplorationCatalog.FileName)))!.AsObject();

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

    private sealed class TestWebHostEnvironment(string contentRootPath) : IWebHostEnvironment
    {
        public string ApplicationName { get; set; } = "LostFlag.Server.Tests";

        public IFileProvider ContentRootFileProvider { get; set; } =
            new NullFileProvider();

        public string ContentRootPath { get; set; } = contentRootPath;

        public string EnvironmentName { get; set; } = "Testing";

        public IFileProvider WebRootFileProvider { get; set; } =
            new NullFileProvider();

        public string WebRootPath { get; set; } = contentRootPath;
    }
}
