using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Configuration;
using LostFlag.Server.Resources;
using LostFlag.Server.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class PostgresPresentboxStoreTests
{
    [Fact]
    public async Task DifferentConcurrentCharacterOperationsShareOwnershipWithoutDeadlock()
    {
        await using var scope = await PostgresPresentboxScope.CreateAsync();
        var player = await scope.CreatePlayerAsync();
        var now = PresentboxPolicy.TruncateToProtocolSecond(DateTimeOffset.UtcNow);
        var gifts = new List<PresentboxItem>();
        foreach (var id in new[] { 4001, 6201, 6501 })
            gifts.Add((await scope.Presentbox.DeliverAsync(PresentboxCharacterTests.Gift(player.UserId, "concurrent-" + id, id, now), default)).Item!);
        var results = await Task.WhenAll(gifts.Select(item => scope.Presentbox.ReceiveAsync(
            new(player.UserId, [item.SlotId], now, now, "distinct-" + item.SlotId, "distinct-" + item.SlotId), default)));
        Assert.All(results, result => Assert.Equal(PresentboxReceiveStatus.Completed, result.Status));
        Assert.Equal(3, await scope.ScalarAsync("SELECT COUNT(*) FROM player_units WHERE user_id=@user_id AND unit_id IN(4001,6201,6501)", player.UserId));
    }

    [Theory]
    [InlineData(4001)]
    [InlineData(14801)]
    public async Task CharacterGiftMixedReceiptIsAtomicAndReplayableAfterStoreRebuild(int unitId)
    {
        await using var scope = await PostgresPresentboxScope.CreateAsync();
        var player = await scope.CreatePlayerAsync();
        var now = PresentboxPolicy.TruncateToProtocolSecond(DateTimeOffset.UtcNow);
        var delivery = PresentboxCharacterTests.Gift(player.UserId, "character", unitId, now);
        var gift = (await scope.Presentbox.DeliverAsync(delivery, default)).Item!;
        Assert.Equal(PresentboxDeliveryStatus.Replayed, (await scope.Presentbox.DeliverAsync(delivery, default)).Status);
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_units WHERE user_id=@user_id AND unit_id=" + unitId, player.UserId));
        var coin = await scope.DeliverAsync(player.UserId, "role-coin", 75);
        var command = new PresentboxReceiveCommand(player.UserId, [gift.SlotId, coin.SlotId],
            coin.PostedAtUtc, coin.PostedAtUtc.AddSeconds(1), "role-receive", "role-receive");
        var results = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => scope.Presentbox.ReceiveAsync(command, default)));
        var completed = Assert.Single(results, result => result.Status == PresentboxReceiveStatus.Completed);
        Assert.All(results, result => Assert.Equal(completed.ResponseJson, result.ResponseJson));
        var response = JsonNode.Parse(completed.ResponseJson!)!;
        var unit = Assert.Single(response["user_units"]!.AsArray(), unit => unit!["unit_id"]!.GetValue<string>() == unitId.ToString())!;
        PresentboxCharacterTests.Catalog.TryGetUnit(unitId, out var definition);
        Assert.Equal(definition!.BasicRank.ToString(), unit["unit_rank"]!.GetValue<string>());
        Assert.Equal("1", unit["level"]!.GetValue<string>());
        Assert.Equal(definition.BasicRank >= 3 ? 3 : 2, unit["skills"]!.AsArray().Count);
        Assert.Equal(75, (await scope.Assets.GetAssetsAsync(player.UserId, default)).FreeCoin);
        Assert.Equal(2, response["received_slots"]!.AsArray().Count);
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id AND assortment_type=2102", player.UserId));
        var rebuilt = new PostgresPresentboxStore(scope.Configuration, scope.Assets, EquipmentProtocol,
            PresentboxCharacterTests.Catalog, UnitSkillLevelUpCatalog.EmbeddedDefault);
        Assert.Equal(completed.ResponseJson, (await rebuilt.ReceiveAsync(command, default)).ResponseJson);
        var duplicate = (await rebuilt.DeliverAsync(delivery with { DeliveryKey = "duplicate" }, default)).Item!;
        await scope.ExecuteAsync("UPDATE player_units SET level=50,exp=123 WHERE user_id=" + player.UserId + " AND unit_id=" + unitId);
        var second = await rebuilt.ReceiveAsync(command with { SlotIds = [duplicate.SlotId], OperationId = "duplicate",
            RequestFingerprint = "duplicate" }, default);
        var owned = Assert.Single(JsonNode.Parse(second.ResponseJson!)!["user_units"]!.AsArray(), unit => unit!["unit_id"]!.GetValue<string>() == unitId.ToString())!;
        Assert.Equal("50", owned["level"]!.GetValue<string>());
        Assert.Equal("123", owned["exp"]!.GetValue<string>());
        Assert.Empty(JsonNode.Parse(second.ResponseJson!)!["converted_presents"]!.AsArray());
        Assert.Equal(1, await scope.ScalarAsync("SELECT COUNT(*) FROM player_units WHERE user_id=@user_id AND unit_id=" + unitId, player.UserId));
    }

    [Fact]
    public async Task CharacterGiftFailureRollsBackOwnershipSkillsCurrencyAndReceipt()
    {
        await using var scope = await PostgresPresentboxScope.CreateAsync();
        var player = await scope.CreatePlayerAsync();
        var now = PresentboxPolicy.TruncateToProtocolSecond(DateTimeOffset.UtcNow);
        var gift = (await scope.Presentbox.DeliverAsync(PresentboxCharacterTests.Gift(player.UserId, "rollback-character", 14801, now), default)).Item!;
        var coin = await scope.DeliverAsync(player.UserId, "rollback-coin", 80);
        var command = new PresentboxReceiveCommand(player.UserId, [gift.SlotId, coin.SlotId], coin.PostedAtUtc,
            coin.PostedAtUtc.AddSeconds(1), "rollback-role", "rollback-role");
        await scope.InstallReceiveFailureTriggerAsync();
        await Assert.ThrowsAsync<PostgresException>(() => scope.Presentbox.ReceiveAsync(command, default));
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_units WHERE user_id=@user_id AND unit_id=14801", player.UserId));
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_unit_skills WHERE user_id=@user_id AND unit_id=14801", player.UserId));
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_operations WHERE user_id=@user_id AND route='presentbox/receive'", player.UserId));
        Assert.Equal(0, (await scope.Assets.GetAssetsAsync(player.UserId, default)).FreeCoin);
        Assert.Equal(2, await scope.ScalarAsync("SELECT COUNT(*) FROM player_present_inbox WHERE user_id=@user_id AND state='pending'", player.UserId));
        await scope.RemoveReceiveFailureTriggerAsync();
        Assert.Equal(PresentboxReceiveStatus.Completed, (await scope.Presentbox.ReceiveAsync(command, default)).Status);
        Assert.Equal(80, (await scope.Assets.GetAssetsAsync(player.UserId, default)).FreeCoin);
    }

    private static readonly IHostEnvironment Environment = new CatalogEnvironment();
    private static readonly EquipmentProtocolProjection EquipmentProtocol = new(
        new EquipmentCatalogService(Environment,
            new ResourceCatalog(Environment, Options.Create(new ResourceCatalogOptions()),
                NullLogger<ResourceCatalog>.Instance)),
        EquipmentProgressionCatalog.LoadFromContentRoot(Environment.ContentRootPath));

    [Fact]
    public async Task ClosingMirrorsCreateOrdinaryInstancesOnceWithMixedAssetsAndFrozenReplay()
    {
        await using var scope = await PostgresPresentboxScope.CreateAsync();
        var player = await scope.CreatePlayerAsync();
        var coin = await scope.DeliverAsync(player.UserId, "closing-coin", 75);
        var first = await DeliverEquipmentAsync(scope, player.UserId, 31383, 1);
        var second = await DeliverEquipmentAsync(scope, player.UserId, 31384, 1);
        var growthResult = await scope.Presentbox.DeliverAsync(
            Delivery(player.UserId, "closing-growth", 2, DateTimeOffset.UtcNow) with
            { AssortmentType = 2501, AssetId = 12001 }, CancellationToken.None);
        var growth = Assert.IsType<PresentboxItem>(growthResult.Item);
        var items = new[] { coin, first, second, growth };
        var command = Receive(player.UserId, first, "closing-mixed", "closing-mixed-fingerprint") with
        {
            SlotIds = items.Select(item => item.SlotId).ToArray(),
            PostedTimeLatestUtc = items.Max(item => item.PostedAtUtc),
            RequestedAtUtc = items.Max(item => item.PostedAtUtc).AddSeconds(2)
        };

        var results = await Task.WhenAll(Enumerable.Range(0, 4)
            .Select(_ => scope.Presentbox.ReceiveAsync(command, CancellationToken.None)));
        var completed = Assert.Single(results, result => result.Status == PresentboxReceiveStatus.Completed);
        Assert.All(results.Where(result => result != completed), result =>
        {
            Assert.Equal(PresentboxReceiveStatus.Replayed, result.Status);
            Assert.Equal(completed.ResponseJson, result.ResponseJson);
        });
        var response = JsonNode.Parse(completed.ResponseJson!)!.AsObject();
        Assert.Equal(4, response["received_slots"]!.AsArray().Count);
        var equipments = response["user_equipments"]!.AsArray();
        Assert.Equal(new[] { "31383", "31384" }, equipments
            .Select(equipment => equipment!["equipment_id"]!.GetValue<string>()).Order());
        Assert.Equal(2, equipments.Select(equipment => equipment!["auth_id"]!.GetValue<string>()).Distinct().Count());
        Assert.All(equipments, equipment =>
        {
            Assert.True(int.Parse(equipment!["auth_id"]!.GetValue<string>()) > 0);
            Assert.Equal("1", equipment["status"]!.GetValue<string>());
            Assert.Equal("1", equipment["level"]!.GetValue<string>());
            Assert.Equal("0", equipment["exp"]!.GetValue<string>());
            Assert.Equal("0", equipment["extended_count"]!.GetValue<string>());
            var skill = Assert.Single(equipment["skills"]!.AsArray());
            Assert.Equal("1", skill!["skill_level"]!.GetValue<string>());
            Assert.NotNull(equipment["equipment_additional_parameters"]);
        });
        var balances = await scope.Assets.GetAssetsAsync(player.UserId, CancellationToken.None);
        Assert.Equal(75, balances.FreeCoin);
        Assert.Equal(new PlayerAssetGrowthEquipmentBalance(12001, 2), Assert.Single(balances.GrowthEquipments));
        Assert.Equal(2, await scope.ScalarAsync(
            "SELECT COUNT(*)::integer FROM player_equipments WHERE user_id = @user_id AND equipment_id IN (31383, 31384);",
            player.UserId));
        Assert.Equal(0, await scope.ScalarAsync(
            "SELECT COUNT(*)::integer FROM player_asset_ledger WHERE user_id = @user_id AND asset_id IN (31383, 31384);",
            player.UserId));
        Assert.Equal(4, await scope.ScalarAsync(
            "SELECT COUNT(*)::integer FROM player_present_inbox WHERE user_id = @user_id AND state = 'received';",
            player.UserId));

        var rebuilt = new PostgresPresentboxStore(scope.Configuration, scope.Assets, EquipmentProtocol);
        var replay = await rebuilt.ReceiveAsync(command, CancellationToken.None);
        Assert.Equal(PresentboxReceiveStatus.Replayed, replay.Status);
        Assert.Equal(completed.ResponseJson, replay.ResponseJson);
        var repeatedSlots = await rebuilt.ReceiveAsync(command with
        { OperationId = "closing-again", RequestFingerprint = "closing-again-fingerprint" }, CancellationToken.None);
        Assert.Equal(PresentboxReceiveStatus.Completed, repeatedSlots.Status);
        var repeatedResponse = JsonNode.Parse(repeatedSlots.ResponseJson!)!.AsObject();
        Assert.Empty(repeatedResponse["received_slots"]!.AsArray());
        Assert.Equal(4, repeatedResponse["ignored_slots"]!.AsArray().Count);
        Assert.Equal(2, await scope.ScalarAsync(
            "SELECT COUNT(*)::integer FROM player_equipments WHERE user_id = @user_id;", player.UserId));
    }

    [Fact]
    public async Task FailedClosingMirrorReceiveRollsBackInstancesAndOperationBeforeRetry()
    {
        await using var scope = await PostgresPresentboxScope.CreateAsync();
        var player = await scope.CreatePlayerAsync();
        var item = await DeliverEquipmentAsync(scope, player.UserId, 31383, 2);
        var command = Receive(player.UserId, item, "closing-rollback", "closing-rollback-fingerprint");
        await scope.InstallReceiveFailureTriggerAsync();

        await Assert.ThrowsAsync<PostgresException>(() =>
            scope.Presentbox.ReceiveAsync(command, CancellationToken.None));
        Assert.Equal(0, await scope.ScalarAsync(
            "SELECT COUNT(*)::integer FROM player_equipments WHERE user_id = @user_id;", player.UserId));
        Assert.Equal(0, await scope.ScalarAsync(
            "SELECT COUNT(*)::integer FROM player_asset_ledger WHERE user_id = @user_id;", player.UserId));
        Assert.Equal(0, await scope.ScalarAsync(
            "SELECT COUNT(*)::integer FROM player_operations WHERE user_id = @user_id AND route = 'presentbox/receive';",
            player.UserId));
        Assert.Equal(1, await scope.ScalarAsync(
            "SELECT COUNT(*)::integer FROM player_present_inbox WHERE user_id = @user_id AND state = 'pending';",
            player.UserId));

        await scope.RemoveReceiveFailureTriggerAsync();
        var retry = await scope.Presentbox.ReceiveAsync(command, CancellationToken.None);
        Assert.Equal(PresentboxReceiveStatus.Completed, retry.Status);
        Assert.Equal(2, JsonNode.Parse(retry.ResponseJson!)!["user_equipments"]!.AsArray().Count);
        Assert.Empty((await scope.Assets.GetAssetsAsync(player.UserId, CancellationToken.None)).GrowthEquipments);
    }

    [Theory]
    [InlineData(75)]
    [InlineData(100000)]
    public async Task ConcurrentReceiveCreditsOnceAndReplaysAfterStoreRebuild(long amount)
    {
        await using var scope = await PostgresPresentboxScope.CreateAsync();
        var player = await scope.CreatePlayerAsync();
        var item = await scope.DeliverAsync(player.UserId, "concurrent", amount);
        var command = Receive(
            player.UserId,
            item,
            "concurrent-receive",
            "concurrent-fingerprint");

        var results = await Task.WhenAll(
            Enumerable.Range(0, 8).Select(_ =>
                scope.Presentbox.ReceiveAsync(command, CancellationToken.None)));

        Assert.Single(results, result => result.Status == PresentboxReceiveStatus.Completed);
        Assert.Equal(
            7,
            results.Count(result => result.Status == PresentboxReceiveStatus.Replayed));
        Assert.Equal(amount, (await scope.Assets.GetAssetsAsync(
            player.UserId,
            CancellationToken.None)).FreeCoin);
        Assert.Equal(1, await scope.ScalarAsync(
            "SELECT COUNT(*)::integer FROM player_asset_ledger WHERE user_id = @user_id AND source_kind = 'presentbox';",
            player.UserId));
        Assert.Equal(1, await scope.ScalarAsync(
            "SELECT COUNT(*)::integer FROM player_present_inbox WHERE user_id = @user_id AND state = 'received';",
            player.UserId));
        Assert.Equal(1, await scope.ScalarAsync(
            "SELECT COUNT(*)::integer FROM player_operations WHERE user_id = @user_id AND route = 'presentbox/receive' AND state = 'completed';",
            player.UserId));

        var rebuilt = new PostgresPresentboxStore(scope.Configuration, scope.Assets, EquipmentProtocol);
        await rebuilt.InitializeAsync(CancellationToken.None);
        var replay = await rebuilt.ReceiveAsync(command, CancellationToken.None);
        Assert.Equal(PresentboxReceiveStatus.Replayed, replay.Status);
        Assert.Equal(amount, (await scope.Assets.GetAssetsAsync(
            player.UserId,
            CancellationToken.None)).FreeCoin);
    }

    [Fact]
    public async Task DifferentOperationsRacingOneSlotNeverDoubleCredit()
    {
        await using var scope = await PostgresPresentboxScope.CreateAsync();
        var player = await scope.CreatePlayerAsync();
        var item = await scope.DeliverAsync(player.UserId, "one-slot", 30);
        var first = Receive(player.UserId, item, "operation-a", "fingerprint-a");
        var second = Receive(player.UserId, item, "operation-b", "fingerprint-b");

        var results = await Task.WhenAll(
            scope.Presentbox.ReceiveAsync(first, CancellationToken.None),
            scope.Presentbox.ReceiveAsync(second, CancellationToken.None));

        Assert.All(results, result => Assert.Equal(
            PresentboxReceiveStatus.Completed,
            result.Status));
        Assert.Single(
            results,
            result => System.Text.Json.Nodes.JsonNode.Parse(result.ResponseJson!)!
                ["received_slots"]!.AsArray().Count == 1);
        Assert.Single(
            results,
            result => System.Text.Json.Nodes.JsonNode.Parse(result.ResponseJson!)!
                ["ignored_slots"]!.AsArray().Count == 1);
        Assert.Equal(30, (await scope.Assets.GetAssetsAsync(
            player.UserId,
            CancellationToken.None)).FreeCoin);
        Assert.Equal(1, await scope.ScalarAsync(
            "SELECT COUNT(*)::integer FROM player_asset_ledger WHERE user_id = @user_id AND source_kind = 'presentbox';",
            player.UserId));
    }

    [Fact]
    public async Task FailedInboxMutationRollsBackLedgerBalanceAndOperation()
    {
        await using var scope = await PostgresPresentboxScope.CreateAsync();
        var player = await scope.CreatePlayerAsync();
        var item = await scope.DeliverAsync(player.UserId, "rollback", 45);
        await scope.InstallReceiveFailureTriggerAsync();
        var command = Receive(player.UserId, item, "rollback-operation", "rollback-fingerprint");

        await Assert.ThrowsAsync<PostgresException>(() =>
            scope.Presentbox.ReceiveAsync(command, CancellationToken.None));

        Assert.Equal(0, (await scope.Assets.GetAssetsAsync(
            player.UserId,
            CancellationToken.None)).FreeCoin);
        Assert.Equal(0, await scope.ScalarAsync(
            "SELECT COUNT(*)::integer FROM player_asset_ledger WHERE user_id = @user_id AND source_kind = 'presentbox';",
            player.UserId));
        Assert.Equal(0, await scope.ScalarAsync(
            "SELECT COUNT(*)::integer FROM player_operations WHERE user_id = @user_id AND route = 'presentbox/receive';",
            player.UserId));
        Assert.Equal(1, await scope.ScalarAsync(
            "SELECT COUNT(*)::integer FROM player_present_inbox WHERE user_id = @user_id AND state = 'pending';",
            player.UserId));

        await scope.RemoveReceiveFailureTriggerAsync();
        var retry = await scope.Presentbox.ReceiveAsync(command, CancellationToken.None);
        Assert.Equal(PresentboxReceiveStatus.Completed, retry.Status);
        Assert.Equal(45, (await scope.Assets.GetAssetsAsync(
            player.UserId,
            CancellationToken.None)).FreeCoin);
    }

    [Fact]
    public async Task ResponseFreezesAfterBalanceAndEmptyOperationPublishesCurrentBalance()
    {
        await using var scope = await PostgresPresentboxScope.CreateAsync();
        var player = await scope.CreatePlayerAsync();
        var now = new DateTimeOffset(2026, 9, 29, 5, 0, 0, TimeSpan.Zero);
        var firstDelivery = await scope.Presentbox.DeliverAsync(
            Delivery(player.UserId, "response-first", 75, now),
            CancellationToken.None);
        var first = Assert.IsType<PresentboxItem>(firstDelivery.Item);
        var firstCommand = Receive(
            player.UserId,
            first,
            "response-first-operation",
            "response-first-fingerprint");
        var firstResult = await scope.Presentbox.ReceiveAsync(firstCommand, CancellationToken.None);
        Assert.Equal(PresentboxReceiveStatus.Completed, firstResult.Status);
        var firstJson = firstResult.ResponseJson!;
        Assert.Equal("75", System.Text.Json.Nodes.JsonNode.Parse(firstJson)!
            ["user_deposit_amount"]!["free_coin"]!.GetValue<string>());

        var secondDelivery = await scope.Presentbox.DeliverAsync(
            Delivery(player.UserId, "response-second", 25, now.AddSeconds(3)),
            CancellationToken.None);
        var second = Assert.IsType<PresentboxItem>(secondDelivery.Item);
        var secondResult = await scope.Presentbox.ReceiveAsync(
            Receive(
                player.UserId,
                second,
                "response-second-operation",
                "response-second-fingerprint"),
            CancellationToken.None);
        Assert.Equal(PresentboxReceiveStatus.Completed, secondResult.Status);
        Assert.Equal("100", System.Text.Json.Nodes.JsonNode.Parse(secondResult.ResponseJson!)!
            ["user_deposit_amount"]!["free_coin"]!.GetValue<string>());

        var rebuilt = new PostgresPresentboxStore(scope.Configuration, scope.Assets, EquipmentProtocol);
        await rebuilt.InitializeAsync(CancellationToken.None);
        var replay = await rebuilt.ReceiveAsync(firstCommand, CancellationToken.None);
        Assert.Equal(PresentboxReceiveStatus.Replayed, replay.Status);
        Assert.Equal(firstJson, replay.ResponseJson);

        var expiredDelivery = await scope.Presentbox.DeliverAsync(
            Delivery(player.UserId, "response-expired", 90, now.AddMinutes(1)) with
            {
                ExpiresAtUtc = now.AddMinutes(2)
            },
            CancellationToken.None);
        var expired = Assert.IsType<PresentboxItem>(expiredDelivery.Item);
        var emptyResult = await rebuilt.ReceiveAsync(
            new PresentboxReceiveCommand(
                player.UserId,
                [first.SlotId, expired.SlotId],
                expired.PostedAtUtc,
                now.AddMinutes(3),
                "response-empty-operation",
                "response-empty-fingerprint"),
            CancellationToken.None);
        var emptyResponse = System.Text.Json.Nodes.JsonNode.Parse(
            emptyResult.ResponseJson!)!.AsObject();
        Assert.Equal(PresentboxReceiveStatus.Completed, emptyResult.Status);
        Assert.Empty(emptyResponse["received_slots"]!.AsArray());
        Assert.Equal([first.SlotId.ToString()], emptyResponse["ignored_slots"]!.AsArray()
            .Select(node => node!.GetValue<string>()));
        Assert.Equal([expired.SlotId.ToString()], emptyResponse["expired_slots"]!.AsArray()
            .Select(node => node!.GetValue<string>()));
        Assert.Equal("100", emptyResponse["user_deposit_amount"]!["free_coin"]!.GetValue<string>());
        Assert.Equal(100, (await scope.Assets.GetAssetsAsync(
            player.UserId,
            CancellationToken.None)).FreeCoin);
    }

    [Fact]
    public async Task DeliveryKeyIsPersistentAndRejectsChangedPayload()
    {
        await using var scope = await PostgresPresentboxScope.CreateAsync();
        var player = await scope.CreatePlayerAsync();
        var now = DateTimeOffset.UtcNow;
        var command = Delivery(player.UserId, "persistent-key", 10, now);

        var created = await scope.Presentbox.DeliverAsync(command, CancellationToken.None);
        var replay = await scope.Presentbox.DeliverAsync(
            command with { PostedAtUtc = now.AddMinutes(1) },
            CancellationToken.None);
        var conflict = await scope.Presentbox.DeliverAsync(
            command with { Amount = 11 },
            CancellationToken.None);

        Assert.Equal(PresentboxDeliveryStatus.Created, created.Status);
        Assert.Equal(PresentboxDeliveryStatus.Replayed, replay.Status);
        Assert.Equal(created.Item!.SlotId, replay.Item!.SlotId);
        Assert.Equal(PresentboxDeliveryStatus.Conflict, conflict.Status);
    }

    [Fact]
    public async Task DeliveryPersistsExactProtocolSecondPrecision()
    {
        await using var scope = await PostgresPresentboxScope.CreateAsync();
        var player = await scope.CreatePlayerAsync();
        var postedAt = new DateTimeOffset(
            2026,
            8,
            27,
            12,
            34,
            56,
            TimeSpan.Zero).AddTicks(7_654_321);
        var expiresAt = postedAt.AddDays(1).AddTicks(123_456);

        var delivered = await scope.Presentbox.DeliverAsync(
            Delivery(player.UserId, "protocol-second", 10, postedAt) with
            {
                ExpiresAtUtc = expiresAt
            },
            CancellationToken.None);
        var item = Assert.IsType<PresentboxItem>(delivered.Item);

        Assert.Equal(PresentboxDeliveryStatus.Created, delivered.Status);
        Assert.Equal(0, item.PostedAtUtc.Ticks % TimeSpan.TicksPerSecond);
        Assert.Equal(0, item.ExpiresAtUtc.Ticks % TimeSpan.TicksPerSecond);
        Assert.Equal(
            "2026-08-27 21:34:56",
            PresentboxPolicy.FormatProtocolTime(item.PostedAtUtc));
        Assert.Equal(
            "2026-08-28 21:34:56",
            PresentboxPolicy.FormatProtocolTime(item.ExpiresAtUtc));
    }

    [Fact]
    public async Task StableSnapshotDoesNotSkipSecondPageAfterFirstPageReceive()
    {
        await using var scope = await PostgresPresentboxScope.CreateAsync();
        var player = await scope.CreatePlayerAsync();
        var start = DateTimeOffset.UtcNow.AddMinutes(-5);
        for (var index = 0; index < 105; index++)
        {
            var result = await scope.Presentbox.DeliverAsync(
                Delivery(
                    player.UserId,
                    $"page-{index:D3}",
                    1,
                    start.AddSeconds(index)),
                CancellationToken.None);
            Assert.Equal(PresentboxDeliveryStatus.Created, result.Status);
        }

        var now = DateTimeOffset.UtcNow;
        var first = await scope.Presentbox.ListAsync(
            player.UserId,
            0,
            ascending: true,
            "postgres-page-snapshot",
            now,
            CancellationToken.None);
        Assert.Equal(100, first.Items.Count);
        var received = await scope.Presentbox.ReceiveAsync(
            new PresentboxReceiveCommand(
                player.UserId,
                first.Items.Select(item => item.SlotId).ToArray(),
                first.Items.Max(item => item.PostedAtUtc),
                now.AddSeconds(1),
                "postgres-page-receive",
                "postgres-page-receive-fingerprint"),
            CancellationToken.None);
        Assert.Equal(PresentboxReceiveStatus.Completed, received.Status);
        Assert.Equal("100", System.Text.Json.Nodes.JsonNode.Parse(received.ResponseJson!)!
            ["user_deposit_amount"]!["free_coin"]!.GetValue<string>());

        Assert.Equal(5, await scope.Presentbox.RefreshAndCountPendingAsync(player.UserId, now.AddSeconds(2), default));
        var second = await scope.Presentbox.ListAsync(
            player.UserId,
            100,
            ascending: true,
            "postgres-page-snapshot",
            now.AddSeconds(2),
            CancellationToken.None);
        Assert.Equal(5, second.Items.Count);
        Assert.Equal(5, second.TotalCount);
    }

    [Fact]
    public async Task RefreshAndCountExpiresGiftsWithoutCreatingListSnapshots()
    {
        await using var scope = await PostgresPresentboxScope.CreateAsync();
        var player = await scope.CreatePlayerAsync();
        var now = PresentboxPolicy.TruncateToProtocolSecond(DateTimeOffset.UtcNow);
        await scope.Presentbox.DeliverAsync(Delivery(player.UserId, "count-valid", 1, now), default);
        var expiring = await scope.Presentbox.DeliverAsync(
            Delivery(player.UserId, "count-expiring", 3, now), default);
        await scope.ExecuteAsync($"UPDATE player_present_inbox SET expires_at=posted_at+INTERVAL '1 second' WHERE slot_id={expiring.Item!.SlotId}");

        Assert.Equal(1, await scope.Presentbox.RefreshAndCountPendingAsync(player.UserId, now.AddSeconds(2), default));
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_present_list_snapshots WHERE user_id=@user_id", player.UserId));
        Assert.Equal(1, await scope.ScalarAsync("SELECT COUNT(*) FROM player_present_inbox WHERE user_id=@user_id AND state='expired' AND loss_reason='expired'", player.UserId));
        var notice = Assert.Single(await scope.Presentbox.ListLossNoticesAsync(player.UserId, now.AddSeconds(2), default));
        Assert.Equal(3m, notice.Items["1002:0"]);
        Assert.Equal(1, await scope.Presentbox.RefreshAndCountPendingAsync(player.UserId, now.AddSeconds(3), default));
        Assert.Equal(3m, Assert.Single(await scope.Presentbox.ListLossNoticesAsync(player.UserId, now.AddSeconds(3), default)).Items["1002:0"]);
    }

    [Fact]
    public async Task ExpiryRemovesExpiredSnapshotsAcrossPlayers()
    {
        await using var scope = await PostgresPresentboxScope.CreateAsync();
        var player = await scope.CreatePlayerAsync();
        var otherPlayer = await scope.CreatePlayerAsync();
        var now = new DateTimeOffset(2026, 8, 27, 0, 0, 0, TimeSpan.Zero);
        await scope.DeliverAsync(player.UserId, "snapshot-cleanup", 1);

        await scope.Presentbox.ListAsync(
            player.UserId,
            0,
            ascending: true,
            "expired-snapshot",
            now,
            CancellationToken.None);
        await scope.Presentbox.ListAsync(
            otherPlayer.UserId,
            0,
            ascending: true,
            "other-expired-snapshot",
            now,
            CancellationToken.None);
        await scope.Presentbox.ListAsync(
            player.UserId,
            0,
            ascending: true,
            "current-snapshot",
            now + PresentboxPolicy.ListSnapshotLifetime,
            CancellationToken.None);
        await scope.Presentbox.ListAsync(
            otherPlayer.UserId,
            0,
            ascending: true,
            "other-current-snapshot",
            now + PresentboxPolicy.ListSnapshotLifetime,
            CancellationToken.None);

        Assert.Equal(2, await scope.ScalarAsync(
            "SELECT COUNT(*) FROM player_present_list_snapshots WHERE user_id=@user_id", player.UserId));
        await scope.Presentbox.ExpireAsync(now + PresentboxPolicy.ListSnapshotLifetime, default);

        Assert.Equal(1, await scope.ScalarAsync(
            "SELECT COUNT(*)::integer FROM player_present_list_snapshots WHERE user_id = @user_id;",
            player.UserId));
        Assert.Equal(1, await scope.ScalarAsync(
            "SELECT COUNT(*)::integer FROM player_present_list_snapshots WHERE user_id = @user_id;",
            otherPlayer.UserId));
    }

    [Fact]
    public async Task SnapshotExpiryIsBoundedAndSkipsLockedRows()
    {
        await using var scope = await PostgresPresentboxScope.CreateAsync();
        var player = await scope.CreatePlayerAsync();
        var now = PresentboxPolicy.TruncateToProtocolSecond(DateTimeOffset.UtcNow);
        await using var connection = new NpgsqlConnection(scope.Configuration.GetConnectionString("LostFlag"));
        await connection.OpenAsync();
        await using (var seed = new NpgsqlCommand("""
            INSERT INTO player_present_list_snapshots(user_id,snapshot_id,is_ascending,slot_ids,created_at,expires_at)
            SELECT @user,'expired-'||LPAD(n::text,3,'0'),FALSE,ARRAY[]::integer[],@now-INTERVAL '2 hours',@now-INTERVAL '1 hour'
            FROM generate_series(0,104) n
            """, connection))
        {
            seed.Parameters.AddWithValue("user", player.UserId);
            seed.Parameters.AddWithValue("now", now);
            await seed.ExecuteNonQueryAsync();
        }
        await using var transaction = await connection.BeginTransactionAsync();
        await using (var locked = new NpgsqlCommand("SELECT snapshot_id FROM player_present_list_snapshots WHERE user_id=@user AND snapshot_id='expired-000' FOR UPDATE", connection, transaction))
        {
            locked.Parameters.AddWithValue("user", player.UserId);
            Assert.Equal("expired-000", await locked.ExecuteScalarAsync());
        }
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await scope.Presentbox.ListAsync(player.UserId, 0, false, "active", now, timeout.Token);
        await scope.Presentbox.ExpireAsync(now, timeout.Token);
        Assert.Equal(5, await scope.ScalarAsync("SELECT COUNT(*) FROM player_present_list_snapshots WHERE user_id=@user_id AND snapshot_id LIKE 'expired-%'", player.UserId));
        Assert.Equal(1, await scope.ScalarAsync("SELECT COUNT(*) FROM player_present_list_snapshots WHERE user_id=@user_id AND snapshot_id='expired-000'", player.UserId));
        await transaction.RollbackAsync();
        await scope.Presentbox.ExpireAsync(now, default);
        Assert.Equal(1, await scope.ScalarAsync("SELECT COUNT(*) FROM player_present_list_snapshots WHERE user_id=@user_id", player.UserId));
    }

    [Fact]
    public async Task CrossPlayerSlotIsIgnoredAndNeverCredited()
    {
        await using var scope = await PostgresPresentboxScope.CreateAsync();
        var owner = await scope.CreatePlayerAsync();
        var attacker = await scope.CreatePlayerAsync();
        var item = await scope.DeliverAsync(owner.UserId, "owner-only", 90);

        var result = await scope.Presentbox.ReceiveAsync(
            Receive(attacker.UserId, item, "cross-player", "cross-player-fingerprint"),
            CancellationToken.None);

        Assert.Equal(PresentboxReceiveStatus.Completed, result.Status);
        var response = System.Text.Json.Nodes.JsonNode.Parse(result.ResponseJson!)!.AsObject();
        Assert.Empty(response["received_slots"]!.AsArray());
        Assert.Equal(
            [item.SlotId.ToString()],
            response["ignored_slots"]!.AsArray().Select(node => node!.GetValue<string>()));
        Assert.Equal(0, (await scope.Assets.GetAssetsAsync(
            owner.UserId,
            CancellationToken.None)).FreeCoin);
        Assert.Equal(0, (await scope.Assets.GetAssetsAsync(
            attacker.UserId,
            CancellationToken.None)).FreeCoin);
    }

    [Fact]
    public async Task AuditFailureRollsBackDeliveryAndSuccessfulRetryWritesBoth()
    {
        await using var scope = await PostgresPresentboxScope.CreateAsync();
        var player = await scope.CreatePlayerAsync();
        var command = Delivery(
            player.UserId,
            "atomic-audit",
            15,
            DateTimeOffset.UtcNow) with
        {
            AuditAction = "reward.delivered",
            AuditRequestId = "postgres-audit-test",
            AuditReason = "验证投递审计原子性"
        };
        await scope.InstallAuditFailureTriggerAsync();

        await Assert.ThrowsAsync<PostgresException>(() =>
            scope.Presentbox.DeliverAsync(command, CancellationToken.None));
        Assert.Equal(0, await scope.ScalarAsync(
            "SELECT COUNT(*)::integer FROM player_present_inbox WHERE user_id = @user_id;",
            player.UserId));
        Assert.Equal(0, await scope.ScalarAsync(
            "SELECT COUNT(*)::integer FROM audit_events WHERE object_type = 'presentbox_delivery';",
            player.UserId));

        await scope.RemoveAuditFailureTriggerAsync();
        var retry = await scope.Presentbox.DeliverAsync(command, CancellationToken.None);
        Assert.Equal(PresentboxDeliveryStatus.Created, retry.Status);
        Assert.Equal(1, await scope.ScalarAsync(
            "SELECT COUNT(*)::integer FROM player_present_inbox WHERE user_id = @user_id;",
            player.UserId));
        Assert.Equal(1, await scope.ScalarAsync(
            "SELECT COUNT(*)::integer FROM audit_events WHERE object_type = 'presentbox_delivery';",
            player.UserId));
    }

    private static async Task<PresentboxItem> DeliverEquipmentAsync(
        PostgresPresentboxScope scope, long userId, int equipmentId, long amount)
    {
        var result = await scope.Presentbox.DeliverAsync(
            Delivery(userId, $"closing-equipment-{equipmentId}", amount, DateTimeOffset.UtcNow) with
            { SourceKind = "launch_login", SourceId = 93003, AssortmentType = 2501, AssetId = equipmentId },
            CancellationToken.None);
        Assert.Equal(PresentboxDeliveryStatus.Created, result.Status);
        return Assert.IsType<PresentboxItem>(result.Item);
    }

    private static PresentboxReceiveCommand Receive(
        long userId,
        PresentboxItem item,
        string operationId,
        string fingerprint) =>
        new(
            userId,
            [item.SlotId],
            item.PostedAtUtc,
            item.PostedAtUtc.AddSeconds(2),
            operationId,
            fingerprint);

    private static PresentboxDeliveryCommand Delivery(
        long userId,
        string deliveryKey,
        long amount,
        DateTimeOffset now) =>
        new(
            userId,
            deliveryKey,
            "postgres_test",
            1,
            1002,
            0,
            amount,
            "PostgreSQL 测试礼物",
            now,
            now.AddDays(1),
            null);

    private sealed class CatalogEnvironment : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Testing";
        public string ApplicationName { get; set; } = "LostFlag.Server";
        public string ContentRootPath { get; set; } = FindContentRoot();
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();

        private static string FindContentRoot()
        {
            var repository = System.Environment.GetEnvironmentVariable("LOSTFLAG_TEST_REPOSITORY_PATH");
            if (!string.IsNullOrEmpty(repository))
            {
                var configured = Path.Combine(repository, "src", "LostFlag.Server");
                if (File.Exists(Path.Combine(configured, "Content", EquipmentProgressionCatalog.FileName)))
                    return configured;
            }
            for (var directory = new DirectoryInfo(AppContext.BaseDirectory);
                 directory is not null; directory = directory.Parent)
            {
                var path = Path.Combine(directory.FullName, "src", "LostFlag.Server");
                if (File.Exists(Path.Combine(path, "Content", EquipmentProgressionCatalog.FileName)))
                    return path;
            }
            throw new DirectoryNotFoundException("Could not locate equipment content.");
        }
    }

    private sealed class PostgresPresentboxScope : IAsyncDisposable
    {
        private readonly string schemaName;
        private readonly string schemaConnectionString;

        private PostgresPresentboxScope(
            string schemaName,
            string schemaConnectionString,
            IConfiguration configuration,
            PostgresPlayerStore players,
            PostgresPlayerAssetStore assets,
            PostgresPresentboxStore presentbox)
        {
            this.schemaName = schemaName;
            this.schemaConnectionString = schemaConnectionString;
            Configuration = configuration;
            Players = players;
            Assets = assets;
            Presentbox = presentbox;
        }

        public IConfiguration Configuration { get; }
        public PostgresPlayerStore Players { get; }
        public PostgresPlayerAssetStore Assets { get; }
        public PostgresPresentboxStore Presentbox { get; }

        public static async Task<PostgresPresentboxScope> CreateAsync()
        {
            var schemaConnectionString = PostgresTestEnvironment.RequireConnectionString();
            var schemaName = $"lostflag_presentbox_{Guid.NewGuid():N}";
            try
            {
                await using var connection = new NpgsqlConnection(schemaConnectionString);
                await connection.OpenAsync();
                await using var command = new NpgsqlCommand(
                    $"CREATE SCHEMA \"{schemaName}\";",
                    connection);
                await command.ExecuteNonQueryAsync();
            }
            catch (NpgsqlException exception)
            {
                throw PostgresTestEnvironment.Unavailable(exception);
            }

            var connectionString = new NpgsqlConnectionStringBuilder(schemaConnectionString)
            {
                SearchPath = schemaName
            }.ConnectionString;
            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ConnectionStrings:LostFlag"] = connectionString
                })
                .Build();
            await PostgresTestEnvironment.MigrateAsync(configuration, CancellationToken.None);
            var players = new PostgresPlayerStore(configuration);
            await players.InitializeAsync(CancellationToken.None);
            var assets = new PostgresPlayerAssetStore(configuration);
            await assets.InitializeAsync(CancellationToken.None);
            var presentbox = new PostgresPresentboxStore(configuration, assets, EquipmentProtocol,
                PresentboxCharacterTests.Catalog, UnitSkillLevelUpCatalog.EmbeddedDefault);
            await presentbox.InitializeAsync(CancellationToken.None);
            return new PostgresPresentboxScope(
                schemaName,
                schemaConnectionString,
                configuration,
                players,
                assets,
                presentbox);
        }

        public async Task<PlayerRecord> CreatePlayerAsync()
        {
            var pending = await Players.GetOrCreatePendingAsync(
                $"presentbox-{Guid.NewGuid():N}",
                CancellationToken.None);
            await Players.MarkCreatedAsync(
                pending.UserId,
                pending.AccessToken,
                CancellationToken.None);
            return await Players.LoginAsync(pending.UserId, CancellationToken.None);
        }

        public async Task<PresentboxItem> DeliverAsync(
            long userId,
            string key,
            long amount)
        {
            var result = await Presentbox.DeliverAsync(
                Delivery(userId, key, amount, DateTimeOffset.UtcNow),
                CancellationToken.None);
            Assert.Equal(PresentboxDeliveryStatus.Created, result.Status);
            return Assert.IsType<PresentboxItem>(result.Item);
        }

        public async Task<int> ScalarAsync(string sql, long userId)
        {
            await using var connection = new NpgsqlConnection(
                Configuration.GetConnectionString("LostFlag"));
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(sql, connection);
            command.Parameters.AddWithValue("user_id", userId);
            return Convert.ToInt32(await command.ExecuteScalarAsync());
        }

        public Task InstallReceiveFailureTriggerAsync() => ExecuteAsync(
            """
            CREATE FUNCTION reject_present_receive() RETURNS trigger AS $$
            BEGIN
                IF NEW.state = 'received' THEN
                    RAISE EXCEPTION 'forced present-box rollback';
                END IF;
                RETURN NEW;
            END;
            $$ LANGUAGE plpgsql;
            CREATE TRIGGER reject_present_receive_trigger
            BEFORE UPDATE ON player_present_inbox
            FOR EACH ROW EXECUTE FUNCTION reject_present_receive();
            """);

        public Task RemoveReceiveFailureTriggerAsync() => ExecuteAsync(
            """
            DROP TRIGGER reject_present_receive_trigger ON player_present_inbox;
            DROP FUNCTION reject_present_receive();
            """);

        public Task InstallAuditFailureTriggerAsync() => ExecuteAsync(
            """
            CREATE FUNCTION reject_present_audit() RETURNS trigger AS $$
            BEGIN
                IF NEW.object_type = 'presentbox_delivery' THEN
                    RAISE EXCEPTION 'forced present-box audit rollback';
                END IF;
                RETURN NEW;
            END;
            $$ LANGUAGE plpgsql;
            CREATE TRIGGER reject_present_audit_trigger
            BEFORE INSERT ON audit_events
            FOR EACH ROW EXECUTE FUNCTION reject_present_audit();
            """);

        public Task RemoveAuditFailureTriggerAsync() => ExecuteAsync(
            """
            DROP TRIGGER reject_present_audit_trigger ON audit_events;
            DROP FUNCTION reject_present_audit();
            """);

        public async Task ExecuteAsync(string sql)
        {
            await using var connection = new NpgsqlConnection(
                Configuration.GetConnectionString("LostFlag"));
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(sql, connection);
            await command.ExecuteNonQueryAsync();
        }

        public async ValueTask DisposeAsync()
        {
            await using var connection = new NpgsqlConnection(schemaConnectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(
                $"DROP SCHEMA IF EXISTS \"{schemaName}\" CASCADE;",
                connection);
            await command.ExecuteNonQueryAsync();
        }
    }
}
