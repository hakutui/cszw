using System.Text.Json.Nodes;
using LostFlag.Server.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.FileProviders;
using Xunit;

namespace LostFlag.Server.Tests;

/// <summary>
/// Every expectation in this file was measured against the shipped snapshot
/// before it was written. Where the total war data differs from the raid data
/// the difference is called out in a comment, because four of the raid
/// assertions would throw if they were copied over: thirteen skill groups
/// publish no rows, one hundred and eighty level zones carry the boss_id 0
/// sentinel, enemy_skills repeats skill_level within a group, and summon decks
/// have no slot 5 column at all.
/// </summary>
public sealed class RecoveredTotalWarCatalogTests
{
    [Fact]
    public void PublicationUsesRecoveredAssessmentOrderAndPreservesConfiguredRaidAcrossMonthBoundaries()
    {
        var root = LoadRoot();
        var catalog = new RecoveredTotalWarCatalog(root);
        Assert.Equal(new[] { 1, 2, 3, 4, 5 }, catalog.ChronologicalTotalWarIds);
        var options = SpecializedGameplayMissionCatalogTests.Options();
        var start = options.StartsAtUtc;
        for (var month = 0; month < 5; month++)
        {
            Assert.Equal(month + 1, Configuration.SpecializedGameplayPublicationResolver.CurrentTotalWarId(
                options, start.AddMonths(month), catalog.ChronologicalTotalWarIds));
            Assert.Equal(17, Configuration.SpecializedGameplayPublicationResolver.CurrentRaidId(
                options, start.AddMonths(month), Enumerable.Range(1, 17).ToArray()));
        }
        Assert.Equal(1, Configuration.SpecializedGameplayPublicationResolver.CurrentTotalWarId(
            options, start.AddMonths(1).AddTicks(-1), catalog.ChronologicalTotalWarIds));
        root["totalwars"]!.AsArray().OfType<JsonObject>().Single(r => r["id"]!.GetValue<string>() == "1")
            ["assessment_end_time"] = "2026-07-07 13:59:59";
        var reordered = new RecoveredTotalWarCatalog(root);
        Assert.Equal(new[] { 2, 3, 4, 5, 1 }, reordered.ChronologicalTotalWarIds);
        Assert.Equal(2, Configuration.SpecializedGameplayPublicationResolver.CurrentTotalWarId(
            options, start, reordered.ChronologicalTotalWarIds));

        var tasks = SpecializedGameplayMissionCatalog.Load();
        foreach (var id in catalog.TotalWarIds)
        {
            var periodTasks = tasks.Missions.Where(m => SpecializedGameplayMissionCatalog.IsForTotalWar(m, catalog.TotalWar(id))).ToArray();
            Assert.Equal(new[] { 79, 78, 81, 78, 75 }[id - 1], periodTasks.Length);
            Assert.All(periodTasks, m => Assert.Equal(new[] { id }, catalog.TotalWarIds.Where(other =>
                SpecializedGameplayMissionCatalog.IsForTotalWar(m, catalog.TotalWar(other)))));
            Assert.All(periodTasks, m => Assert.True(SpecializedGameplayMissionCatalog.IsAvailable(m, options,
                m.EventTotalWarId > 0 ? SpecializedGameplayMissionCatalog.AvailableFrom(m, options).AddTicks(1)
                    : options.EndsAtUtc.AddTicks(-1)) || m.ResetType == 1));
        }
        Assert.False(SpecializedGameplayMissionCatalog.IsForTotalWar(tasks.Missions.Single(m => m.MissionId == 808210116), catalog.TotalWar(1)));
    }

    [Fact]
    public void LoadsEveryRecoveredTableAndPassesValidation()
    {
        // Construction runs the whole Validate() pass over 8269 drop elements,
        // 350 level zones and 350 piece generators, so reaching the asserts at
        // all is the headline result of this fixture.
        var catalog = new RecoveredTotalWarCatalog(LoadRoot());

        Assert.Equal(5, catalog.TotalWars.Count);
        Assert.Equal(51, catalog.Stages.Count);
        Assert.Equal(15, catalog.EventPhases.Count);
        Assert.Equal(35, catalog.Enemies.Count);
        Assert.Equal(350, catalog.EnemyLevelZones.Count);
        Assert.Equal(350, catalog.EnemyGrowthParams.Count);
        Assert.Equal(3522, catalog.EnemySkills.Count);
        Assert.Equal(170, catalog.Bosses.Count);
        Assert.Equal(170, catalog.BossGrowthConditions.Count);
        Assert.Equal(17, catalog.SummonDecks.Count);
        Assert.Equal(150, catalog.DropBoxes.Count);
        Assert.Equal(8269, catalog.DropElements.Count);
        Assert.Equal(5, catalog.JackpotSettings.Count);
        Assert.Equal(17, catalog.PieceElements.Count);
        Assert.Equal(62, catalog.PieceEffects.Count);
        Assert.Equal(210, catalog.PieceCombinations.Count);
        Assert.Equal(22, catalog.PieceFixedGenerators.Count);
        Assert.Equal(350, catalog.PieceRandomGenerators.Count);
        Assert.Equal(18, catalog.SourceTables.Count);

        Assert.Equal([1, 2, 3, 4, 5], catalog.TotalWarIds);

        // Unlike the raid snapshot, which is missing raid 1's jackpot row,
        // every total war publishes one.
        foreach (var totalWarId in catalog.TotalWarIds)
        {
            Assert.NotNull(catalog.Jackpot(totalWarId));
        }

        var totalWar = catalog.TotalWar(1);
        Assert.Equal(70, totalWar.EventGroupId);
        Assert.Equal(7, totalWar.LimitSkillStageId);
        Assert.Equal(10001, totalWar.LimitSkillMessageGroupId);
        Assert.Equal("2024-07-07 13:59:59", totalWar.AssessmentEndTime);

        Assert.True(catalog.TryGetTotalWar(5, out var last));
        Assert.Equal(82, last.EventGroupId);
        Assert.False(catalog.TryGetTotalWar(6, out _));
    }

