using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Storage;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class HonorExchangeTests
{
    [Theory]
    [InlineData(NormalShopCatalog.ProductLedgerRevision)]
    [InlineData(NormalShopCatalog.ProductLedgerRevisionV2)]
    [InlineData(NormalShopCatalog.ProductLedgerRevisionV3)]
    public async Task ExchangeConsumesOnlyVesselsAndReplaysWithoutDoubleGrant(string revision)
    {
        var assets = new InMemoryBattleSettlementStore();
        var catalog = new NormalShopCatalog(revision);
        var offer = catalog.FindNormalOffer(NormalShopCatalog.HonorExchangeShopItemId)!;
        Assert.NotNull(offer);
        Assert.Equal(1, offer.OrdinaryCoinPrice);
        Assert.Equal(NormalShopCatalog.HonorVesselItemId, offer.PaymentAssetId);
        Assert.Equal(NormalShopCatalog.ItemAssortmentType, offer.PaymentAssortmentType);
        Assert.Equal(20, offer.RewardAmount);
        Assert.Equal(0, offer.PlayerLimit);
        Assert.DoesNotContain(catalog.GetItemOffers(), o => o.RewardAmount == 20 &&
            o.RewardItemId == NormalShopCatalog.HonorExperienceItemId);
        var store = new NormalShopStore(new ConfigurationBuilder().Build(), assets, catalog);
        var now = new DateTimeOffset(2026, 10, 27, 0, 0, 0, TimeSpan.Zero);
        await assets.TransactAsync(new PlayerAssetTransactionCommand(1, "honor-seed",
            "honor-seed", "test", 0,
            [new(2201, NormalShopCatalog.HonorVesselItemId, 3)], "{}", now), default);
        var request = new NormalShopPurchaseRequest(1, 1, offer.ShopItemId, 2,
            ShopBusinessCalendar.GetBusinessDate(now), now, new JsonObject(), "honor-buy");
        Assert.Equal(NormalShopPurchaseStatus.Completed, (await store.PurchaseAsync(request, default)).Status);
        Assert.Equal(NormalShopPurchaseStatus.Replayed, (await store.PurchaseAsync(request, default)).Status);
        var state = await assets.GetAssetsAsync(1, default);
        Assert.Equal(1, state.Items.Single(i => i.ItemId == NormalShopCatalog.HonorVesselItemId).Amount);
        Assert.Equal(40, state.Items.Single(i => i.ItemId == NormalShopCatalog.HonorExperienceItemId).Amount);
        Assert.Equal(0, state.OrdinaryCoin); Assert.Equal(0, state.FreeCoin);
        var failed = await store.PurchaseAsync(request with { OperationId = "honor-short" }, default);
        Assert.Equal(NormalShopPurchaseStatus.InsufficientMaterial, failed.Status);
        var after = await assets.GetAssetsAsync(1, default);
        Assert.Equal(40, after.Items.Single(i => i.ItemId == NormalShopCatalog.HonorExperienceItemId).Amount);
    }
}
