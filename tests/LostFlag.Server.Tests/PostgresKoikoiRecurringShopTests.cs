using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Xunit;
using static LostFlag.Server.Tests.PostgresNormalShopEndpointIntegrationTests;

namespace LostFlag.Server.Tests;

public sealed partial class PostgresKoikoiEconomyTests
{
    [Fact]
    public async Task RecurringShopProjectsNativeFieldsWithoutChangingThePermanentLedger()
    {
        await using var scope = await PostgresNormalShopEndpointScope.CreateAsync();
        var game = await CreateShopGameAsync(scope.ConnectionString, 10000);
        var shop = (await game.Call("shop_list", new()))["shop"]!;
        Assert.Equal(10, shop["items"]!.AsArray().Count);
        Assert.Equal(10, shop["user_limit_items"]!.AsArray().Count);
        var catalog = KoikoiShopCatalog.LoadEmbedded(game.Master);
        Assert.Equal(6, catalog.Offers.Count);
        Assert.Equal(10, catalog.AllOffers.Select(x => x.ItemId).Distinct().Count());
        foreach (var offer in KoikoiRecurringShopCatalog.Offers)
        {
            var item = Assert.Single(shop["items"]!.AsArray(), x => x!["id"]!.ToString() == offer.ItemId.ToString())!;
            Assert.Equal(offer.Category.ToString(), item["shop_category"]!.ToString());
            Assert.Equal(offer.GrantedItemId.ToString(), item["sale_any_id"]!.ToString());
            Assert.Equal(offer.ResetType.ToString(), item["reset_type"]!.ToString());
            Assert.False(game.Master.IsCustomisationItem(offer.ItemId));
        }
    }

    [Fact]
    public async Task WeeklyPartialPurchasesIgnoreExistingInventoryAndResetMondayAtFive()
    {
        await using var scope = await PostgresNormalShopEndpointScope.CreateAsync();
        var game = await CreateShopGameAsync(scope.ConnectionString, 5000);
        var clock = new KoikoiShopClock(DateTimeOffset.Parse("2026-11-02T04:59:59+08:00"));
        game.ShopClock = clock;
        game.Now = DateTimeOffset.Parse("2019-12-30T12:00:00+00:00");
        await game.Assets.TransactAsync(new(game.Session.UserId, "stamina-existing", "stamina-existing",
            "test", 0, [new(2201, 1000004, 8)], "{}", clock.GetUtcNow()), CancellationToken.None);
        var id = KoikoiRecurringShopCatalog.WeeklyStaminaOfferId;
        var duplicate = await Task.WhenAll(Buy(game, id, 1, "weekly-first"), Buy(game, id, 1, "weekly-first"));
        Assert.Equal(duplicate[0].ToJsonString(), duplicate[1].ToJsonString());
        await Buy(game, id, 2, "weekly-rest");
        Assert.Equal(4100, await game.Balance());
        Assert.Equal(11, await ItemAmount(game, 1000004));
        Assert.Equal("3", await LimitCount(game, id));
        var error = await Assert.ThrowsAsync<ProtocolException>(() => Buy(game, id, 1, "weekly-over"));
        Assert.Equal("koikoi_shop_limit_reached", error.Code);
        clock.Now = DateTimeOffset.Parse("2026-11-02T05:00:00+08:00");
        Assert.Equal("0", await LimitCount(game, id));
        Assert.Equal(duplicate[0].ToJsonString(), (await Buy(game, id, 1, "weekly-first")).ToJsonString());
        var conflict = await Assert.ThrowsAsync<ProtocolException>(() => Buy(game, id, 2, "weekly-first"));
        Assert.Equal("koikoi_operation_conflict", conflict.Code);
        Assert.Equal(4100, await game.Balance());
        Assert.Equal("0", await LimitCount(game, id));
        await Buy(game, id, 3, "weekly-new");
        Assert.Equal(3200, await game.Balance());
        Assert.Equal(14, await ItemAmount(game, 1000004));
        Assert.Equal("3", await LimitCount(game, id));
    }

    [Fact]
    public async Task PermanentCardBackKeepsTheHistoricalOneTimePurchaseRule()
    {
        await using var scope = await PostgresNormalShopEndpointScope.CreateAsync();
        var game = await CreateShopGameAsync(scope.ConnectionString, 20000);
        var owned = (await game.Assets.GetAssetsAsync(game.Session.UserId, CancellationToken.None))
            .Items.Where(x => x.Amount > 0).Select(x => x.ItemId).ToHashSet();
        var offer = KoikoiShopCatalog.LoadEmbedded(game.Master).Offers.First(x => !owned.Contains(x.ItemId));
        var first = await Buy(game, offer.ItemId, 1, "permanent");
        Assert.Equal(first.ToJsonString(), (await Buy(game, offer.ItemId, 1, "permanent")).ToJsonString());
        Assert.Equal(10000, await game.Balance());
        Assert.Equal(1, await ItemAmount(game, offer.ItemId));
        Assert.Equal("1", await LimitCount(game, offer.ItemId));
        var error = await Assert.ThrowsAsync<ProtocolException>(() => Buy(game, offer.ItemId, 1));
        Assert.Equal("koikoi_shop_item_owned", error.Code);
    }

