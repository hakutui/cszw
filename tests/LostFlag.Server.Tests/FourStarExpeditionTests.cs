using System.Text.Json;
using LostFlag.Server.Application;
using LostFlag.Server.Storage;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class FourStarExpeditionTests
{
    [Fact]
    public void FourStarDrawingMapsToFourEqualRequestsWithExactFixedTerms()
    {
        Assert.Equal(
            "expedition-permanent/v1",
            PermanentExpeditionRewardPolicy.RewardComponentRevision);
        Assert.Equal(
            [25, 26, 27, 28],
            OrdinaryBattleDropSnapshotPolicy.GetExpeditionRequests(13_000_029));

        for (var requestId = 1;
             requestId < ExpeditionRequestCompatibilityPolicy.FourStarFirstRequestId;
             requestId++)
        {
            Assert.True(ExpeditionRequestCompatibilityPolicy.IsSupported(requestId));
            var legacyGrants = PermanentExpeditionRewardPolicy.CreateGrants(
                900,
                Guid.NewGuid(),
                DateTimeOffset.Parse("2026-09-30T00:00:00Z"),
                requestId);
            Assert.All(
                legacyGrants,
                grant => Assert.Equal(PermanentExpeditionPolicy.RequestId, grant.SourceId));
        }

        foreach (var requestId in OrdinaryBattleDropSnapshotPolicy
                     .GetExpeditionRequests(13_000_029))
        {
            Assert.True(ExpeditionRequestCompatibilityPolicy.IsSupported(requestId));
            Assert.Equal(
                43_200,
                ExpeditionRequestCompatibilityPolicy.ResolveDurationSeconds(requestId));
            Assert.Equal(
                56_000,
                ExpeditionRequestCompatibilityPolicy.ResolveRecommendedStrength(requestId));

            var reward = PermanentExpeditionRewardPolicy.ResolveFixedReward(requestId);
            Assert.Equal(3_200, reward.OrdinaryCoin);
            Assert.Equal(640, reward.UnitExp);
            Assert.Equal(3_200, reward.ConquestPoint);
            Assert.Equal(30_000_020, reward.ItemId);
            Assert.Equal(1, reward.ItemAmount);

            var grants = PermanentExpeditionRewardPolicy.CreateGrants(
                901,
                Guid.NewGuid(),
                DateTimeOffset.Parse("2026-09-30T00:00:00Z"),
                requestId);
            Assert.Equal(3, grants.Count);
            Assert.All(grants, grant => Assert.Equal(requestId, grant.SourceId));
            Assert.Contains(grants, grant =>
                grant.AssortmentType == FirstNormalStageSettlementPolicy.OrdinaryCoinAssortmentType &&
                grant.AssetId == 0 &&
                grant.Delta == 3_200);
            Assert.Contains(grants, grant =>
                grant.AssortmentType == FirstNormalStageSettlementPolicy.ItemAssortmentType &&
                grant.AssetId == 30_000_020 &&
                grant.Delta == 1);
            Assert.Contains(grants, grant =>
                grant.AssortmentType == PlayerAssetPolicy.ConquestPointAssortmentType &&
                grant.AssetId == 0 &&
                grant.Delta == 3_200);
        }

        Assert.False(ExpeditionRequestCompatibilityPolicy.IsSupported(29));
        Assert.Throws<InvalidOperationException>(() =>
            PermanentExpeditionRewardPolicy.ResolveFixedReward(29));
    }

    [Fact]
    public void EveryPositiveWeightMainlineElementCanBeRolledAtItsWeightBoundary()
    {
        var catalog = CreateCatalog();
        var sawFourStarDrawing = false;

        foreach (var stage in catalog.Stages)
        {
            foreach (var box in catalog.GetBoxesForStage(stage.StageId))
            {
                foreach (var element in GetGroup(catalog, box).Elements.Where(candidate =>
                             candidate.Weight > 0))
                {
                    var snapshot = Roll(
                        catalog,
                        stage.StageId,
                        box.BoxId,
                        element.ElementId,
                        expeditionRequestRoll: 0);
                    var grant = Assert.Single(snapshot.Grants, candidate =>
                        candidate.BoxId == box.BoxId &&
                        candidate.ElementId == element.ElementId);

                    Assert.Equal(element.ElementType, grant.AnyType);
                    Assert.Equal(element.AssetId, grant.AnyId);
                    Assert.Equal(element.Amount, grant.AnyNum);
                    Assert.True(OrdinaryBattleDropSnapshotPolicy.IsComplete(
                        snapshot,
                        stage.StageId,
                        catalog));
                    if (grant.AnyType == 2202)
                    {
                        Assert.Contains(
                            grant.ExpeditionRequestId!.Value,
                            OrdinaryBattleDropSnapshotPolicy.GetExpeditionRequests(grant.AnyId));
                    }

                    sawFourStarDrawing |= grant.AnyId == 13_000_029;
                }
            }
        }

        Assert.True(sawFourStarDrawing);
    }

    [Fact]
    public async Task InMemoryMainlineDropCreatesAndSettlesFourStarRequestOnce()
    {
        const long userId = 902;
        var startedAtUtc = DateTimeOffset.Parse("2026-09-30T01:00:00Z");
        var catalog = CreateCatalog();
        var target = (
            from stage in catalog.Stages
            from box in catalog.GetBoxesForStage(stage.StageId)
            from element in GetGroup(catalog, box).Elements
            where element.Weight > 0 &&
                element.ElementType == 2202 &&
                element.AssetId == 13_000_029
            select (stage.StageId, Box: box, Element: element)).First();
        var snapshot = Roll(
            catalog,
            target.StageId,
            target.Box.BoxId,
            target.Element.ElementId,
            expeditionRequestRoll: 3);
        var ledger = MainlineStageLedgerCatalog.LoadFromContentRoot(ServerContentRoot);
        var store = new InMemoryBattleSettlementStore(
            mainlineStageLedger: ledger,
            ordinaryMainlineDropCatalog: catalog);

        var start = await store.StartAsync(
            userId,
            "four-star-drop-session",
            target.StageId,
            [new BattleDeckPositionSnapshot(1, 101)],
            "four-star-drop-start",
            startedAtUtc,
            CancellationToken.None,
            dropSnapshotFactory: () => snapshot);
        Assert.Equal(PersistentBattleTicketStartStatus.Created, start.Status);
        Assert.NotNull(start.TicketId);

        var battleFinish = await store.FinishAsync(
            userId,
            "four-star-drop-session",
            start.TicketId!.Value,
            "four-star-drop-finish",
            1,
            startedAtUtc.AddSeconds(1),
            _ => "{\"ok\":true}",
            CancellationToken.None);
        Assert.Equal(PersistentBattleFinishStatus.Completed, battleFinish.Status);

        var offered = (await store.ListAsync(
                userId,
                startedAtUtc.AddSeconds(1),
                CancellationToken.None))
            .Single(state => state.DrawingItemId == 13_000_029);
        Assert.Equal(28, offered.RequestId);
        Assert.Equal(43_200, offered.DurationSeconds);
        Assert.Equal(ExpeditionLifecycleStatus.Before, offered.Status);

        var acceptedAtUtc = startedAtUtc.AddSeconds(2);
        var accepted = await store.AcceptAsync(
            new ExpeditionAcceptCommand(
                userId,
                offered.AuthId,
                1,
                "[]",
                "four-star-accept",
                RewardReleaseCatalog.Revision,
                acceptedAtUtc),
            CancellationToken.None);
        Assert.Equal(56_000, accepted.State.Strength);
        Assert.Equal(43_200, accepted.State.DurationSeconds);
        Assert.Equal(acceptedAtUtc.AddSeconds(43_200), accepted.State.EndAtUtc);

        var before = await store.GetAssetsAsync(userId, CancellationToken.None);
        var finishedAtUtc = accepted.State.EndAtUtc;
        var finishCommand = new ExpeditionFinishCommand(
            userId,
            offered.AuthId,
            "four-star-finish",
            RewardReleaseCatalog.Revision,
            finishedAtUtc,
            outcome => JsonSerializer.Serialize(new
            {
                request_id = outcome.State.RequestId,
                ordinary_coin = outcome.AfterAssets.OrdinaryCoin,
                conquest_point = outcome.AfterAssets.ConquestPoint
            }));
        var finish = await store.FinishAsync(finishCommand, CancellationToken.None);
        var replay = await store.FinishAsync(
            finishCommand with { FinishedAtUtc = finishedAtUtc.AddSeconds(1) },
            CancellationToken.None);

        Assert.False(finish.Replayed);
        Assert.True(replay.Replayed);
        Assert.Equal(finish.ResponseJson, replay.ResponseJson);
        var after = await store.GetAssetsAsync(userId, CancellationToken.None);
        Assert.Equal(3_200, after.OrdinaryCoin - before.OrdinaryCoin);
        Assert.Equal(3_200, after.ConquestPoint - before.ConquestPoint);
        Assert.Equal(
            1,
            FindItemAmount(after, 30_000_020) - FindItemAmount(before, 30_000_020));

        var rewardLedger = (await store.ListAssetLedgerAsync(userId, CancellationToken.None))
            .Where(entry => entry.SourceKind == "expedition")
            .ToArray();
        Assert.Equal(3, rewardLedger.Length);
        Assert.All(rewardLedger, entry => Assert.Equal(28, entry.SourceId));
    }

    private static long FindItemAmount(PlayerAssetBalances assets, long itemId) =>
        assets.Items.SingleOrDefault(item => item.ItemId == itemId)?.Amount ?? 0;

    private static OrdinaryBattleDropSnapshot Roll(
        OrdinaryMainlineDropCatalog catalog,
        int stageId,
        int targetBoxId,
        int targetElementId,
        int expeditionRequestRoll)
    {
        var random = new SequenceRandomSource(BuildRandomSequence(
            catalog,
            stageId,
            targetBoxId,
            targetElementId,
            expeditionRequestRoll));
        var snapshot = new OrdinaryBattleDropRollService(catalog, random).Roll(stageId);
        random.AssertExhausted();
        return snapshot;
    }

    private static int[] BuildRandomSequence(
        OrdinaryMainlineDropCatalog catalog,
        int stageId,
        int targetBoxId,
        int targetElementId,
        int expeditionRequestRoll)
    {
        var values = new List<int>();
        foreach (var box in catalog.GetBoxesForStage(stageId))
        {
            var probabilityRoll = box.BoxId == targetBoxId || box.Probability == 10_000
                ? 0
                : box.Probability;
            values.Add(probabilityRoll);
            if (probabilityRoll >= box.Probability)
            {
                continue;
            }

            var group = GetGroup(catalog, box);
            var element = box.BoxId == targetBoxId
                ? group.Elements.Single(candidate => candidate.ElementId == targetElementId)
                : group.Elements.First(candidate => candidate.Weight > 0);
            values.Add(group.Elements
                .Where(candidate => candidate.Weight > 0)
                .TakeWhile(candidate => candidate.ElementId != element.ElementId)
                .Sum(candidate => candidate.Weight));
            if (element.ElementType == 2202)
            {
                values.Add(box.BoxId == targetBoxId ? expeditionRequestRoll : 0);
            }
        }

        return values.ToArray();
    }

    private static OrdinaryMainlineDropElementGroup GetGroup(
        OrdinaryMainlineDropCatalog catalog,
        OrdinaryMainlineDropBox box)
    {
        Assert.True(catalog.TryGetElementGroup(box.DropElementGroupId, out var group));
        return Assert.IsType<OrdinaryMainlineDropElementGroup>(group);
    }

    private static OrdinaryMainlineDropCatalog CreateCatalog()
    {
        var ledger = MainlineStageLedgerCatalog.LoadFromContentRoot(ServerContentRoot);
        return OrdinaryMainlineDropCatalog.LoadFromContentRoot(ServerContentRoot, ledger);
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

    private sealed class SequenceRandomSource(IEnumerable<int> values) :
        IOrdinaryBattleDropRandomSource
    {
        private readonly Queue<int> remaining = new(values);

        public int GetInt32(int exclusiveUpperBound) =>
            remaining.Count > 0
                ? remaining.Dequeue()
                : throw new InvalidOperationException(
                    "The deterministic random sequence is empty.");

        public void AssertExhausted() => Assert.Empty(remaining);
    }
}
