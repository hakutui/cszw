using LostFlag.Server.Storage;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class PresentboxStoreTests
{
    [Theory]
    [InlineData(31383)]
    [InlineData(31384)]
    public void ClosingMirrorDeliveryIsAdmittedWithoutBecomingAGrowthLedgerAsset(long equipmentId)
    {
        var now = DateTimeOffset.UtcNow;
        var command = Delivery(1001, "closing-equipment", now, now.AddDays(1), 1) with
        { AssortmentType = 2501, AssetId = equipmentId };
        Assert.Equal(equipmentId, PresentboxPolicy.NormalizeDelivery(command).AssetId);
        Assert.True(PresentboxPolicy.IsOrdinaryEquipment(2501, equipmentId));
        Assert.False(PresentboxPolicy.IsOrdinaryEquipment(2201, equipmentId));
        Assert.False(PlayerAssetPolicy.IsSupported(2501, equipmentId));
    }

    [Theory]
    [InlineData(31382)]
    [InlineData(31385)]
    [InlineData(11001)]
    public void OtherOrdinaryEquipmentIsNotAdmittedToThePresentboxWhitelist(long equipmentId)
    {
        var now = DateTimeOffset.UtcNow;
        var command = Delivery(1001, "unapproved-equipment", now, now.AddDays(1), 1) with
        { AssortmentType = 2501, AssetId = equipmentId };
        Assert.Throws<ArgumentException>(() => PresentboxPolicy.NormalizeDelivery(command));
    }

    [Fact]
    public async Task InMemoryReceiveClassifiesSlotsAndCreditsOnlyEligibleItems()
    {
        var assets = new InMemoryBattleSettlementStore();
        var store = new InMemoryPresentboxStore(assets);
        var now = new DateTimeOffset(2026, 8, 27, 4, 0, 0, TimeSpan.Zero);
        var eligible = await DeliverAsync(store, 1001, "eligible", now, now.AddDays(1), 25);
        var expired = await DeliverAsync(
            store,
            1001,
            "expired",
            now.AddDays(-2),
            now.AddDays(-1),
            40);
        var afterSnapshot = await DeliverAsync(
            store,
            1001,
            "after-snapshot",
            now.AddMinutes(1),
            now.AddDays(1),
            50);
        var otherPlayer = await DeliverAsync(
            store,
            1002,
            "other-player",
            now,
            now.AddDays(1),
            60);
        var result = await store.ReceiveAsync(
            new PresentboxReceiveCommand(
                1001,
                [eligible.SlotId, expired.SlotId, afterSnapshot.SlotId, otherPlayer.SlotId, 999999],
                now.AddSeconds(1),
                now,
                "receive-one",
                "fingerprint-one"),
            CancellationToken.None);

        Assert.Equal(PresentboxReceiveStatus.Completed, result.Status);
        var response = System.Text.Json.Nodes.JsonNode.Parse(result.ResponseJson!)!.AsObject();
        Assert.Equal(
            [eligible.SlotId.ToString()],
            response["received_slots"]!.AsArray().Select(node => node!.GetValue<string>()));
        Assert.Equal(
            [afterSnapshot.SlotId.ToString(), otherPlayer.SlotId.ToString(), "999999"],
            response["ignored_slots"]!.AsArray().Select(node => node!.GetValue<string>()));
        Assert.Equal(
            [expired.SlotId.ToString()],
            response["expired_slots"]!.AsArray().Select(node => node!.GetValue<string>()));
        Assert.Equal("25", response["user_deposit_amount"]!["free_coin"]!.GetValue<string>());
        Assert.Equal(25, (await assets.GetAssetsAsync(1001, CancellationToken.None)).FreeCoin);
        Assert.Equal(0, (await assets.GetAssetsAsync(1002, CancellationToken.None)).FreeCoin);
    }

    [Fact]
    public async Task InMemoryConcurrentReplayCreditsOnceAndConflictingBodyIsRejected()
    {
        var assets = new InMemoryBattleSettlementStore();
        var store = new InMemoryPresentboxStore(assets);
        var now = DateTimeOffset.UtcNow;
        var item = await DeliverAsync(store, 2001, "concurrent", now, now.AddDays(1), 80);
        var command = new PresentboxReceiveCommand(
            2001,
            [item.SlotId],
            now.AddSeconds(1),
            now,
            "same-operation",
            "same-fingerprint");

        var results = await Task.WhenAll(
            Enumerable.Range(0, 8).Select(_ =>
                store.ReceiveAsync(command, CancellationToken.None)));

        Assert.Single(results, result => result.Status == PresentboxReceiveStatus.Completed);
        Assert.Equal(
            7,
            results.Count(result => result.Status == PresentboxReceiveStatus.Replayed));
        Assert.Equal(80, (await assets.GetAssetsAsync(2001, CancellationToken.None)).FreeCoin);

        var conflict = await store.ReceiveAsync(
            command with { RequestFingerprint = "different-fingerprint" },
            CancellationToken.None);
        Assert.Equal(PresentboxReceiveStatus.Conflict, conflict.Status);
        Assert.Equal(80, (await assets.GetAssetsAsync(2001, CancellationToken.None)).FreeCoin);
    }

    [Fact]
    public async Task InMemoryReplayKeepsOriginalBalanceAndEmptyReceiptPublishesCurrentBalance()
    {
        var assets = new InMemoryBattleSettlementStore();
        var store = new InMemoryPresentboxStore(assets);
        var now = new DateTimeOffset(2026, 9, 29, 4, 0, 0, TimeSpan.Zero);
        var first = await DeliverAsync(store, 2101, "first", now, now.AddDays(1), 25);
        var firstCommand = new PresentboxReceiveCommand(
            2101,
            [first.SlotId],
            first.PostedAtUtc,
            now.AddSeconds(1),
            "first-receive",
            "first-fingerprint");
        var firstResult = await store.ReceiveAsync(firstCommand, CancellationToken.None);
        Assert.Equal(PresentboxReceiveStatus.Completed, firstResult.Status);
        var firstJson = firstResult.ResponseJson!;
        var firstResponse = System.Text.Json.Nodes.JsonNode.Parse(firstJson)!.AsObject();
        Assert.Equal("25", firstResponse["user_deposit_amount"]!["free_coin"]!.GetValue<string>());

        var second = await DeliverAsync(
            store,
            2101,
            "second",
            now.AddSeconds(2),
            now.AddDays(1),
            15);
        var secondResult = await store.ReceiveAsync(
            new PresentboxReceiveCommand(
                2101,
                [second.SlotId],
                second.PostedAtUtc,
                now.AddSeconds(3),
                "second-receive",
                "second-fingerprint"),
            CancellationToken.None);
        var secondResponse = System.Text.Json.Nodes.JsonNode.Parse(
            secondResult.ResponseJson!)!.AsObject();
        Assert.Equal(PresentboxReceiveStatus.Completed, secondResult.Status);
        Assert.Equal("40", secondResponse["user_deposit_amount"]!["free_coin"]!.GetValue<string>());

        var replay = await store.ReceiveAsync(firstCommand, CancellationToken.None);
        Assert.Equal(PresentboxReceiveStatus.Replayed, replay.Status);
        Assert.Equal(firstJson, replay.ResponseJson);

        var expired = await DeliverAsync(
            store,
            2101,
            "expired-empty",
            now.AddMinutes(1),
            now.AddMinutes(2),
            90);
        var emptyResult = await store.ReceiveAsync(
            new PresentboxReceiveCommand(
                2101,
                [first.SlotId, expired.SlotId],
                expired.PostedAtUtc,
                now.AddMinutes(3),
                "empty-receive",
                "empty-fingerprint"),
            CancellationToken.None);
        var emptyResponse = System.Text.Json.Nodes.JsonNode.Parse(
            emptyResult.ResponseJson!)!.AsObject();
        Assert.Equal(PresentboxReceiveStatus.Completed, emptyResult.Status);
        Assert.Empty(emptyResponse["received_slots"]!.AsArray());
        Assert.Equal([first.SlotId.ToString()], emptyResponse["ignored_slots"]!.AsArray()
            .Select(node => node!.GetValue<string>()));
        Assert.Equal([expired.SlotId.ToString()], emptyResponse["expired_slots"]!.AsArray()
            .Select(node => node!.GetValue<string>()));
        Assert.Equal("40", emptyResponse["user_deposit_amount"]!["free_coin"]!.GetValue<string>());
        Assert.Equal(40, (await assets.GetAssetsAsync(2101, CancellationToken.None)).FreeCoin);
    }

    [Fact]
    public async Task InMemoryListUsesStableOrderingTotalAndOneHundredItemPages()
    {
        var store = new InMemoryPresentboxStore(new InMemoryBattleSettlementStore());
        var start = new DateTimeOffset(2026, 8, 27, 0, 0, 0, TimeSpan.Zero);
        for (var index = 0; index < 105; index++)
        {
            await DeliverAsync(
                store,
                3001,
                $"page-{index:D3}",
                start.AddSeconds(index),
                start.AddDays(1),
                1);
        }

        var listTime = start.AddMinutes(5);
        var first = await store.ListAsync(
            3001,
            0,
            ascending: true,
            "stable-page",
            listTime,
            CancellationToken.None);
        var receive = await store.ReceiveAsync(
            new PresentboxReceiveCommand(
                3001,
                first.Items.Select(item => item.SlotId).ToArray(),
                first.Items.Max(item => item.PostedAtUtc),
                listTime.AddSeconds(1),
                "page-receive",
                "page-receive-fingerprint"),
            CancellationToken.None);
        Assert.Equal(PresentboxReceiveStatus.Completed, receive.Status);
        Assert.Equal("100", System.Text.Json.Nodes.JsonNode.Parse(receive.ResponseJson!)!
            ["user_deposit_amount"]!["free_coin"]!.GetValue<string>());
        var second = await store.ListAsync(
            3001,
            100,
            ascending: true,
            "stable-page",
            listTime.AddSeconds(2),
            CancellationToken.None);
        var descending = await store.ListAsync(
            3001,
            0,
            ascending: false,
            "stable-page-descending",
            listTime.AddSeconds(2),
            CancellationToken.None);

        Assert.Equal(105, first.TotalCount);
        Assert.Equal(100, first.Items.Count);
        Assert.Equal(5, second.Items.Count);
        Assert.Equal(5, second.TotalCount);
        Assert.Equal(1, first.Items[0].SlotId);
        Assert.Equal(105, descending.Items[0].SlotId);
    }

    [Fact]
    public async Task InMemoryListRemovesExpiredSnapshotsAcrossPlayers()
    {
        var store = new InMemoryPresentboxStore(new InMemoryBattleSettlementStore());
        var now = new DateTimeOffset(2026, 8, 27, 0, 0, 0, TimeSpan.Zero);
        await DeliverAsync(store, 3501, "snapshot-cleanup", now, now.AddDays(1), 1);

        await store.ListAsync(
            3501,
            0,
            ascending: true,
            "expired-snapshot",
            now,
            CancellationToken.None);
        await DeliverAsync(store, 3502, "other-snapshot-cleanup", now, now.AddDays(1), 1);
        await store.ListAsync(
            3502,
            0,
            ascending: true,
            "other-expired-snapshot",
            now,
            CancellationToken.None);
        await store.ListAsync(
            3501,
            0,
            ascending: true,
            "current-snapshot",
            now + PresentboxPolicy.ListSnapshotLifetime,
            CancellationToken.None);
        await store.ListAsync(
            3502,
            0,
            ascending: true,
            "other-current-snapshot",
            now + PresentboxPolicy.ListSnapshotLifetime,
            CancellationToken.None);

        var field = typeof(InMemoryPresentboxStore).GetField(
            "listSnapshots",
            System.Reflection.BindingFlags.Instance |
            System.Reflection.BindingFlags.NonPublic);
        var snapshots = Assert.IsAssignableFrom<System.Collections.IDictionary>(
            field!.GetValue(store));
        Assert.Equal(2, snapshots.Count);
    }

    [Fact]
    public async Task InMemoryDeliveryKeyReplaysSamePayloadAndRejectsDifferentPayload()
    {
        var store = new InMemoryPresentboxStore(new InMemoryBattleSettlementStore());
        var now = DateTimeOffset.UtcNow;
        var command = Delivery(4001, "stable-key", now, now.AddDays(1), 10);

        var created = await store.DeliverAsync(command, CancellationToken.None);
        var replay = await store.DeliverAsync(
            command with { PostedAtUtc = now.AddMinutes(5) },
            CancellationToken.None);
        var conflict = await store.DeliverAsync(
            command with { Amount = 11 },
            CancellationToken.None);

        Assert.Equal(PresentboxDeliveryStatus.Created, created.Status);
        Assert.Equal(PresentboxDeliveryStatus.Replayed, replay.Status);
        Assert.Equal(created.Item!.SlotId, replay.Item!.SlotId);
        Assert.Equal(PresentboxDeliveryStatus.Conflict, conflict.Status);
        Assert.Equal(0, created.Item.PostedAtUtc.Ticks % TimeSpan.TicksPerSecond);
        Assert.Equal(0, created.Item.ExpiresAtUtc.Ticks % TimeSpan.TicksPerSecond);
    }

    [Fact]
    public async Task InMemoryAuditFailureRollsBackTheDelivery()
    {
        var store = new InMemoryPresentboxStore(new InMemoryBattleSettlementStore());
        var now = DateTimeOffset.UtcNow;
        var command = Delivery(5001, "atomic-audit", now, now.AddDays(1), 10) with
        {
            AuditAction = "reward.delivered",
            AuditRequestId = "in-memory-audit-test",
            AuditReason = "验证投递审计原子性"
        };

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            store.DeliverAsync(command, CancellationToken.None));

        var retry = await store.DeliverAsync(
            command with
            {
                AuditAction = null,
                AuditRequestId = null,
                AuditReason = null
            },
            CancellationToken.None);
        Assert.Equal(PresentboxDeliveryStatus.Created, retry.Status);
    }

    [Fact]
    public async Task InMemoryBatchConflictCreatesNoPartialDeliveries()
    {
        var store = new InMemoryPresentboxStore(new InMemoryBattleSettlementStore());
        var now = DateTimeOffset.UtcNow;
        await store.DeliverAsync(
            Delivery(6001, "existing", now, now.AddDays(1), 10),
            CancellationToken.None);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            store.DeliverBatchAsync(
                [
                    Delivery(6001, "new-item", now, now.AddDays(1), 20),
                    Delivery(6001, "existing", now, now.AddDays(1), 11)
                ],
                null,
                CancellationToken.None));

        var page = await store.ListAsync(
            6001,
            0,
            ascending: true,
            "batch-conflict",
            now.AddSeconds(1),
            CancellationToken.None);
        var item = Assert.Single(page.Items);
        Assert.Equal("existing", item.DeliveryKey);
        Assert.Equal(10, item.Amount);
    }

    [Fact]
    public async Task InMemoryBatchAuditFailureRollsBackEveryDelivery()
    {
        var store = new InMemoryPresentboxStore(new InMemoryBattleSettlementStore());
        var now = DateTimeOffset.UtcNow;
        var deliveries = new[]
        {
            Delivery(7001, "audit-item-1", now, now.AddDays(1), 20),
            Delivery(7001, "audit-item-2", now, now.AddDays(1), 30)
        };
        var audit = new PresentboxBatchAuditCommand(
            null,
            "reward.receive",
            "reward_receipt",
            Guid.NewGuid().ToString("D"),
            "batch-audit-test",
            null,
            null,
            "batch=test;rewards=2",
            now);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            store.DeliverBatchAsync(deliveries, audit, CancellationToken.None));

        var retried = await store.DeliverBatchAsync(
            deliveries,
            null,
            CancellationToken.None);
        Assert.Equal(2, retried.Count);
    }

    private static async Task<PresentboxItem> DeliverAsync(
        IPresentboxStore store,
        long userId,
        string key,
        DateTimeOffset postedAt,
        DateTimeOffset expiresAt,
        long amount)
    {
        var result = await store.DeliverAsync(
            Delivery(userId, key, postedAt, expiresAt, amount),
            CancellationToken.None);
        Assert.Equal(PresentboxDeliveryStatus.Created, result.Status);
        return Assert.IsType<PresentboxItem>(result.Item);
    }

    private static PresentboxDeliveryCommand Delivery(
        long userId,
        string key,
        DateTimeOffset postedAt,
        DateTimeOffset expiresAt,
        long amount) =>
        new(
            userId,
            key,
            "test",
            1,
            1002,
            0,
            amount,
            "测试礼物",
            postedAt,
            expiresAt,
            null);
}
