using System.Text.Json.Nodes;
using LostFlag.Server.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.FileProviders;
using Xunit;

namespace LostFlag.Server.Tests;

/// <summary>
/// Every expectation in this file was measured against the shipped snapshot
/// before it was written. The synonym data is far more regular than the raid or
/// total war data — four identical slots, ninety-nine contiguous levels, one
/// series per synonym — so most of the assertions here are whole-table
/// invariants rather than spot checks.
///
/// Two of them exist because the catalog deliberately does NOT enforce them at
/// construction time: the parameter rates are only summed inside
/// RollParameters, and slot_reroll_lots is required to stay empty because the
/// flat reroll_cost path is the only one implemented.
/// </summary>
public sealed class RecoveredSynonymCatalogTests
{
    [Fact]
    public void LoadsEveryRecoveredTableAndPassesValidation()
    {
        var catalog = new RecoveredSynonymCatalog(LoadRoot());

        Assert.Equal(724, catalog.Synonyms.Count);
        Assert.Equal(77, catalog.Series.Count);
        Assert.Equal(4, catalog.SlotCount);
        Assert.Equal(99, catalog.MaxSlotLevel);

        Assert.Equal(724, catalog.SynonymIds.Count);
        Assert.Equal(catalog.SynonymIds.Order(), catalog.SynonymIds);
        Assert.Equal(11001, catalog.SynonymIds[0]);
        Assert.Equal(781004, catalog.SynonymIds[^1]);
    }

    [Fact]
    public void ConstructsFromTheContentRootTheWayProductionDoes()
    {
        var catalog = new RecoveredSynonymCatalog(
            new TestWebHostEnvironment(ServerContentRoot));

        Assert.Equal(724, catalog.SynonymIds.Count);
        Assert.Equal(4, catalog.SlotCount);
        Assert.Equal(99, catalog.MaxSlotLevel);
        Assert.Equal("か", catalog.Synonym(11001).Name);
    }

    [Fact]
    public void EverySynonymResolvesAndPointsAtAPublishedSeries()
    {
        var catalog = new RecoveredSynonymCatalog(LoadRoot());
        var seriesIds = catalog.Series.Select(row => Number(row, "id")).ToHashSet();
        Assert.Equal(77, seriesIds.Count);

        foreach (var synonymId in catalog.SynonymIds)
        {
            Assert.True(catalog.HasSynonym(synonymId));
            var synonym = catalog.Synonym(synonymId);
            Assert.Equal(synonymId, synonym.Id);
            Assert.Contains(synonym.SeriesId, seriesIds);
            Assert.NotEqual(string.Empty, synonym.Name);
            Assert.True(synonym.No >= 1);
        }

        var first = catalog.Synonym(11001);
        Assert.Equal("か", first.Name);
        Assert.Equal(11, first.SeriesId);
        Assert.Equal(1, first.No);
        Assert.Equal("1", first.Row["name_length"]!.ToString());

        // Every synonym carries a one or two character name; the client sizes
        // the slot strip off name_length, so a third length would break it.
        var lengths = catalog.Synonyms
            .Select(row => Number(row, "name_length"))
            .GroupBy(length => length)
            .ToDictionary(group => group.Key, group => group.Count());
        Assert.Equal(new Dictionary<int, int> { [1] = 305, [2] = 419 }, lengths);
    }

    [Fact]
    public void EverySlotSharesTheSameOfficialParameterRates()
    {
        var catalog = new RecoveredSynonymCatalog(LoadRoot());

        foreach (var slot in Enumerable.Range(1, catalog.SlotCount))
        {
            var definition = catalog.Slot(slot);
            Assert.Equal(slot, definition.Slot);
            Assert.Equal(1, definition.UnlockCost);
            Assert.Equal(8000, definition.DefaultParamRateMaxHp);
            Assert.Equal(2000, definition.DefaultParamRateAttack);
            Assert.Equal(5, definition.RerollCost);
        }

        Assert.Contains(
            "has no slot 0",
            Assert.Throws<KeyNotFoundException>(() => catalog.Slot(0)).Message,
            StringComparison.Ordinal);
        Assert.Contains(
            "has no slot 5",
            Assert.Throws<KeyNotFoundException>(() => catalog.Slot(5)).Message,
            StringComparison.Ordinal);
    }