    [Fact]
    public void RecoversStageOwnershipFromEventPhasesBecauseStagesHaveNoOwningColumn()
    {
        var catalog = new RecoveredTotalWarCatalog(LoadRoot());

        Assert.Equal(new TotalWarStageOwner(1, 1, 1), catalog.OwnerOf(1));
        Assert.Equal(new TotalWarStageOwner(1, 1, 2), catalog.OwnerOf(2));
        Assert.Equal(new TotalWarStageOwner(1, 3, 5), catalog.OwnerOf(11));
        Assert.Equal(new TotalWarStageOwner(2, 1, 1), catalog.OwnerOf(12));

        Assert.Equal([1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11], catalog.StageIds(1));
        Assert.Equal([12, 13, 14, 15, 16, 17, 18, 19, 20, 21], catalog.StageIds(2));
        Assert.Equal(10, catalog.StageIds(3).Count);
        Assert.Equal(10, catalog.StageIds(4).Count);
        Assert.Equal(10, catalog.StageIds(5).Count);

        // All 51 stages are claimed, so no stage is unreachable.
        foreach (var row in catalog.Stages)
        {
            var stageId = Number(row, "id");
            var owner = catalog.OwnerOf(stageId);
            Assert.Contains(stageId, catalog.StageIds(owner.TotalWarId));
        }

        foreach (var totalWarId in catalog.TotalWarIds)
        {
            var phases = catalog.Phases(totalWarId);
            Assert.Equal(3, phases.Count);
            Assert.Equal([1, 2, 3], phases.Select(phase => phase.EventPhase));
            Assert.All(phases, phase => Assert.All(phase.StageIds, stageId =>
                Assert.Equal(totalWarId, catalog.OwnerOf(stageId).TotalWarId)));
        }

        var first = catalog.Phases(1)[0];
        Assert.Equal(70101, first.Id);
        Assert.Equal([1, 2], first.StageIds);
        Assert.Equal(0, first.ScoreCommitCost);
    }

