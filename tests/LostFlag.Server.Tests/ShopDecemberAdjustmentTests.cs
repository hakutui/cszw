using LostFlag.Server.Application;
using LostFlag.Server.Storage;
using Xunit;

namespace LostFlag.Server.Tests;
public sealed class ShopDecemberAdjustmentTests
{
    [Fact]
    public void ShopCardsPlaceAllMirrorsAfterConsumablesAndKeepUnderlyingEconomics()
    {
        var offers = new SpecializedGameplayShopCatalog().Offers;
        foreach (var category in offers.GroupBy(o => o.ShopCategory))
        {
            var mirrors = category.Where(o => o.RewardType == 2501).ToArray();
            var items = category.Where(o => o.RewardType != 2501).ToArray();
            if (mirrors.Length == 0 || items.Length == 0) continue;
            Assert.True(mirrors.Min(o => int.Parse(o.ToNativeItem()["sort_no"]!.ToString())) >
                items.Max(o => int.Parse(o.ToNativeItem()["sort_no"]!.ToString())),
                $"category={category.Key}: mirror cards must follow consumable cards");
            foreach (var o in category)
            {
                var wire = o.ToNativeItem();
                Assert.Equal(o.Price.ToString(), wire["use_item_price"]!.ToString());
                Assert.Equal(o.EquipmentId.ToString(), wire["sale_any_id"]!.ToString());
                Assert.Equal(o.Limit.ToString(), wire["limit_count"]!.ToString());
            }
        }
        Assert.True(int.Parse(ShopItemSortPolicy.ForWire(1, 2501)) > int.Parse(ShopItemSortPolicy.ForWire(400, 2201)));
    }

    [Fact]
    public void JewelRaidTicketFollowsAllSeventeenPeriodsAndDisabledModeHasNoOffer()
    {
        var source = new NormalShopCatalog(NormalShopCatalog.ProductLedgerRevisionV3);
        var ids = new HashSet<int>();
        for (var period = 1; period <= 17; period++)
        {
            var catalog = source.ForRaidTickets(period);
            var offer = Assert.Single(catalog.GetItemOffers(), o => o.ShopItemId >= 831001);
            Assert.True(ids.Add(offer.ShopItemId));
            Assert.Equal(19_000_001 + LostFlag.Server.Configuration.RaidCalendar.EventGroups[period - 1] * 10, offer.RewardItemId);
            Assert.Equal(100, offer.OrdinaryCoinPrice);
            Assert.Equal(0, offer.PlayerLimit);
            Assert.Equal(1, offer.RewardAmount);
            Assert.Equal(1002, offer.PaymentAssortmentType);
            Assert.Contains($"{offer.RewardItemId:D8}", offer.ImagePath);
            Assert.Null(catalog.FindItemOffer(831000 + period % 17 + 1));
        }
        Assert.DoesNotContain(source.ForRaidTickets(null).GetItemOffers(), o => o.ShopItemId >= 831001);
    }
}

public sealed partial class PostgresNormalShopStoreTests
{
    [Fact]
    public async Task JewelRaidTicketHasNoStockLimitAndSettlesAndReplaysAtomically()
    {
        await using var scope = await PostgresNormalShopScope.CreateAsync();
        var player = await scope.CreatePlayerAsync();
        var catalog = scope.Catalog.ForRaidTickets(2);
        var offer = catalog.FindItemOffer(831002)!;
        await scope.GrantFreeCoinAsync(player.UserId, 20_000);
        var now = new DateTimeOffset(2026, 12, 6, 5, 0, 0, TimeSpan.Zero);
        var date = ShopBusinessCalendar.GetBusinessDate(now);
        var request = Purchase(player.UserId, offer.ShopItemId, 101, date, now, "jewel-ticket-101", 3);
        var first = await scope.Store.PurchaseAsync(request, catalog, default);
        Assert.Equal(NormalShopPurchaseStatus.Completed, first.Status);
        var after = await scope.AssetSettlements.GetAssetsAsync(player.UserId, default);
        Assert.Equal(9_900, after.FreeCoin);
        Assert.Equal(101, after.Items.Single(i => i.ItemId == 19000201).Amount);
        var replay = await scope.Store.PurchaseAsync(request, catalog, default);
        Assert.Equal(NormalShopPurchaseStatus.Replayed, replay.Status);
        Assert.Equal(first.ResponseJson, replay.ResponseJson);
        var poor = await scope.Store.PurchaseAsync(request with {OperationId="too-many-tickets", PurchaseNum=100}, catalog, default);
        Assert.Equal(NormalShopPurchaseStatus.InsufficientFreeCoin, poor.Status);
        after = await scope.AssetSettlements.GetAssetsAsync(player.UserId, default);
        Assert.Equal(9_900, after.FreeCoin);
        Assert.Equal(101, after.Items.Single(i => i.ItemId == 19000201).Amount);
        var second = await scope.Store.PurchaseAsync(request with {OperationId="second-tickets", PurchaseNum=99}, catalog, default);
        Assert.Equal(NormalShopPurchaseStatus.Completed, second.Status);
        after = await scope.AssetSettlements.GetAssetsAsync(player.UserId, default);
        Assert.Equal(0, after.FreeCoin);
        Assert.Equal(200, after.Items.Single(i => i.ItemId == 19000201).Amount);
    }
}
