using LostFlag.Server.Application;
using LostFlag.Server.Storage;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed partial class PostgresNormalShopStoreTests
{
    [Fact]
    public async Task CompletionItemDailyLimitRejectsThirdPurchaseResetsNextDayAndReplaysWithoutAnotherDebit()
    {
        await using var scope = await PostgresNormalShopScope.CreateAsync();
        var player = await scope.CreatePlayerAsync();
        var offer = GetItemOffer(scope.Catalog, NormalShopCatalog.ExpeditionCompletionShopItemId);
        Assert.Equal(500, offer.OrdinaryCoinPrice);
        Assert.Equal(NormalShopCatalog.FreePreciousCoinAssortmentType, offer.PaymentAssortmentType);
        Assert.Equal(0, offer.PaymentAssetId);
        Assert.Equal(ExpeditionItemUsePolicy.CompletionItemId, offer.RewardItemId);
        Assert.Equal(1, offer.RewardAmount);
        Assert.Equal(2, offer.PlayerLimit);
        var now = new DateTimeOffset(2031, 2, 4, 20, 59, 57, TimeSpan.Zero);
        var date = ShopBusinessCalendar.GetBusinessDate(now);
        await scope.GrantFreeCoinAsync(player.UserId, 2_000);
        await scope.GrantOrdinaryCoinAsync(player.UserId, 31);
        var seedKey = $"completion-shop-seed:{Guid.NewGuid():N}";
        var seed = await scope.AssetSettlements.TransactAsync(new PlayerAssetTransactionCommand(
            player.UserId, seedKey, seedKey, "completion_shop_test", offer.ShopItemId,
            [new PlayerAssetMutation(1001, 0, 43),
             new PlayerAssetMutation(2201, ExpeditionItemUsePolicy.AcceleratorItemId, 2)],
            "{}", now), CancellationToken.None);
        Assert.Equal(PlayerAssetTransactionStatus.Completed, seed.Status);
        var before = await scope.AssetSettlements.GetAssetsAsync(player.UserId, CancellationToken.None);
        var firstRequest = Purchase(player.UserId, offer.ShopItemId, 1, date, now,
            "completion-shop-first", NormalShopCatalog.ItemShopCategory);
        var first = await scope.Store.PurchaseAsync(firstRequest, CancellationToken.None);
        var second = await scope.Store.PurchaseAsync(firstRequest with
        {
            OperationId = "completion-shop-second", RequestedAtUtc = now.AddSeconds(1)
        }, CancellationToken.None);
        Assert.Equal(NormalShopPurchaseStatus.Completed, first.Status);
        Assert.Equal(NormalShopPurchaseStatus.Completed, second.Status);
        var afterTwo = await scope.AssetSettlements.GetAssetsAsync(player.UserId, CancellationToken.None);
        Assert.Equal(before.FreeCoin - 1_000, afterTwo.FreeCoin);
        Assert.Equal(before.OrdinaryCoin, afterTwo.OrdinaryCoin);
        Assert.Equal(before.PaidCoin, afterTwo.PaidCoin);
        Assert.Equal(2, afterTwo.Items.Single(item => item.ItemId == offer.RewardItemId).Amount);
        Assert.Equal(2, afterTwo.Items.Single(item => item.ItemId == ExpeditionItemUsePolicy.AcceleratorItemId).Amount);
        var rejected = await scope.Store.PurchaseAsync(firstRequest with
        {
            OperationId = "completion-shop-third", RequestedAtUtc = now.AddSeconds(2)
        }, CancellationToken.None);
        Assert.Equal(NormalShopPurchaseStatus.LimitReached, rejected.Status);
        var afterRejected = await scope.AssetSettlements.GetAssetsAsync(player.UserId, CancellationToken.None);
        Assert.Equal(afterTwo.FreeCoin, afterRejected.FreeCoin);
        Assert.Equal(afterTwo.OrdinaryCoin, afterRejected.OrdinaryCoin);
        Assert.Equal(afterTwo.PaidCoin, afterRejected.PaidCoin);
        Assert.Equal(afterTwo.Items.OrderBy(item => item.ItemId), afterRejected.Items.OrderBy(item => item.ItemId));
        Assert.Equal(2, (await scope.Store.GetStateAsync(player.UserId, date, CancellationToken.None))
            .Purchases[offer.ShopItemId].PurchaseCount);

        var restarted = new PostgresNormalShopStore(scope.Configuration, scope.AssetSettlements, scope.Catalog);
        var resetAt = now.AddSeconds(3);
        var nextDay = ShopBusinessCalendar.GetBusinessDate(resetAt);
        Assert.Equal(date.AddDays(1), nextDay);
        Assert.False((await restarted.GetStateAsync(player.UserId, nextDay, CancellationToken.None))
            .Purchases.ContainsKey(offer.ShopItemId));
        var replayRequest = firstRequest with { ServerDate = nextDay, RequestedAtUtc = resetAt };
        var replay = await restarted.PurchaseAsync(replayRequest, CancellationToken.None);
        Assert.Equal(NormalShopPurchaseStatus.Replayed, replay.Status);
        Assert.Equal(first.ResponseJson, replay.ResponseJson);
        Assert.Equal(afterTwo.FreeCoin,
            (await scope.AssetSettlements.GetAssetsAsync(player.UserId, CancellationToken.None)).FreeCoin);
        Assert.False((await restarted.GetStateAsync(player.UserId, nextDay, CancellationToken.None))
            .Purchases.ContainsKey(offer.ShopItemId));
        var next = await restarted.PurchaseAsync(replayRequest with
        {
            OperationId = "completion-shop-next-day", RequestedAtUtc = resetAt.AddSeconds(1)
        }, CancellationToken.None);
        Assert.Equal(NormalShopPurchaseStatus.Completed, next.Status);
        var replayAgain = await restarted.PurchaseAsync(replayRequest, CancellationToken.None);
        Assert.Equal(NormalShopPurchaseStatus.Replayed, replayAgain.Status);
        Assert.Equal(first.ResponseJson, replayAgain.ResponseJson);
        var final = await scope.AssetSettlements.GetAssetsAsync(player.UserId, CancellationToken.None);
        Assert.Equal(before.FreeCoin - 1_500, final.FreeCoin);
        Assert.Equal(before.OrdinaryCoin, final.OrdinaryCoin);
        Assert.Equal(before.PaidCoin, final.PaidCoin);
        Assert.Equal(3, final.Items.Single(item => item.ItemId == offer.RewardItemId).Amount);
        Assert.Equal(2, final.Items.Single(item => item.ItemId == ExpeditionItemUsePolicy.AcceleratorItemId).Amount);
        Assert.Equal(1, (await restarted.GetStateAsync(player.UserId, nextDay, CancellationToken.None))
            .Purchases[offer.ShopItemId].PurchaseCount);
        Assert.Equal(3, await scope.CountAsync(
            "SELECT COUNT(*) FROM normal_shop_orders WHERE user_id=@user_id;", player.UserId));
        Assert.Equal(3, await scope.CountAsync(
            "SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id AND source_kind='normal_shop' AND source_id=830027 AND assortment_type=1002 AND asset_id=0 AND delta=-500;", player.UserId));
        Assert.Equal(3, await scope.CountAsync(
            "SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id AND source_kind='normal_shop' AND source_id=830027 AND assortment_type=2201 AND asset_id=14000002 AND delta=1;", player.UserId));
        Assert.Equal(6, await scope.CountAsync(
            "SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id AND source_kind='normal_shop';", player.UserId));
    }
}