    [Fact]
    public void ResolvesTheWholeStageChainAtLevelOne()
    {
        var catalog = new RecoveredTotalWarCatalog(LoadRoot());

        var challenge = catalog.Resolve(1, 1);

        Assert.Equal(1, challenge.TotalWar.Id);
        Assert.Equal(new TotalWarStageOwner(1, 1, 1), challenge.Owner);
        Assert.Equal(1, challenge.Level);

        Assert.Equal(1, challenge.Stage.Id);
        Assert.Equal(101, challenge.Stage.BossEnemyId);
        Assert.Equal(1, challenge.Stage.BossGrowthConditionGroupId);
        Assert.Equal(10000, challenge.Stage.RewardDropBoxGroupId);
        Assert.Equal(1, challenge.Stage.RewardDropNum);
        Assert.Equal(126, challenge.Stage.RewardUserExp);
        Assert.Equal(126, challenge.Stage.RewardUnitExp);
        Assert.Equal(90, challenge.Stage.TimeLimit);
        Assert.Equal(830000, challenge.Stage.FieldBackgroundId);
        Assert.Equal(4, challenge.Stage.BossPlacementPattern);
        Assert.Equal(6, challenge.Stage.CameraPattern);
        Assert.Equal(0, challenge.Stage.ProloguePerformanceGroupId);

        Assert.Equal(101, challenge.Enemy.Id);
        Assert.Equal(5160192L, challenge.Enemy.UnitId);
        Assert.Equal(3, challenge.Enemy.EnemyType);
        Assert.Equal(101, challenge.Enemy.LevelZoneGroupId);
        Assert.Equal([5, 6], challenge.Enemy.WeakAttributes);

        Assert.Equal(10101, challenge.Zone.Id);
        Assert.Equal(1, challenge.Zone.LevelStart);
        Assert.Equal(49, challenge.Zone.LevelEnd);
        Assert.Equal(0, challenge.Zone.InternalLevel);
        Assert.Equal(10101, challenge.Zone.SkillGroupId);
        Assert.Equal(10101, challenge.Zone.GrowthParameterId);
        Assert.Equal(10101, challenge.Zone.BossId);
        Assert.Equal(2290L, challenge.Zone.StrengthMin);
        Assert.Equal(19378L, challenge.Zone.StrengthMax);
        Assert.Equal(4000, challenge.Zone.AttackCoolTime);
        Assert.Equal(1000, challenge.Zone.AttackMotionSpeed);

        Assert.Equal(10101, challenge.Growth.Id);
        Assert.Equal(0L, challenge.Growth.GrowthMaxHpValue);
        Assert.Equal(1L, challenge.Growth.GrowthMaxHpRate);
        Assert.Equal(100L, challenge.Growth.GrowthAttackValue);
        Assert.Equal(5L, challenge.Growth.GrowthAttackRate);
        Assert.Equal(1470000L, challenge.Growth.GrowthEffectDamageHp);

        // enemy_skills repeats skill_level 1 across every row, so the catalog
        // orders skills by id. The raid catalog orders by skill_level.
        Assert.Equal(
            [1010101, 1010102, 1010103, 1010104, 1010105],
            challenge.Skills.Select(skill => skill.Id));
        Assert.Equal(1005160101L, challenge.Skills[0].SkillId);
        Assert.Equal(1, challenge.Skills[0].SkillLevel);
        Assert.Equal(0, challenge.Skills[0].SkillStepMax);
        Assert.Equal(3, challenge.Skills[4].SkillStepMax);

        Assert.NotNull(challenge.Boss);
        Assert.Equal(10101, challenge.Boss!.Id);
        Assert.Equal(0, challenge.Boss.KillerSkillLevelCondition);
        Assert.Equal(0, challenge.Boss.KillerSkillLevelGauge);
        Assert.Equal(4, challenge.Boss.KillerSkillElapsedTimeGauge);
        Assert.Equal([2, 3, 2, 3, 3], challenge.Boss.KillerSkillStepPatterns);

        Assert.Equal(101, challenge.BossGrowthCondition.Id);
        Assert.Equal(1, challenge.BossGrowthCondition.LevelMin);
        Assert.Equal(30000L, challenge.BossGrowthCondition.ConditionValue);

        // summon_decks has no enemy_id_5 column; slot 2 is the only populated
        // one on this deck.
        Assert.Equal([102], challenge.SummonDeck);
    }

    [Fact]
    public void ResolvesEverySegmentBoundaryAndRefusesLevelsOutsideThem()
    {
        var catalog = new RecoveredTotalWarCatalog(LoadRoot());

        (int Start, int End)[] segments =
        [
            (1, 49), (50, 99), (100, 199), (200, 299), (300, 399),
            (400, 499), (500, 599), (600, 799), (800, 999), (1000, 10000),
        ];

        foreach (var (start, end) in segments)
        {
            foreach (var level in new[] { start, end })
            {
                var challenge = catalog.Resolve(1, level);
                Assert.Equal(start, challenge.Zone.LevelStart);
                Assert.Equal(end, challenge.Zone.LevelEnd);
                Assert.Equal(level, challenge.Level);
            }
        }

        Assert.Contains(
            "has no level zone covering level 0",
            Assert.Throws<InvalidOperationException>(() => catalog.Resolve(1, 0)).Message,
            StringComparison.Ordinal);
        Assert.Contains(
            "has no level zone covering level 10001",
            Assert.Throws<InvalidOperationException>(() => catalog.Resolve(1, 10001)).Message,
            StringComparison.Ordinal);
    }

    [Fact]
    public void BossGrowthConditionsStayInForceUntilTheNextLevelMin()
    {
        // boss_growth_conditions has no level_end column, so a row opens at its
        // level_min and holds until the next row opens.
        var catalog = new RecoveredTotalWarCatalog(LoadRoot());

        Assert.Equal(30000L, catalog.BossGrowthCondition(1, 1).ConditionValue);
        Assert.Equal(30000L, catalog.BossGrowthCondition(1, 49).ConditionValue);
        Assert.Equal(100000L, catalog.BossGrowthCondition(1, 50).ConditionValue);
        Assert.Equal(200000L, catalog.BossGrowthCondition(1, 100).ConditionValue);
        Assert.Equal(180000L, catalog.BossGrowthCondition(1, 599).ConditionValue);
        Assert.Equal(160000L, catalog.BossGrowthCondition(1, 999).ConditionValue);
        Assert.Equal(300000L, catalog.BossGrowthCondition(1, 1000).ConditionValue);
        Assert.Equal(300000L, catalog.BossGrowthCondition(1, 10000).ConditionValue);
        Assert.Equal(110, catalog.BossGrowthCondition(1, 10000).Id);

        Assert.Contains(
            "has no boss growth condition group 999999",
            Assert.Throws<InvalidOperationException>(
                () => catalog.BossGrowthCondition(999999, 1)).Message,
            StringComparison.Ordinal);
    }

