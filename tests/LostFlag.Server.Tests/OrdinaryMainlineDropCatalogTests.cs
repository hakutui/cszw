using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class OrdinaryMainlineDropCatalogTests
{
    [Fact]
    public void LoadsExactPublishedMainlineDropMasterSlice()
    {
        var stageLedger = MainlineStageLedgerCatalog.LoadFromContentRoot(ServerContentRoot);
        var catalog = OrdinaryMainlineDropCatalog.LoadFromContentRoot(
            ServerContentRoot,
            stageLedger);

        Assert.Equal("57601", catalog.SourceRevision.DropBoxesMasterVersion);
        Assert.Equal("57601", catalog.SourceRevision.DropElementsMasterVersion);
        Assert.Equal(423, catalog.Stages.Count);
        Assert.Equal(1269, catalog.DropBoxes.Count);
        Assert.Equal(297, catalog.DropElementGroups.Count);
        Assert.Equal(1205, catalog.DropElementGroups.Sum(group => group.Elements.Count));
        // The drop tables now mirror the whole natively published mainline, so the
        // drop stage scope must equal the published scope exactly.
        var stageIds = catalog.Stages.Select(stage => stage.StageId).ToArray();
        Assert.Equal(stageIds.Order(), stageIds);
        Assert.Equal(stageIds.Length, stageIds.Distinct().Count());
        Assert.Equal(
            MainlineReleaseCatalog.PublishedStageIds.Order(),
            stageIds);
        Assert.All(
            stageIds,
            stageId => Assert.True(MainlineReleaseCatalog.IsManagedStage(stageId)));
        Assert.Equal(99, catalog.ElementTypeCounts[1101]);
        Assert.Equal(635, catalog.ElementTypeCounts[2201]);
        Assert.Equal(276, catalog.ElementTypeCounts[2202]);
        Assert.Equal(195, catalog.ElementTypeCounts[2501]);
    }

    /// <summary>
    /// Hard and very-hard mainline stages are part of the published scope, so they must
    /// carry drops too. They previously had no rows at all, which is why hard stages
    /// dropped nothing and a hard skip was rejected as an unavailable stage.
    /// </summary>
    [Theory]
    [InlineData(110120103)]   // hard 1-3
    [InlineData(110120601)]   // hard 6-1
    [InlineData(110130101)]   // very hard 1-1
    [InlineData(110131501)]   // very hard 15-1
    public void HardAndVeryHardStagesCarryDrops(int stageId)
    {
        var stageLedger = MainlineStageLedgerCatalog.LoadFromContentRoot(ServerContentRoot);
        var catalog = OrdinaryMainlineDropCatalog.LoadFromContentRoot(
            ServerContentRoot,
            stageLedger);

        var boxes = catalog.GetBoxesForStage(stageId);

        Assert.Equal(3, boxes.Count);
        Assert.All(
            boxes,
            box => Assert.True(catalog.TryGetElementGroup(box.DropElementGroupId, out _)));
    }

    [Fact]
    public void Q101PreservesNativeBoxAndElementRowsWithoutCrossTypeConfusion()
    {
        var stageLedger = MainlineStageLedgerCatalog.LoadFromContentRoot(ServerContentRoot);
        var catalog = OrdinaryMainlineDropCatalog.LoadFromContentRoot(
            ServerContentRoot,
            stageLedger);

        var boxes = catalog.GetBoxesForStage(110110101);

        Assert.Equal(3, boxes.Count);
        Assert.Equal([10000, 300, 100], boxes.Select(box => box.Probability));
        Assert.All(boxes, box => Assert.Equal(1, box.DropElementPickNum));
        Assert.True(catalog.TryGetElementGroup(100002, out var rareGroup));
        var growthEquipment = Assert.Single(
            rareGroup!.Elements,
            element => element.ElementType == 2501);
        Assert.Equal(12001, growthEquipment.AssetId);
        Assert.Equal(1, growthEquipment.Amount);
        Assert.True(catalog.TryGetElementGroup(100003, out var expeditionGroup));
        var expeditionItem = Assert.Single(expeditionGroup!.Elements);
        Assert.Equal(2202, expeditionItem.ElementType);
        Assert.Equal(13000001, expeditionItem.AssetId);
    }

    [Fact]
    public void EveryPublishedBoxAndElementGroupRemainsReachable()
    {
        var stageLedger = MainlineStageLedgerCatalog.LoadFromContentRoot(ServerContentRoot);
        var catalog = OrdinaryMainlineDropCatalog.LoadFromContentRoot(
            ServerContentRoot,
            stageLedger);
        var reachableBoxIds = new HashSet<int>();
        var reachableElementGroupIds = new HashSet<int>();

        foreach (var stage in catalog.Stages)
        {
            var boxes = catalog.GetBoxesForStage(stage.StageId);
            Assert.NotEmpty(boxes);
            foreach (var box in boxes)
            {
                Assert.True(reachableBoxIds.Add(box.BoxId));
                reachableElementGroupIds.Add(box.DropElementGroupId);
                Assert.True(catalog.TryGetElementGroup(box.DropElementGroupId, out var group));
                Assert.NotNull(group);
                Assert.Contains(group!.Elements, element => element.Weight > 0);
            }
        }

        Assert.Equal(catalog.DropBoxes.Count, reachableBoxIds.Count);
        Assert.Equal(catalog.DropElementGroups.Count, reachableElementGroupIds.Count);
    }

    [Fact]
    public void LoaderRejectsMutationOfImmutableArtifact()
    {
        var source = Path.Combine(
            ServerContentRoot,
            "Content",
            OrdinaryMainlineDropCatalog.FileName);
        var root = Path.Combine(
            Path.GetTempPath(),
            "lostflag-ordinary-drop-tests",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var path = Path.Combine(root, OrdinaryMainlineDropCatalog.FileName);
        try
        {
            var document = JsonNode.Parse(File.ReadAllText(source))!.AsObject();
            document["counts"]!["selected_drop_boxes"] = 566;
            File.WriteAllText(path, document.ToJsonString());
            var stageLedger = MainlineStageLedgerCatalog.LoadFromContentRoot(ServerContentRoot);

            var exception = Assert.Throws<InvalidOperationException>(
                () => OrdinaryMainlineDropCatalog.Load(path, stageLedger));

            Assert.Contains("immutable artifact", exception.Message, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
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
