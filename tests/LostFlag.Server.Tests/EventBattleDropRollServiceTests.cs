using System.Collections.ObjectModel;
using LostFlag.Server.Application;
using LostFlag.Server.Storage;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class EventBattleDropRollServiceTests
{
    [Fact]
    public void RetrospectivePracticeHasAnEmptyFrozenDropAndRejectsForgedRewards()
    {
        var catalog = CreateCatalog();
        var random = new SequenceRandomSource([]);
        var snapshot = new EventBattleDropRollService(catalog, random).Roll(5093101);
        random.AssertExhausted();
        Assert.Empty(snapshot.Grants);
        Assert.Null(snapshot.EventBonus);
        Assert.True(EventBattleDropSnapshotPolicy.IsComplete(snapshot, 5093101, catalog));
        Assert.False(EventBattleDropSnapshotPolicy.IsComplete(snapshot with
        { MainlineCoinGuaranteeRevision = OrdinaryBattleDropSnapshotPolicy.CoinGuaranteeRevision }, 5093101, catalog));
        Assert.False(EventBattleDropSnapshotPolicy.IsComplete(snapshot with
        {
            Grants = [new OrdinaryBattleDropGrant(1, 1, 1, 1101, 0, 1, null)]
        }, 5093101, catalog));
        Assert.False(EventBattleDropSnapshotPolicy.IsComplete(snapshot with
        {
            EventBonus = new EventBattleBonusDropSnapshot(FollowupEventBonusCatalog.Revision, 1, 0)
        }, 5093101, catalog));
        Assert.False(EventBattleDropSnapshotPolicy.IsComplete(snapshot, 5093102, catalog));
    }

    [Fact]
    public void EveryPositiveWeightElementInAllSupportedStagesCanBeRolledAndSettled()
    {
        var catalog = CreateCatalog();
        Assert.Equal(632, catalog.Stages.Count);
        foreach (var stage in catalog.Stages)
        {
            foreach (var box in catalog.GetBoxesForStage(stage.StageId))
            {
                foreach (var element in GetGroup(catalog, box).Elements.Where(e => e.Weight > 0))
                {
                    var snapshot = Roll(catalog, stage.StageId, box.BoxId, 0, element.ElementId);
                    var grant = Assert.Single(snapshot.Grants, g => g.BoxId == box.BoxId);
                    Assert.Equal(element.AssetId, grant.AnyId);
                    Assert.Equal(element.Amount, grant.AnyNum);
                    Assert.True(EventBattleDropSnapshotPolicy.IsComplete(snapshot, stage.StageId, catalog));
                    if (grant.AnyType == 2202)
                    {
                        Assert.Contains(grant.ExpeditionRequestId!.Value,
                            OrdinaryBattleDropSnapshotPolicy.GetExpeditionRequests(grant.AnyId));
                    }
                }
            }
        }
        Assert.False(catalog.TryGetStage(5_002_101, out _));
    }

    [Fact]
    public void ProbabilityThresholdIsExclusiveForEachIndependentBox()
    {
        var catalog = CreateCatalog();
        var targetBox = catalog.DropBoxes.First(box => box.Probability < 10_000);
        var stageId = catalog.Stages.First(stage =>
            stage.DropBoxGroupId == targetBox.DropBoxGroupId).StageId;
        var targetElement = GetGroup(catalog, targetBox)
            .Elements.First(element => element.Weight > 0);

        var success = Roll(
            catalog,
            stageId,
            targetBox.BoxId,
            targetBox.Probability - 1,
            targetElement.ElementId);
        var failure = Roll(
            catalog,
            stageId,
            targetBox.BoxId,
            targetBox.Probability,
            targetElementId: null);

        Assert.Contains(success.Grants, grant => grant.BoxId == targetBox.BoxId);
        Assert.DoesNotContain(failure.Grants, grant => grant.BoxId == targetBox.BoxId);
        Assert.True(EventBattleDropSnapshotPolicy.IsComplete(success, stageId, catalog));
        Assert.True(EventBattleDropSnapshotPolicy.IsComplete(failure, stageId, catalog));
    }

    [Theory]
    [InlineData(5_001_101, 500111101, 30000102, 1101, 0, 300, null)]
    [InlineData(5_001_101, 500111101, 30000101, 2201, 3000001, 1, null)]
    [InlineData(5_001_108, 500112102, 30000501, 2201, 4000101, 2, null)]
    [InlineData(5_001_101, 500111102, 30000202, 2501, 12001, 1, null)]
    [InlineData(5_001_101, 500111102, 30000203, 2501, 22001, 1, null)]
    [InlineData(5_001_113, 500113102, 30000806, 2501, 32001, 1, null)]
    [InlineData(5_001_101, 500111103, 30000301, 2202, 13000001, 1, 1)]
    public void PreservesExactAssetTypeIdAndQuantity(
        int stageId,
        int boxId,
        int elementId,
        int expectedType,
        long expectedId,
        int expectedAmount,
        int? expectedExpeditionRequestId)
    {
        var catalog = CreateCatalog();
        var snapshot = Roll(
            catalog,
            stageId,
            boxId,
            probabilityRoll: 0,
            targetElementId: elementId);
        var grant = Assert.Single(snapshot.Grants, candidate =>
            candidate.BoxId == boxId && candidate.ElementId == elementId);

        Assert.Equal(expectedType, grant.AnyType);
        Assert.Equal(expectedId, grant.AnyId);
        Assert.Equal(expectedAmount, grant.AnyNum);
        Assert.Equal(expectedExpeditionRequestId, grant.ExpeditionRequestId);
        Assert.True(EventBattleDropSnapshotPolicy.IsComplete(snapshot, stageId, catalog));
    }

    [Fact]
    public void ZeroWeightElementCannotBeSelectedOrAccepted()
    {
        const int stageId = 5_001_108;
        const int boxId = 500112103;
        const int positiveElementId = 30000601;
        const int zeroWeightElementId = 30000603;
        var catalog = CreateCatalog();
        var snapshot = Roll(
            catalog,
            stageId,
            boxId,
            probabilityRoll: 0,
            targetElementId: positiveElementId);
        Assert.DoesNotContain(snapshot.Grants, grant => grant.ElementId == zeroWeightElementId);

        var grantIndex = snapshot.Grants
            .Select((grant, index) => (grant, index))
            .Single(pair => pair.grant.BoxId == boxId)
            .index;
        var forgedGrants = snapshot.Grants.Select(grant => grant with { }).ToArray();
        forgedGrants[grantIndex] = forgedGrants[grantIndex] with
        {
            ElementId = zeroWeightElementId,
            AnyType = 2202,
            AnyId = 13_000_003,
            AnyNum = 1,
            ExpeditionRequestId = 17
        };
        var forged = snapshot with
        {
            Grants = new ReadOnlyCollection<OrdinaryBattleDropGrant>(forgedGrants)
        };

        Assert.False(EventBattleDropSnapshotPolicy.IsComplete(forged, stageId, catalog));
    }

    [Fact]
    public void RejectsWrongStageRevisionDuplicateAmountAndMissingGuaranteedBox()
    {
        const int stageId = 5_001_101;
        var catalog = CreateCatalog();
        var snapshot = Roll(
            catalog,
            stageId,
            targetBoxId: 500111102,
            probabilityRoll: 0,
            targetElementId: 30000202);
        Assert.True(EventBattleDropSnapshotPolicy.IsComplete(snapshot, stageId, catalog));

        Assert.False(EventBattleDropSnapshotPolicy.IsComplete(
            snapshot with { SchemaVersion = "wrong" },
            stageId,
            catalog));
        Assert.False(EventBattleDropSnapshotPolicy.IsComplete(
            snapshot with { RuleRevision = "wrong" },
            stageId,
            catalog));
        Assert.False(EventBattleDropSnapshotPolicy.IsComplete(
            snapshot with { MasterRevision = "wrong" },
            stageId,
            catalog));
        Assert.False(EventBattleDropSnapshotPolicy.IsComplete(
            snapshot with { StageId = 5_001_102 },
            stageId,
            catalog));
        Assert.False(EventBattleDropSnapshotPolicy.IsComplete(
            snapshot,
            5_001_102,
            catalog));

        var duplicate = snapshot with
        {
            Grants = new ReadOnlyCollection<OrdinaryBattleDropGrant>(
                snapshot.Grants
                    .Append(snapshot.Grants[0] with { Ordinal = snapshot.Grants.Count + 1 })
                    .ToArray())
        };
        Assert.False(EventBattleDropSnapshotPolicy.IsComplete(duplicate, stageId, catalog));

        var wrongAmount = snapshot with
        {
            Grants = new ReadOnlyCollection<OrdinaryBattleDropGrant>(
                snapshot.Grants
                    .Select((grant, index) => index == 0
                        ? grant with { AnyNum = grant.AnyNum + 1 }
                        : grant with { })
                    .ToArray())
        };
        Assert.False(EventBattleDropSnapshotPolicy.IsComplete(wrongAmount, stageId, catalog));

        var guaranteedBoxIds = catalog.GetBoxesForStage(stageId)
            .Where(box => box.Probability == 10_000)
            .Select(box => box.BoxId)
            .ToHashSet();
        var withoutGuaranteed = snapshot with
        {
            Grants = new ReadOnlyCollection<OrdinaryBattleDropGrant>(
                snapshot.Grants
                    .Where(grant => !guaranteedBoxIds.Contains(grant.BoxId))
                    .Select((grant, index) => grant with { Ordinal = index + 1 })
                    .ToArray())
        };
        Assert.False(EventBattleDropSnapshotPolicy.IsComplete(
            withoutGuaranteed,
            stageId,
            catalog));
    }

    [Fact]
    public void CanRollOnlyCataloguedEventStagesAndCloneIsIndependent()
    {
        var catalog = CreateCatalog();
        var service = new EventBattleDropRollService(
            catalog,
            new SequenceRandomSource([]));

        Assert.True(service.CanRoll(5_001_101));
        Assert.False(service.CanRoll(110_110_101));
        Assert.Throws<ArgumentOutOfRangeException>(() => service.Roll(110_110_101));

        var snapshot = Roll(
            catalog,
            5_001_101,
            targetBoxId: 500111101,
            probabilityRoll: 0,
            targetElementId: 30000102);
        var clone = EventBattleDropSnapshotPolicy.Clone(snapshot);
        Assert.Equal(snapshot.SchemaVersion, clone.SchemaVersion);
        Assert.Equal(snapshot.RuleRevision, clone.RuleRevision);
        Assert.Equal(snapshot.MasterRevision, clone.MasterRevision);
        Assert.Equal(snapshot.StageId, clone.StageId);
        Assert.Equal(snapshot.Grants.ToArray(), clone.Grants.ToArray());
        Assert.NotSame(snapshot.Grants, clone.Grants);
    }

    private static OrdinaryBattleDropSnapshot Roll(
        EventBattleDropCatalog catalog,
        int stageId,
        int targetBoxId,
        int probabilityRoll,
        int? targetElementId)
    {
        var random = new SequenceRandomSource(
            BuildRandomSequence(
                catalog,
                stageId,
                targetBoxId,
                probabilityRoll,
                targetElementId));
        var snapshot = new EventBattleDropRollService(catalog, random).Roll(stageId);
        random.AssertExhausted();
        return snapshot;
    }

    private static int[] BuildRandomSequence(
        EventBattleDropCatalog catalog,
        int stageId,
        int targetBoxId,
        int targetProbabilityRoll,
        int? targetElementId)
    {
        var values = new List<int>();
        foreach (var box in catalog.GetBoxesForStage(stageId))
        {
            var probabilityRoll = box.BoxId == targetBoxId
                ? targetProbabilityRoll
                : box.Probability == 10_000
                    ? 0
                    : box.Probability;
            values.Add(probabilityRoll);
            if (probabilityRoll >= box.Probability)
            {
                continue;
            }

            var group = GetGroup(catalog, box);
            var element = box.BoxId == targetBoxId && targetElementId is int elementId
                ? group.Elements.Single(candidate => candidate.ElementId == elementId)
                : group.Elements.First(candidate => candidate.Weight > 0);
            Assert.True(element.Weight > 0);
            values.Add(group.Elements
                .Where(candidate => candidate.Weight > 0)
                .TakeWhile(candidate => candidate.ElementId != element.ElementId)
                .Sum(candidate => candidate.Weight));
            if (element.ElementType == 2202)
            {
                values.Add(0);
            }
        }

        return values.ToArray();
    }

    private static OrdinaryMainlineDropElementGroup GetGroup(
        EventBattleDropCatalog catalog,
        OrdinaryMainlineDropBox box)
    {
        Assert.True(catalog.TryGetElementGroup(box.DropElementGroupId, out var group));
        return Assert.IsType<OrdinaryMainlineDropElementGroup>(group);
    }

    private static EventBattleDropCatalog CreateCatalog() =>
        EventBattleDropCatalog.LoadFromContentRoot(ServerContentRoot);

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

    private sealed class SequenceRandomSource(IEnumerable<int> values) :
        IEventBattleDropRandomSource
    {
        private readonly Queue<int> remaining = new(values);

        public int GetInt32(int exclusiveUpperBound) =>
            remaining.Count > 0
                ? remaining.Dequeue()
                : throw new InvalidOperationException(
                    "The deterministic event drop random sequence is empty.");

        public void AssertExhausted() => Assert.Empty(remaining);
    }
}
