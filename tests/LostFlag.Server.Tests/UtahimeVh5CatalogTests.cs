using System.Globalization;
using System.Text.Json;
using LostFlag.Server.Application;
using LostFlag.Server.Storage;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class UtahimeVh5CatalogTests
{
    [Fact]
    public void GroupNineOpensAllSeventeenStagesAtActivityStartAndClosesAtEnd()
    {
        var group = LoadCatalog().Groups.Single(group => group.EventGroupId == 9);
        var phases = FollowupEventStagePhaseCatalog.Default;
        var start = MasterTime(group.RootEvent.Window.Start);
        var end = MasterTime(group.RootEvent.Window.End);
        Assert.Equal(Enumerable.Range(5009101, 17), group.Stages.Select(stage => stage.StageId));
        Assert.True(phases.Covers(group));
        Assert.All(group.Stages, stage =>
        {
            Assert.False(phases.IsActive(group, stage.StageId, start.AddTicks(-1)));
            Assert.True(phases.IsActive(group, stage.StageId, start));
            Assert.True(phases.IsActive(group, stage.StageId, end.AddTicks(-1)));
            Assert.False(phases.IsActive(group, stage.StageId, end));
        });

        var other = LoadCatalog().Groups.Single(group => group.EventGroupId == 11);
        Assert.True(phases.IsActive(other, 5011114, MasterTime(other.RootEvent.Window.Start)));
    }

    [Fact]
    public void VeryHardTwoThroughFiveStillRequireTheImmediatelyPreviousBattle()
    {
        var group = LoadCatalog().Groups.Single(group => group.EventGroupId == 9);
        foreach (var stageId in Enumerable.Range(5009114, 4))
        {
            var stage = group.Stages.Single(stage => stage.StageId == stageId);
            Assert.Equal(new RecoveredUnlockCondition(4104, stageId - 1, 1),
                Assert.Single(stage.RawUnlockConditionTuples.Where(condition => condition.Type != 0)));
            var cleared = group.Stages.Select(stage => stage.StageId)
                .Where(id => id != stageId - 1).ToHashSet();
            Assert.False(EventStageUnlockPolicy.IsUnlocked(stage, cleared, new HashSet<int>()));
            cleared.Add(stageId - 1);
            Assert.True(EventStageUnlockPolicy.IsUnlocked(stage, cleared, new HashSet<int>()));
        }
    }

    [Fact]
    public void VhFiveReusesTheRerunBattleAndDirectPackagesUnderTheOriginalActivityIdentity()
    {
        var catalog = LoadCatalog();
        var group = catalog.Groups.Single(group => group.EventGroupId == 9);
        var stage = group.Stages.Single(stage => stage.StageId == 5009117);
        var source = catalog.Groups.Single(group => group.EventGroupId == 23)
            .Stages.Single(stage => stage.StageId == 5023117);
        Assert.Equal((9117, 5, 2, 21, 1),
            (stage.EventStageId, stage.StageNo, stage.StageType, stage.Cost, stage.IsSkip));
        Assert.Equal(502311701, stage.EnemyDeck.EnemyDeckId);
        Assert.Equal(source.EnemyDeck.Slots, stage.EnemyDeck.Slots);
        Assert.Equal(4101581, Assert.Single(stage.EnemyDeck.Slots.Where(slot => slot.EnemyId > 0)).EnemyId);
        Assert.Equal(new RecoveredStageTypeDifficultyRule(91003, 3, 2, 3, 21, 21),
            Assert.Single(group.StageTypeDifficultyIndex));

        var closure = LaunchEventStageCatalog.LoadFromContentRoot(ContentDirectory(),
            "launch-event-stage-closure-followup-v1.json");
        closure.ValidateAgainst(catalog);
        Assert.True(closure.IsPublishedStageSetClosed(9, group.Stages.Select(stage => stage.StageId).ToArray()));
        using var document = ReadContent("launch-event-stage-closure-followup-v1.json");
        var packages = document.RootElement.GetProperty("groups").EnumerateArray()
            .Where(group => group.GetProperty("event_group_id").GetInt32() is 9 or 23)
            .SelectMany(group => group.GetProperty("stage_direct_packages").EnumerateArray())
            .Where(stage => stage.GetProperty("stage_id").GetInt32() is 5009117 or 5023117)
            .Select(stage => stage.GetProperty("package_names").EnumerateArray()
                .Select(package => package.GetString()).ToArray()).ToArray();
        Assert.Equal(2, packages.Length);
        Assert.Equal(packages[1], packages[0]);

        using var candidate = JsonDocument.Parse(File.ReadAllText(Path.Combine(ServerRoot(),
            "appsettings.FollowupActivitiesCandidate.json")));
        Assert.Equal(group.Stages.Select(stage => stage.StageId), candidate.RootElement.GetProperty("Events")
            .GetProperty("Definitions").EnumerateArray()
            .Single(row => row.GetProperty("EventGroupId").GetInt32() == 9)
            .GetProperty("PublishedStageIds").EnumerateArray().Select(row => row.GetInt32()));
    }

    [Fact]
    public void VhFiveUsesRerunSettlementAndDropsWithGroupNineMemberBonuses()
    {
        var points = RecoveredEventPointCatalog.LoadFromContentRoot(ContentDirectory());
        Assert.True(points.TryGetStage(5009117, out var reward));
        Assert.Equal(new RecoveredEventPointRule(9, 5009117, 51, 126, 1000, 126, 10), reward);
        var drops = EventBattleDropCatalog.LoadFromContentRoot(ServerRoot());
        Assert.True(drops.TryGetStage(5009117, out var drop));
        Assert.Equal(5023115, drop!.DropBoxGroupId);
        Assert.Equal(drops.GetBoxesForStage(5023117), drops.GetBoxesForStage(5009117));
        var bonuses = FollowupEventBonusCatalog.Default;
        Assert.True(bonuses.TryGetStage(5009117, out var bonus));
        Assert.Equal(new FollowupEventBonusStage(5009117, 9, 91, 3, 2, 3, 21,
            "event_stage_unique_add_rewards", 91003, 502311601), bonus);
        var start = DateTimeOffset.Parse("2030-01-01T00:00:00Z");
        var rolled = new EventBattleDropRollService(drops, new ZeroRandom()).Roll(5009117,
            [new BattleDeckPositionSnapshot(1, 4502)], start, start.AddDays(30), start);
        Assert.Equal(new EventBattleBonusDropSnapshot(FollowupEventBonusCatalog.Revision, 91003, 1), rolled.EventBonus);
        Assert.Equal(502311601, Assert.Single(rolled.Grants.Where(grant => grant.EventBonusDrawOrdinal == 1)).BoxId);
        Assert.True(EventBattleDropSnapshotPolicy.IsComplete(rolled, 5009117, drops));
    }

    [Fact]
    public void RerunGroupTwentyThreeRetainsItsOriginalIdentityAndSeventeenStages()
    {
        var group = LoadCatalog().Groups.Single(group => group.EventGroupId == 23);
        Assert.Equal(231, group.RootEvent.EventId);
        Assert.Equal(Enumerable.Range(5023101, 17), group.Stages.Select(stage => stage.StageId));
        Assert.Empty(group.StageTypeDifficultyIndex);
        var stage = group.Stages.Single(stage => stage.StageId == 5023117);
        Assert.Equal(23117, stage.EventStageId);
        Assert.Equal(new RecoveredUnlockCondition(4104, 5023116, 1), stage.RawUnlockConditionTuples[0]);
        Assert.Equal(502311701, stage.EnemyDeck.EnemyDeckId);
        Assert.True(FollowupEventStagePhaseCatalog.Default.IsActive(group, stage.StageId,
            MasterTime("2021-07-01 14:00:00")));
        Assert.True(FollowupEventBonusCatalog.Default.TryGetStage(stage.StageId, out var bonus));
        Assert.Equal(new FollowupEventBonusStage(5023117, 23, 231, 3, 2, 3, 21,
            "event_stage_unique_add_rewards", 23117, 502311601), bonus);
    }

    private static RecoveredEventCatalog LoadCatalog() => RecoveredEventCatalog.LoadFromContentRoot(
        ContentDirectory(), "recovered-followup-events-740.json");

    private static JsonDocument ReadContent(string name) => JsonDocument.Parse(
        File.ReadAllText(Path.Combine(ContentDirectory(), name)));

    private static string ContentDirectory() => Path.Combine(ServerRoot(), "Content");

    private static string ServerRoot()
    {
        var repository = Environment.GetEnvironmentVariable("LOSTFLAG_TEST_REPOSITORY_PATH");
        if (!string.IsNullOrEmpty(repository)) return Path.Combine(repository, "src", "LostFlag.Server");
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            var root = Path.Combine(directory.FullName, "src", "LostFlag.Server");
            if (File.Exists(Path.Combine(root, "LostFlag.Server.csproj"))) return root;
        }
        throw new DirectoryNotFoundException("Lost Flag project root was not found.");
    }

    private static DateTimeOffset MasterTime(string value) => new(DateTime.ParseExact(value,
        "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture), TimeSpan.FromHours(9));

    private sealed class ZeroRandom : IEventBattleDropRandomSource
    {
        public int GetInt32(int exclusiveUpperBound) => 0;
    }
}
