using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Storage;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class EventNativeCombatDependencyLedgerCatalogTests
{
    [Fact]
    public void DefaultV1ArtifactMatchesRecoveredEventOneAndFiveStagePublicationSplit()
    {
        var events = RecoveredEventCatalog.LoadFromContentRoot(ServerCatalogContentRoot);
        var catalog = EventNativeCombatDependencyLedgerCatalog.LoadFromContentRoot(
            ServerContentRoot,
            events);

        Assert.Equal(
            [5001101, 5001102, 5001103, 5001104, 5001105, 5001106, 5001107, 5001108, 5001109, 5001110],
            catalog.CandidateStageIds);
        Assert.Equal([5001101, 5001102, 5001103, 5001104, 5001105], catalog.RuntimePublishedStageIds);
        Assert.Equal([5001106, 5001107, 5001108, 5001109, 5001110], catalog.PendingStageIds);
        Assert.Equal(19, catalog.SourceRevision.MasterPackages.Count);
        Assert.Equal(10, catalog.Counts["event_catalog_master_exact_matches"]);
        Assert.True(catalog.IsPublishedStageSetClosed(
            EventNativeCombatDependencyLedgerCatalog.EventGroupId,
            catalog.RuntimePublishedStageIds));

        Assert.True(events.TryGetGroup(1, out var eventOne));
        Assert.NotNull(eventOne);
        Assert.Equal(11, eventOne!.RootEvent.EventId);

        foreach (var recoveredStage in eventOne.Stages.Where(stage =>
                     catalog.CandidateStageIds.Contains(stage.StageId)))
        {
            Assert.True(catalog.TryGetMasterCompleteStage(
                EventNativeCombatDependencyLedgerCatalog.EventGroupId,
                recoveredStage.StageId,
                out var masterStage));
            Assert.NotNull(masterStage);
            Assert.Equal(recoveredStage.EventStageId, masterStage!.EventStageId);
            Assert.Equal(recoveredStage.StageNo, masterStage.StageNo);
            Assert.Equal(recoveredStage.StageType, masterStage.StageType);
            Assert.Equal(recoveredStage.Cost, masterStage.Cost);
            Assert.Equal(
                recoveredStage.RawUnlockConditionTuples,
                masterStage.RawUnlockConditionTuples);
            Assert.Equal(recoveredStage.EnemyDeck.EnemyDeckId, masterStage.EnemyDeck.EnemyDeckId);
            Assert.Equal(recoveredStage.EnemyDeck.Slots, masterStage.EnemyDeck.Slots);
        }
    }

    [Fact]
    public void ExplicitTenStageArtifactMatchesRecoveredEventOneAndUsesTheTenStagePartition()
    {
        var events = RecoveredEventCatalog.LoadFromContentRoot(ServerCatalogContentRoot);
        var fromContentRoot = EventNativeCombatDependencyLedgerCatalog.LoadFromContentRoot(
            ServerContentRoot,
            events,
            EventNativeCombatDependencyLedgerCatalog.TenStageFileName);
        var loadedDirectly = EventNativeCombatDependencyLedgerCatalog.Load(
            Path.Combine(
                ServerContentRoot,
                "Content",
                EventNativeCombatDependencyLedgerCatalog.TenStageFileName),
            events);

        Assert.Equal(
            [5001101, 5001102, 5001103, 5001104, 5001105, 5001106, 5001107, 5001108, 5001109, 5001110],
            fromContentRoot.RuntimePublishedStageIds);
        Assert.Empty(fromContentRoot.PendingStageIds);
        Assert.Equal(fromContentRoot.RuntimePublishedStageIds, loadedDirectly.RuntimePublishedStageIds);
        Assert.Equal(fromContentRoot.PendingStageIds, loadedDirectly.PendingStageIds);
        Assert.True(fromContentRoot.IsPublishedStageSetClosed(
            EventNativeCombatDependencyLedgerCatalog.EventGroupId,
            fromContentRoot.RuntimePublishedStageIds));
    }

    [Fact]
    public void PublishedSubsetIsRejectedWhileAnEmptyStoryOnlySetIsAccepted()
    {
        var catalog = LoadCatalog();
        var subset = new[] { 5001101, 5001103, 5001105 };

        var exception = Assert.Throws<EventNativeCombatPublicationException>(() =>
            catalog.ValidatePublishedStages(
                EventNativeCombatDependencyLedgerCatalog.EventGroupId,
                subset));

        Assert.Equal(
            EventNativeCombatPublicationFailureReason.IncompleteStageSet,
            exception.Reason);
        Assert.False(catalog.IsPublishedStageSetClosed(
            EventNativeCombatDependencyLedgerCatalog.EventGroupId,
            subset));
        catalog.ValidatePublishedStages(
            EventNativeCombatDependencyLedgerCatalog.EventGroupId,
            []);
    }

    [Fact]
    public void PublishedValidationUsesStableReasonsForPendingAndOutsideLedgerStages()
    {
        var catalog = LoadCatalog();

        var pendingException = Assert.Throws<EventNativeCombatPublicationException>(() =>
            catalog.ValidatePublishedStages(
                EventNativeCombatDependencyLedgerCatalog.EventGroupId,
                [5001106]));
        Assert.Equal(
            EventNativeCombatPublicationFailureReason.PendingStage,
            pendingException.Reason);

        var outsideStageException = Assert.Throws<EventNativeCombatPublicationException>(() =>
            catalog.ValidatePublishedStages(
                EventNativeCombatDependencyLedgerCatalog.EventGroupId,
                [5001111]));
        Assert.Equal(
            EventNativeCombatPublicationFailureReason.OutsideLedgerScope,
            outsideStageException.Reason);

        var groupException = Assert.Throws<EventNativeCombatPublicationException>(() =>
            catalog.ValidatePublishedStages(2, [5001101]));
        Assert.Equal(
            EventNativeCombatPublicationFailureReason.OutsideLedgerScope,
            groupException.Reason);
        Assert.False(catalog.TryGetMasterCompleteStage(2, 5001101, out _));
        Assert.False(catalog.IsPublishedStageSetClosed(2, catalog.RuntimePublishedStageIds));
    }

    [Fact]
    public void PublishedValidationAndClosureRejectDuplicateRuntimeStage()
    {
        var catalog = LoadCatalog();
        var duplicateFirstFive = new[]
        {
            5001101, 5001102, 5001103, 5001104, 5001105, 5001101
        };

        var exception = Assert.Throws<EventNativeCombatPublicationException>(() =>
            catalog.ValidatePublishedStages(
                EventNativeCombatDependencyLedgerCatalog.EventGroupId,
                duplicateFirstFive));

        Assert.Equal(
            EventNativeCombatPublicationFailureReason.DuplicateStage,
            exception.Reason);
        Assert.False(catalog.IsPublishedStageSetClosed(
            EventNativeCombatDependencyLedgerCatalog.EventGroupId,
            duplicateFirstFive));
    }

    [Fact]
    public void TenStagePublicationAllowsStoryOnlyOrAllTenAndRejectsEveryOtherSet()
    {
        var catalog = LoadCatalog(EventNativeCombatDependencyLedgerCatalog.TenStageFileName);
        var allTenStages = catalog.RuntimePublishedStageIds.ToArray();

        catalog.ValidatePublishedStages(
            EventNativeCombatDependencyLedgerCatalog.EventGroupId,
            []);
        catalog.ValidatePublishedStages(
            EventNativeCombatDependencyLedgerCatalog.EventGroupId,
            allTenStages);
        Assert.False(catalog.IsPublishedStageSetClosed(
            EventNativeCombatDependencyLedgerCatalog.EventGroupId,
            []));

        var subsetException = Assert.Throws<EventNativeCombatPublicationException>(() =>
            catalog.ValidatePublishedStages(
                EventNativeCombatDependencyLedgerCatalog.EventGroupId,
                allTenStages[..^1]));
        Assert.Equal(
            EventNativeCombatPublicationFailureReason.IncompleteStageSet,
            subsetException.Reason);

        var unknownException = Assert.Throws<EventNativeCombatPublicationException>(() =>
            catalog.ValidatePublishedStages(
                EventNativeCombatDependencyLedgerCatalog.EventGroupId,
                [.. allTenStages, 5001111]));
        Assert.Equal(
            EventNativeCombatPublicationFailureReason.OutsideLedgerScope,
            unknownException.Reason);

        var duplicateException = Assert.Throws<EventNativeCombatPublicationException>(() =>
            catalog.ValidatePublishedStages(
                EventNativeCombatDependencyLedgerCatalog.EventGroupId,
                [.. allTenStages, 5001101]));
        Assert.Equal(
            EventNativeCombatPublicationFailureReason.DuplicateStage,
            duplicateException.Reason);
    }

    [Fact]
    public void LoaderRejectsCandidateStageMovedToAnotherEventGroup()
    {
        var root = JsonNode.Parse(File.ReadAllText(Path.Combine(
            ServerContentRoot,
            "Content",
            RecoveredEventCatalog.FileName)))!.AsObject();
        var groups = root["events"]!.AsArray();
        var eventOneStages = FindGroup(groups, 1)["stages"]!.AsArray();
        var eventTwoStages = FindGroup(groups, 2)["stages"]!.AsArray();
        var eventOneCandidate = eventOneStages.Single(stage =>
            stage!["stage_id"]!.GetValue<int>() == 5001101)!;
        var eventTwoStage = eventTwoStages[0]!;

        eventOneStages.Remove(eventOneCandidate);
        eventTwoStages.Remove(eventTwoStage);
        eventOneStages.Add(eventTwoStage);
        eventTwoStages.Add(eventOneCandidate);

        var rootPath = Path.Combine(
            Path.GetTempPath(),
            "lostflag-event-native-combat-ledger-tests",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(rootPath);
        var path = Path.Combine(rootPath, RecoveredEventCatalog.FileName);
        try
        {
            File.WriteAllText(path, root.ToJsonString());
            var events = RecoveredEventCatalog.Load(path);

            Assert.True(events.TryGetStage(5001101, out _));
            Assert.DoesNotContain(FindGroup(events, 1).Stages, stage => stage.StageId == 5001101);
            Assert.Contains(FindGroup(events, 2).Stages, stage => stage.StageId == 5001101);

            var exception = Assert.Throws<InvalidOperationException>(() =>
                EventNativeCombatDependencyLedgerCatalog.LoadFromContentRoot(
                    ServerContentRoot,
                    events));

            Assert.Contains("recovered Event 1 identity", exception.Message, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(rootPath, recursive: true);
        }
    }

    [Fact]
    public void LoaderRejectsArtifactTamper()
    {
        var source = Path.Combine(
            ServerContentRoot,
            "Content",
            EventNativeCombatDependencyLedgerCatalog.FileName);
        var root = Path.Combine(
            Path.GetTempPath(),
            "lostflag-event-native-combat-ledger-tests",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var path = Path.Combine(root, EventNativeCombatDependencyLedgerCatalog.FileName);
        try
        {
            File.WriteAllBytes(path, File.ReadAllBytes(source).Concat(new byte[] { 0 }).ToArray());

            var exception = Assert.Throws<InvalidOperationException>(() =>
                EventNativeCombatDependencyLedgerCatalog.Load(
                    path,
                    RecoveredEventCatalog.LoadFromContentRoot(ServerCatalogContentRoot)));

            Assert.Contains("approved artifact", exception.Message, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void LoaderRejectsAnyFileNameOtherThanTheApprovedV1OrV2Artifacts()
    {
        var exception = Assert.Throws<InvalidOperationException>(() =>
            EventNativeCombatDependencyLedgerCatalog.LoadFromContentRoot(
                ServerContentRoot,
                RecoveredEventCatalog.LoadFromContentRoot(ServerCatalogContentRoot),
                "event-native-combat-dependency-ledger-740-v3.json"));

        Assert.Contains("approved artifact", exception.Message, StringComparison.Ordinal);
    }

    private static EventNativeCombatDependencyLedgerCatalog LoadCatalog(string? fileName = null) =>
        EventNativeCombatDependencyLedgerCatalog.LoadFromContentRoot(
            ServerContentRoot,
            RecoveredEventCatalog.LoadFromContentRoot(ServerCatalogContentRoot),
            fileName);

    private static JsonObject FindGroup(JsonArray groups, int eventGroupId) =>
        groups.Select(group => group!.AsObject())
            .Single(group => group["event_group_id"]!.GetValue<int>() == eventGroupId);

    private static RecoveredEventGroup FindGroup(
        RecoveredEventCatalog catalog,
        int eventGroupId)
    {
        Assert.True(catalog.TryGetGroup(eventGroupId, out var group));
        return Assert.IsType<RecoveredEventGroup>(group);
    }

    private static string ServerContentRoot =>
        Path.Combine(FindProjectRoot(), "src", "LostFlag.Server");

    private static string ServerCatalogContentRoot =>
        Path.Combine(ServerContentRoot, "Content");

    private static string FindProjectRoot()
    {
        foreach (var startingDirectory in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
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
