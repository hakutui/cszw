using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Storage;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class NormalShopRevisionTests
{
    [Fact]
    public void ShopReleaseBundleAcceptsTheHistoricalFormAndTheExplicitProductFormsOnly()
    {
        var eventRevision = Guid.Parse("e327fd00-b81a-47a8-893f-386b5a2e9406");

        Assert.True(ShopReleaseRevisionBundle.TryParse(
            ShopReleaseRevisionBundle.Create(eventRevision), out var legacy));
        Assert.Equal(NormalShopCatalog.ProductLedgerRevision, legacy!.ProductRevision);

        Assert.True(ShopReleaseRevisionBundle.TryParse(
            ShopReleaseRevisionBundle.Create(
                eventRevision,
                NormalShopCatalog.ProductLedgerRevisionV2), out var v2));
        Assert.Equal(NormalShopCatalog.ProductLedgerRevisionV2, v2!.ProductRevision);

        Assert.True(ShopReleaseRevisionBundle.TryParse(
            ShopReleaseRevisionBundle.Create(
                eventRevision,
                NormalShopCatalog.ProductLedgerRevisionV3), out var v3));
        Assert.Equal(NormalShopCatalog.ProductLedgerRevisionV3, v3!.ProductRevision);

        Assert.False(ShopReleaseRevisionBundle.TryParse(
            $"{ShopReleaseRevisionBundle.Schema};normal=alpha-v1;products=unknown;event={eventRevision:D}",
            out _));
        Assert.False(ShopReleaseRevisionBundle.TryParse(
            $"{ShopReleaseRevisionBundle.Schema};normal=alpha-v2;event={eventRevision:D}",
            out _));
    }

    [Fact]
    public async Task SharedInMemoryStateKeepsV1LimitsAndDailySeedWhenV2IsSelected()
    {
        var assets = new InMemoryBattleSettlementStore();
        var configuration = new ConfigurationBuilder().Build();
        var v1 = new NormalShopCatalog();
        var v2 = new NormalShopCatalog(NormalShopCatalog.ProductLedgerRevisionV2);
        var store = new NormalShopStore(configuration, assets, v1);
        var date = new DateOnly(2026, 9, 7);
        var at = new DateTimeOffset(2026, 9, 7, 12, 0, 0, TimeSpan.Zero);
        var v1Offer = v1.FindItemOffer(830001)!;
        var v2Offer = v2.FindItemOffer(830001)!;

        await FundAsync(
            assets,
            1001,
            v1Offer.OrdinaryCoinPrice + v2Offer.OrdinaryCoinPrice,
            NormalShopCatalog.FreePreciousCoinAssortmentType);
        var completed = await store.PurchaseAsync(
            Request(1001, v1Offer, date, at, "revision-history-v1", "2"),
            v1,
            CancellationToken.None);
        var v2State = await new NormalShopStore(configuration, assets, v2).GetStateAsync(
            1001, date, v2, CancellationToken.None);
        var historicalRetry = await store.PurchaseAsync(
            Request(1001, v2Offer, date, at, "revision-history-v1", "10"),
            v2,
            CancellationToken.None);
        var v2Purchase = await store.PurchaseAsync(
            Request(1001, v2Offer, date, at.AddSeconds(1), "revision-history-v2", "10"),
            v2,
            CancellationToken.None);

        Assert.Equal(NormalShopPurchaseStatus.Completed, completed.Status);
        Assert.Equal(1, v2State.Purchases[830001].PurchaseCount);
        Assert.Equal(
            v1.CreateDailyOfferSet(1001, date).Select(offer => offer.ShopItemId),
            v2State.DailyOffers.Select(offer => offer.ShopItemId));
        Assert.Equal(NormalShopPurchaseStatus.Replayed, historicalRetry.Status);
        Assert.Equal(completed.ResponseJson, historicalRetry.ResponseJson);
        Assert.Equal(NormalShopPurchaseStatus.Completed, v2Purchase.Status);
        Assert.Equal(2, (await store.GetStateAsync(1001, date, v2, CancellationToken.None))
            .Purchases[830001].PurchaseCount);
    }

    private static NormalShopPurchaseRequest Request(
        long userId,
        NormalShopOffer offer,
        DateOnly date,
        DateTimeOffset at,
        string operationId,
        string displayedPrice) =>
        new(
            userId,
            offer.ShopCategory,
            offer.ShopItemId,
            1,
            date,
            at,
            new JsonObject { ["price"] = displayedPrice },
            operationId);

    private static async Task FundAsync(
        InMemoryBattleSettlementStore assets,
        long userId,
        long amount,
        int assortmentType)
    {
        var result = await assets.TransactAsync(
            new PlayerAssetTransactionCommand(
                userId,
                $"normal-shop-revision-fund:{userId}:{amount}:{assortmentType}",
                "normal-shop-revision-fund",
                "normal_shop_revision_test",
                0,
                [new PlayerAssetMutation(
                    assortmentType,
                    0,
                    amount)],
                "{}",
                DateTimeOffset.UtcNow),
            CancellationToken.None);
        Assert.Equal(PlayerAssetTransactionStatus.Completed, result.Status);
    }
}
