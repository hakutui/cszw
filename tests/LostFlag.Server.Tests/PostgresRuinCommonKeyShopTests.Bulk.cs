using System.Net;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed partial class PostgresRuinCommonKeyShopTests
{
    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task BulkEndpointIncludesVisibleCommonKeyAfterAllOrdinaryItemsSellOut(string prefix)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory(builder => builder.UseSetting("GameplayPublication:EnforceWindow", "false"));
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        var now = DateTimeOffset.UtcNow;
        var store = BulkStore(factory.Services);
        await SellOutOrdinary(scope, session, store, now);
        await SeedCoins(scope, session, 150, 850);
        async Task<JsonObject> Post(string route, JsonObject body)
        {
            var response = await protocol.PostEncryptedAsync(prefix + "/shop/" + route,
                session.Key, body, session.UserId, session.Token, session.SessionId);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return protocol.DecryptResponseBody(response, session.Key);
        }
        var list = await Post("list", new JsonObject { ["shop_categories"] = new JsonArray("3") });
        // Independent native-visible expectation: do not derive this from bulk Offers().
        Assert.Contains(list["shop"]!["items"]!.AsArray(), row => row!["id"]!.ToString() == "940410001");
        // The endpoint may select a content-bound ledger different from the fixture's default.
        var ordinary = list["shop"]!["items"]!.AsArray().Where(row => row!["id"]!.ToString() != "940410001").ToArray();
        var values = ordinary.Select(row => $"(@user_id,'{NormalShopCatalog.DailyLimitVersion}',3,'{ShopBusinessCalendar.GetBusinessDate(now):yyyy-MM-dd}'," +
            $"{int.Parse(row!["id"]!.ToString())},{int.Parse(row["limit_count"]!.ToString())},NOW())");
        await scope.ExecuteAsync("INSERT INTO normal_shop_purchase_limits(user_id,catalog_version,shop_category,scope_date,shop_item_id,purchase_count,updated_at) VALUES " +
            string.Join(',', values) + " ON CONFLICT(user_id,catalog_version,shop_category,scope_date,shop_item_id) DO UPDATE SET purchase_count=EXCLUDED.purchase_count;", session.Id);
        var quote = await Post("bulk_quote", new JsonObject { ["shop_category"] = 3 });
        var line = Assert.Single(quote["items"]!.AsArray());
        Assert.Equal("940410001", line!["shop_item_id"]!.ToString());
        Assert.Equal("10", line["purchase_num"]!.ToString());
        Assert.True(quote["can_purchase"]!.GetValue<bool>());
        var request = new JsonObject { ["shop_category"] = 3, ["quote_id"] = quote["quote_id"]!.ToString(), ["request_id"] = "endpoint-key-only" };
        var bought = await Post("bulk_buy", request);
        Assert.Equal("940410001", bought["shop_item"]!["id"]!.ToString());
        Assert.Equal("2201", bought["rewards"]![0]!["any_type"]!.ToString());
        Assert.Equal("40020001", bought["rewards"]![0]!["any_id"]!.ToString());
        Assert.Equal("10", CommonLimit(bought));
        Assert.Equal(10, await Keys(scope, session));
        AssertDeposit(bought, 0, 0);
        await Post("bulk_buy", request);
        Assert.Equal(10, await Keys(scope, session));
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM normal_shop_purchase_limits WHERE user_id=@user_id AND shop_item_id=940410001;", session.Id));
    }

    [Theory]
    [InlineData(1000L, 700L, 0L, 700L)]
    [InlineData(150L, 900L, 0L, 50L)]
    [InlineData(0L, 1000L, 0L, 0L)]
    public async Task BulkKeyOnlyUsesFreeFirstAndPersistsRestartReplay(long free, long paid, long afterFree, long afterPaid)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory();
        using var client = factory.CreateClient();
        var session = await MercenarySupportTestScope.LoginAsync(new ProtocolTestClient(client), "/api");
        var store = BulkStore(factory.Services);
        await SellOutOrdinary(scope, session, store, October);
        await SeedCoins(scope, session, free, paid);
        var quote = await BulkQuote(store, session, October);
        Assert.Equal(OfferId, Assert.Single(quote.Items).ShopItemId);
        var request = BulkRequest(session, quote, October, "key-restart");
        var result = await store.BuyBulkAsync(request, BulkCatalog, BulkResponse, default);
        Assert.Null(result.ErrorCode);
        Assert.Equal(afterFree, await Coin(scope, session, 1002));
        Assert.Equal(afterPaid, await Coin(scope, session, 1001));
        Assert.Equal(10, await Keys(scope, session));
        var restarted = BulkStore(factory.Services);
        Assert.Equal(result.ResponseJson, (await restarted.BuyBulkAsync(request with
            { RequestedAtUtc = NovemberBoundary, ServerDate = ShopBusinessCalendar.GetBusinessDate(NovemberBoundary) },
            BulkCatalog, (_, _) => throw new Exception("Replay rebuilt the receipt"), default)).ResponseJson);
        Assert.Equal("10", CommonLimit(await List(Flow(factory.Services, new MutableClock(October)), session, October)));
        var error = await Assert.ThrowsAsync<ProtocolException>(() => Buy(Flow(factory.Services, new MutableClock(October)), session, 1, "after-bulk", October));
        Assert.Equal("shop_purchase_limit", error.Code);
        Assert.Equal(1, await scope.ScalarAsync("SELECT COUNT(*) FROM player_operations WHERE user_id=@user_id AND route='shop/bulk_buy' AND operation_id='key-restart' AND state='completed';", session.Id));
        Assert.Equal(1, await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_transactions WHERE user_id=@user_id AND source_kind='normal_shop_bulk' AND operation_key LIKE 'normal-shop-bulk:%' AND response_json::jsonb->'purchased_items' @> '[{\"shop_item_id\":940410001}]'::jsonb;", session.Id));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BulkReservesFreeOnlyOrdinaryCostsAndRollsBackWholeInsufficientOrder(bool sufficient)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory();
        using var client = factory.CreateClient();
        var session = await MercenarySupportTestScope.LoginAsync(new ProtocolTestClient(client), "/api");
        var cost = BulkCatalog.GetItemOffers().Where(offer => offer.IsPublished && offer.PlayerLimit > 0)
            .Sum(offer => offer.OrdinaryCoinPrice * offer.PlayerLimit);
        await SeedCoins(scope, session, cost + 150, sufficient ? 850 : 849);
        var store = BulkStore(factory.Services);
        var quote = await BulkQuote(store, session, October);
        Assert.Contains(quote.Items, row => row.ShopItemId == 940410001 && row.PurchaseNum == 10);
        Assert.Contains(quote.Costs, row => row.AssortmentType == 1002 && row.Required == cost + 150);
        Assert.Contains(quote.Costs, row => row.AssortmentType == 1001 && row.Required == 850);
        Assert.Equal(sufficient, quote.CanPurchase);
        var request = BulkRequest(session, quote, October, "combined");
        var result = await store.BuyBulkAsync(request, BulkCatalog, BulkResponse, default);
        if (sufficient)
        {
            Assert.Null(result.ErrorCode);
            Assert.Equal(0, await Coin(scope, session, 1002));
            Assert.Equal(0, await Coin(scope, session, 1001));
            Assert.Equal(10, await Keys(scope, session));
            var state = await store.GetStateAsync(session.Id, ShopBusinessCalendar.GetBusinessDate(October), BulkCatalog, default);
            Assert.All(BulkCatalog.GetItemOffers().Where(offer => offer.IsPublished && offer.PlayerLimit > 0),
                offer => Assert.Equal(offer.PlayerLimit, state.Purchases[offer.ShopItemId].PurchaseCount));
        }
        else
        {
            Assert.Equal("normal_shop_bulk_insufficient_balance", result.ErrorCode);
            Assert.Equal(cost + 150, await Coin(scope, session, 1002));
            Assert.Equal(849, await Coin(scope, session, 1001));
            Assert.Equal(0, await Keys(scope, session));
            Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM normal_shop_purchase_limits WHERE user_id=@user_id;", session.Id));
            Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_transactions WHERE user_id=@user_id AND source_kind='normal_shop_bulk';", session.Id));
            Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id AND source_kind='normal_shop_bulk';", session.Id));
            await SeedCoins(scope, session, cost + 150, 850);
            Assert.Equal(result, await BulkStore(factory.Services).BuyBulkAsync(request, BulkCatalog, BulkResponse, default));
        }
    }

    [Fact]
    public async Task SinglePurchaseInvalidatesBulkQuoteAndMonthChangesResetSharedCount()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory();
        using var client = factory.CreateClient();
        var session = await MercenarySupportTestScope.LoginAsync(new ProtocolTestClient(client), "/api");
        var store = BulkStore(factory.Services);
        await SellOutOrdinary(scope, session, store, October);
        await SeedCoins(scope, session, 2000, 1000);
        var flow = Flow(factory.Services, new MutableClock(October));
        var stale = await BulkQuote(store, session, October);
        await Buy(flow, session, 2, "single-two", October);
        Assert.Equal("normal_shop_bulk_requote_required", (await store.BuyBulkAsync(
            BulkRequest(session, stale, October, "stale-after-single"), BulkCatalog, BulkResponse, default)).ErrorCode);
        var fresh = await BulkQuote(store, session, October);
        Assert.Equal(8, Assert.Single(fresh.Items).PurchaseNum);
        Assert.Null((await store.BuyBulkAsync(BulkRequest(session, fresh, October, "remaining-eight"), BulkCatalog, BulkResponse, default)).ErrorCode);
        Assert.Equal(10, await Keys(scope, session));
        Assert.Equal("10", CommonLimit(await List(flow, session, October)));
        var november = await BulkQuote(store, session, NovemberBoundary);
        Assert.Contains(november.Items, row => row.ShopItemId == 940410001 && row.PurchaseNum == 10);
        Assert.Equal("normal_shop_bulk_requote_required", (await store.BuyBulkAsync(
            BulkRequest(session, fresh, NovemberBoundary, "stale-month"), BulkCatalog, BulkResponse, default)).ErrorCode);
        Assert.Equal(10, await Keys(scope, session));
    }

    [Fact]
    public async Task ConcurrentSingleAndBulkCannotExceedCommonMonthlyLimit()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory();
        using var client = factory.CreateClient();
        var session = await MercenarySupportTestScope.LoginAsync(new ProtocolTestClient(client), "/api");
        var store = BulkStore(factory.Services);
        await SellOutOrdinary(scope, session, store, October);
        await SeedCoins(scope, session, 3000, 1000);
        var quote = await BulkQuote(store, session, October);
        var single = Record.ExceptionAsync(() => Buy(Flow(factory.Services, new MutableClock(October)), session, 1, "race-single", October));
        var bulk = store.BuyBulkAsync(BulkRequest(session, quote, October, "race-bulk"), BulkCatalog, BulkResponse, default);
        await Task.WhenAll(single, bulk);
        var singleError = await single;
        var bulkResult = await bulk;
        if (singleError is null)
        {
            Assert.Equal("normal_shop_bulk_requote_required", bulkResult.ErrorCode);
            var remaining = await BulkQuote(store, session, October);
            Assert.Equal(9, Assert.Single(remaining.Items).PurchaseNum);
            Assert.Null((await store.BuyBulkAsync(BulkRequest(session, remaining, October, "race-finish"), BulkCatalog, BulkResponse, default)).ErrorCode);
        }
        else
        {
            Assert.Equal("shop_purchase_limit", Assert.IsType<ProtocolException>(singleError).Code);
            Assert.Null(bulkResult.ErrorCode);
        }
        Assert.Equal(10, await Keys(scope, session));
        Assert.Equal(2000, await Coin(scope, session, 1002));
        Assert.Equal(1000, await Coin(scope, session, 1001));
    }

    [Fact]
    public async Task BulkRechecksMonthAfterWaitingForPlayerLock()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory();
        using var client = factory.CreateClient();
        var session = await MercenarySupportTestScope.LoginAsync(new ProtocolTestClient(client), "/api");
        var store = BulkStore(factory.Services);
        var before = NovemberBoundary.AddSeconds(-1);
        await SellOutOrdinary(scope, session, store, before);
        await SeedCoins(scope, session, 2000, 0);
        var quote = await BulkQuote(store, session, before);
        var clock = new MutableClock(before);
        await using var held = new NpgsqlConnection(scope.ConnectionString);
        await held.OpenAsync();
        await using var transaction = await held.BeginTransactionAsync();
        await PostgresPlayerAssetLock.AcquireAsync(held, transaction, session.Id, default);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var waiting = store.BuyBulkAsync(BulkRequest(session, quote, before, "wait-across-month") with
            { UtcNow = clock.GetUtcNow }, BulkCatalog, BulkResponse, timeout.Token);
        try
        {
            await WaitForAssetLockWaiter(scope, session, held.ProcessID);
            clock.SetUtcNow(NovemberBoundary);
        }
        catch
        {
            await timeout.CancelAsync();
            try { await waiting; } catch { }
            throw;
        }
        finally { await transaction.RollbackAsync(); }
        Assert.Equal("normal_shop_bulk_requote_required", (await waiting).ErrorCode);
        Assert.Equal(0, await Keys(scope, session));
        Assert.Equal(2000, await Coin(scope, session, 1002));
    }

    private static readonly NormalShopCatalog BulkCatalog = new(NormalShopCatalog.ProductLedgerRevisionV3);

    [Fact]
    public async Task BulkPublicationClosureOmitsCommonKeyAndOtherCategoriesNeverIncludeIt()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory(builder =>
        {
            builder.UseSetting("GameplayPublication:EnforceWindow", "true");
            builder.UseSetting("GameplayPublication:EnableRuin", "false");
            builder.UseSetting("GameplayPublication:StartsAtUtc", "2026-01-01T00:00:00Z");
            builder.UseSetting("GameplayPublication:EndsAtUtc", "2026-02-01T00:00:00Z");
        });
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await MercenarySupportTestScope.LoginAsync(protocol, "/api");
        for (var category = 1; category <= 3; category++)
        {
            var response = await protocol.PostEncryptedAsync("/api/shop/bulk_quote", session.Key,
                new JsonObject { ["shop_category"] = category }, session.UserId, session.Token, session.SessionId);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var quote = protocol.DecryptResponseBody(response, session.Key);
            Assert.DoesNotContain(quote["items"]!.AsArray(), row => row!["shop_item_id"]!.ToString() == "940410001");
        }
    }

    [Fact]
    public async Task ClosingCommonKeyPublicationAfterQuoteRequiresRequote()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory();
        using var client = factory.CreateClient();
        var session = await MercenarySupportTestScope.LoginAsync(new ProtocolTestClient(client), "/api");
        var store = BulkStore(factory.Services);
        await SellOutOrdinary(scope, session, store, October);
        await SeedCoins(scope, session, 1000, 1000);
        var quote = await BulkQuote(store, session, October);
        var result = await store.BuyBulkAsync(BulkRequest(session, quote, October, "closed-after-quote") with
            { UtcNow = () => October, CommonKeyAvailability = _ => false }, BulkCatalog, BulkResponse, default);
        Assert.Equal("normal_shop_bulk_requote_required", result.ErrorCode);
        Assert.Equal(0, await Keys(scope, session));
        Assert.Equal(1000, await Coin(scope, session, 1002));
        Assert.Equal(1000, await Coin(scope, session, 1001));
    }

    [Theory]
    [InlineData(1000L, 500L, true)]
    [InlineData(500L, 1000L, true)]
    [InlineData(1000L, 1500L, false)]
    public async Task ChangedFreePaidSplitRequiresNewConfirmationBeforeAnyMutation(long initialFree, long changedFree, bool requote)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory();
        using var client = factory.CreateClient();
        var session = await MercenarySupportTestScope.LoginAsync(new ProtocolTestClient(client), "/api");
        var store = BulkStore(factory.Services);
        await SellOutOrdinary(scope, session, store, October);
        await SeedCoins(scope, session, initialFree, 1000);
        var quote = await BulkQuote(store, session, October);
        Assert.Equal(Math.Max(0, 1000 - initialFree), quote.Costs.SingleOrDefault(cost => cost.AssortmentType == 1001)?.Required ?? 0);
        await SeedCoins(scope, session, changedFree, 1000);
        var result = await store.BuyBulkAsync(BulkRequest(session, quote, October, "changed-split"), BulkCatalog, BulkResponse, default);
        if (requote)
        {
            Assert.Equal("normal_shop_bulk_requote_required", result.ErrorCode);
            Assert.Equal(changedFree, await Coin(scope, session, 1002));
            Assert.Equal(1000, await Coin(scope, session, 1001));
            Assert.Equal(0, await Keys(scope, session));
        }
        else
        {
            // Balance changes alone do not invalidate a quote whose actual debit stays identical.
            Assert.Null(result.ErrorCode);
            Assert.Equal(changedFree - 1000, await Coin(scope, session, 1002));
            Assert.Equal(1000, await Coin(scope, session, 1001));
            Assert.Equal(10, await Keys(scope, session));
        }
    }
    private static PostgresNormalShopStore BulkStore(IServiceProvider services) => new(
        services.GetRequiredService<IConfiguration>(), services.GetRequiredService<PostgresPlayerAssetStore>());
    private static Task<NormalShopBulkQuote> BulkQuote(PostgresNormalShopStore store, SupportTestSession session, DateTimeOffset now) =>
        store.QuoteAsync(session.Id, 3, ShopBusinessCalendar.GetBusinessDate(now), now, null, BulkCatalog, default, true);
    private static NormalShopBulkBuyRequest BulkRequest(SupportTestSession session, NormalShopBulkQuote quote, DateTimeOffset now, string id) =>
        new(session.Id, 3, quote.QuoteId, id, ShopBusinessCalendar.GetBusinessDate(now), now, null) { IncludeCommonKey = true };
    private static string BulkResponse(IReadOnlyList<NormalShopBulkLine> lines, PlayerAssetBalances assets) => new JsonObject().ToJsonString();
    private static async Task SellOutOrdinary(MercenarySupportTestScope scope, SupportTestSession session, PostgresNormalShopStore store, DateTimeOffset now)
    {
        await SeedCoins(scope, session, 1_000_000_000, 0);
        var date = ShopBusinessCalendar.GetBusinessDate(now);
        var quote = await store.QuoteAsync(session.Id, 3, date, now, null, BulkCatalog, default);
        Assert.DoesNotContain(quote.Items, row => row.ShopItemId == 940410001);
        var result = await store.BuyBulkAsync(new(session.Id, 3, quote.QuoteId, "ordinary-sellout", date, now, null), BulkCatalog, BulkResponse, default);
        Assert.Null(result.ErrorCode);
    }
}