    [Fact]
    public async Task MonthlyMaterialsHaveIndependentLimitsAndResetOnTheFirstAtFive()
    {
        await using var scope = await PostgresNormalShopEndpointScope.CreateAsync();
        var game = await CreateShopGameAsync(scope.ConnectionString, 60000);
        var clock = new KoikoiShopClock(DateTimeOffset.Parse("2026-11-01T04:59:59+08:00"));
        game.ShopClock = clock;
        var offers = KoikoiRecurringShopCatalog.Offers.Where(x => x.Period == KoikoiShopPeriod.Monthly).ToArray();
        var first = await Buy(game, offers[0].ItemId, 1, "month-first");
        await Buy(game, offers[1].ItemId, 1, "month-earth");
        await Buy(game, offers[2].ItemId, 1, "month-heart");
        Assert.Equal(30000, await game.Balance());
        foreach (var offer in offers)
        {
            Assert.Equal(1, await ItemAmount(game, offer.GrantedItemId));
            var error = await Assert.ThrowsAsync<ProtocolException>(() => Buy(game, offer.ItemId, 1));
            Assert.Equal("koikoi_shop_limit_reached", error.Code);
        }
        clock.Now = DateTimeOffset.Parse("2026-11-01T05:00:00+08:00");
        Assert.Equal(first.ToJsonString(), (await Buy(game, offers[0].ItemId, 1, "month-first")).ToJsonString());
        Assert.Equal("0", await LimitCount(game, offers[0].ItemId));
        foreach (var offer in offers) await Buy(game, offer.ItemId, 1, "next-" + offer.ItemId);
        Assert.Equal(0, await game.Balance());
        foreach (var offer in offers) Assert.Equal(2, await ItemAmount(game, offer.GrantedItemId));
    }

    [Fact]
    public async Task ShortageAndInvalidQuantityLeavePointsItemsAndLimitUnchanged()
    {
        await using var scope = await PostgresNormalShopEndpointScope.CreateAsync();
        var game = await CreateShopGameAsync(scope.ConnectionString, 299);
        var id = KoikoiRecurringShopCatalog.WeeklyStaminaOfferId;
        var shortError = await Assert.ThrowsAsync<ProtocolException>(() => Buy(game, id, 1, "shortage"));
        Assert.Equal("koikoi_shop_point_shortage", shortError.Code);
        foreach (var quantity in new long[] { 0, 4, long.MaxValue })
        {
            var error = await Assert.ThrowsAsync<ProtocolException>(() => Buy(game, id, quantity));
            Assert.Equal("invalid_koikoi_shop_num", error.Code);
        }
        Assert.Equal(299, await game.Balance());
        Assert.Equal(0, await ItemAmount(game, 1000004));
        Assert.Equal("0", await LimitCount(game, id));
        await game.Assets.TransactAsync(new(game.Session.UserId, "stamina-topup", "stamina-topup",
            "test", 0, [new(6000, 0, 1)], "{}", game.Now), CancellationToken.None);
        await Buy(game, id, 1, "shortage");
        Assert.Equal(0, await game.Balance());
        Assert.Equal(1, await ItemAmount(game, 1000004));
        Assert.Equal("1", await LimitCount(game, id));
    }

    [Fact]
    public async Task ConcurrentDifferentOperationsCannotExceedTheWeeklyLimit()
    {
        await using var scope = await PostgresNormalShopEndpointScope.CreateAsync();
        var game = await CreateShopGameAsync(scope.ConnectionString, 5000);
        var id = KoikoiRecurringShopCatalog.WeeklyStaminaOfferId;
        var results = await Task.WhenAll(Attempt("limit-a"), Attempt("limit-b"));
        Assert.Single(results, x => x is null);
        Assert.Equal("koikoi_shop_limit_reached", Assert.Single(results, x => x is not null));
        Assert.Equal(4400, await game.Balance());
        Assert.Equal(2, await ItemAmount(game, 1000004));
        Assert.Equal("2", await LimitCount(game, id));

        async Task<string?> Attempt(string operation)
        {
            try { await Buy(game, id, 2, operation); return null; }
            catch (ProtocolException exception) { return exception.Code; }
        }
    }

    private static async Task<Game> CreateShopGameAsync(string connection, long points)
    {
        var game = await CreateAsync(connection, points: 0);
        // First entry correctly grants the native starter 450 wood slips.
        // Shop boundary tests need an exact balance, independent of that grant.
        var delta = points - await game.Balance();
        await game.Assets.TransactAsync(new(game.Session.UserId, "shop-test-balance", "shop-test-balance",
            "test", 0, [new(6000, 0, delta)], "{}", game.Now), CancellationToken.None);
        return game;
    }

    private static Task<JsonObject> Buy(Game game, long id, long count, string? operation = null) =>
        game.Call("shop_buy_item", new() { ["minigame_shop_item_id"] = id, ["purchase_num"] = count }, operation);

    private static async Task<long> ItemAmount(Game game, long id) =>
        (await game.Assets.GetAssetsAsync(game.Session.UserId, CancellationToken.None)).Items
            .Where(x => x.ItemId == id).Sum(x => x.Amount);

    private static async Task<string> LimitCount(Game game, long id) =>
        (await game.Call("shop_list", new()))["shop"]!["user_limit_items"]!.AsArray()
            .Single(x => x!["minigame_shop_item_id"]!.ToString() == id.ToString())!["count"]!.ToString();

    private sealed class KoikoiShopClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now.ToUniversalTime();
    }
}