    [Fact]
    public void SlotLevelsRunOneToNinetyNineAtThirtyStrengthPerLevel()
    {
        var catalog = new RecoveredSynonymCatalog(LoadRoot());

        var costs = new List<int>();
        for (var level = 1; level <= catalog.MaxSlotLevel; level++)
        {
            var definition = catalog.SlotLevel(level);
            Assert.Equal(level, definition.Level);
            Assert.Equal(level * 30, definition.Strength);
            Assert.True(definition.Cost >= 1);
            costs.Add(definition.Cost);
        }

        Assert.Equal([1, 1, 2, 3, 4, 6, 8, 10, 12, 15], costs.Take(10));
        Assert.Equal(510, costs[^1]);
        Assert.Equal(33723, costs.Sum());
        Assert.Equal(2970, catalog.SlotLevel(99).Strength);

        Assert.Contains(
            "has no slot level 0",
            Assert.Throws<KeyNotFoundException>(() => catalog.SlotLevel(0)).Message,
            StringComparison.Ordinal);
        Assert.Contains(
            "has no slot level 100",
            Assert.Throws<KeyNotFoundException>(() => catalog.SlotLevel(100)).Message,
            StringComparison.Ordinal);
    }

    [Fact]
    public void DefaultParametersSplitStrengthAtTheBasisPointsAndAlwaysTotalIt()
    {
        var catalog = new RecoveredSynonymCatalog(LoadRoot());

        Assert.Equal(new SynonymSlotParameters(24, 6), catalog.DefaultParameters(1, 1));
        Assert.Equal(new SynonymSlotParameters(1200, 300), catalog.DefaultParameters(1, 50));
        Assert.Equal(new SynonymSlotParameters(2376, 594), catalog.DefaultParameters(4, 99));
        Assert.Equal(new SynonymSlotParameters(168, 42), catalog.DefaultParameters(2, 7));

        for (var slot = 1; slot <= catalog.SlotCount; slot++)
        {
            for (var level = 1; level <= catalog.MaxSlotLevel; level++)
            {
                var strength = catalog.SlotLevel(level).Strength;
                var parameters = catalog.DefaultParameters(slot, level);
                Assert.Equal(strength, parameters.MaxHp + parameters.Attack);
                Assert.Equal(strength * 2000 / 10000, parameters.Attack);
            }
        }
    }

    [Fact]
    public void RollParametersAwardsEveryPointToTheSideTheChooserPicks()
    {
        var catalog = new RecoveredSynonymCatalog(LoadRoot());

        Assert.Equal(new SynonymSlotParameters(30, 0), catalog.RollParameters(1, 1, _ => 0));
        Assert.Equal(new SynonymSlotParameters(0, 30), catalog.RollParameters(1, 1, _ => 9999));

        // The max_hp basis point is 8000, so 7999 is the last roll that lands on
        // max_hp and 8000 is the first that lands on attack.
        Assert.Equal(new SynonymSlotParameters(30, 0), catalog.RollParameters(1, 1, _ => 7999));
        Assert.Equal(new SynonymSlotParameters(0, 30), catalog.RollParameters(1, 1, _ => 8000));

        var alternating = 0;
        Assert.Equal(
            new SynonymSlotParameters(15, 15),
            catalog.RollParameters(1, 1, _ => alternating++ % 2 == 0 ? 0 : 9999));

        // One roll per point of strength, and the chooser is always handed the
        // full 10000 point rate scale.
        var calls = 0;
        var scales = new HashSet<int>();
        var rolled = catalog.RollParameters(4, 99, scale =>
        {
            calls++;
            scales.Add(scale);
            return 0;
        });
        Assert.Equal(2970, calls);
        Assert.Equal([10000], scales);
        Assert.Equal(new SynonymSlotParameters(2970, 0), rolled);
    }

