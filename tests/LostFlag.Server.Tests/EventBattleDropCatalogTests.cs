using LostFlag.Server.Application;
using LostFlag.Server.Storage;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class EventBattleDropCatalogTests
{
    [Fact]
    public void LoadsExactRecoveredEventDropMasterSlice()
    {
        var catalog = EventBattleDropCatalog.LoadFromContentRoot(ServerContentRoot);

        Assert.Equal("recovered-events-740-master-candidate-v2", catalog.SourceRevision.EventStageCatalog);
        Assert.Equal(
            "5f09fb0a6ae9778e60fd274d99c13263c91e7f9d1e2ae6dce7fbf63aef58d1bb",
            catalog.SourceRevision.EventStageCatalogSha256);
        Assert.Equal(
            "3030e1d95796ebea3d738653fcadc1c92ec409828b6bdfcb509ad9e8b39a243c",
            catalog.SourceRevision.DropBoxesCsvSha256);
        Assert.Equal(
            "8cc3b9a2344d75347af69d8d69e207e6a607965342c42fd2809a968894f6282e",
            catalog.SourceRevision.DropElementsCsvSha256);
        Assert.Equal(632, catalog.Stages.Count);
        Assert.Equal(332, catalog.Stages.Select(stage => stage.DropBoxGroupId).Distinct().Count());
        Assert.Equal(1002, catalog.DropBoxes.Count);
        Assert.Equal(969, catalog.DropElementGroups.Count);
        Assert.Equal(5190, catalog.DropElementGroups.Sum(group => group.Elements.Count));
        Assert.Equal(
            21,
            catalog.DropElementGroups
                .SelectMany(group => group.Elements)
                .Count(element => element.Weight == 0));
        Assert.Equal(320, catalog.ElementTypeCounts[1101]);
        Assert.Equal(3416, catalog.ElementTypeCounts[2201]);
        Assert.Equal(871, catalog.ElementTypeCounts[2202]);
        Assert.Equal(583, catalog.ElementTypeCounts[2501]);
        Assert.All(
            catalog.DropBoxes,
            box =>
            {
                Assert.Equal(0, box.ConditionType);
                Assert.Equal(0, box.ConditionId);
                Assert.Equal(0, box.ConditionValue);
                Assert.Equal(1, box.DropElementPickNum);
            });
        Assert.All(
            catalog.DropElementGroups,
            group => Assert.Contains(group.Elements, element => element.Weight > 0));
    }

    [Fact]
    public void PreservesFifteenStageNormalHardAndVeryHardAssociations()
    {
        var catalog = EventBattleDropCatalog.LoadFromContentRoot(ServerContentRoot);
        var expected = new Dictionary<int, int>
        {
            [5_001_101] = 5_001_111,
            [5_001_102] = 5_001_112,
            [5_001_103] = 5_001_113,
            [5_001_104] = 5_001_114,
            [5_001_105] = 5_001_115,
            [5_001_106] = 5_001_116,
            [5_001_107] = 5_001_117,
            [5_001_108] = 5_001_121,
            [5_001_109] = 5_001_122,
            [5_001_110] = 5_001_123,
            [5_001_111] = 5_001_124,
            [5_001_112] = 5_001_125,
            [5_001_113] = 5_001_131,
            [5_001_114] = 5_001_132,
            [5_001_115] = 5_001_133
        };

        var stages = catalog.Stages
            .Where(stage => expected.ContainsKey(stage.StageId))
            .ToDictionary(stage => stage.StageId, stage => stage.DropBoxGroupId);
        Assert.Equal(expected.Count, stages.Count);
        foreach (var pair in expected)
        {
            Assert.Equal(pair.Value, stages[pair.Key]);
            Assert.NotEmpty(catalog.GetBoxesForStage(pair.Key));
        }
    }

    [Fact]
    public void UsesEmbeddedArtifactWhenContentFileIsAbsent()
    {
        var missingContentRoot = Path.Combine(
            Path.GetTempPath(),
            $"lostflag-event-drop-{Guid.NewGuid():N}");

        var catalog = EventBattleDropCatalog.LoadFromContentRoot(missingContentRoot);

        Assert.Equal(632, catalog.Counts.EventStages);
        Assert.Equal(632, catalog.Stages.Count);
        Assert.True(catalog.TryGetStage(5_001_101, out var stage));
        Assert.Equal(5_001_111, stage!.DropBoxGroupId);
    }

    [Fact]
    public void ExposesReadOnlyCollections()
    {
        var catalog = EventBattleDropCatalog.LoadFromContentRoot(ServerContentRoot);
        var stages = Assert.IsAssignableFrom<IList<OrdinaryMainlineDropStage>>(catalog.Stages);
        var elements = Assert.IsAssignableFrom<IList<OrdinaryMainlineDropElement>>(
            catalog.DropElementGroups[0].Elements);

        Assert.Throws<NotSupportedException>(() =>
            stages.Add(new OrdinaryMainlineDropStage(1, 1)));
        Assert.Throws<NotSupportedException>(() =>
            elements.Add(new OrdinaryMainlineDropElement(1, 1, 1, 2201, 1, 1, 1)));
    }

    [Fact]
    public void EarlyFollowupStagesUseExactClientMasterDropBoxes()
    {
        var catalog = EventBattleDropCatalog.LoadFromContentRoot(ServerContentRoot);

        foreach (var stageId in new[] { 5_007_101, 5_007_201, 5_009_101, 5_011_101, 5_013_101, 5_014_101 })
        {
            Assert.True(catalog.TryGetStage(stageId, out _));
            var boxes = catalog.GetBoxesForStage(stageId);
            Assert.Equal(new[] { 10_000, 800, 100 }, boxes.Select(box => box.Probability));
            Assert.Equal(new[] { stageId * 100 + 1, stageId * 100 + 2, stageId * 100 + 3 },
                boxes.Select(box => box.BoxId));
            foreach (var box in boxes)
            {
                Assert.True(catalog.TryGetElementGroup(box.DropElementGroupId, out var group));
                Assert.All(group!.Elements.Where(element => element.Weight > 0), element =>
                {
                    if (element.ElementType == 2202)
                        Assert.NotEmpty(OrdinaryBattleDropSnapshotPolicy.GetExpeditionRequests(element.AssetId));
                    else if (element.ElementType == 2501)
                        Assert.Contains(element.AssetId, new long[] { 12001, 13001, 22001, 23001, 32001, 33001 });
                    else
                        Assert.True(PlayerAssetPolicy.IsSupported(element.ElementType, element.AssetId));
                });
            }
        }
    }

    [Fact]
    public void LaterFollowupStagesUseExactClientMasterDropBoxes()
    {
        var catalog = EventBattleDropCatalog.LoadFromContentRoot(ServerContentRoot);
        var boxes = catalog.GetBoxesForStage(5_015_101);

        Assert.Equal(3, boxes.Count);
        Assert.Equal(new[] { 10_000, 800, 100 }, boxes.Select(box => box.Probability));
        Assert.Equal(new[] { 5_015_10101, 5_015_10102, 5_015_10103 },
            boxes.Select(box => box.BoxId));
        Assert.All(boxes, box => Assert.Equal(5_015_101, box.DropBoxGroupId));
    }

    private static string ServerContentRoot =>
        Path.Combine(FindProjectRoot(), "src", "LostFlag.Server");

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
}
