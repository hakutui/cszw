using LostFlag.Server.Application;
using LostFlag.Server.Configuration;
using LostFlag.Server.Storage;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class EventBattleCombatSnapshotPolicyTests
{
    [Fact]
    public void Followup93FreezesItsExactMasterMissionAndCompleteRewards()
    {
        var catalog = RecoveredEventCatalog.Load(FindCatalogPath("recovered-followup-events-740.json"));
        Assert.True(catalog.TryGetGroup(93, out var group));
        Assert.Equal(32, group!.Stages.Count);
        int[] titleIds =
        [
            771001, 771004, 771007, 771027, 771030, 771020, 771010, 771015,
            771006, 771013, 771018, 771024, 771023, 771002, 771009, 771028,
            771016, 771003, 771025, 771029, 771005, 771008, 771011, 771012,
            771014, 771017, 771019, 771021, 771022, 771026, 771031
        ];
        foreach (var stage in group.Stages.OrderBy(stage => stage.StageId))
        {
            var snapshot = EventBattleCombatSnapshotPolicy.Resolve(CreateActiveStage(group, stage));
            Assert.True(EventBattleCombatSnapshotPolicy.IsComplete(snapshot, stage.StageId));
            Assert.Equal(3, snapshot.MissionRewards!.Count);
            if (stage.StageId == 5093101)
            {
                Assert.Equal(0, stage.Cost);
                Assert.Equal(0, stage.IsSkip);
                Assert.Equal(new[] { 20014, 20015, 20016 }, snapshot.MissionRewards!.Select(mission => mission.MissionId));
                Assert.Equal(new long[] { 781001, 781002, 781003 }, snapshot.MissionRewards!.Select(mission => mission.Reward.AssetId));
                Assert.All(snapshot.MissionRewards!, mission => Assert.Equal(2601, mission.Reward.AssortmentType));
                Assert.Equal(new RecoveredEventStageReward(2601, 781004, 1), snapshot.CompleteMissionReward);
            }
            else
            {
                var index = stage.StageId - 5093102;
                Assert.Equal(new[] { 20017 + index, 20012, 20013 }, snapshot.MissionRewards!.Select(mission => mission.MissionId));
                Assert.Equal(new RecoveredEventStageReward(2601, titleIds[index], 1), snapshot.MissionRewards![0].Reward);
                Assert.Equal(new RecoveredEventStageReward(1101, 0, 5000), snapshot.MissionRewards![1].Reward);
                Assert.Equal(new RecoveredEventStageReward(2201, 30000006, 5), snapshot.MissionRewards![2].Reward);
                Assert.Equal(new RecoveredEventStageReward(2201, 3000004, 10), snapshot.CompleteMissionReward);
            }
        }
    }

    [Fact]
    public void FrozenMissionRewardsControlLedgerAssetsAndNativeRewardSlots()
    {
        var catalog = RecoveredEventCatalog.Load(FindCatalogPath("recovered-followup-events-740.json"));
        Assert.True(catalog.TryGetGroup(93, out var group));
        var stage = group!.Stages.Single(stage => stage.StageId == 5093101);
        var snapshot = EventBattleCombatSnapshotPolicy.Resolve(CreateActiveStage(group, stage));
        var clone = EventBattleCombatSnapshotPolicy.Clone(snapshot);
        Assert.NotSame(snapshot.MissionRewards, clone.MissionRewards);
        Assert.NotSame(snapshot.MissionRewards![0], clone.MissionRewards![0]);
        Assert.NotSame(snapshot.MissionRewards![0].Reward, clone.MissionRewards![0].Reward);
        Assert.NotSame(snapshot.CompleteMissionReward, clone.CompleteMissionReward);
        var options = new System.Text.Json.JsonSerializerOptions { PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.SnakeCaseLower };
        var frozen = System.Text.Json.JsonSerializer.Deserialize<EventBattleCombatSnapshot>(
            System.Text.Json.JsonSerializer.Serialize(clone, options), options)!;
        var entries = EventBattleCombatSnapshotPolicy.BuildMissionRewardEntries(frozen, Guid.NewGuid(), 123,
            7, true, DateTimeOffset.UtcNow);
        Assert.Equal(4, entries.Count);
        Assert.All(entries, entry => Assert.True(PlayerAssetPolicy.IsAssetized(entry, eventCombatSnapshot: frozen)));
        Assert.False(PlayerAssetPolicy.IsAssetized(entries[0]));
        Assert.False(PlayerAssetPolicy.IsAssetized(entries[0] with { AssetId = 781002 }, eventCombatSnapshot: frozen));
        Assert.False(PlayerAssetPolicy.IsAssetized(entries[0] with { Amount = 2 }, eventCombatSnapshot: frozen));
        Assert.False(PlayerAssetPolicy.IsAssetized(entries[0] with { SourceId = 20011, AssortmentType = 1002, AssetId = 0, Amount = 20 }, eventCombatSnapshot: frozen));
        Assert.Empty(EventBattleCombatSnapshotPolicy.BuildMissionRewardEntries(frozen, Guid.NewGuid(), 123,
            0, false, DateTimeOffset.UtcNow));
        var grants = entries.Select(entry => PlayerAssetPolicy.ToAssetLedgerEntry(entry, eventCombatSnapshot: frozen)).ToArray();
        var response = QuestBattleFinishFlowService.BuildGrantedMissionRewards(grants, frozen);
        Assert.Equal(new[] { "10", "20", "30", "40" }, response.Select(node => node!["reward_type"]!.GetValue<string>()));
        var assets = PlayerAssetPolicy.Apply(PlayerAssetBalances.Empty, grants);
        Assert.Equal(4, assets.RuinAssets.Count);
        Assert.Equal(0, assets.FreeCoin);

        Assert.False(EventBattleCombatSnapshotPolicy.IsComplete(frozen with { MissionRewards = frozen.MissionRewards!.Take(2).ToArray() }, frozen.StageId));
        Assert.False(EventBattleCombatSnapshotPolicy.IsComplete(frozen with { CompleteMissionReward = frozen.CompleteMissionReward! with { Amount = 0 } }, frozen.StageId));
        var malformed = frozen.MissionRewards!.ToArray();
        malformed[1] = malformed[1] with { ConditionValue = 4 };
        Assert.False(EventBattleCombatSnapshotPolicy.IsComplete(frozen with { MissionRewards = malformed }, frozen.StageId));
        var historical = frozen with { MissionRewards = null, CompleteMissionReward = null };
        Assert.True(EventBattleCombatSnapshotPolicy.IsComplete(historical, frozen.StageId));
        Assert.Throws<InvalidOperationException>(() => EventBattleCombatSnapshotPolicy.Resolve(
            CreateActiveStage(group, stage with { MissionRewards = null, CompleteMissionReward = null })));
    }

    [Fact]
    public void RecoveredEventStagesProduceCompleteExactSnapshots()
    {
        var catalog = RecoveredEventCatalog.Load(FindCatalogPath());

        foreach (var group in catalog.Groups)
        {
            foreach (var stage in group.Stages)
            {
                var snapshot = EventBattleCombatSnapshotPolicy.Resolve(
                    CreateActiveStage(group, stage));

                Assert.True(EventBattleCombatSnapshotPolicy.IsComplete(snapshot, stage.StageId));
                Assert.Equal(EventBattleCombatSnapshotPolicy.SchemaVersion, snapshot.SchemaVersion);
                Assert.Equal(EventBattleCombatSnapshotPolicy.CatalogRevision, snapshot.RevisionId);
                Assert.Equal(stage.StageId, snapshot.StageId);
                Assert.Equal(stage.EnemyDeck.EnemyDeckId, snapshot.EnemyDeckId);
                Assert.Equal(
                    stage.EnemyDeck.Slots.Select(slot => (slot.Slot, slot.EnemyId)),
                    snapshot.EnemySlots.Select(slot => (slot.Position, slot.EnemyId)));
            }
        }
    }

    [Fact]
    public void CompletenessRejectsMissingOrTamperedEventCombatInputs()
    {
        var snapshot = ResolveStage(5002101);
        var duplicatePositionSlots = snapshot.EnemySlots.ToArray();
        duplicatePositionSlots[1] = duplicatePositionSlots[1] with
        {
            Position = duplicatePositionSlots[0].Position
        };

        Assert.False(EventBattleCombatSnapshotPolicy.IsComplete(null, snapshot.StageId));
        Assert.False(EventBattleCombatSnapshotPolicy.IsComplete(
            snapshot with { SchemaVersion = "wrong-schema" },
            snapshot.StageId));
        Assert.False(EventBattleCombatSnapshotPolicy.IsComplete(
            snapshot with { RevisionId = "wrong-revision" },
            snapshot.StageId));
        Assert.False(EventBattleCombatSnapshotPolicy.IsComplete(
            snapshot with { StageId = snapshot.StageId + 1 },
            snapshot.StageId));
        Assert.False(EventBattleCombatSnapshotPolicy.IsComplete(
            snapshot with { EnemyDeckId = 0 },
            snapshot.StageId));
        Assert.False(EventBattleCombatSnapshotPolicy.IsComplete(
            snapshot with { EnemySlots = snapshot.EnemySlots.Take(8).ToArray() },
            snapshot.StageId));
        Assert.False(EventBattleCombatSnapshotPolicy.IsComplete(
            snapshot with { EnemySlots = duplicatePositionSlots },
            snapshot.StageId));
        Assert.False(EventBattleCombatSnapshotPolicy.IsComplete(
            snapshot with
            {
                EnemySlots = snapshot.EnemySlots
                    .Select(slot => slot with { EnemyId = 0 })
                    .ToArray()
            },
            snapshot.StageId));
    }

    [Fact]
    public void CloneDoesNotShareEnemySlotCollectionOrEntries()
    {
        var original = ResolveStage(5002101);

        var clone = EventBattleCombatSnapshotPolicy.Clone(original);

        Assert.Equal(original.SchemaVersion, clone.SchemaVersion);
        Assert.Equal(original.RevisionId, clone.RevisionId);
        Assert.Equal(original.StageId, clone.StageId);
        Assert.Equal(original.EnemyDeckId, clone.EnemyDeckId);
        Assert.Equal(
            original.EnemySlots.Select(slot => (slot.Position, slot.EnemyId)),
            clone.EnemySlots.Select(slot => (slot.Position, slot.EnemyId)));
        Assert.NotSame(original.EnemySlots, clone.EnemySlots);
        Assert.NotSame(original.EnemySlots[0], clone.EnemySlots[0]);
    }

    private static EventBattleCombatSnapshot ResolveStage(int stageId)
    {
        var catalog = RecoveredEventCatalog.Load(FindCatalogPath());
        var group = catalog.Groups.Single(candidate => candidate.Stages.Any(
            stage => stage.StageId == stageId));
        var stage = group.Stages.Single(candidate => candidate.StageId == stageId);

        return EventBattleCombatSnapshotPolicy.Resolve(CreateActiveStage(group, stage));
    }

    private static ActiveEventStage CreateActiveStage(
        RecoveredEventGroup group,
        RecoveredEventStage stage) =>
        new(
            new EventDefinition
            {
                EventTopGroupId = group.EventTopGroupId,
                EventGroupId = group.EventGroupId,
                PublishedStageIds = [stage.StageId]
            },
            group,
            stage);

    private static string FindCatalogPath(string fileName = RecoveredEventCatalog.FileName)
    {
        foreach (var startingDirectory in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            for (var directory = new DirectoryInfo(startingDirectory); directory is not null; directory = directory.Parent)
            {
                var outputPath = Path.Combine(
                    directory.FullName,
                    "Content",
                    fileName);
                if (File.Exists(outputPath))
                {
                    return outputPath;
                }

                var sourcePath = Path.Combine(
                    directory.FullName,
                    "src",
                    "LostFlag.Server",
                    "Content",
                    fileName);
                if (File.Exists(sourcePath))
                {
                    return sourcePath;
                }
            }
        }

        throw new FileNotFoundException($"Could not find {fileName}.");
    }
}
