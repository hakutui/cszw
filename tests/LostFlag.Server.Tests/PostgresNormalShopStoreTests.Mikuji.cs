using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Storage;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed partial class PostgresNormalShopStoreTests
{
    private static Task<PlayerAssetTransactionResult> GrantMikuji(PostgresNormalShopScope scope, long userId, long amount) =>
        scope.AssetSettlements.TransactAsync(new PlayerAssetTransactionCommand(userId,
            "mikuji-seed-"+Guid.NewGuid().ToString("N"), "mikuji-seed", "test", 1,
            [new(9000, 0, amount)], "{}", DateTimeOffset.UtcNow), default);

    [Fact]
    public async Task MikujiAllFiveOffersSettleAndMonthlyLimitsSurviveRestart()
    {
        await using var scope = await PostgresNormalShopScope.CreateAsync();
        var player = await scope.CreatePlayerAsync();
        await GrantMikuji(scope, player.UserId, 5000);
        var day = new DateOnly(2026, 10, 22);
        var now = new DateTimeOffset(2026, 10, 22, 6, 0, 0, TimeSpan.Zero);
        var quantities = new[] { 1, 300, 2, 2, 2 };
        var offers = scope.Catalog.GetMikujiOffers();
        foreach (var (offer, i) in offers.Select((offer, i) => (offer, i)))
        {
            var request = Purchase(player.UserId, offer.ShopItemId, quantities[i], day, now, "mikuji-buy-"+i, 7);
            Assert.Equal(NormalShopPurchaseStatus.Completed, (await scope.Store.PurchaseAsync(request, default)).Status);
            Assert.Equal(NormalShopPurchaseStatus.Replayed, (await scope.Store.PurchaseAsync(request, default)).Status);
        }
        var assets = await scope.AssetSettlements.GetAssetsAsync(player.UserId, default);
        Assert.Equal(3176, assets.Dust);
        Assert.Equal(300, assets.Items.Single(x => x.ItemId == 2000001).Amount);
        Assert.Equal(2, assets.Items.Single(x => x.ItemId == 3000003).Amount);
        Assert.Equal(20, assets.Items.Single(x => x.ItemId == 30000006).Amount);
        Assert.Equal(2, assets.Items.Single(x => x.ItemId == 14000002).Amount);
        Assert.Equal(1, assets.GrowthEquipments.Single(x => x.EquipmentId == 33001).Amount);
        var restarted = new PostgresNormalShopStore(scope.Configuration, scope.AssetSettlements, scope.Catalog);
        Assert.Equal(300, (await restarted.GetStateAsync(player.UserId, day.AddDays(1), default)).Purchases[970700002].PurchaseCount);
        Assert.Equal(NormalShopPurchaseStatus.LimitReached, (await restarted.PurchaseAsync(
            Purchase(player.UserId, 970700002, 1, day.AddDays(1), now.AddDays(1), "same-month", 7), default)).Status);
        Assert.Empty((await restarted.GetStateAsync(player.UserId, new DateOnly(2026, 11, 1), default)).Purchases);
        Assert.Equal(NormalShopPurchaseStatus.Completed, (await restarted.PurchaseAsync(
            Purchase(player.UserId, 970700002, 1, new DateOnly(2026, 11, 1), now.AddDays(10), "next-month", 7), default)).Status);
    }

    [Fact]
    public async Task MikujiHeaderlessPurchaseReplaysAcrossMonthlyResetAfterRestart()
    {
        await using var scope = await PostgresNormalShopScope.CreateAsync();
        var player = await scope.CreatePlayerAsync();
        await GrantMikuji(scope, player.UserId, 600);
        const int shopItemId = 970700001;
        var before = new DateTimeOffset(2026, 10, 31, 20, 59, 55, TimeSpan.Zero);
        var request = Purchase(player.UserId, shopItemId, 1,
            ShopBusinessCalendar.GetBusinessDate(before), before, null, 7);
        var completed = await scope.Store.PurchaseAsync(request, default);
        Assert.Equal(NormalShopPurchaseStatus.Completed, completed.Status);

        var restarted = new PostgresNormalShopStore(scope.Configuration, scope.AssetSettlements, scope.Catalog);
        var retryTime = before.AddSeconds(10);
        var retry = request with { ServerDate = ShopBusinessCalendar.GetBusinessDate(retryTime),
            RequestedAtUtc = retryTime, ResponseSnapshot = new JsonObject { ["receipt"] = "november" } };
        Assert.Equal(new DateOnly(2026, 11, 1), retry.ServerDate);
        var replayed = await restarted.PurchaseAsync(retry, default);
        Assert.Equal(NormalShopPurchaseStatus.Replayed, replayed.Status);
        Assert.Equal(completed.ResponseJson, replayed.ResponseJson);
        var afterReplay = await scope.AssetSettlements.GetAssetsAsync(player.UserId, default);
        Assert.Equal(300, afterReplay.Dust);
        Assert.Equal(1, Assert.Single(afterReplay.GrowthEquipments).Amount);
        Assert.Empty((await restarted.GetStateAsync(player.UserId, retry.ServerDate, default)).Purchases);
        Assert.Equal(1, (await restarted.GetStateAsync(player.UserId, request.ServerDate, default)).Purchases[shopItemId].PurchaseCount);

        var next = await restarted.PurchaseAsync(retry with { RequestedAtUtc = before.AddSeconds(16) }, default);
        Assert.Equal(NormalShopPurchaseStatus.Completed, next.Status);
        Assert.NotEqual(completed.ResponseJson, next.ResponseJson);
        var final = await scope.AssetSettlements.GetAssetsAsync(player.UserId, default);
        Assert.Equal(0, final.Dust);
        Assert.Equal(2, Assert.Single(final.GrowthEquipments).Amount);
        Assert.Equal(1, (await restarted.GetStateAsync(player.UserId, retry.ServerDate, default)).Purchases[shopItemId].PurchaseCount);
    }

    [Fact]
    public async Task MikujiConcurrentOrdersCannotExceed300AndFailedResponseRollsBack()
    {
        await using var scope = await PostgresNormalShopScope.CreateAsync();
        var player = await scope.CreatePlayerAsync();
        await GrantMikuji(scope, player.UserId, 2000);
        var day = new DateOnly(2026, 10, 22);
        var now = DateTimeOffset.UtcNow;
        var request = Purchase(player.UserId, 970700002, 200, day, now, "mikuji-rollback", 7);
        await Assert.ThrowsAsync<InvalidOperationException>(() => scope.Store.PurchaseAsync(request with
        { ResponseFactory = _ => throw new InvalidOperationException("receipt") }, default));
        Assert.Equal(2000, (await scope.AssetSettlements.GetAssetsAsync(player.UserId, default)).Dust);
        Assert.Empty((await scope.Store.GetStateAsync(player.UserId, day, default)).Purchases);
        var results = await Task.WhenAll(Enumerable.Range(0, 2).Select(i => scope.Store.PurchaseAsync(
            request with { OperationId = "mikuji-race-"+i }, default)));
        Assert.Single(results, x => x.Status == NormalShopPurchaseStatus.Completed);
        Assert.Single(results, x => x.Status == NormalShopPurchaseStatus.LimitReached);
        var assets = await scope.AssetSettlements.GetAssetsAsync(player.UserId, default);
        Assert.Equal(1000, assets.Dust);
        Assert.Equal(200, assets.Items.Single(x => x.ItemId == 2000001).Amount);
    }

    [Fact]
    public async Task MikujiInsufficientCurrencyAndUnlimitedOffersUseRealBalances()
    {
        await using var scope = await PostgresNormalShopScope.CreateAsync();
        var player = await scope.CreatePlayerAsync();
        var request = Purchase(player.UserId, 970700003, 2, new DateOnly(2026, 10, 22), DateTimeOffset.UtcNow, "mikuji-poor", 7);
        Assert.Equal(NormalShopPurchaseStatus.InsufficientMikuji, (await scope.Store.PurchaseAsync(request, default)).Status);
        Assert.All((await scope.Store.GetStateAsync(player.UserId, request.ServerDate, default)).Purchases.Values,
            state => Assert.Equal(0, state.PurchaseCount));
        await GrantMikuji(scope, player.UserId, 10);
        Assert.Equal(NormalShopPurchaseStatus.InsufficientMikuji, (await scope.Store.PurchaseAsync(request, default)).Status);
        for (var i = 0; i < 2; i++)
            Assert.Equal(NormalShopPurchaseStatus.Completed, (await scope.Store.PurchaseAsync(
                request with { OperationId = "mikuji-unlimited-"+i }, default)).Status);
        Assert.Equal(2, (await scope.AssetSettlements.GetAssetsAsync(player.UserId, default)).Dust);
    }
}
