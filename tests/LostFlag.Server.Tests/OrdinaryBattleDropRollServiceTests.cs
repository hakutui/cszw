using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Storage;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class OrdinaryBattleDropRollServiceTests
{
    [Fact]
    public void Q101RollsEachBoxIndependentlyAndMapsExpeditionDrawingItem()
    {
        var random = new SequenceRandomSource(0, 39, 0, 50, 0, 0, 119);
        var catalog = CreateCatalog();
        var service = new OrdinaryBattleDropRollService(catalog, random);

        var snapshot = service.Roll(110110101);

        Assert.Equal(OrdinaryBattleDropSnapshotPolicy.SchemaVersion, snapshot.SchemaVersion);
        Assert.Equal(OrdinaryBattleDropSnapshotPolicy.RuleRevision, snapshot.RuleRevision);
        Assert.Equal(OrdinaryMainlineDropCatalog.RevisionId, snapshot.MasterRevision);
        Assert.Equal(110110101, snapshot.StageId);
        Assert.Collection(
            snapshot.Grants,
            grant =>
            {
                Assert.Equal(1, grant.Ordinal);
                Assert.Equal(10010101, grant.BoxId);
                Assert.Equal(10000102, grant.ElementId);
                Assert.Equal(1101, grant.AnyType);
                Assert.Equal(0, grant.AnyId);
                Assert.Equal(300, grant.AnyNum);
                Assert.Null(grant.ExpeditionRequestId);
            },
            grant =>
            {
                Assert.Equal(2, grant.Ordinal);
                Assert.Equal(10010102, grant.BoxId);
                Assert.Equal(10000202, grant.ElementId);
                Assert.Equal(2201, grant.AnyType);
                Assert.Equal(4000601, grant.AnyId);
                Assert.Equal(1, grant.AnyNum);
                Assert.Null(grant.ExpeditionRequestId);
            },
            grant =>
            {
                Assert.Equal(3, grant.Ordinal);
                Assert.Equal(10010103, grant.BoxId);
                Assert.Equal(10000301, grant.ElementId);
                Assert.Equal(2202, grant.AnyType);
                Assert.Equal(13000001, grant.AnyId);
                Assert.Equal(1, grant.AnyNum);
                Assert.Equal(6, grant.ExpeditionRequestId);
            });
        Assert.True(OrdinaryBattleDropSnapshotPolicy.IsComplete(
            snapshot,
            110110101,
            catalog));
        random.AssertExhausted();
    }

    [Fact]
    public void ProbabilityBoundaryMissesWithoutConsumingElementRoll()
    {
        var random = new SequenceRandomSource(9_999, 99, 300, 100);
        var service = CreateService(random);

        var snapshot = service.Roll(110110101);

        var grant = Assert.Single(snapshot.Grants, grant => grant.AnyType != 1101);
        Assert.Equal(10010101, grant.BoxId);
        Assert.Equal(10000103, grant.ElementId);
        Assert.Equal(4000701, grant.AnyId);
        Assert.Equal(300, Assert.Single(snapshot.Grants, row => row.AnyType == 1101).AnyNum);
        Assert.Equal(OrdinaryBattleDropSnapshotPolicy.CoinGuaranteeRevision, snapshot.MainlineCoinGuaranteeRevision);
        random.AssertExhausted();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EveryMainlineStageGuaranteesExactlyItsMasterCoinAmount(bool upperBoundary)
    {
        var catalog = CreateCatalog();
        Assert.Equal(423, catalog.Stages.Count);
        Assert.Equal(new[] { 1, 2, 3 }, catalog.Stages.Select(stage => stage.StageId / 10_000 % 10).Distinct().Order());
        foreach (var stage in catalog.Stages)
        {
            var expected = OrdinaryBattleDropSnapshotPolicy.GetGuaranteedCoin(stage.StageId, catalog);
            var snapshot = new OrdinaryBattleDropRollService(catalog, new BoundaryRandomSource(upperBoundary))
                .Roll(stage.StageId);
            var coin = Assert.Single(snapshot.Grants, grant => grant.AnyType == 1101);
            Assert.Equal(expected.Element.Amount, coin.AnyNum);
            Assert.Equal(expected.Element.ElementId, coin.ElementId);
            Assert.Equal(expected.Box.BoxId, coin.BoxId);
            Assert.True(OrdinaryBattleDropSnapshotPolicy.IsComplete(snapshot, stage.StageId, catalog));
            Assert.Equal(snapshot.Grants.Count, snapshot.Grants.Select(grant => grant.Ordinal).Distinct().Count());
        }
    }

    [Fact]
    public void GuaranteedCoinIsFrozenAndValidatedWithoutChangingLegacySnapshots()
    {
        var catalog = CreateCatalog();
        var random = new SequenceRandomSource(0, 0, 9_999, 9_999);
        var snapshot = new OrdinaryBattleDropRollService(catalog, random).Roll(110110101);
        random.AssertExhausted();
        Assert.Equal(2, snapshot.Grants.Count);
        Assert.Equal(snapshot.Grants[0].BoxId, snapshot.Grants[1].BoxId);
        var legacy = snapshot with { MainlineCoinGuaranteeRevision = null, Grants = snapshot.Grants.Take(1).ToArray() };
        Assert.True(OrdinaryBattleDropSnapshotPolicy.IsComplete(legacy, snapshot.StageId, catalog));
        Assert.False(OrdinaryBattleDropSnapshotPolicy.IsComplete(legacy with
        { MainlineCoinGuaranteeRevision = snapshot.MainlineCoinGuaranteeRevision }, snapshot.StageId, catalog));
        Assert.False(OrdinaryBattleDropSnapshotPolicy.IsComplete(snapshot with
        { MainlineCoinGuaranteeRevision = null }, snapshot.StageId, catalog));
        Assert.False(OrdinaryBattleDropSnapshotPolicy.IsComplete(snapshot with
        { MainlineCoinGuaranteeRevision = "unknown" }, snapshot.StageId, catalog));
        Assert.False(OrdinaryBattleDropSnapshotPolicy.IsComplete(snapshot with
        { Grants = [snapshot.Grants[0], snapshot.Grants[1] with { AnyNum = 301 }] }, snapshot.StageId, catalog));
        Assert.False(OrdinaryBattleDropSnapshotPolicy.IsComplete(snapshot with
        { Grants = [.. snapshot.Grants, snapshot.Grants[1] with { Ordinal = 3 }] }, snapshot.StageId, catalog));
        var json = System.Text.Json.JsonSerializer.Serialize(snapshot);
        var restored = System.Text.Json.JsonSerializer.Deserialize<OrdinaryBattleDropSnapshot>(json)!;
        Assert.Equal(snapshot.MainlineCoinGuaranteeRevision, restored.MainlineCoinGuaranteeRevision);
        Assert.True(OrdinaryBattleDropSnapshotPolicy.IsComplete(restored, snapshot.StageId, catalog));
        Assert.DoesNotContain(nameof(snapshot.MainlineCoinGuaranteeRevision), System.Text.Json.JsonSerializer.Serialize(legacy));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NewGuaranteedAndLegacyZeroCoinTicketsSettleOnlyTheirFrozenRewards(bool legacy)
    {
        var ledger = MainlineStageLedgerCatalog.LoadFromContentRoot(ServerContentRoot);
        var catalog = CreateCatalog();
        var snapshot = new OrdinaryBattleDropRollService(catalog, new SequenceRandomSource(0, 0, 9_999, 9_999))
            .Roll(110110101);
        if (legacy) snapshot = snapshot with
        { MainlineCoinGuaranteeRevision = null, Grants = snapshot.Grants.Take(1).ToArray() };
        var store = new InMemoryBattleSettlementStore(mainlineStageLedger: ledger, ordinaryMainlineDropCatalog: catalog);
        var at = DateTimeOffset.Parse("2026-10-18T00:00:00Z");
        var start = await store.StartAsync(94, "coin-guarantee", snapshot.StageId,
            [new BattleDeckPositionSnapshot(1, 101)], "coin-start", at, CancellationToken.None,
            dropSnapshotFactory: () => snapshot);
        Assert.Equal(PersistentBattleTicketStartStatus.Created, start.Status);
        var ticket = (await store.GetTicketAsync(94, "coin-guarantee", at, CancellationToken.None))!;
        Assert.Equal(snapshot.MainlineCoinGuaranteeRevision, ticket.DropSnapshot!.MainlineCoinGuaranteeRevision);
        var finish = await store.FinishAsync(94, "coin-guarantee", ticket.TicketId, "coin-finish", 1,
            at.AddSeconds(1), _ => "{}", CancellationToken.None);
        Assert.Equal(PersistentBattleFinishStatus.Completed, finish.Status);
        Assert.Equal(legacy ? 0 : 300, finish.Outcome!.AfterAssets.OrdinaryCoin);
        var replay = await store.FinishAsync(94, "coin-guarantee", ticket.TicketId, "coin-finish", 1,
            at.AddSeconds(2), _ => throw new InvalidOperationException("replay"), CancellationToken.None);
        Assert.Equal(PersistentBattleFinishStatus.Replayed, replay.Status);
        var drops = (await store.ListAssetLedgerAsync(94, CancellationToken.None)).Where(row => row.SourceKind == "drop").ToArray();
        Assert.Equal(legacy ? 1 : 2, drops.Length);
        if (!legacy)
        {
            var coin = Assert.Single(drops, row => row.AssortmentType == 1101);
            var boosted = BattleStartMechanismPolicy.AddCoinBonus(drops, 5000);
            Assert.Equal(150, Assert.Single(boosted, row => row.SourceKind == BattleStartMechanismPolicy.CoinBonusSource).Delta);
            Assert.Equal(boosted.Length, boosted.Select(row => row.SourceKey).Distinct().Count());
            Assert.Equal(300, coin.Delta);
            var rows = QuestBattleFinishFlowService.BuildGrantedBattleRewards(boosted, ticket.DropSnapshot);
            var coinRows = rows.Where(row => row!["any_type"]!.ToString() == "1101").ToArray();
            Assert.Equal(new[] { "50", "70" }, coinRows.Select(row => row!["reward_type"]!.ToString()));
            Assert.Equal(new[] { "300", "150" }, coinRows.Select(row => row!["any_num"]!.ToString()));
        }
    }

    [Fact]
    public void ExpeditionDrawingItemsUseSameRarityNativeRequestGroups()
    {
        Assert.Equal(
            [1, 2, 3, 4, 5, 6],
            OrdinaryBattleDropSnapshotPolicy.GetExpeditionRequests(13_000_001));
        Assert.Equal(
            [9, 10, 11, 12, 7, 8],
            OrdinaryBattleDropSnapshotPolicy.GetExpeditionRequests(13_000_002));
        Assert.Equal(
            [17, 18, 13, 14, 15, 16, 19, 20, 21, 22, 23, 24],
            OrdinaryBattleDropSnapshotPolicy.GetExpeditionRequests(13_000_003));
    }

    [Fact]
    public void RejectsOutOfRangeRandomSource()
    {
        var service = CreateService(new SequenceRandomSource(10_000));

        var exception = Assert.Throws<InvalidOperationException>(
            () => service.Roll(110110101));

        Assert.Contains("out-of-range", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void SnapshotValidationRejectsMasterDriftAndMissingGuaranteedDrop()
    {
        var catalog = CreateCatalog();
        var snapshot = new OrdinaryBattleDropRollService(
            catalog,
            new SequenceRandomSource(0, 39, 0, 50, 0, 0, 119)).Roll(110110101);
        var guaranteed = snapshot.Grants[0];
        var expedition = snapshot.Grants[2];

        Assert.False(OrdinaryBattleDropSnapshotPolicy.IsComplete(
            snapshot with { Grants = snapshot.Grants.Skip(1).ToArray() },
            snapshot.StageId,
            catalog));
        Assert.False(OrdinaryBattleDropSnapshotPolicy.IsComplete(
            snapshot with
            {
                Grants = [guaranteed with { BoxId = 10010201 }]
            },
            snapshot.StageId,
            catalog));
        Assert.False(OrdinaryBattleDropSnapshotPolicy.IsComplete(
            snapshot with
            {
                Grants = [guaranteed with { ElementId = 10000101 }]
            },
            snapshot.StageId,
            catalog));
        Assert.False(OrdinaryBattleDropSnapshotPolicy.IsComplete(
            snapshot with
            {
                Grants = [guaranteed with { AnyNum = guaranteed.AnyNum + 1 }]
            },
            snapshot.StageId,
            catalog));
        Assert.False(OrdinaryBattleDropSnapshotPolicy.IsComplete(
            snapshot with
            {
                Grants = snapshot.Grants
                    .Select(grant => grant.Ordinal == expedition.Ordinal
                        ? grant with { ExpeditionRequestId = 24 }
                        : grant)
                    .ToArray()
            },
            snapshot.StageId,
            catalog));
    }

    [Fact]
    public async Task InMemoryTicketClonesFrozenDropSnapshot()
    {
        var ledger = MainlineStageLedgerCatalog.LoadFromContentRoot(ServerContentRoot);
        var catalog = OrdinaryMainlineDropCatalog.LoadFromContentRoot(
            ServerContentRoot,
            ledger);
        var grants = new List<OrdinaryBattleDropGrant>
        {
            new(1, 10010101, 10000102, 1101, 0, 300, null)
        };
        var snapshot = new OrdinaryBattleDropSnapshot(
            OrdinaryBattleDropSnapshotPolicy.SchemaVersion,
            OrdinaryBattleDropSnapshotPolicy.RuleRevision,
            OrdinaryMainlineDropCatalog.RevisionId,
            110110101,
            grants);
        var store = new InMemoryBattleSettlementStore(
            mainlineStageLedger: ledger,
            ordinaryMainlineDropCatalog: catalog);

        var start = await store.StartAsync(
            91,
            "drop-clone-session",
            110110101,
            [new BattleDeckPositionSnapshot(1, 101)],
            "drop-clone-start",
            DateTimeOffset.UtcNow,
            CancellationToken.None,
            allowSameSessionRepeat: true,
            dropSnapshotFactory: () => snapshot);
        grants.Clear();
        var ticket = await store.GetTicketAsync(
            91,
            "drop-clone-session",
            DateTimeOffset.UtcNow,
            CancellationToken.None);

        Assert.Equal(PersistentBattleTicketStartStatus.Created, start.Status);
        var stored = Assert.IsType<OrdinaryBattleDropSnapshot>(ticket!.DropSnapshot);
        Assert.Single(stored.Grants);
        Assert.NotSame(snapshot.Grants, stored.Grants);
        Assert.True(OrdinaryBattleDropSnapshotPolicy.IsComplete(
            stored,
            110110101,
            catalog));
    }

    [Fact]
    public async Task PublishedMainlineRequiresDropSnapshotAndReplayDoesNotInvokeFactoryAgain()
    {
        var ledger = MainlineStageLedgerCatalog.LoadFromContentRoot(ServerContentRoot);
        var catalog = OrdinaryMainlineDropCatalog.LoadFromContentRoot(
            ServerContentRoot,
            ledger);
        var store = new InMemoryBattleSettlementStore(
            mainlineStageLedger: ledger,
            ordinaryMainlineDropCatalog: catalog);
        var releaseId = Guid.NewGuid();
        var startedAtUtc = DateTimeOffset.UtcNow;

        var missing = await Assert.ThrowsAsync<InvalidOperationException>(() => store.StartAsync(
            92,
            "drop-required-session",
            110110101,
            [new BattleDeckPositionSnapshot(1, 101)],
            "drop-required-start",
            startedAtUtc,
            CancellationToken.None,
            contentReleaseRevisionId: releaseId));
        Assert.Contains("ordinary-drop snapshot", missing.Message, StringComparison.Ordinal);

        var snapshot = new OrdinaryBattleDropRollService(
            catalog,
            new SequenceRandomSource(0, 39, 9_999, 9_999)).Roll(110110101);
        var factoryCalls = 0;
        OrdinaryBattleDropSnapshot Factory()
        {
            factoryCalls++;
            return snapshot;
        }

        var first = await store.StartAsync(
            92,
            "drop-required-session",
            110110101,
            [new BattleDeckPositionSnapshot(1, 101)],
            "drop-required-start",
            startedAtUtc,
            CancellationToken.None,
            contentReleaseRevisionId: releaseId,
            dropSnapshotFactory: Factory);
        var replay = await store.StartAsync(
            92,
            "drop-required-session",
            110110101,
            [new BattleDeckPositionSnapshot(1, 101)],
            "drop-required-start",
            startedAtUtc.AddMilliseconds(1),
            CancellationToken.None,
            contentReleaseRevisionId: releaseId,
            dropSnapshotFactory: Factory);

        Assert.Equal(PersistentBattleTicketStartStatus.Created, first.Status);
        Assert.Equal(PersistentBattleTicketStartStatus.Replayed, replay.Status);
        Assert.Equal(first.TicketId, replay.TicketId);
        Assert.Equal(1, factoryCalls);
    }

    [Fact]
    public void DropSettlementUsesTypedAssetsAndNativeRewardRows()
    {
        var ticketId = Guid.Parse("b0734b46-0c10-42d9-b128-8557b922741b");
        var createdAtUtc = DateTimeOffset.Parse("2026-09-02T00:00:00Z");
        var snapshot = new OrdinaryBattleDropSnapshot(
            OrdinaryBattleDropSnapshotPolicy.SchemaVersion,
            OrdinaryBattleDropSnapshotPolicy.RuleRevision,
            OrdinaryMainlineDropCatalog.RevisionId,
            110110101,
            [
                new OrdinaryBattleDropGrant(1, 10010101, 10000102, 1101, 0, 300, null),
                new OrdinaryBattleDropGrant(2, 10010102, 10000202, 2201, 4000601, 1, null),
                new OrdinaryBattleDropGrant(3, 10010103, 10000301, 2202, 13000001, 1, 6),
                new OrdinaryBattleDropGrant(4, 10010202, 10000201, 2501, 12001, 1, null)
            ]);

        var entries = PlayerAssetPolicy.ToOrdinaryBattleDropLedgerEntries(
            ticketId,
            91,
            snapshot,
            createdAtUtc);

        Assert.Collection(
            entries,
            entry => AssertDropEntry(entry, ticketId, 91, 10010101, 1101, 0, 300, 1, 10000102),
            entry => AssertDropEntry(entry, ticketId, 91, 10010102, 2201, 4000601, 1, 2, 10000202),
            entry => AssertDropEntry(entry, ticketId, 91, 10010202, 2501, 12001, 1, 4, 10000201));
        var after = PlayerAssetPolicy.Apply(PlayerAssetBalances.Empty, entries);
        Assert.Equal(300, after.OrdinaryCoin);
        Assert.Equal(new PlayerAssetItemBalance(4000601, 1), Assert.Single(after.Items));
        Assert.Equal(
            new PlayerAssetGrowthEquipmentBalance(12001, 1),
            Assert.Single(after.GrowthEquipments));

        var rewards = QuestBattleFinishFlowService.BuildGrantedBattleRewards([], snapshot);
        Assert.Equal(4, rewards.Count);
        for (var index = 0; index < rewards.Count; index++)
        {
            var reward = Assert.IsType<JsonObject>(rewards[index]);
            var grant = snapshot.Grants[index];
            Assert.Equal(7, reward.Count);
            Assert.Equal("50", reward["reward_type"]!.GetValue<string>());
            Assert.Equal(grant.AnyType.ToString(), reward["any_type"]!.GetValue<string>());
            Assert.Equal(grant.AnyId.ToString(), reward["any_id"]!.GetValue<string>());
            Assert.Equal(grant.AnyNum.ToString(), reward["any_num"]!.GetValue<string>());
            Assert.Equal("0", reward["added_num"]!.GetValue<string>());
            Assert.Equal("0", reward["is_boost_skill_base"]!.GetValue<string>());
            Assert.Equal("0", reward["is_hidden"]!.GetValue<string>());
        }
    }

    [Fact]
    public async Task InMemoryFinishSettlesFrozenAssetDropsOnce()
    {
        var ledger = MainlineStageLedgerCatalog.LoadFromContentRoot(ServerContentRoot);
        var catalog = OrdinaryMainlineDropCatalog.LoadFromContentRoot(
            ServerContentRoot,
            ledger);
        var snapshot = CreateAssetDropSnapshot();
        var store = new InMemoryBattleSettlementStore(
            mainlineStageLedger: ledger,
            ordinaryMainlineDropCatalog: catalog);
        var startedAtUtc = DateTimeOffset.Parse("2026-09-02T00:00:00Z");

        var start = await store.StartAsync(
            93,
            "drop-settlement-session",
            110110101,
            [new BattleDeckPositionSnapshot(1, 101)],
            "drop-settlement-start",
            startedAtUtc,
            CancellationToken.None,
            dropSnapshotFactory: () => snapshot);
        var ticket = await store.GetTicketAsync(
            93,
            "drop-settlement-session",
            startedAtUtc,
            CancellationToken.None);
        Assert.Equal(PersistentBattleTicketStartStatus.Created, start.Status);
        Assert.NotNull(ticket);

        var finish = await store.FinishAsync(
            93,
            "drop-settlement-session",
            ticket!.TicketId,
            "drop-settlement-finish",
            1,
            startedAtUtc.AddSeconds(1),
            _ => "{\"ok\":true}",
            CancellationToken.None);
        var replay = await store.FinishAsync(
            93,
            "drop-settlement-session",
            ticket.TicketId,
            "drop-settlement-finish",
            1,
            startedAtUtc.AddSeconds(2),
            _ => throw new InvalidOperationException("Replay must use the stored response."),
            CancellationToken.None);

        Assert.Equal(PersistentBattleFinishStatus.Completed, finish.Status);
        Assert.Equal(PersistentBattleFinishStatus.Replayed, replay.Status);
        Assert.Equal(finish.StoredResponseJson, replay.StoredResponseJson);
        Assert.Equal(300, finish.Outcome!.AfterAssets.OrdinaryCoin);
        Assert.Equal(
            new PlayerAssetGrowthEquipmentBalance(12001, 1),
            Assert.Single(finish.Outcome.AfterAssets.GrowthEquipments));
        var dropEntries = (await store.ListAssetLedgerAsync(93, CancellationToken.None))
            .Where(entry => entry.SourceKind == "drop")
            .ToArray();
        Assert.Equal(2, dropEntries.Length);
    }

    [Fact]
    public async Task InMemoryFinishMaterializesOneExpeditionRequestAndReplayDoesNotDuplicateIt()
    {
        const long userId = 1_000_000_000;
        var ledger = MainlineStageLedgerCatalog.LoadFromContentRoot(ServerContentRoot);
        var catalog = OrdinaryMainlineDropCatalog.LoadFromContentRoot(
            ServerContentRoot,
            ledger);
        var snapshot = CreateAssetAndExpeditionDropSnapshot();
        var store = new InMemoryBattleSettlementStore(
            mainlineStageLedger: ledger,
            ordinaryMainlineDropCatalog: catalog);
        var startedAtUtc = DateTimeOffset.Parse("2026-09-02T01:00:00Z");

        var start = await store.StartAsync(
            userId,
            "expedition-drop-session",
            110110101,
            [new BattleDeckPositionSnapshot(1, 101)],
            "expedition-drop-start",
            startedAtUtc,
            CancellationToken.None,
            dropSnapshotFactory: () => snapshot);
        var ticket = await store.GetTicketAsync(
            userId,
            "expedition-drop-session",
            startedAtUtc,
            CancellationToken.None);
        Assert.Equal(PersistentBattleTicketStartStatus.Created, start.Status);
        Assert.NotNull(ticket);

        var finish = await store.FinishAsync(
            userId,
            "expedition-drop-session",
            ticket!.TicketId,
            "expedition-drop-finish",
            1,
            startedAtUtc.AddSeconds(1),
            _ => "{\"ok\":true}",
            CancellationToken.None);
        var firstRequest = Assert.Single(await store.ListAsync(
            userId,
            startedAtUtc.AddSeconds(1),
            CancellationToken.None));

        Assert.Equal(PersistentBattleFinishStatus.Completed, finish.Status);
        Assert.NotEqual(userId, firstRequest.AuthId);
        Assert.InRange(firstRequest.AuthId, 1, (long)int.MaxValue);
        Assert.Equal(ExpeditionLifecycleStatus.Before, firstRequest.Status);
        Assert.Equal(2, firstRequest.Position);
        Assert.Equal(6, firstRequest.RequestId);
        Assert.Equal(32_400, firstRequest.DurationSeconds);
        Assert.Equal(ExpeditionRequestCompatibilityPolicy.Revision, firstRequest.RequestRevision);
        Assert.Null(firstRequest.RewardRevision);
        Assert.Equal(ticket.TicketId, firstRequest.SourceTicketId);
        Assert.Equal(3, firstRequest.SourceDropOrdinal);
        Assert.Equal(13_000_001, firstRequest.DrawingItemId);

        var replay = await store.FinishAsync(
            userId,
            "expedition-drop-session",
            ticket.TicketId,
            "expedition-drop-finish",
            1,
            startedAtUtc.AddSeconds(2),
            _ => throw new InvalidOperationException("Replay must use the stored response."),
            CancellationToken.None);
        var replayedRequest = Assert.Single(await store.ListAsync(
            userId,
            startedAtUtc.AddSeconds(2),
            CancellationToken.None));

        Assert.Equal(PersistentBattleFinishStatus.Replayed, replay.Status);
        Assert.Equal(firstRequest, replayedRequest);
    }

    private static OrdinaryBattleDropRollService CreateService(
        IOrdinaryBattleDropRandomSource random)
    {
        return new OrdinaryBattleDropRollService(CreateCatalog(), random);
    }

    private static OrdinaryMainlineDropCatalog CreateCatalog()
    {
        var ledger = MainlineStageLedgerCatalog.LoadFromContentRoot(ServerContentRoot);
        return OrdinaryMainlineDropCatalog.LoadFromContentRoot(ServerContentRoot, ledger);
    }

    internal static OrdinaryBattleDropSnapshot CreateAssetDropSnapshot() =>
        new(
            OrdinaryBattleDropSnapshotPolicy.SchemaVersion,
            OrdinaryBattleDropSnapshotPolicy.RuleRevision,
            OrdinaryMainlineDropCatalog.RevisionId,
            110110101,
            [
                new OrdinaryBattleDropGrant(1, 10010101, 10000102, 1101, 0, 300, null),
                new OrdinaryBattleDropGrant(2, 10010102, 10000201, 2501, 12001, 1, null)
            ]);

    internal static OrdinaryBattleDropSnapshot CreateAssetAndExpeditionDropSnapshot() =>
        new(
            OrdinaryBattleDropSnapshotPolicy.SchemaVersion,
            OrdinaryBattleDropSnapshotPolicy.RuleRevision,
            OrdinaryMainlineDropCatalog.RevisionId,
            110110101,
            [
                new OrdinaryBattleDropGrant(1, 10010101, 10000102, 1101, 0, 300, null),
                new OrdinaryBattleDropGrant(2, 10010102, 10000202, 2201, 4000601, 1, null),
                new OrdinaryBattleDropGrant(3, 10010103, 10000301, 2202, 13000001, 1, 6)
            ]);

    private static string ServerContentRoot =>
        Path.Combine(FindProjectRoot(), "src", "LostFlag.Server");

    private static void AssertDropEntry(
        PlayerAssetLedgerEntry entry,
        Guid ticketId,
        long userId,
        int boxId,
        int assortmentType,
        long assetId,
        long delta,
        int ordinal,
        int elementId)
    {
        Assert.Equal(ticketId, entry.TicketId);
        Assert.Equal(userId, entry.UserId);
        Assert.Equal(
            $"battle:{ticketId:D}:drop:{ordinal}:{boxId}:{elementId}",
            entry.SourceKey);
        Assert.Equal("drop", entry.SourceKind);
        Assert.Equal(boxId, entry.SourceId);
        Assert.Equal(assortmentType, entry.AssortmentType);
        Assert.Equal(assetId, entry.AssetId);
        Assert.Equal(delta, entry.Delta);
    }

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

    private sealed class BoundaryRandomSource(bool upperBoundary) : IOrdinaryBattleDropRandomSource
    {
        public int GetInt32(int exclusiveUpperBound) => upperBoundary ? exclusiveUpperBound - 1 : 0;
    }

    private sealed class SequenceRandomSource(params int[] values) :
        IOrdinaryBattleDropRandomSource
    {
        private readonly Queue<int> remaining = new(values);

        public int GetInt32(int exclusiveUpperBound) =>
            remaining.Count > 0
                ? remaining.Dequeue()
                : throw new InvalidOperationException("The deterministic random sequence is empty.");

        public void AssertExhausted() => Assert.Empty(remaining);
    }
}