    [Fact]
    public void SkillGroupsThatPublishNoRowsReturnEmptyInsteadOfThrowing()
    {
        // Thirteen skill_group_id values are referenced by level zones but have
        // zero enemy_skills rows. The raid snapshot has none, so copying its
        // "every group has rows" assertion would break construction here.
        var catalog = new RecoveredTotalWarCatalog(LoadRoot());

        int[] emptyGroups =
        [
            20201, 30201, 40201, 50201, 70201, 80201, 90201,
            90301, 110201, 120201, 140201, 150201, 170201,
        ];

        foreach (var groupId in emptyGroups)
        {
            Assert.Empty(catalog.SkillGroup(groupId));
        }

        Assert.Equal(5, catalog.SkillGroup(10101).Count);

        Assert.Contains(
            "has no skill group 999999",
            Assert.Throws<InvalidOperationException>(() => catalog.SkillGroup(999999)).Message,
            StringComparison.Ordinal);
    }

    [Fact]
    public void ToleratesTheBossIdZeroSentinelOnEscortLevelZones()
    {
        // 180 of the 350 level zones carry boss_id 0. They all belong to the 18
        // escort enemies, which no stage names as its boss, so a resolved
        // challenge always has a boss even though the column is optional.
        var catalog = new RecoveredTotalWarCatalog(LoadRoot());

        var sentinels = catalog.EnemyLevelZones
            .Where(row => Number(row, "boss_id") == 0)
            .ToArray();
        Assert.Equal(180, sentinels.Length);

        var escortGroups = sentinels
            .Select(row => Number(row, "level_zone_group_id"))
            .Distinct()
            .ToHashSet();
        Assert.Equal(18, escortGroups.Count);

        var bossEnemies = catalog.Stages
            .Select(row => Number(row, "boss_enemy_id"))
            .ToHashSet();
        Assert.Empty(escortGroups.Intersect(bossEnemies));

        foreach (var row in catalog.Stages)
        {
            var challenge = catalog.Resolve(Number(row, "id"), 1);
            Assert.NotNull(challenge.Boss);
        }

        // Escort enemies are reachable through a summon deck, and they are the
        // enemies with no deck of their own.
        Assert.True(catalog.TryGetSummonDeck(101, out var deck));
        Assert.Equal([102], deck);
        Assert.False(catalog.TryGetSummonDeck(102, out var missing));
        Assert.Empty(missing);
        Assert.Equal(1, catalog.Enemy(102).EnemyType);
    }

    [Fact]
    public void EveryStageAwardsExactlyOneDropRoll()
    {
        var catalog = new RecoveredTotalWarCatalog(LoadRoot());

        foreach (var row in catalog.Stages)
        {
            Assert.Equal(1, catalog.PickCount(Number(row, "id")));
        }

        Assert.Contains(
            "has no stage 999",
            Assert.Throws<InvalidOperationException>(() => catalog.PickCount(999)).Message,
            StringComparison.Ordinal);
    }

    [Fact]
    public void RollsThePieceOnlyPoolsOfStageOne()
    {
        var catalog = new RecoveredTotalWarCatalog(LoadRoot());

        var normalPreview = catalog.DropPreview(1, 1, 0);
        Assert.Equal(56, normalPreview.Count);
        Assert.Equal(2900L, normalPreview.Sum(candidate => candidate.Weight));
        Assert.Equal(10000001, normalPreview[0].Id);
        Assert.Equal(11012, normalPreview[0].ElementType);
        Assert.Equal(101011L, normalPreview[0].ElementId);
        Assert.Equal(200L, normalPreview[0].Weight);
        Assert.All(normalPreview, candidate => Assert.Equal(0, candidate.DropType));

        var first = catalog.RollDrops(1, 1, 0, _ => 0);
        Assert.Equal(1, first.PickCount);
        Assert.Equal(0, first.DropType);
        Assert.Empty(first.Assets);
        Assert.Equal([101011], first.PieceGeneratorIds);

        var last = catalog.RollDrops(1, 1, 0, bound => bound - 1);
        Assert.Empty(last.Assets);
        Assert.Equal([103044], last.PieceGeneratorIds);

        // drop_type 1 is a second, independent pool on the same element group —
        // the raid snapshot splits by phase instead.
        var specialPreview = catalog.DropPreview(1, 1, 1);
        Assert.Equal(6, specialPreview.Count);
        Assert.Equal(18L, specialPreview.Sum(candidate => candidate.Weight));
        Assert.All(specialPreview, candidate => Assert.Equal(1, candidate.DropType));

        var special = catalog.RollDrops(1, 1, 1, _ => 0);
        Assert.Equal(1, special.DropType);
        Assert.Empty(special.Assets);
        Assert.Equal([101053], special.PieceGeneratorIds);

        Assert.Empty(normalPreview.Select(candidate => candidate.Id)
            .Intersect(specialPreview.Select(candidate => candidate.Id)));
    }

