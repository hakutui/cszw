using LostFlag.Server.Application;
using LostFlag.Server.Configuration;
using LostFlag.Server.Storage;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class BattleStageCombatSnapshotPolicyTests
{
    [Fact]
    public void EveryPublishedMainlineStageProducesAnExactCombatSnapshot()
    {
        var catalog = MainlineStageLedgerCatalog.LoadFromContentRoot(
            Path.Combine(AppContext.BaseDirectory));

        // The native mainline expansion publishes every ledger stage, so this walks
        // the whole 423-stage closure rather than the earlier batch slice.
        Assert.Equal(423, MainlineReleaseCatalog.PublishedStageIds.Count);
        foreach (var stageId in MainlineReleaseCatalog.PublishedStageIds)
        {
            Assert.True(catalog.TryGetCompleteStage(stageId, out var stage));
            var snapshot = BattleStageCombatSnapshotPolicy.ResolveMainline(stageId, catalog);

            Assert.NotNull(snapshot);
            Assert.True(BattleStageCombatSnapshotPolicy.IsComplete(snapshot, stageId));
            Assert.Equal(MainlineStageLedgerCatalog.RevisionId, snapshot!.RevisionId);
            Assert.Equal(MainlineReleaseCatalog.Revision, snapshot.MainlineRevision);
            Assert.Contains(
                NativeCombatDependencyLedgerCatalog.RevisionId,
                snapshot.MainlineRevision,
                StringComparison.Ordinal);
            Assert.Equal(stage!.TimeLimit, snapshot.TimeLimitSeconds);
            Assert.Equal(stage.FieldWidth, snapshot.FieldWidth);
            Assert.Equal(stage.FieldBackgroundId, snapshot.FieldBackgroundId);
            Assert.Equal(stage.GroundEffect, snapshot.GroundEffectId);
            Assert.Equal(stage.WinCondition.ConditionType, snapshot.WinConditionType);
            Assert.Equal(stage.WinCondition.ConditionId, snapshot.WinConditionId);
            Assert.Equal(stage.EnemyDeckId, snapshot.EnemyDeckId);
            Assert.Equal(
                stage.EnemyDeck.Slots.Where(slot => slot.EnemyId != 0).Select(slot => slot.Slot),
                snapshot.Enemies.Select(enemy => enemy.Position));
            Assert.Equal(
                stage.EnemyDeck.Slots.Where(slot => slot.EnemyId != 0).Select(slot => slot.EnemyId),
                snapshot.Enemies.Select(enemy => enemy.EnemyId));
            // The allowance covers the prerequisite closure plus the earlier stages the
            // area-batch unlock lets the client co-clear, not the prerequisite closure alone.
            Assert.Equal(
                MainlineReleaseCatalog
                    .GetPrerequisiteStageIds(stageId)
                    .Concat(MainlineReleaseCatalog.GetBatchClearableStageIds(stageId))
                    .Distinct()
                    .Order(),
                snapshot.AllowedSkipStageIds);
            // The opening stage is its own first clear, so it can never co-clear anything.
            if (stageId != FirstNormalStageSettlementPolicy.StageId)
            {
                Assert.Contains(
                    FirstNormalStageSettlementPolicy.StageId,
                    snapshot.AllowedSkipStageIds);
            }

            Assert.DoesNotContain(stageId, snapshot.AllowedSkipStageIds);
            Assert.Collection(
                snapshot.Missions,
                mission => Assert.Equal(
                    new BattleStageMissionCombatSnapshot(
                        1,
                        FirstNormalStageSettlementPolicy.VictoryMissionId,
                        1,
                        0,
                        1,
                        FirstNormalStageSettlementPolicy.FreePreciousCoinAssortmentType,
                        0,
                        FirstNormalStageSettlementPolicy.VictoryMissionRewardAmount),
                    mission),
                mission => Assert.Equal(
                    new BattleStageMissionCombatSnapshot(
                        2,
                        FirstNormalStageSettlementPolicy.ThreeSurvivorsMissionId,
                        2,
                        0,
                        3,
                        FirstNormalStageSettlementPolicy.OrdinaryCoinAssortmentType,
                        0,
                        FirstNormalStageSettlementPolicy.ThreeSurvivorsMissionRewardAmount),
                    mission),
                mission => Assert.Equal(
                    new BattleStageMissionCombatSnapshot(
                        3,
                        FirstNormalStageSettlementPolicy.FourSurvivorsMissionId,
                        2,
                        0,
                        4,
                        FirstNormalStageSettlementPolicy.ItemAssortmentType,
                        FirstNormalStageSettlementPolicy.FourSurvivorsMissionRewardItemId,
                        FirstNormalStageSettlementPolicy.FourSurvivorsMissionRewardAmount),
                    mission));
            Assert.Equal(
                new BattleStageRewardRuleSnapshot(
                    FirstNormalStageSettlementPolicy.FreePreciousCoinAssortmentType,
                    0,
                    FirstNormalStageSettlementPolicy.AllMissionsRewardAmount),
                snapshot.AllMissionsReward);
        }
    }

    /// <summary>
    /// Master unlocks a whole chapter at once, so a player can enter a later stage of a
    /// chapter while its earlier stages are still uncleared. The client reports those
    /// earlier stages as co-cleared, and the frozen allowance has to accept them or a
    /// legitimate finish is rejected with invalid_battle_finish_skip_stages.
    /// </summary>
    [Theory]
    [InlineData(110110203, new[] { 110110201, 110110202 })]
    [InlineData(110110204, new[] { 110110201, 110110202, 110110203 })]
    [InlineData(110120601, new[] { 110120501, 110120502 })]
    public void AreaBatchClearSiblingsAreAllowed(int stageId, int[] coClearedSiblings)
    {
        var catalog = MainlineStageLedgerCatalog.LoadFromContentRoot(
            Path.Combine(AppContext.BaseDirectory));

        var snapshot = BattleStageCombatSnapshotPolicy.ResolveMainline(stageId, catalog);

        Assert.NotNull(snapshot);
        foreach (var sibling in coClearedSiblings)
        {
            Assert.Contains(sibling, snapshot!.AllowedSkipStageIds);
        }

        // The prerequisite chain stays allowed, and the stage can never allow itself.
        foreach (var prerequisite in MainlineReleaseCatalog.GetPrerequisiteStageIds(stageId))
        {
            Assert.Contains(prerequisite, snapshot!.AllowedSkipStageIds);
        }

        Assert.DoesNotContain(stageId, snapshot.AllowedSkipStageIds);
    }

    /// <summary>
    /// The batch-clear allowance is one-sided: earlier stages of the same difficulty tier
    /// are accepted, but a stage that comes later in the area, or that belongs to another
    /// tier, is not. The bridge integration tests rely on this boundary for their negative
    /// skip probes.
    /// </summary>
    [Fact]
    public void BatchClearAllowanceStopsAtTheBattleStage()
    {
        var catalog = MainlineStageLedgerCatalog.LoadFromContentRoot(
            Path.Combine(AppContext.BaseDirectory));

        var snapshot = BattleStageCombatSnapshotPolicy.ResolveMainline(110110203, catalog)!;

        Assert.Contains(110110201, snapshot.AllowedSkipStageIds);
        Assert.Contains(110110202, snapshot.AllowedSkipStageIds);
        Assert.DoesNotContain(110110203, snapshot.AllowedSkipStageIds);
        Assert.DoesNotContain(110110204, snapshot.AllowedSkipStageIds);
        Assert.DoesNotContain(110110301, snapshot.AllowedSkipStageIds);
        Assert.DoesNotContain(110130101, snapshot.AllowedSkipStageIds);
    }

    [Fact]
    public void CombatSnapshotCloneDoesNotShareNestedCollections()
    {
        var catalog = MainlineStageLedgerCatalog.LoadFromContentRoot(
            Path.Combine(AppContext.BaseDirectory));
        var original = BattleStageCombatSnapshotPolicy.ResolveMainline(
            QuestOptions.SecondNormalStageId,
            catalog)!;

        var clone = BattleStageCombatSnapshotPolicy.Clone(original);

        Assert.Equal(original.StageId, clone.StageId);
        Assert.Equal(original.RevisionId, clone.RevisionId);
        Assert.Equal(original.AllowedSkipStageIds, clone.AllowedSkipStageIds);
        Assert.Equal(
            System.Text.Json.JsonSerializer.Serialize(original.Enemies),
            System.Text.Json.JsonSerializer.Serialize(clone.Enemies));
        Assert.Equal(
            System.Text.Json.JsonSerializer.Serialize(original.Missions),
            System.Text.Json.JsonSerializer.Serialize(clone.Missions));
        Assert.Equal(original.AllMissionsReward, clone.AllMissionsReward);
        Assert.NotSame(original.AllowedSkipStageIds, clone.AllowedSkipStageIds);
        Assert.NotSame(original.Enemies, clone.Enemies);
        Assert.NotSame(original.Enemies[0].WeaknessAttributes, clone.Enemies[0].WeaknessAttributes);
        Assert.NotSame(original.Missions, clone.Missions);
        Assert.NotSame(original.AllMissionsReward, clone.AllMissionsReward);
    }

    [Fact]
    public void FrozenSnapshotRemainsReadableAfterLedgerRevisionAdvances()
    {
        var catalog = MainlineStageLedgerCatalog.LoadFromContentRoot(
            Path.Combine(AppContext.BaseDirectory));
        var current = BattleStageCombatSnapshotPolicy.ResolveMainline(
            QuestOptions.SecondNormalStageId,
            catalog)!;
        var historical = current with
        {
            RevisionId = "lostflag-mainline-stage-ledger-740/historical"
        };

        Assert.True(BattleStageCombatSnapshotPolicy.IsComplete(
            historical,
            QuestOptions.SecondNormalStageId));
    }

    [Fact]
    public void HistoricalV36SnapshotRemainsReadableAfterNativeCombatBinding()
    {
        var catalog = MainlineStageLedgerCatalog.LoadFromContentRoot(
            Path.Combine(AppContext.BaseDirectory));
        var current = BattleStageCombatSnapshotPolicy.ResolveMainline(
            QuestOptions.SecondNormalStageId,
            catalog)!;
        var historical = current with
        {
            MainlineRevision = MainlineReleaseCatalog.Q19ThroughQ21PartialBatchRevision
        };

        Assert.True(BattleStageCombatSnapshotPolicy.IsComplete(
            historical,
            QuestOptions.SecondNormalStageId));
        // v36's scope is frozen at the batch it shipped. The native mainline
        // expansion widened the current revision to every ledger stage, so the
        // historical snapshot stays readable and its scope is a strict subset.
        var historicalScope = MainlineReleaseCatalog.GetPublishedStageIds(
            historical.MainlineRevision);
        Assert.Equal(189, historicalScope.Count);
        Assert.All(
            historicalScope,
            stageId => Assert.Contains(stageId, MainlineReleaseCatalog.PublishedStageIds));
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(2, 1)]
    [InlineData(3, 3)]
    [InlineData(4, 7)]
    public void PublishedMainlineMissionsFollowNativeSurvivorConditions(
        int survivorCount,
        int expectedMissionMask)
    {
        var catalog = MainlineStageLedgerCatalog.LoadFromContentRoot(
            Path.Combine(AppContext.BaseDirectory));

        foreach (var stageId in MainlineReleaseCatalog.PublishedStageIds)
        {
            var snapshot = BattleStageCombatSnapshotPolicy.ResolveMainline(stageId, catalog)!;

            Assert.Equal(
                expectedMissionMask,
                BattleStageCombatSnapshotPolicy.EvaluateMissionMask(snapshot, survivorCount));
        }
    }
}
