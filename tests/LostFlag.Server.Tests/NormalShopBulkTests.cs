using System.Text.Json;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class NormalShopBulkTests
{
    private static readonly DateOnly Date = new(2026, 10, 18);
    private static readonly DateTimeOffset Now = new(2026, 10, 18, 5, 0, 0, TimeSpan.Zero);
    private const long User = 190001;

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task QuoteAndBuyCoverEveryLimitedProductWithOneDebitAndDurableReplay(int category)
    {
        var (store, assets, catalog) = await CreateAsync();
        var state = await store.GetStateAsync(User, Date, catalog, default);
        var expected = NormalShopBulkPolicy.Offers(category, catalog, state);
        var quote = await store.QuoteAsync(User, category, Date, Now, "release-a", catalog, default);
        Assert.Equal(expected.Count, quote.Items.Count);
        Assert.True(quote.CanPurchase);
        foreach (var line in quote.Items)
            Assert.Equal(expected.Single(offer => offer.ShopItemId == line.ShopItemId).PlayerLimit, line.PurchaseNum);
        var before = await assets.GetAssetsAsync(User, default);
        var request = Request(quote, "bulk-all");
        var results = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ =>
            store.BuyBulkAsync(request, catalog, Response, default)));
        Assert.All(results, result => { Assert.Null(result.ErrorCode); Assert.Equal(results[0].ResponseJson, result.ResponseJson); });
        var after = await assets.GetAssetsAsync(User, default);
        foreach (var cost in quote.Costs)
            Assert.Equal(NormalShopBulkPolicy.Owned(before, cost.AssortmentType, cost.AssetId) - cost.Required,
                NormalShopBulkPolicy.Owned(after, cost.AssortmentType, cost.AssetId));
        foreach (var offer in expected)
            Assert.Contains(after.Items, item => item.ItemId == offer.RewardItemId &&
                item.Amount >= checked(offer.RewardAmount * offer.PlayerLimit));
        var final = await store.GetStateAsync(User, Date, catalog, default);
        Assert.All(expected, offer => Assert.Equal(offer.PlayerLimit, final.Purchases[offer.ShopItemId].PurchaseCount));
        var nextDayReplay = await store.BuyBulkAsync(request with { ServerDate = Date.AddDays(1), RequestedAtUtc = Now.AddDays(1) }, catalog,
            (_, _) => throw new Exception("Replay must not rebuild a receipt"), default);
        Assert.Equal(results[0].ResponseJson, nextDayReplay.ResponseJson);
    }

    [Theory]
    [InlineData(NormalShopCatalog.ProductLedgerRevision)]
    [InlineData(NormalShopCatalog.ProductLedgerRevisionV2)]
    [InlineData(NormalShopCatalog.ProductLedgerRevisionV3)]
    public async Task RetiredGemMirrorsAreExcludedFromBulkQuotesWithoutSpending(string revision)
    {
        var (store, assets, _) = await CreateAsync();
        var catalog = new NormalShopCatalog(revision);
        var before = JsonSerializer.Serialize(await assets.GetAssetsAsync(User, default));
        var quote = await store.QuoteAsync(User, 3, Date, Now, null, catalog, default);
        Assert.Equal(25, quote.Items.Count);
        Assert.DoesNotContain(quote.Items, line => line.ShopItemId is 830025 or 830026);
        Assert.Equal(before, JsonSerializer.Serialize(await assets.GetAssetsAsync(User, default)));
        Assert.Empty((await store.GetStateAsync(User, Date, catalog, default)).Purchases);
    }

    [Fact]
    public async Task InsufficientCurrencyRejectsEntireOrderAndPersistsFailure()
    {
        var (store, assets, catalog) = await CreateAsync(fund: false);
        // Ordinary currency cannot pay the item shop's free-coin total.
        await FundAsync(assets, 1101, 1_000_000_000);
        var quote = await store.QuoteAsync(User, 3, Date, Now, null, catalog, default);
        Assert.False(quote.CanPurchase);
        var request = Request(quote, "poor") with { ReleaseRevision = null };
        var rejected = await store.BuyBulkAsync(request, catalog, Response, default);
        Assert.Equal("normal_shop_bulk_insufficient_balance", rejected.ErrorCode);
        Assert.Empty((await store.GetStateAsync(User, Date, catalog, default)).Purchases);
        Assert.Empty((await assets.GetAssetsAsync(User, default)).Items);
        await FundAsync(assets, 1002, 1_000_000_000);
        Assert.Equal(rejected, await store.BuyBulkAsync(request, catalog, Response, default));
        Assert.Null((await store.BuyBulkAsync(request with { RequestId = "funded" }, catalog, Response, default)).ErrorCode);
    }

    [Theory]
    [InlineData("date")]
    [InlineData("release")]
    [InlineData("expiry")]
    [InlineData("refresh")]
    [InlineData("stock")]
    public async Task ConfirmRejectsAnyStaleSnapshotWithoutSpending(string change)
    {
        var (store, assets, catalog) = await CreateAsync();
        var quote = await store.QuoteAsync(User, 2, Date, Now, "release-a", catalog, default);
        var request = Request(quote, "stale");
        if (change == "date") request = request with { ServerDate = Date.AddDays(1) };
        if (change == "release") request = request with { ReleaseRevision = "release-b" };
        if (change == "expiry") request = request with { RequestedAtUtc = quote.ExpiresAtUtc };
        if (change == "refresh") await store.RefreshDailyAsync(User, Date, catalog, default);
        if (change == "stock")
        {
            var offer = catalog.FindDailyCandidate(quote.Items[0].ShopItemId)!;
            var bought = await store.PurchaseAsync(new NormalShopPurchaseRequest(User, 2, offer.ShopItemId, 1, Date, Now, new JsonObject()), catalog, default);
            Assert.Equal(NormalShopPurchaseStatus.Completed, bought.Status);
        }
        var before = JsonSerializer.Serialize(await assets.GetAssetsAsync(User, default));
        Assert.Equal("normal_shop_bulk_requote_required", (await store.BuyBulkAsync(request, catalog, Response, default)).ErrorCode);
        Assert.Equal(before, JsonSerializer.Serialize(await assets.GetAssetsAsync(User, default)));
    }

    [Fact]
    public async Task ConcurrentDifferentRequestsCannotBuySameStockAndRequestReuseConflicts()
    {
        var (store, assets, catalog) = await CreateAsync();
        var quote = await store.QuoteAsync(User, 1, Date, Now, "release-a", catalog, default);
        var results = await Task.WhenAll(Enumerable.Range(0, 4).Select(index =>
            store.BuyBulkAsync(Request(quote, $"race-{index}"), catalog, Response, default)));
        Assert.Single(results, result => result.ErrorCode is null);
        Assert.Equal(3, results.Count(result => result.ErrorCode == "normal_shop_bulk_requote_required"));
        var conflict = await store.BuyBulkAsync(Request(quote, "race-0") with { QuoteId = Guid.NewGuid().ToString("N") }, catalog, Response, default);
        Assert.Equal("normal_shop_bulk_operation_conflict", conflict.ErrorCode);
    }

    [Fact]
    public async Task CashShopCategoryAndOtherPlayersQuoteAreRejected()
    {
        var (store, _, catalog) = await CreateAsync();
        Assert.Equal("normal_shop_bulk_category_invalid", (await Assert.ThrowsAsync<ProtocolException>(() =>
            store.QuoteAsync(User, 4, Date, Now, null, catalog, default))).Code);
        var quote = await store.QuoteAsync(User, 1, Date, Now, "release-a", catalog, default);
        Assert.Equal("normal_shop_bulk_requote_required", (await store.BuyBulkAsync(
            Request(quote, "other-player") with { UserId = User + 1 }, catalog, Response, default)).ErrorCode);
    }

    [Fact]
    public void PerCurrencyTotalsDoNotOffsetOrSubstituteCurrencies()
    {
        var offers = new[]
        {
            new NormalShopOffer(1, 1, "a", "a", "a", 7, 1000002, 1, 2, 1, true),
            new NormalShopOffer(2, 1, "b", "b", "b", 5, 1000003, 1, 3, 2, true, 1002)
        };
        var costs = offers.GroupBy(offer => (offer.PaymentAssortmentType, offer.PaymentAssetId)).Select(group =>
            new NormalShopBulkCost(group.Key.PaymentAssortmentType, group.Key.PaymentAssetId,
                group.Sum(offer => offer.OrdinaryCoinPrice * offer.PlayerLimit), group.Key.PaymentAssortmentType == 1101 ? 100 : 0)).ToArray();
        var quote = new NormalShopBulkQuote("q", 1, Date, Now, "s", [new(1, 2), new(2, 3)], costs);
        Assert.False(quote.CanPurchase);
        Assert.Contains(costs, cost => cost.AssortmentType == 1101 && cost.Required == 14);
        Assert.Contains(costs, cost => cost.AssortmentType == 1002 && cost.Required == 15);
        Assert.Equal(4, NormalShopBulkPolicy.Mutations(quote, offers).Count);
    }

    private static NormalShopBulkBuyRequest Request(NormalShopBulkQuote quote, string id) =>
        new(User, quote.ShopCategory, quote.QuoteId, id, Date, Now, "release-a");
    private static string Response(IReadOnlyList<NormalShopBulkLine> lines, PlayerAssetBalances assets) =>
        JsonSerializer.Serialize(new { Lines = lines, assets.OrdinaryCoin, assets.FreeCoin });
    private static async Task<(InMemoryNormalShopStore, InMemoryBattleSettlementStore, NormalShopCatalog)> CreateAsync(bool fund = true)
    {
        var assets = new InMemoryBattleSettlementStore();
        if (fund) { await FundAsync(assets, 1101, 1_000_000_000); await FundAsync(assets, 1002, 1_000_000_000); }
        return (new InMemoryNormalShopStore(assets), assets, new NormalShopCatalog(NormalShopCatalog.ProductLedgerRevisionV3));
    }
    private static async Task FundAsync(IPlayerAssetTransactionStore assets, int type, long amount)
    {
        var id = Guid.NewGuid().ToString("N");
        var result = await assets.TransactAsync(new PlayerAssetTransactionCommand(User, id, id, "test", 0,
            [new(type, 0, amount)], "{}", Now), default);
        Assert.Equal(PlayerAssetTransactionStatus.Completed, result.Status);
    }
}