    [Fact]
    public void RollsAssetRewardsWhenTheElementTypeIsNotAPiece()
    {
        // Stage 12's element groups mix piece rows with element_type 2202 and
        // 2201 rows, which come back as asset mutations rather than generator
        // ids.
        var catalog = new RecoveredTotalWarCatalog(LoadRoot());

        var preview = catalog.DropPreview(12, 1, 0);
        Assert.Equal(58, preview.Count);
        Assert.Equal(14349L, preview.Sum(candidate => candidate.Weight));

        var piece = catalog.RollDrops(12, 1, 0, _ => 0);
        Assert.Empty(piece.Assets);
        Assert.Equal([201011], piece.PieceGeneratorIds);

        var asset = catalog.RollDrops(12, 1, 0, _ => 14194);
        Assert.Empty(asset.PieceGeneratorIds);
        Assert.Equal(new PlayerAssetMutation(2202, 13000001L, 1L), Assert.Single(asset.Assets));

        var tail = catalog.RollDrops(12, 1, 0, bound => bound - 1);
        Assert.Equal(new PlayerAssetMutation(2202, 13000002L, 1L), Assert.Single(tail.Assets));

        var higher = catalog.RollDrops(12, 300, 0, _ => 6867);
        Assert.Equal(new PlayerAssetMutation(2201, 2014004L, 1L), Assert.Single(higher.Assets));
    }

    [Fact]
    public void EverySegmentOfEveryStageCanBeRolledFromEitherPool()
    {
        var catalog = new RecoveredTotalWarCatalog(LoadRoot());

        var boxesByGroup = catalog.DropBoxes
            .GroupBy(row => Number(row, "drop_box_group_id"))
            .ToDictionary(
                group => group.Key,
                group => group
                    .Select(row => (Start: Number(row, "level_start"), End: Number(row, "level_end")))
                    .OrderBy(segment => segment.Start)
                    .ToArray());

        var maximum = 0L;
        var rolls = 0;

        foreach (var stageRow in catalog.Stages)
        {
            var stageId = Number(stageRow, "id");
            foreach (var (start, end) in boxesByGroup[Number(stageRow, "reward_drop_box_group_id")])
            {
                foreach (var level in new[] { start, (start + end) / 2, end })
                {
                    foreach (var dropType in new[] { 0, 1 })
                    {
                        var preview = catalog.DropPreview(stageId, level, dropType);
                        Assert.NotEmpty(preview);
                        Assert.All(preview, candidate => Assert.True(candidate.Weight >= 0));

                        var total = preview.Sum(candidate => candidate.Weight);
                        Assert.InRange(total, 1L, int.MaxValue);
                        maximum = Math.Max(maximum, total);

                        // Exercises TotalWeight and SelectWeighted, which throw
                        // if the reduced total leaves the supported range.
                        var plan = catalog.RollDrops(stageId, level, dropType, _ => 0);
                        Assert.Equal(1, plan.PickCount);
                        Assert.Equal(1, plan.Assets.Count + plan.PieceGeneratorIds.Count);
                        rolls++;
                    }
                }
            }
        }

        Assert.Equal(51 * 10 * 3 * 2, rolls);
        Assert.Equal(6256244L, maximum);
    }

    [Fact]
    public void RejectsDropTypesOutsideTheTwoPublishedPools()
    {
        var catalog = new RecoveredTotalWarCatalog(LoadRoot());

        foreach (var dropType in new[] { -1, 2, 11012 })
        {
            Assert.Contains(
                "outside the supported range",
                Assert.Throws<InvalidOperationException>(
                    () => catalog.DropPreview(1, 1, dropType)).Message,
                StringComparison.Ordinal);
        }

        Assert.Contains(
            "chooser returned an out-of-range value",
            Assert.Throws<InvalidOperationException>(
                () => catalog.RollDrops(1, 1, 0, _ => 2900)).Message,
            StringComparison.Ordinal);
        Assert.Contains(
            "chooser returned an out-of-range value",
            Assert.Throws<InvalidOperationException>(
                () => catalog.RollDrops(1, 1, 0, _ => -1)).Message,
            StringComparison.Ordinal);
    }

    [Fact]
    public void BuildsPiecesFromTheOfficialFixedGeneratorWhenOneExists()
    {
        var catalog = new RecoveredTotalWarCatalog(LoadRoot());

        var piece = catalog.CreatePiece(101015);

        Assert.Equal(1, piece.TotalWarId);
        Assert.Equal(101015, piece.GeneratorId);
        Assert.Equal(101, piece.ElementId);
        Assert.Equal(5, piece.Rarity);
        Assert.Equal(1, piece.Cost);
        Assert.Equal(210003, piece.EffectId);
        Assert.Equal(1, piece.EffectSize);
        Assert.Equal(1, piece.EffectValue);
        Assert.True(piece.HasOfficialProfile);
    }