    [Fact]
    public void RollParametersRejectsChoosersOutsideTheRateScale()
    {
        var catalog = new RecoveredSynonymCatalog(LoadRoot());

        Assert.Contains(
            "out-of-range",
            Assert.Throws<InvalidOperationException>(
                () => catalog.RollParameters(1, 1, scale => scale)).Message,
            StringComparison.Ordinal);
        Assert.Contains(
            "out-of-range",
            Assert.Throws<InvalidOperationException>(
                () => catalog.RollParameters(1, 1, _ => -1)).Message,
            StringComparison.Ordinal);

        Assert.Throws<KeyNotFoundException>(() => catalog.RollParameters(5, 1, _ => 0));
        Assert.Throws<KeyNotFoundException>(() => catalog.RollParameters(1, 100, _ => 0));
    }

    [Fact]
    public void RollParametersRejectsSlotRatesThatDoNotSumToTheScale()
    {
        // Construction does not check the rate split — the catalog only enforces
        // it when a roll actually needs it, so a snapshot with a broken slot
        // still loads and only fails on the slot it broke.
        var root = LoadRoot();
        root["slots"]!.AsArray()[0]!.AsObject()["default_param_rate_attack"] = "3000";
        var catalog = new RecoveredSynonymCatalog(root);

        Assert.Contains(
            "parameter rates sum to 11000, expected 10000",
            Assert.Throws<InvalidOperationException>(
                () => catalog.RollParameters(1, 1, _ => 0)).Message,
            StringComparison.Ordinal);

        Assert.Equal(new SynonymSlotParameters(30, 0), catalog.RollParameters(2, 1, _ => 0));
    }

    [Fact]
    public void ReportsUnknownIdsInsteadOfReturningEmptyResults()
    {
        var catalog = new RecoveredSynonymCatalog(LoadRoot());

        Assert.False(catalog.HasSynonym(999999));
        Assert.Contains(
            "has no synonym 999999",
            Assert.Throws<KeyNotFoundException>(() => catalog.Synonym(999999)).Message,
            StringComparison.Ordinal);
        Assert.Contains(
            "has no synonym 0",
            Assert.Throws<KeyNotFoundException>(() => catalog.Synonym(0)).Message,
            StringComparison.Ordinal);
    }

