using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration;
using LostFlag.Server.Application;
using LostFlag.Server.Storage;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class MikujiShopCatalogTests
{
    [Theory]
    [InlineData("2026-10-31T20:59:59Z", 10)]
    [InlineData("2026-10-31T21:00:00Z", 11)]
    public void MonthlyLimitUsesBeijingFirstDayAtFive(string instant, int month)
    {
        var date = ShopBusinessCalendar.GetBusinessDate(DateTimeOffset.Parse(instant));
        Assert.Equal(new DateOnly(2026, month, 1), NormalShopCatalog.GetPurchaseLimitScopeDate(7, date));
    }

    [Fact]
    public async Task HeaderlessPurchaseReplaysAcrossMonthlyResetWithoutSpendingNewAllowance()
    {
        const long userId = 1001;
        const int shopItemId = 970700001;
        var assets = new InMemoryBattleSettlementStore();
        var catalog = new NormalShopCatalog();
        var store = new NormalShopStore(new ConfigurationBuilder().Build(), assets, catalog);
        await assets.TransactAsync(new PlayerAssetTransactionCommand(userId, "monthly-replay-seed",
            "monthly-replay-seed", "test", 1, [new(9000, 0, 600)], "{}", DateTimeOffset.UtcNow), default);
        var before = new DateTimeOffset(2026, 10, 31, 20, 59, 55, TimeSpan.Zero);
        var request = new NormalShopPurchaseRequest(userId, 7, shopItemId, 1,
            ShopBusinessCalendar.GetBusinessDate(before), before, new JsonObject { ["receipt"] = "october" });
        var completed = await store.PurchaseAsync(request, default);
        Assert.Equal(NormalShopPurchaseStatus.Completed, completed.Status);

        var retryTime = before.AddSeconds(10);
        var retry = request with { ServerDate = ShopBusinessCalendar.GetBusinessDate(retryTime),
            RequestedAtUtc = retryTime, ResponseSnapshot = new JsonObject { ["receipt"] = "november" } };
        Assert.Equal(new DateOnly(2026, 11, 1), retry.ServerDate);
        var replayed = await store.PurchaseAsync(retry, default);
        Assert.Equal(NormalShopPurchaseStatus.Replayed, replayed.Status);
        Assert.Equal(completed.ResponseJson, replayed.ResponseJson);
        var afterReplay = await assets.GetAssetsAsync(userId, default);
        Assert.Equal(300, afterReplay.Dust);
        Assert.Equal(1, Assert.Single(afterReplay.GrowthEquipments).Amount);
        Assert.Empty((await store.GetStateAsync(userId, retry.ServerDate, default)).Purchases);
        Assert.Equal(1, (await store.GetStateAsync(userId, request.ServerDate, default)).Purchases[shopItemId].PurchaseCount);

        var next = await store.PurchaseAsync(retry with { RequestedAtUtc = before.AddSeconds(16) }, default);
        Assert.Equal(NormalShopPurchaseStatus.Completed, next.Status);
        Assert.NotEqual(completed.ResponseJson, next.ResponseJson);
        var final = await assets.GetAssetsAsync(userId, default);
        Assert.Equal(0, final.Dust);
        Assert.Equal(2, Assert.Single(final.GrowthEquipments).Amount);
        Assert.Equal(1, (await store.GetStateAsync(userId, retry.ServerDate, default)).Purchases[shopItemId].PurchaseCount);
    }

    [Fact]
    public void BulkGoldMirrorsGiveTenEachAndExcludeGoldGrowthMaterials()
    {
        var now = DateTimeOffset.UtcNow;
        var mirrors = new[] { new PlayerEquipmentRecord(1, 31001, 0, 1, 0, 0, now),
            new PlayerEquipmentRecord(2, 31001, 0, 15, 50, 4, now),
            new PlayerEquipmentRecord(3, 11001, 0, 1, 0, 0, now) };
        var snapshot = EquipmentBulkSalePolicy.Select([1, 3], mirrors, [new(33001, 50)], new HashSet<int>(),
            id => new EquipmentEconomyItem(id, id == 33001 ? 3 : 1, id == 11001 ? 1 : 3, 1, 10000));
        Assert.Equal(20, snapshot.MikujiPoint);
        Assert.Equal(20, snapshot.Projection("token")["total_mikuji_point"]!.GetValue<long>());
    }
}