    [Fact]
    public void FallsBackToTheRarityCostSampleWhenNoFixedGeneratorMatches()
    {
        var catalog = new RecoveredTotalWarCatalog(LoadRoot());

        // Rarity 4 has eight fixed rows across the whole snapshot: three cost 1
        // and five cost 2. The catalog samples that multiset rather than
        // inventing a value, and never invents an effect.
        var costs = Enumerable.Range(0, 8)
            .Select(index => catalog.CreatePiece(101014, _ => index))
            .ToArray();

        Assert.All(costs, piece =>
        {
            Assert.Equal(4, piece.Rarity);
            Assert.Equal(101, piece.ElementId);
            Assert.Equal(0, piece.EffectId);
            Assert.Equal(0, piece.EffectSize);
            Assert.Equal(0, piece.EffectValue);
            Assert.False(piece.HasOfficialProfile);
        });
        Assert.Equal(
            [1, 1, 1, 2, 2, 2, 2, 2],
            costs.Select(piece => piece.Cost).Order());

        // Rarities 1, 2 and 3 have no fixed rows at all, so they take the
        // snapshot-wide maximum cost of 2.
        var fallback = catalog.CreatePiece(101011);
        Assert.Equal(1, fallback.Rarity);
        Assert.Equal(2, fallback.Cost);
        Assert.Equal(0, fallback.EffectId);
        Assert.False(fallback.HasOfficialProfile);
    }

    [Fact]
    public void ChoosesBetweenTheTwoFixedRowsThatShareATriple()
    {
        // (total war 1, element 105, rarity 4) is the only triple with more than
        // one fixed row. They are ordered by id.
        var catalog = new RecoveredTotalWarCatalog(LoadRoot());

        var first = catalog.CreatePiece(101054, _ => 0);
        Assert.Equal(2, first.Cost);
        Assert.Equal(110006, first.EffectId);
        Assert.Equal(2160, first.EffectSize);
        Assert.Equal(4320, first.EffectValue);
        Assert.True(first.HasOfficialProfile);

        var second = catalog.CreatePiece(101054, _ => 1);
        Assert.Equal(1, second.Cost);
        Assert.Equal(210014, second.EffectId);
        Assert.Equal(1, second.EffectSize);
        Assert.Equal(1, second.EffectValue);
        Assert.True(second.HasOfficialProfile);

        Assert.Contains(
            "chooser returned an out-of-range value",
            Assert.Throws<InvalidOperationException>(
                () => catalog.CreatePiece(101054, _ => 2)).Message,
            StringComparison.Ordinal);
    }

    [Fact]
    public void BuildsEveryPublishedPieceGenerator()
    {
        var catalog = new RecoveredTotalWarCatalog(LoadRoot());

        var official = 0;
        foreach (var row in catalog.PieceRandomGenerators)
        {
            var piece = catalog.CreatePiece(Number(row, "id"), _ => 0);

            Assert.InRange(piece.TotalWarId, 1, 5);
            Assert.InRange(piece.Rarity, 1, 5);
            Assert.InRange(piece.Cost, 1, 2);
            Assert.Equal(Number(row, "totalwar_piece_element_id"), piece.ElementId);

            if (piece.HasOfficialProfile)
            {
                official++;
                Assert.NotEqual(0, piece.EffectId);
                Assert.Equal(piece.Cost * piece.EffectSize, piece.EffectValue);
            }
            else
            {
                Assert.Equal(0, piece.EffectId);
            }
        }

        // 21 of the 350 generators can be answered entirely from official data.
        Assert.Equal(21, official);

        Assert.Contains(
            "has no piece random generator 999999",
            Assert.Throws<InvalidOperationException>(() => catalog.CreatePiece(999999)).Message,
            StringComparison.Ordinal);
    }