    [Fact]
    public void ConstructionRejectsBrokenReferencesAndGaps()
    {
        var unknownSeries = LoadRoot();
        unknownSeries["synonyms"]!.AsArray()[0]!.AsObject()["series_id"] = "999999";
        Assert.Contains(
            "references unknown series 999999",
            Assert.Throws<InvalidOperationException>(
                () => new RecoveredSynonymCatalog(unknownSeries)).Message,
            StringComparison.Ordinal);

        var slotGap = LoadRoot();
        slotGap["slots"]!.AsArray()[1]!.AsObject()["slot"] = "5";
        Assert.Contains(
            "slots are not numbered contiguously from 1",
            Assert.Throws<InvalidOperationException>(
                () => new RecoveredSynonymCatalog(slotGap)).Message,
            StringComparison.Ordinal);

        var levelGap = LoadRoot();
        levelGap["slot_levels"]!.AsArray()[1]!.AsObject()["level"] = "100";
        Assert.Contains(
            "slot levels are not numbered contiguously from 1",
            Assert.Throws<InvalidOperationException>(
                () => new RecoveredSynonymCatalog(levelGap)).Message,
            StringComparison.Ordinal);

        var zeroStrength = LoadRoot();
        zeroStrength["slot_levels"]!.AsArray()[1]!.AsObject()["strength"] = "0";
        Assert.Contains(
            "level 2 has a non-positive strength",
            Assert.Throws<InvalidOperationException>(
                () => new RecoveredSynonymCatalog(zeroStrength)).Message,
            StringComparison.Ordinal);

        var fallingStrength = LoadRoot();
        fallingStrength["slot_levels"]!.AsArray()[1]!.AsObject()["strength"] = "10";
        Assert.Contains(
            "level 2 lowers strength below level 1",
            Assert.Throws<InvalidOperationException>(
                () => new RecoveredSynonymCatalog(fallingStrength)).Message,
            StringComparison.Ordinal);

        var rerollLots = LoadRoot();
        rerollLots["slot_reroll_lots"]!.AsArray().Add(new JsonObject { ["id"] = "1" });
        Assert.Contains(
            "unexpectedly ships reroll lot rows",
            Assert.Throws<InvalidOperationException>(
                () => new RecoveredSynonymCatalog(rerollLots)).Message,
            StringComparison.Ordinal);

        var noSynonyms = LoadRoot();
        noSynonyms["synonyms"] = new JsonArray();
        Assert.Contains(
            "contains no synonyms",
            Assert.Throws<InvalidOperationException>(
                () => new RecoveredSynonymCatalog(noSynonyms)).Message,
            StringComparison.Ordinal);

        var noSlots = LoadRoot();
        noSlots["slots"] = new JsonArray();
        Assert.Contains(
            "contains no slots",
            Assert.Throws<InvalidOperationException>(
                () => new RecoveredSynonymCatalog(noSlots)).Message,
            StringComparison.Ordinal);

        var noLevels = LoadRoot();
        noLevels["slot_levels"] = new JsonArray();
        Assert.Contains(
            "contains no slot levels",
            Assert.Throws<InvalidOperationException>(
                () => new RecoveredSynonymCatalog(noLevels)).Message,
            StringComparison.Ordinal);

        var missingTable = LoadRoot();
        missingTable.Remove("series");
        Assert.Contains(
            "snapshot is missing series",
            Assert.Throws<InvalidOperationException>(
                () => new RecoveredSynonymCatalog(missingTable)).Message,
            StringComparison.Ordinal);

        var duplicateSynonym = LoadRoot();
        var synonyms = duplicateSynonym["synonyms"]!.AsArray();
        synonyms.Add(synonyms[0]!.DeepClone());
        Assert.Contains(
            "duplicate id 11001",
            Assert.Throws<InvalidOperationException>(
                () => new RecoveredSynonymCatalog(duplicateSynonym)).Message,
            StringComparison.Ordinal);
    }

    [Fact]
    public void PublishedRowsAreCopiesSoCallersCannotMutateTheSnapshot()
    {
        var catalog = new RecoveredSynonymCatalog(LoadRoot());

        var originalSeries = catalog.Series[0]["name"]!.ToString();
        Assert.False(string.IsNullOrWhiteSpace(originalSeries));
        catalog.Synonyms[0]["name"] = "mutated";
        catalog.Series[0]["name"] = "mutated";
        catalog.Synonym(11001).Row["no"] = "999";

        Assert.Equal("か", catalog.Synonyms[0]["name"]!.ToString());
        Assert.Equal(originalSeries, catalog.Series[0]["name"]!.ToString());
        Assert.Equal(1, catalog.Synonym(11001).No);
        Assert.Equal("1", catalog.Synonym(11001).Row["no"]!.ToString());
    }

    private static int Number(JsonObject row, string property) =>
        int.Parse(row[property]!.ToString());

    private static string ServerContentRoot =>
        Path.Combine(FindProjectRoot(), "src", "LostFlag.Server");

    private static JsonObject LoadRoot() =>
        JsonNode.Parse(File.ReadAllText(Path.Combine(
            ServerContentRoot, "Content", RecoveredSynonymCatalog.FileName)))!.AsObject();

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
