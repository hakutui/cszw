using LostFlag.Server.Application;
using LostFlag.Server.Storage;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class EventStageUnlockPolicyTests
{
    [Fact]
    public void StoryOnlyStagesAndIndependentDifficultyRootsAreVisibleWithoutProgress()
    {
        var catalog = RecoveredEventCatalog.Load(FindCatalogPath());

        var resolvedByGroup = catalog.Groups
            .Select(
                group => EventStageUnlockPolicy.Resolve(
                    group,
                    new HashSet<int>(),
                    new HashSet<int>()))
            .ToArray();

        Assert.Equal([1, 3, 11, 3, 1], resolvedByGroup.Select(stages => stages.Count));
        Assert.Equal(
            [
                [5001101],
                [5002101, 5002104, 5002107],
                [5003101, 5003102, 5003103, 5003105, 5003106, 5003107, 5003108, 5003109, 5003110, 5003111, 5003112],
                [5004101, 5004104, 5004107],
                [5005101]
            ],
            resolvedByGroup.Select(stages => stages.Select(stage => stage.StageId).ToArray()));
    }

    [Fact]
    public void StageRequiresItsClearedBattleButNotStoryCompletion()
    {
        var group = GetGroup(1);
        var target = group.Stages.Single(stage => stage.StageId == 5001102);

        Assert.True(
            EventStageUnlockPolicy.IsUnlocked(
                target,
                new HashSet<int> { 5001101 },
                new HashSet<int>()));
        Assert.False(
            EventStageUnlockPolicy.IsUnlocked(
                target,
                new HashSet<int>(),
                new HashSet<int> { 30010004 }));
        Assert.True(
            EventStageUnlockPolicy.IsUnlocked(
                target,
                new HashSet<int> { 5001101 },
                new HashSet<int> { 30010004 }));

        var visible = EventStageUnlockPolicy.Resolve(
            group,
            new HashSet<int> { 5001101 },
            new HashSet<int> { 30010004 });

        Assert.Equal([5001101, 5001102], visible.Select(stage => stage.StageId));
    }

    [Fact]
    public void ProductionCatalogDoesNotInventBattleConditionsForStoryOnlyStages()
    {
        var catalog = RecoveredEventCatalog.Load(Path.Combine(
            Path.GetDirectoryName(FindCatalogPath())!, "recovered-events-740-master-candidate-v2.json"));
        var roots = catalog.Groups.Select(group => EventStageUnlockPolicy.Resolve(
            group, new HashSet<int>(), new HashSet<int>()).Select(stage => stage.StageId).ToArray());
        Assert.Equal(
            [
                [5001101],
                [5002101, 5002104, 5002107],
                [5003101, 5003102, 5003103, 5003104, 5003105, 5003106, 5003107, 5003108, 5003109, 5003110, 5003111, 5003112],
                [5005101]
            ], roots);
        foreach (var group in catalog.Groups)
        {
            var allStories = group.Episodes.Select(episode => episode.EpisodeId).ToHashSet();
            foreach (var stage in group.Stages)
            {
                var battles = stage.RawUnlockConditionTuples.Where(condition => condition.Type == 4104)
                    .Select(condition => condition.Id).ToHashSet();
                Assert.True(EventStageUnlockPolicy.IsUnlocked(stage, battles, new HashSet<int>()));
                Assert.True(EventStageUnlockPolicy.IsUnlocked(stage, battles, allStories));
                foreach (var required in battles)
                    Assert.False(EventStageUnlockPolicy.IsUnlocked(stage,
                        battles.Where(id => id != required).ToHashSet(), allStories));
            }
        }
    }

    [Fact]
    public void P1FourthStageRequiresItsThirdStageWithoutEpisodeEight()
    {
        var group = GetGroup(1);
        var target = group.Stages.Single(stage => stage.StageId == 5001104);

        Assert.True(
            EventStageUnlockPolicy.IsUnlocked(
                target,
                new HashSet<int> { 5001103 },
                new HashSet<int>()));
        Assert.False(
            EventStageUnlockPolicy.IsUnlocked(
                target,
                new HashSet<int>(),
                new HashSet<int> { 30010008 }));
        Assert.True(
            EventStageUnlockPolicy.IsUnlocked(
                target,
                new HashSet<int> { 5001103 },
                new HashSet<int> { 30010008 }));
    }

    [Fact]
    public void P1FifthStageRequiresItsFourthStageWithoutEpisodeNine()
    {
        var group = GetGroup(1);
        var target = group.Stages.Single(stage => stage.StageId == 5001105);

        Assert.True(
            EventStageUnlockPolicy.IsUnlocked(
                target,
                new HashSet<int> { 5001104 },
                new HashSet<int>()));
        Assert.False(
            EventStageUnlockPolicy.IsUnlocked(
                target,
                new HashSet<int>(),
                new HashSet<int> { 30010009 }));
        Assert.True(
            EventStageUnlockPolicy.IsUnlocked(
                target,
                new HashSet<int> { 5001104 },
                new HashSet<int> { 30010009 }));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    public void EveryDifficultyIgnoresStoriesAndKeepsEveryBattlePrerequisite(int groupId)
    {
        var group = GetGroup(groupId);
        var allStories = group.Episodes.Select(episode => episode.EpisodeId).ToHashSet();
        foreach (var stage in group.Stages)
        {
            var requiredBattles = stage.RawUnlockConditionTuples
                .Where(condition => condition.Type == 4104)
                .Select(condition => condition.Id).ToHashSet();
            Assert.True(EventStageUnlockPolicy.IsUnlocked(stage, requiredBattles, new HashSet<int>()));
            Assert.True(EventStageUnlockPolicy.IsUnlocked(stage, requiredBattles, allStories));
            foreach (var required in requiredBattles)
            {
                var incomplete = requiredBattles.Where(id => id != required).ToHashSet();
                Assert.False(EventStageUnlockPolicy.IsUnlocked(stage, incomplete, allStories));
            }
        }
    }

    [Fact]
    public void UnknownNonZeroConditionFailsClosed()
    {
        var root = GetGroup(1).Stages[0] with
        {
            RawUnlockConditionTuples =
            [
                new RecoveredUnlockCondition(0, 0, 0),
                new RecoveredUnlockCondition(9999, 1, 1),
                new RecoveredUnlockCondition(0, 0, 0)
            ]
        };

        Assert.False(
            EventStageUnlockPolicy.IsUnlocked(
                root,
                new HashSet<int> { 1 },
                new HashSet<int> { 1 }));
    }

    [Fact]
    public void CrossGroupPrerequisitesDoNotUnlockAStage()
    {
        var target = GetGroup(1).Stages.Single(stage => stage.StageId == 5001102);

        Assert.False(
            EventStageUnlockPolicy.IsUnlocked(
                target,
                new HashSet<int> { 5002101 },
                new HashSet<int> { 30030004 }));
    }

    private static RecoveredEventGroup GetGroup(int eventGroupId)
    {
        var catalog = RecoveredEventCatalog.Load(FindCatalogPath());

        Assert.True(catalog.TryGetGroup(eventGroupId, out var group));
        return Assert.IsType<RecoveredEventGroup>(group);
    }

    private static string FindCatalogPath()
    {
        foreach (var startingDirectory in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            for (var directory = new DirectoryInfo(startingDirectory); directory is not null; directory = directory.Parent)
            {
                var outputPath = Path.Combine(
                    directory.FullName,
                    "Content",
                    RecoveredEventCatalog.FileName);
                if (File.Exists(outputPath))
                {
                    return outputPath;
                }

                var sourcePath = Path.Combine(
                    directory.FullName,
                    "src",
                    "LostFlag.Server",
                    "Content",
                    RecoveredEventCatalog.FileName);
                if (File.Exists(sourcePath))
                {
                    return sourcePath;
                }
            }
        }

        throw new FileNotFoundException($"Could not find {RecoveredEventCatalog.FileName}.");
    }
}
