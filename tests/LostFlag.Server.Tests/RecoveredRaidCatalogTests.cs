using System.Text.Json.Nodes;
using LostFlag.Server.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.FileProviders;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class RecoveredRaidCatalogTests
{
    [Fact]
    public void LoadsEveryRecoveredRaidTableIncludingTheEmptyAssessmentTable()
    {
        var catalog = new RecoveredRaidCatalog(new TestWebHostEnvironment(ServerContentRoot));

        Assert.Equal(17, catalog.Raids.Count);
        Assert.Equal(120, catalog.LevelZones.Count);
        Assert.Equal(298, catalog.LevelZonePhases.Count);
        Assert.Equal(228, catalog.Units.Count);
        Assert.Equal(228, catalog.UnitGrowthParameters.Count);
        Assert.Equal(1076, catalog.Skills.Count);
        Assert.Equal(585, catalog.BossBerserks.Count);
        Assert.Equal(4113, catalog.DropBoxes.Count);
        Assert.Equal(4113, catalog.EffectiveDropBoxes.Count);
        Assert.Equal(55, catalog.DropSuccessGroups.Count);
        Assert.Equal(23, catalog.PieceElements.Count);
        Assert.Equal(143, catalog.PieceEffects.Count);
        Assert.Equal(681, catalog.PieceCombinations.Count);
        Assert.Equal(122, catalog.PieceFixedGenerators.Count);
        Assert.Equal(1130, catalog.PieceRandomGenerators.Count);
        Assert.Equal(17, catalog.SourceTables.Count);

        // Sixteen rows, not seventeen: raid 1 predates the jackpot feature.
        Assert.Equal(16, catalog.JackpotSettings.Count);
        Assert.Null(catalog.Jackpot(1));
        Assert.NotNull(catalog.Jackpot(2));

        // Ships zero rows and must not be mistaken for a corrupt snapshot.
        Assert.Empty(catalog.KaleidoscopeAssessments);

        Assert.Equal(Enumerable.Range(1, 17).ToArray(), catalog.RaidIds.ToArray());
    }

    [Fact]
    public void ResolvePreservesTheFirstRaidZoneAndPhaseFacts()
    {
        var catalog = new RecoveredRaidCatalog(LoadRoot());
        var challenge = catalog.Resolve(1, 1);

        Assert.Equal(1, challenge.Raid.Id);
        Assert.Equal(16, challenge.Raid.EventGroupId);
        Assert.Equal(19_000_161, challenge.Raid.BattleTicketItemId);
        Assert.Equal(51_401, challenge.Raid.BossCharacterVariationId);
        Assert.Equal("2021-02-07 13:59:59", challenge.Raid.AssessmentEndTime);

        Assert.Equal(101, challenge.Zone.Id);
        Assert.Equal(1, challenge.Zone.LevelZoneId);
        Assert.Equal(1, challenge.Zone.LevelStart);
        Assert.Equal(10, challenge.Zone.LevelEnd);
        Assert.Equal(2, challenge.Zone.InternalLevel);
        Assert.Equal(1, challenge.Zone.MaxPhaseNo);
        Assert.Equal(2290, challenge.Zone.BossStrengthMin);
        Assert.Equal(15_320, challenge.Zone.BossStrengthMax);
        Assert.Equal("2021-01-12 14:00:00", challenge.Zone.PeriodStartTime);
        Assert.Equal(
            new RaidZoneReward(1031, 16, 100, 100),
            challenge.Zone.AllPhaseAchieveReward);

        var phase = Assert.Single(challenge.Phases);
        Assert.Equal(10_101, phase.Id);
        Assert.Equal(1, phase.PhaseNo);
        Assert.Equal(10_101, phase.UnitId);
        Assert.Equal(1, phase.SkillGroupId);
        Assert.Equal(200, phase.RewardUserExp);
        Assert.Equal(200, phase.RewardUnitExp);
        Assert.Equal(30, phase.RewardSkillPoint);
        Assert.Equal(30, phase.RewardEventPoint);
        Assert.Equal(0, phase.RewardOrdinaryCoin);
    }

    [Fact]
    public void ResolveIgnoresPhaseRowsBeyondTheZonesMaxPhaseNo()
    {
        var catalog = new RecoveredRaidCatalog(LoadRoot());

        // Raid 15 zone 1 caps at one phase but still carries leftover phase 2
        // and 3 rows from an earlier balance pass.
        var challenge = catalog.Resolve(15, 1);

        Assert.Equal(1, challenge.Zone.MaxPhaseNo);
        var phase = Assert.Single(challenge.Phases);
        Assert.Equal(1, phase.PhaseNo);
    }

    [Fact]
    public void ResolveAcceptsTheNegativeInternalLevelZones()
    {
        var catalog = new RecoveredRaidCatalog(LoadRoot());

        Assert.Equal(-40, catalog.Resolve(5, 110).Zone.InternalLevel);
    }

    [Fact]
    public void UnitGrowthBerserkAndSkillLookupsReturnTheRecoveredRows()
    {
        var catalog = new RecoveredRaidCatalog(LoadRoot());

        var unit = catalog.Unit(10_101);
        Assert.Equal(5_140_190, unit.UnitId);
        Assert.Equal(3, unit.EnemyType);
        Assert.Equal(1, unit.GrowthGroupId);
        Assert.Equal(1, unit.BerserkGroupId);
        // weak_attribute_3 and _4 are 0 placeholders and are dropped.
        Assert.Equal([4, 7], unit.WeakAttributes.ToArray());

        var growth = catalog.Growth(unit.GrowthGroupId);
        Assert.Equal(1, growth.LevelStart);
        Assert.Equal(999, growth.LevelEnd);
        Assert.Equal(17_500, growth.GrowthMaxHpValue);
        Assert.Equal(28, growth.GrowthAttackValue);
        Assert.Equal(0, growth.GrowthDefenseValue);

        var berserks = catalog.BerserkGroup(unit.BerserkGroupId);
        Assert.Equal(3, berserks.Count);
        Assert.Equal([1, 2, 3], berserks.Select(entry => entry.BerserkLevel).ToArray());
        Assert.Equal([12, 13, 14], berserks.Select(entry => entry.SkillGroupId).ToArray());
        Assert.Equal([90, 30, 30], berserks.Select(entry => entry.TriggerTime).ToArray());

        var skills = catalog.SkillGroup(1);
        Assert.Equal(3, skills.Count);
        Assert.Equal(1, skills[0].SkillLevel);
        Assert.Equal(505_140_101, skills[0].SkillId);
    }

    [Fact]
    public void PickCountFollowsTheSuccessGroupInForceAtEachLevel()
    {
        var catalog = new RecoveredRaidCatalog(LoadRoot());

        // Raid 1 publishes three success rows: level 1, 11 and 41.
        Assert.Equal(2, catalog.PickCount(1, 1, 1));
        Assert.Equal(0, catalog.PickCount(1, 1, 2));
        Assert.Equal(0, catalog.PickCount(1, 1, 3));

        Assert.Equal(2, catalog.PickCount(1, 10, 1));

        Assert.Equal(1, catalog.PickCount(1, 11, 1));
        Assert.Equal(2, catalog.PickCount(1, 11, 2));
        Assert.Equal(0, catalog.PickCount(1, 11, 3));

        Assert.Equal(1, catalog.PickCount(1, 41, 1));
        Assert.Equal(1, catalog.PickCount(1, 41, 2));
        Assert.Equal(2, catalog.PickCount(1, 41, 3));

        // The last row stays in force to the top of the ladder.
        Assert.Equal(2, catalog.PickCount(1, 999, 3));
    }

    [Fact]
    public void RollDropsUsesInjectedWeightedChoicesAndSplitsPiecesFromAssets()
    {
        var catalog = new RecoveredRaidCatalog(LoadRoot());
        var bounds = new List<int>();

        var plan = catalog.RollDrops(1, 1, 1, upperBound =>
        {
            bounds.Add(upperBound);
            return 0;
        });

        // Two picks, and the reduced total weight is 11 (gcd 45,000,000).
        Assert.Equal(2, plan.PickCount);
        Assert.Equal([11, 11], bounds.ToArray());
        Assert.Empty(plan.PieceGeneratorIds);
        Assert.Equal(
            [
                new PlayerAssetMutation(1101, 0, 10_000),
                new PlayerAssetMutation(1101, 0, 10_000)
            ],
            plan.Assets);
    }

    [Fact]
    public void RollDropsReturnsPieceGeneratorIdsForTheKaleidoscopeRewardType()
    {
        var catalog = new RecoveredRaidCatalog(LoadRoot());

        // The fourth candidate of raid 1 level 1 is reward_type 7012.
        var plan = catalog.RollDrops(1, 1, 1, _ => 6);

        Assert.Equal(2, plan.PickCount);
        Assert.Empty(plan.Assets);
        Assert.Equal([101_011, 101_011], plan.PieceGeneratorIds);
        Assert.All(
            plan.PieceGeneratorIds,
            id => Assert.Equal(RecoveredRaidCatalog.PieceRewardType, DropRewardType(catalog, id)));
    }

    [Fact]
    public void RollDropsShortCircuitsWhenThePhaseAwardsNoPicks()
    {
        var catalog = new RecoveredRaidCatalog(LoadRoot());
        var called = false;

        var plan = catalog.RollDrops(1, 1, 2, _ =>
        {
            called = true;
            return 0;
        });

        Assert.Equal(0, plan.PickCount);
        Assert.Empty(plan.Assets);
        Assert.Empty(plan.PieceGeneratorIds);
        Assert.False(called);
    }

    [Fact]
    public void EveryZoneBoundaryAndPhaseProducesSelectableDropWeights()
    {
        var catalog = new RecoveredRaidCatalog(new TestWebHostEnvironment(ServerContentRoot));
        var checkedCombinations = 0;

        foreach (var raidId in catalog.RaidIds)
        foreach (var zone in catalog.LevelZones.Where(row =>
                     row["raid_id"]!.GetValue<string>() == raidId.ToString()))
        {
            foreach (var level in new[]
                     {
                         int.Parse(zone["level_start"]!.GetValue<string>()),
                         int.Parse(zone["level_end"]!.GetValue<string>())
                     })
            for (var phaseNo = 1; phaseNo <= RecoveredRaidCatalog.MaxPhaseNo; phaseNo++)
            {
                var candidates = catalog.DropPreview(raidId, level, phaseNo);
                Assert.NotEmpty(candidates);
                Assert.All(candidates, candidate => Assert.True(candidate.Weight >= 0));

                // The Int32 guard in RecoveredSnapshotReader.TotalWeight is what
                // the gcd reduction exists to satisfy.
                var total = candidates.Sum(candidate => candidate.Weight);
                Assert.InRange(total, 1, int.MaxValue);
                checkedCombinations++;
            }
        }

        Assert.Equal(720, checkedCombinations);
    }

    [Fact]
    public void CreatePieceUsesTheOfficialFixedRowWhenTheTripleHasOne()
    {
        var catalog = new RecoveredRaidCatalog(LoadRoot());

        var piece = catalog.CreatePiece(101_053, _ => 0);

        Assert.True(piece.HasOfficialProfile);
        Assert.Equal(1, piece.RaidId);
        Assert.Equal(105, piece.ElementId);
        Assert.Equal(3, piece.Rarity);
        Assert.Equal(2, piece.Cost);
        Assert.Equal(100_101, piece.EffectId);
        Assert.Equal(360, piece.EffectSize);
        // Native RaidPieceDetailWindow.Init multiplies fixed cost by effect_size.
        Assert.Equal(720, piece.EffectValue);
    }

    [Fact]
    public void CreatePieceFallsBackToTheRarityCostSampleAndLeavesTheEffectEmpty()
    {
        var catalog = new RecoveredRaidCatalog(LoadRoot());

        // Rarity 5 has no fixed row for this triple, but every rarity 5 fixed
        // row costs 1, so the fallback is not really a draw.
        var rarityFive = catalog.CreatePiece(101_015, _ => 0);
        Assert.False(rarityFive.HasOfficialProfile);
        Assert.Equal(101, rarityFive.ElementId);
        Assert.Equal(5, rarityFive.Rarity);
        Assert.Equal(1, rarityFive.Cost);
        Assert.Equal(0, rarityFive.EffectId);
        Assert.Equal(0, rarityFive.EffectSize);
        Assert.Equal(0, rarityFive.EffectValue);

        // Rarity 1 has no fixed rows anywhere, so it falls back to the highest
        // cost the table publishes.
        var rarityOne = catalog.CreatePiece(101_011, _ => 0);
        Assert.False(rarityOne.HasOfficialProfile);
        Assert.Equal(1, rarityOne.Rarity);
        Assert.Equal(3, rarityOne.Cost);
        Assert.Equal(0, rarityOne.EffectId);
    }

    [Fact]
    public void EveryRandomGeneratorProducesAPieceWithAPositiveCost()
    {
        var catalog = new RecoveredRaidCatalog(new TestWebHostEnvironment(ServerContentRoot));
        var official = 0;

        foreach (var row in catalog.PieceRandomGenerators)
        {
            var piece = catalog.CreatePiece(int.Parse(row["id"]!.GetValue<string>()), _ => 0);
            Assert.InRange(piece.Cost, 1, 3);
            Assert.Equal(piece.Cost * piece.EffectSize, piece.EffectValue);
            if (piece.HasOfficialProfile)
            {
                official++;
                Assert.NotEqual(0, piece.EffectId);
            }
            else
            {
                Assert.Equal(0, piece.EffectId);
            }
        }

        // 115 of the 1130 generators resolve to a fully official profile.
        Assert.Equal(115, official);
    }

    [Fact]
    public void EvaluateKaleidoscopeFiresTheHighestSatisfiedCombinationPerElement()
    {
        var catalog = new RecoveredRaidCatalog(LoadRoot());

        // Raid 1 element 101 publishes three rows:
        //   priority 1 — 3 pieces at rarity 1+  → score 3, effect value 1
        //   priority 2 — 5 pieces at rarity 1+  → score 5, effect value 2
        //   priority 3 — 5 pieces at rarity 4+  → score 8, effect value 4
        var low = catalog.EvaluateKaleidoscope(1, Pieces(101, 1, 1, 1));
        var combination = Assert.Single(low.Combinations);
        Assert.Equal(3, low.TotalScore);
        Assert.Equal(1, combination.Priority);
        Assert.Equal(101, combination.ElementId);
        var effect = Assert.Single(combination.Effects);
        Assert.Equal(new RaidKaleidoscopeEffect(200_101, 1), effect);

        var high = catalog.EvaluateKaleidoscope(1, Pieces(101, 4, 4, 4, 4, 4));
        Assert.Equal(8, high.TotalScore);
        Assert.Equal(3, Assert.Single(high.Combinations).Priority);

        // Below every condition: no row fires and nothing is scored.
        var none = catalog.EvaluateKaleidoscope(1, Pieces(101, 1, 1));
        Assert.Equal(0, none.TotalScore);
        Assert.Empty(none.Combinations);

        // Scores from different elements add up.
        var mixed = catalog.EvaluateKaleidoscope(
            1,
            [.. Pieces(101, 1, 1, 1), .. Pieces(102, 1, 1, 1)]);
        Assert.Equal(2, mixed.Combinations.Count);
        Assert.Equal(6, mixed.TotalScore);
    }

    [Theory]
    [InlineData(2, 4, 0, 0)]
    [InlineData(3, 1, 1, 8)]
    [InlineData(4, 4, 1, 8)]
    [InlineData(5, 1, 2, 12)]
    [InlineData(7, 4, 2, 12)]
    [InlineData(8, 3, 2, 12)]
    [InlineData(8, 4, 3, 20)]
    public void RaidSeventeenPurpleCapacityUsesTheHighestSatisfiedRecoveredTier(
        int count, int rarity, int priority, int capacityBonus)
    {
        var catalog = new RecoveredRaidCatalog(LoadRoot());
        var assessment = catalog.EvaluateKaleidoscope(17,
            Enumerable.Repeat(new RaidPieceSlot(105, rarity), count));
        if (priority == 0)
        {
            Assert.Empty(assessment.Combinations);
            return;
        }
        var combination = Assert.Single(assessment.Combinations);
        Assert.Equal(priority, combination.Priority);
        var effect = Assert.Single(combination.Effects);
        Assert.Equal(capacityBonus, effect.EffectValue);
        Assert.Equal("11", catalog.PieceEffects.Single(row => row["id"]!.GetValue<string>() ==
            effect.EffectId.ToString())["effect_type"]!.GetValue<string>());
    }

    [Fact]
    public void LookupsRejectUnknownRaidsLevelsAndPhases()
    {
        var catalog = new RecoveredRaidCatalog(LoadRoot());

        Assert.Contains(
            "no raid 18",
            Assert.Throws<InvalidOperationException>(() => catalog.Resolve(18, 1)).Message,
            StringComparison.Ordinal);
        Assert.Contains(
            "no level zone covering level 1000",
            Assert.Throws<InvalidOperationException>(() => catalog.Resolve(1, 1000)).Message,
            StringComparison.Ordinal);
        Assert.Contains(
            "outside the supported range",
            Assert.Throws<InvalidOperationException>(() => catalog.PickCount(1, 1, 0)).Message,
            StringComparison.Ordinal);
        Assert.Contains(
            "outside the supported range",
            Assert.Throws<InvalidOperationException>(() => catalog.RollDrops(1, 1, 4)).Message,
            StringComparison.Ordinal);
        Assert.Contains(
            "no piece random generator 999999",
            Assert.Throws<InvalidOperationException>(() => catalog.CreatePiece(999_999)).Message,
            StringComparison.Ordinal);
        Assert.Contains(
            "no raid 18",
            Assert.Throws<InvalidOperationException>(
                () => catalog.EvaluateKaleidoscope(18, Pieces(101, 1))).Message,
            StringComparison.Ordinal);
        Assert.Contains(
            "no unit 999999",
            Assert.Throws<InvalidOperationException>(() => catalog.Unit(999_999)).Message,
            StringComparison.Ordinal);
    }

    [Fact]
    public void ConstructionRejectsBrokenReferencesAndGaps()
    {
        var missingUnit = LoadRoot();
        missingUnit["level_zone_phases"]!.AsArray()[0]!.AsObject()["raid_unit_id"] = "999999";
        Assert.Contains(
            "unknown unit 999999",
            Assert.Throws<InvalidOperationException>(
                () => new RecoveredRaidCatalog(missingUnit)).Message,
            StringComparison.Ordinal);

        var noncontiguous = LoadRoot();
        noncontiguous["level_zones"]!.AsArray()[1]!.AsObject()["level_start"] = "12";
        Assert.Contains(
            "not contiguous",
            Assert.Throws<InvalidOperationException>(
                () => new RecoveredRaidCatalog(noncontiguous)).Message,
            StringComparison.Ordinal);

        var missingPhase = LoadRoot();
        missingPhase["level_zones"]!.AsArray()[0]!.AsObject()["max_phase_no"] = "2";
        Assert.Contains(
            "missing phase 2",
            Assert.Throws<InvalidOperationException>(
                () => new RecoveredRaidCatalog(missingPhase)).Message,
            StringComparison.Ordinal);

        var missingGenerator = LoadRoot();
        var pieceDrop = missingGenerator["effective_drop_boxes"]!.AsArray()
            .First(row => row!["reward_type"]!.GetValue<string>() == "7012")!.AsObject();
        pieceDrop["reward_id"] = "999999";
        Assert.Contains(
            "unknown piece generator 999999",
            Assert.Throws<InvalidOperationException>(
                () => new RecoveredRaidCatalog(missingGenerator)).Message,
            StringComparison.Ordinal);

        var missingEffect = LoadRoot();
        missingEffect["piece_combinations"]!.AsArray()[0]!.AsObject()["raid_piece_effect_id_1"] = "999999";
        Assert.Contains(
            "unknown effect 999999",
            Assert.Throws<InvalidOperationException>(
                () => new RecoveredRaidCatalog(missingEffect)).Message,
            StringComparison.Ordinal);

        var duplicateGrowth = LoadRoot();
        duplicateGrowth["unit_growth_parameters"]!.AsArray()[1]!
            .AsObject()["raid_unit_growth_group_id"] = "1";
        Assert.Contains(
            "growth group 1 contains more than one row",
            Assert.Throws<InvalidOperationException>(
                () => new RecoveredRaidCatalog(duplicateGrowth)).Message,
            StringComparison.Ordinal);

        var zeroMultiplier = LoadRoot();
        zeroMultiplier["effective_drop_boxes"]!.AsArray()[0]!
            .AsObject()["phase_1_weight_additional_value"] = "0";
        Assert.Contains(
            "non-positive phase 1 weight multiplier",
            Assert.Throws<InvalidOperationException>(
                () => new RecoveredRaidCatalog(zeroMultiplier)).Message,
            StringComparison.Ordinal);
    }

    [Fact]
    public void PublishedRowsAreCopiesAndCannotMutateTheCatalog()
    {
        var catalog = new RecoveredRaidCatalog(LoadRoot());

        catalog.Raids[0]["raid_event_group_id"] = "999";
        catalog.LevelZones[0]["level_end"] = "999";
        catalog.Resolve(1, 1).Zone.Row["level_end"] = "999";

        Assert.Equal(16, catalog.Raid(1).EventGroupId);
        Assert.Equal(10, catalog.Resolve(1, 1).Zone.LevelEnd);
    }

    private static IReadOnlyList<RaidPieceSlot> Pieces(int elementId, params int[] rarities) =>
        [.. rarities.Select(rarity => new RaidPieceSlot(elementId, rarity))];

    private static int DropRewardType(RecoveredRaidCatalog catalog, int generatorId) =>
        catalog.EffectiveDropBoxes
            .Where(row => row["reward_id"]!.GetValue<string>() == generatorId.ToString())
            .Select(row => int.Parse(row["reward_type"]!.GetValue<string>()))
            .First();

    private static string ServerContentRoot =>
        Path.Combine(FindProjectRoot(), "src", "LostFlag.Server");

    private static JsonObject LoadRoot() =>
        JsonNode.Parse(File.ReadAllText(Path.Combine(
            ServerContentRoot,
            "Content",
            RecoveredRaidCatalog.FileName)))!.AsObject();

    private static string FindProjectRoot()
    {
        foreach (var startingDirectory in new[]
                 {
                     Environment.GetEnvironmentVariable("LOSTFLAG_TEST_REPOSITORY_PATH"),
                     AppContext.BaseDirectory,
                     Directory.GetCurrentDirectory()
                 })
        {
            if (string.IsNullOrWhiteSpace(startingDirectory)) continue;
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

        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();

        public string ContentRootPath { get; set; } = contentRootPath;

        public string EnvironmentName { get; set; } = "Testing";

        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();

        public string WebRootPath { get; set; } = contentRootPath;
    }
}