    [Fact]
    public void ScoresTheKaleidoscopeFromTheHighestPriorityConditionThatHolds()
    {
        var catalog = new RecoveredTotalWarCatalog(LoadRoot());

        var weakest = catalog.EvaluateKaleidoscope(1, Pieces(101, 1, 1));
        Assert.Equal(2, weakest.TotalScore);
        var only = Assert.Single(weakest.Combinations);
        Assert.Equal(101, only.ElementId);
        Assert.Equal(1, only.Priority);
        Assert.Equal(2, only.AssessmentScore);
        var effect = Assert.Single(only.Effects);
        Assert.Equal(210001, effect.EffectId);
        Assert.Equal(1, effect.EffectValue);

        var middle = catalog.EvaluateKaleidoscope(1, Pieces(101, 3, 3, 3, 3, 3));
        Assert.Equal(8, middle.TotalScore);
        Assert.Equal(2, Assert.Single(middle.Combinations).Priority);
        Assert.Equal(210002, Assert.Single(Assert.Single(middle.Combinations).Effects).EffectId);

        var best = catalog.EvaluateKaleidoscope(1, Pieces(101, 5, 5, 5, 5, 5));
        Assert.Equal(14, best.TotalScore);
        Assert.Equal(3, Assert.Single(best.Combinations).Priority);

        // One piece meets no condition at all.
        var none = catalog.EvaluateKaleidoscope(1, Pieces(101, 1));
        Assert.Equal(0, none.TotalScore);
        Assert.Empty(none.Combinations);

        // Elements score independently and the results come back by element id.
        var mixed = catalog.EvaluateKaleidoscope(
            1, [.. Pieces(101, 1, 1), .. Pieces(105, 1, 1, 1)]);
        Assert.Equal(5, mixed.TotalScore);
        Assert.Equal([101, 105], mixed.Combinations.Select(combination => combination.ElementId));
        Assert.Equal(3, mixed.Combinations[1].AssessmentScore);
        Assert.Equal(210013, Assert.Single(mixed.Combinations[1].Effects).EffectId);
        Assert.Equal(8, Assert.Single(mixed.Combinations[1].Effects).EffectValue);

        // An element with no combination rows is ignored rather than fatal.
        Assert.Empty(catalog.EvaluateKaleidoscope(1, Pieces(999, 5, 5, 5, 5, 5)).Combinations);
        Assert.Empty(catalog.EvaluateKaleidoscope(1, []).Combinations);

        Assert.Contains(
            "has no total war 9",
            Assert.Throws<InvalidOperationException>(
                () => catalog.EvaluateKaleidoscope(9, Pieces(101, 5))).Message,
            StringComparison.Ordinal);
    }

    [Fact]
    public void ReportsUnknownIdsInsteadOfReturningEmptyResults()
    {
        var catalog = new RecoveredTotalWarCatalog(LoadRoot());

        Assert.Contains(
            "has no total war 9",
            Assert.Throws<InvalidOperationException>(() => catalog.TotalWar(9)).Message,
            StringComparison.Ordinal);
        Assert.Contains(
            "has no jackpot setting for total war 9",
            Assert.Throws<InvalidOperationException>(() => catalog.Jackpot(9)).Message,
            StringComparison.Ordinal);
        Assert.Contains(
            "total war 9 has no event phases",
            Assert.Throws<InvalidOperationException>(() => catalog.Phases(9)).Message,
            StringComparison.Ordinal);
        Assert.Contains(
            "total war 9 has no stages",
            Assert.Throws<InvalidOperationException>(() => catalog.StageIds(9)).Message,
            StringComparison.Ordinal);
        Assert.Contains(
            "no event phase claiming stage 999",
            Assert.Throws<InvalidOperationException>(() => catalog.OwnerOf(999)).Message,
            StringComparison.Ordinal);
        Assert.Contains(
            "has no stage 999",
            Assert.Throws<InvalidOperationException>(() => catalog.Stage(999)).Message,
            StringComparison.Ordinal);
        Assert.Contains(
            "has no enemy 999",
            Assert.Throws<InvalidOperationException>(() => catalog.Enemy(999)).Message,
            StringComparison.Ordinal);
        Assert.Contains(
            "has no enemy growth parameter 999",
            Assert.Throws<InvalidOperationException>(() => catalog.Growth(999)).Message,
            StringComparison.Ordinal);
        Assert.Contains(
            "has no boss 999",
            Assert.Throws<InvalidOperationException>(() => catalog.Boss(999)).Message,
            StringComparison.Ordinal);
        Assert.Contains(
            "has no stage 999",
            Assert.Throws<InvalidOperationException>(() => catalog.RollDrops(999, 1, 0)).Message,
            StringComparison.Ordinal);
        Assert.Contains(
            "has no drop box covering level 20000",
            Assert.Throws<InvalidOperationException>(
                () => catalog.DropPreview(1, 20000, 0)).Message,
            StringComparison.Ordinal);
    }

