using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Storage;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class LaunchEventStageCatalogTests
{
    [Fact]
    public void ClosureBindsEveryRecoveredMasterCandidateStageAndAll284PhysicalPackages()
    {
        var events = RecoveredEventCatalog.LoadFromContentRoot(
            Path.Combine(ServerContentRoot, "Content"),
            LaunchEventStageCatalog.CandidateCatalogFileName);
        var closure = LaunchEventStageCatalog.LoadFromContentRoot(Path.Combine(ServerContentRoot, "Content"));

        closure.ValidateAgainst(events);

        Assert.Equal([1, 2, 3, 4, 5], closure.Groups.Select(group => group.EventGroupId));
        Assert.Equal(63, closure.Groups.Sum(group => group.Stages.Count));
        Assert.Equal([15, 9, 15, 9, 15], closure.Groups.Select(group => group.Stages.Count));
        foreach (var group in closure.Groups)
        {
            Assert.True(events.TryGetGroup(group.EventGroupId, out var recovered));
            Assert.NotNull(recovered);
            Assert.Equal(recovered!.EventTopGroupId, group.EventTopGroupId);
            Assert.Equal(recovered.RootEvent.EventId, group.RootEventId);
            Assert.Equal(recovered.Stages.Select(stage => stage.StageId), group.Stages.Select(stage => stage.StageId));
            Assert.True(closure.IsPublishedStageSetClosed(
                group.EventGroupId,
                group.Stages.Select(stage => stage.StageId)));
        }
    }

    [Fact]
    public void ClosureRequiresCompleteGroupFourAndRejectsMissingOrMismatchedGroupSets()
    {
        var closure = LaunchEventStageCatalog.LoadFromContentRoot(Path.Combine(ServerContentRoot, "Content"));
        var groupTwo = Assert.Single(closure.Groups, group => group.EventGroupId == 2);

        Assert.False(closure.IsPublishedStageSetClosed(4, [5004101]));
        Assert.False(closure.IsPublishedStageSetClosed(2, groupTwo.Stages.Take(8).Select(stage => stage.StageId)));
        Assert.False(closure.IsPublishedStageSetClosed(2, [.. groupTwo.Stages.Select(stage => stage.StageId), 5001101]));
        Assert.Equal(
            LaunchEventStagePublicationFailureReason.IncompleteStageSet,
            Assert.Throws<LaunchEventStagePublicationException>(() =>
                closure.ValidatePublishedStages(4, [5004101])).Reason);
        Assert.Equal(
            LaunchEventStagePublicationFailureReason.IncompleteStageSet,
            Assert.Throws<LaunchEventStagePublicationException>(() =>
                closure.ValidatePublishedStages(2, groupTwo.Stages.Take(8).Select(stage => stage.StageId))).Reason);
    }

    [Fact]
    public void ClosureLoaderRejectsAChangedNativeBinding()
    {
        var root = JsonNode.Parse(File.ReadAllText(Path.Combine(
            ServerContentRoot,
            "Content",
            LaunchEventStageCatalog.FileName)))!.AsObject();
        root["groups"]![0]!["stages"]![0]!["enemy_deck_id"] = 1;
        var directory = Path.Combine(Path.GetTempPath(), "lostflag-launch-stage-catalog", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, LaunchEventStageCatalog.FileName);
        try
        {
            File.WriteAllText(path, root.ToJsonString());
            var changed = LaunchEventStageCatalog.Load(path);
            var events = RecoveredEventCatalog.LoadFromContentRoot(Path.Combine(ServerContentRoot, "Content"), LaunchEventStageCatalog.CandidateCatalogFileName);
            Assert.Throws<InvalidOperationException>(() => changed.ValidateAgainst(events));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static string ServerContentRoot => Path.Combine(FindProjectRoot(), "src", "LostFlag.Server");

    private static string FindProjectRoot()
    {
        for (var current = new DirectoryInfo(AppContext.BaseDirectory); current is not null; current = current.Parent)
        {
            if (File.Exists(Path.Combine(current.FullName, "LostFlag.sln")))
            {
                return current.FullName;
            }
        }

        throw new DirectoryNotFoundException("Lost Flag project root was not found.");
    }
}
