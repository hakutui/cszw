using System.Globalization;
using LostFlag.Server.Application;
using LostFlag.Server.Storage;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class WhiteMistCompatibilityCatalogTests
{
    [Theory]
    [InlineData(13)]
    [InlineData(15)]
    public void CompatibilityStagesKeepNativeBattleAndRewardsAndSequentialPrerequisites(int groupId)
    {
        var root = Path.Combine(Environment.GetEnvironmentVariable("LOSTFLAG_TEST_REPOSITORY_PATH")!,
            "src", "LostFlag.Server");
        var content = Path.Combine(root, "Content");
        var catalog = RecoveredEventCatalog.LoadFromContentRoot(content, "recovered-followup-events-740.json");
        var group = catalog.Groups.Single(g => g.EventGroupId == groupId);
        Assert.Equal(Enumerable.Range(5000101 + groupId * 1000, 12), group.Stages.Select(s => s.StageId));
        var original = group.Stages.Single(s => s.StageId == 5000108 + groupId * 1000);
        var points = RecoveredEventPointCatalog.LoadFromContentRoot(content);
        var drops = EventBattleDropCatalog.LoadFromContentRoot(root);
        Assert.True(points.TryGetStage(original.StageId, out var originalReward));
        Assert.True(FollowupEventBonusCatalog.Default.TryGetStage(original.StageId, out var originalBonus));
        var start = new DateTimeOffset(DateTime.ParseExact(group.RootEvent.Window.Start,
            "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture), TimeSpan.FromHours(9));
        foreach (var stage in group.Stages.Where(s => s.StageId > original.StageId))
        {
            Assert.Equal(original.StageId, stage.EnemyDeck.EnemyDeckId);
            Assert.Equal(original.EnemyDeck.Slots, stage.EnemyDeck.Slots);
            Assert.Equal((21, 1), (stage.Cost, stage.IsSkip));
            Assert.True(FollowupEventStagePhaseCatalog.Default.IsActive(group, stage.StageId, start));
            Assert.False(EventStageUnlockPolicy.IsUnlocked(stage, new HashSet<int>(), new HashSet<int>()));
            Assert.True(EventStageUnlockPolicy.IsUnlocked(stage,
                new HashSet<int> { stage.StageId - 1 }, new HashSet<int>()));
            Assert.True(points.TryGetStage(stage.StageId, out var reward));
            Assert.Equal(originalReward! with { StageId = stage.StageId }, reward);
            Assert.Equal(drops.GetBoxesForStage(original.StageId), drops.GetBoxesForStage(stage.StageId));
            Assert.True(FollowupEventBonusCatalog.Default.TryGetStage(stage.StageId, out var bonus));
            Assert.Equal(originalBonus! with { StageId = stage.StageId }, bonus);
        }
        var closure = LaunchEventStageCatalog.LoadFromContentRoot(content,
            "launch-event-stage-closure-followup-v1.json");
        closure.ValidateAgainst(catalog);
        Assert.True(closure.IsPublishedStageSetClosed(groupId, group.Stages.Select(s => s.StageId).ToArray()));
    }
}
