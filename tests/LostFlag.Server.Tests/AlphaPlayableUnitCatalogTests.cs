using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class AlphaPlayableUnitCatalogTests
{
    [Fact]
    public void LoadFromContentRootLoadsTheExpectedStaticUnitAndPersonCounts()
    {
        var catalog = AlphaPlayableUnitCatalog.LoadFromContentRoot(ServerContentRoot);

        Assert.Equal(AlphaPlayableUnitCatalog.ExpectedPlayableUnitCount, catalog.Units.Count);
        Assert.Equal(AlphaPlayableUnitCatalog.ExpectedCharacterVariationCount,
            catalog.Units.Select(unit => unit.CharacterVariationId).Distinct().Count());
        Assert.Equal(AlphaPlayableUnitCatalog.ExpectedCharacterPersonCount, catalog.Persons.Count);
        Assert.Equal("lf-p9e-zh-Hans-v1", catalog.SourceRevision.Translations);
        Assert.True(catalog.TryGetUnit(101, out var unit101));
        Assert.True(catalog.TryGetUnit(201, out var unit201));
        Assert.Equal("阿库塔", unit101!.ApprovedChineseName);
        Assert.Equal("未凪", unit201!.ApprovedChineseName);
    }

    [Fact]
    public void CanonicalCatalogMarksOnlyTheSeventeenUnevidencedRecordsAsLocalAndClosesResources()
    {
        var catalog = AlphaPlayableUnitCatalog.LoadFromContentRoot(ServerContentRoot);
        var localOnly = catalog.Units
            .Where(unit => !unit.HistoricalGachaPrizeEvidence)
            .ToArray();
        var historical = catalog.Units
            .Where(unit => unit.HistoricalGachaPrizeEvidence)
            .ToArray();

        Assert.Equal(AlphaPlayableUnitCatalog.ExpectedLocalAlphaEligibilityCount, localOnly.Length);
        Assert.Equal(
            AlphaPlayableUnitCatalog.ExpectedPlayableUnitCount -
            AlphaPlayableUnitCatalog.ExpectedLocalAlphaEligibilityCount,
            historical.Length);
        Assert.Equal(2102, AlphaPlayableUnitCatalog.HistoricalGachaPrizeAnyType);
        Assert.All(
            catalog.Units,
            unit => Assert.Equal(unit.CharacterVariationId, unit.HistoricalGachaPrizeAnyId));
        Assert.All(historical, unit => Assert.True(unit.HistoricalGachaPrizeId > 0));
        Assert.All(
            localOnly,
            unit =>
            {
                Assert.Equal("local_alpha_eligibility_not_official", unit.Eligibility);
                Assert.Null(unit.HistoricalGachaPrizeId);
            });
        Assert.Equal(3005122, catalog.Units.Single(unit => unit.UnitId == 108).HistoricalGachaPrizeId);
        Assert.Equal(30278001, catalog.Units.Single(unit => unit.UnitId == 116).HistoricalGachaPrizeId);
        Assert.Equal(30522001, catalog.Units.Single(unit => unit.UnitId == 122).HistoricalGachaPrizeId);
        Assert.All(
            catalog.Units,
            unit =>
            {
                Assert.True(unit.ResourceClosure.UnitModelMaterialPresent);
                Assert.True(unit.ResourceClosure.CharacterTexturePresent);
                Assert.True(unit.ResourceClosure.SoundVoicePresent);
                Assert.True(unit.ResourceClosure.AllRequiredResourcesPresent);
            });
    }

    [Fact]
    public void EquipmentSlotPolicyCoversEveryPlayableUnitAtEachRecoveredRank()
    {
        var catalog = AlphaPlayableUnitCatalog.LoadFromContentRoot(ServerContentRoot);

        foreach (var unit in catalog.Units)
        {
            var extra = unit.UnitId is 122 or 8906 or 8907 ? 2 : 0;
            Assert.True(UnitRankEquipmentSlotPolicy.TryGetAllowedSlotCount(
                catalog,
                unit.UnitId,
                1,
                out var rankOneSlots));
            Assert.Equal(1 + extra, rankOneSlots);
            Assert.True(UnitRankEquipmentSlotPolicy.TryGetAllowedSlotCount(
                catalog,
                unit.UnitId,
                3,
                out var rankThreeSlots));
            Assert.Equal(1 + extra, rankThreeSlots);
            Assert.True(UnitRankEquipmentSlotPolicy.TryGetAllowedSlotCount(
                catalog,
                unit.UnitId,
                4,
                out var rankFourSlots));
            Assert.Equal(2 + extra, rankFourSlots);
            Assert.True(UnitRankEquipmentSlotPolicy.TryGetAllowedSlotCount(
                catalog,
                unit.UnitId,
                5,
                out var rankFiveSlots));
            Assert.Equal(2 + extra, rankFiveSlots);
        }

        Assert.False(UnitRankEquipmentSlotPolicy.TryGetAllowedSlotCount(
            catalog,
            999_999,
            1,
            out _));
        Assert.False(UnitRankEquipmentSlotPolicy.TryGetAllowedSlotCount(
            catalog,
            101,
            6,
            out _));
    }

    [Fact]
    public void LoadRejectsHistoricalEvidenceWithoutAPositivePrizeId()
    {
        var root = LoadCanonicalJson();
        FindUnit(root, 108)["historical_gacha_prize_id"] = null;

        using var fixture = new CatalogFixture(root);

        var exception = Assert.Throws<InvalidOperationException>(
            () => AlphaPlayableUnitCatalog.Load(fixture.Path));

        Assert.Contains("historical gacha prize evidence", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void LoadRejectsLocalEligibilityWithAPrizeId()
    {
        var root = LoadCanonicalJson();
        FindUnit(root, 101)["historical_gacha_prize_id"] = 1;

        using var fixture = new CatalogFixture(root);

        var exception = Assert.Throws<InvalidOperationException>(
            () => AlphaPlayableUnitCatalog.Load(fixture.Path));

        Assert.Contains("local gacha prize evidence", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void LoadRejectsAnUnapprovedSourceRevision()
    {
        var root = LoadCanonicalJson();
        root["source_revision"]!["units"] = "units_invalid";

        using var fixture = new CatalogFixture(root);

        var exception = Assert.Throws<InvalidOperationException>(
            () => AlphaPlayableUnitCatalog.Load(fixture.Path));

        Assert.Contains("source revision", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void LoadRejectsAnIncompleteResourceClosure()
    {
        var root = LoadCanonicalJson();
        root["units"]![0]!["resource_closure"]!["all_required_resources_present"] = false;

        using var fixture = new CatalogFixture(root);

        var exception = Assert.Throws<InvalidOperationException>(
            () => AlphaPlayableUnitCatalog.Load(fixture.Path));

        Assert.Contains("resource closure", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void LoadKeepsAPlayableUnitWhenOnlyItsVoiceResourcesAreMissing()
    {
        var root = LoadCanonicalJson();
        var unit = FindUnit(root, 801);
        root["counts"]!["missing_required_resources"] = 1;
        unit["resource_paths"]!["sound_voice"] = new JsonArray();
        unit["resource_closure"]!["sound_voice_present"] = false;
        unit["resource_closure"]!["all_required_resources_present"] = false;

        using var fixture = new CatalogFixture(root);

        var catalog = AlphaPlayableUnitCatalog.Load(fixture.Path);

        Assert.True(catalog.TryGetUnit(801, out var playableUnit));
        Assert.NotNull(playableUnit);
        Assert.Empty(playableUnit.ResourcePaths.SoundVoice);
        Assert.False(playableUnit.ResourceClosure.SoundVoicePresent);
        Assert.False(playableUnit.ResourceClosure.AllRequiredResourcesPresent);
        Assert.True(playableUnit.ResourceClosure.CorePlayableResourcesPresent);
    }

    private static string ServerContentRoot => Path.Combine(FindProjectRoot(), "src", "LostFlag.Server");

    private static JsonObject LoadCanonicalJson() =>
        JsonNode.Parse(File.ReadAllText(
            Path.Combine(ServerContentRoot, "Content", AlphaPlayableUnitCatalog.FileName)))!.AsObject();

    private static JsonObject FindUnit(JsonObject root, int unitId) =>
        root["units"]!.AsArray()
            .Select(node => node!.AsObject())
            .Single(unit => unit["unit_id"]!.GetValue<int>() == unitId);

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
                "lost-flag-alpha-playable-unit-catalog-tests",
                Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            Path = System.IO.Path.Combine(root, AlphaPlayableUnitCatalog.FileName);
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