    [Fact]
    public void ConstructionRejectsBrokenReferencesAndGaps()
    {
        var unknownEnemy = LoadRoot();
        unknownEnemy["stages"]!.AsArray()[0]!.AsObject()["boss_enemy_id"] = "999999";
        Assert.Contains(
            "references unknown enemy 999999",
            Assert.Throws<InvalidOperationException>(
                () => new RecoveredTotalWarCatalog(unknownEnemy)).Message,
            StringComparison.Ordinal);

        var zoneGap = LoadRoot();
        zoneGap["enemy_level_zones"]!.AsArray()[1]!.AsObject()["level_start"] = "60";
        Assert.Contains(
            "is not contiguous",
            Assert.Throws<InvalidOperationException>(
                () => new RecoveredTotalWarCatalog(zoneGap)).Message,
            StringComparison.Ordinal);

        var boxGap = LoadRoot();
        boxGap["drop_boxes"]!.AsArray()[1]!.AsObject()["level_start"] = "60";
        Assert.Contains(
            "is not contiguous",
            Assert.Throws<InvalidOperationException>(
                () => new RecoveredTotalWarCatalog(boxGap)).Message,
            StringComparison.Ordinal);

        var unknownGenerator = LoadRoot();
        unknownGenerator["drop_elements"]!.AsArray()[0]!.AsObject()["element_id"] = "999999";
        Assert.Contains(
            "awards unknown piece generator 999999",
            Assert.Throws<InvalidOperationException>(
                () => new RecoveredTotalWarCatalog(unknownGenerator)).Message,
            StringComparison.Ordinal);

        var unknownEffect = LoadRoot();
        unknownEffect["piece_combinations"]!.AsArray()[0]!.AsObject()["totalwar_piece_effect_id_1"] = "999999";
        Assert.Contains(
            "references unknown effect 999999",
            Assert.Throws<InvalidOperationException>(
                () => new RecoveredTotalWarCatalog(unknownEffect)).Message,
            StringComparison.Ordinal);

        var missingJackpot = LoadRoot();
        missingJackpot["jackpot_settings"]!.AsArray().RemoveAt(0);
        Assert.Contains(
            "has no jackpot setting",
            Assert.Throws<InvalidOperationException>(
                () => new RecoveredTotalWarCatalog(missingJackpot)).Message,
            StringComparison.Ordinal);

        // Two phases claiming the same stage would make ownership ambiguous.
        var contestedStage = LoadRoot();
        contestedStage["event_phases"]!.AsArray()[1]!.AsObject()["totalwar_stage_id_1"] = "1";
        Assert.Contains(
            "is claimed by total war",
            Assert.Throws<InvalidOperationException>(
                () => new RecoveredTotalWarCatalog(contestedStage)).Message,
            StringComparison.Ordinal);

        // Emptying one pool of an element group would leave a caller unable to
        // roll that drop type.
        var oneSidedPool = LoadRoot();
        foreach (var node in oneSidedPool["drop_elements"]!.AsArray())
        {
            var row = node!.AsObject();
            if (row["drop_element_group_id"]!.ToString() == "10000")
            {
                row["drop_type"] = "0";
            }
        }

        Assert.Contains(
            "is missing the special pool",
            Assert.Throws<InvalidOperationException>(
                () => new RecoveredTotalWarCatalog(oneSidedPool)).Message,
            StringComparison.Ordinal);

        var orphanStage = LoadRoot();
        foreach (var node in orphanStage["event_phases"]!.AsArray())
        {
            var row = node!.AsObject();
            for (var slot = 1; slot <= 5; slot++)
            {
                if (row[$"totalwar_stage_id_{slot}"]?.ToString() == "1")
                {
                    row[$"totalwar_stage_id_{slot}"] = "0";
                }
            }
        }

        Assert.Contains(
            "stage 1 is claimed by no event phase",
            Assert.Throws<InvalidOperationException>(
                () => new RecoveredTotalWarCatalog(orphanStage)).Message,
            StringComparison.Ordinal);
    }

    [Fact]
    public void PublishedRowsAreCopiesSoCallersCannotMutateTheSnapshot()
    {
        var catalog = new RecoveredTotalWarCatalog(LoadRoot());

        catalog.Stages[0]["reward_drop_num"] = "999";
        catalog.EnemyLevelZones[0]["level_end"] = "999";
        catalog.TotalWars[0]["totalwar_event_group_id"] = "999";
        catalog.Resolve(1, 1).Zone.Row["level_end"] = "999";
        catalog.DropPreview(1, 1, 0)[0].Row["weight_start"] = "9";
        catalog.Jackpot(1)["lottery_time_o_clock"] = "999";

        Assert.Equal(1, catalog.Stage(1).RewardDropNum);
        Assert.Equal(49, catalog.Resolve(1, 1).Zone.LevelEnd);
        Assert.Equal(70, catalog.TotalWar(1).EventGroupId);
        Assert.Equal(200L, catalog.DropPreview(1, 1, 0)[0].Weight);
        Assert.Equal("14", catalog.Jackpot(1)["lottery_time_o_clock"]!.ToString());
    }

    private static int Number(JsonObject row, string property) =>
        int.Parse(row[property]!.ToString());

    private static IReadOnlyList<TotalWarPieceSlot> Pieces(int elementId, params int[] rarities) =>
        [.. rarities.Select(rarity => new TotalWarPieceSlot(elementId, rarity))];

    private static string ServerContentRoot =>
        Path.Combine(FindProjectRoot(), "src", "LostFlag.Server");

    private static JsonObject LoadRoot() =>
        JsonNode.Parse(File.ReadAllText(Path.Combine(
            ServerContentRoot, "Content", RecoveredTotalWarCatalog.FileName)))!.AsObject();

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
