using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Configuration;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Npgsql;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed partial class PostgresRuinCommonKeyShopTests
{
    private const int OfferId = 940410001;
    private const int KeyId = 40020001;
    private static readonly DateTimeOffset October = new(2026, 10, 15, 12, 0, 0, TimeSpan.Zero);
    // Use the monthly business boundary in JST.
    private static readonly DateTimeOffset NovemberBoundary = new(2026, 10, 31, 20, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task NativeRoutesMergeCommonOfferBuyAndPersistBothCoinBalances(string prefix)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        var clock = new MutableClock(October);
        using var factory = scope.Factory(builder =>
        {
            builder.UseSetting("GameplayPublication:EnforceWindow", "false");
            builder.ConfigureTestServices(services => services.AddSingleton<TimeProvider>(clock));
        });
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        await SeedCoins(scope, session, 150, 250);
        async Task<JsonObject> Post(string route, JsonObject body)
        {
            var response = await protocol.PostEncryptedAsync(prefix + "/shop/" + route,
                session.Key, body, session.UserId, session.Token, session.SessionId);
            Assert.True(response.StatusCode == HttpStatusCode.OK, response.Envelope.ToJsonString());
            return protocol.DecryptResponseBody(response, session.Key);
        }

        var list = await Post("list", new JsonObject { ["shop_categories"] = new JsonArray("3", "5") });
        var common = Assert.Single(list["shop"]!["items"]!.AsArray(), item => item!["id"]!.ToString() == "940410001")!;
        Assert.Equal("3", common["shop_category"]!.ToString());
        Assert.Equal("100", common["use_item_price"]!.ToString());
        Assert.Equal("3", common["reset_type"]!.ToString());
        Assert.Equal("0", CommonLimit(list));
        Assert.True(list["shop"]!["items"]!.AsArray().Count > 1);
        Assert.Equal(20, list["event_shop"]!["items"]!.AsArray().Count(item =>
            int.Parse(item!["id"]!.ToString(), CultureInfo.InvariantCulture) is >= 940400000 and < 940400100));
        Assert.DoesNotContain(list["event_shop"]!["items"]!.AsArray(), item => item!["id"]!.ToString() == "940410001");
        Assert.Equal(0, await Transactions(scope, session));

        var request = Body(2);
        request["request_id"] = "native-common-key";
        var receipt = await Post("buy_item", request);
        Assert.Equal("940410001", receipt["shop_item"]!["id"]!.ToString());
        Assert.Equal("3", receipt["shop_category"]!.ToString());
        Assert.Null(receipt["event_item"]);
        Assert.Null(receipt["daily_item"]);
        Assert.Equal("2", ReceiptLimit(receipt));
        Assert.Equal("2", receipt["user_items"]!.AsArray().Single(item => item!["item_id"]!.ToString() == "40020001")!["item_num"]!.ToString());
        AssertDeposit(receipt, 0, 200);
        Assert.True(JsonNode.DeepEquals(receipt, await Post("buy_item", request)));
        session = await MercenarySupportTestScope.LoginAsync(protocol, prefix, session.Uuid);
        var relogged = await Post("list", new JsonObject { ["shop_categories"] = new JsonArray("3") });
        Assert.Equal("2", CommonLimit(relogged));
        Assert.Equal(2, await Keys(scope, session));
        Assert.Equal(0, await Coin(scope, session, 1002));
        Assert.Equal(200, await Coin(scope, session, 1001));
        Assert.Equal(1, await Transactions(scope, session));
        var persisted = await factory.Services.GetRequiredService<PostgresPlayerAssetStore>().GetAssetsAsync(session.Id, CancellationToken.None);
        Assert.Equal(0, persisted.FreeCoin);
        Assert.Equal(200, persisted.PaidCoin);
    }

    [Theory]
    [InlineData(500L, 700L, 200L, 700L, -300L, 0L)]
    [InlineData(150L, 700L, 0L, 550L, -150L, -150L)]
    [InlineData(0L, 700L, 0L, 400L, 0L, -300L)]
    public async Task CoinFundingUsesFreeFirstThenOnlyTheRequiredPaidRemainder(
        long free, long paid, long expectedFree, long expectedPaid, long freeDebit, long paidDebit)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory();
        using var client = factory.CreateClient();
        var session = await MercenarySupportTestScope.LoginAsync(new ProtocolTestClient(client), "/api");
        await SeedCoins(scope, session, free, paid);
        var flow = Flow(factory.Services, new MutableClock(October));
        var receipt = await Buy(flow, session, 3, "funding", October);
        AssertDeposit(receipt, expectedFree, expectedPaid);
        Assert.Equal(expectedFree, await Coin(scope, session, 1002));
        Assert.Equal(expectedPaid, await Coin(scope, session, 1001));
        Assert.Equal(3, await Keys(scope, session));
        Assert.Equal(freeDebit, await CoinLedger(scope, session, 1002));
        Assert.Equal(paidDebit, await CoinLedger(scope, session, 1001));
        Assert.Equal(freeDebit == 0 ? 0 : 1, await CoinLedgerCount(scope, session, 1002));
        Assert.Equal(paidDebit == 0 ? 0 : 1, await CoinLedgerCount(scope, session, 1001));
        Assert.Equal(1, await Transactions(scope, session));
        Assert.Equal(1, await Operations(scope, session, "completed"));
    }

    [Fact]
    public async Task InsufficientCoinRollsBackAndFailedReceiptSurvivesFundingConflictAndMonthChange()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory();
        using var client = factory.CreateClient();
        var session = await MercenarySupportTestScope.LoginAsync(new ProtocolTestClient(client), "/api");
        await SeedCoins(scope, session, 60, 39);
        var clock = new MutableClock(October);
        var flow = Flow(factory.Services, clock);
        var failure = await Assert.ThrowsAsync<ProtocolException>(() => Buy(flow, session, 1, "failed-funding", October));
        Assert.Equal("shop_insufficient_coin", failure.Code);
        Assert.Equal(60, await Coin(scope, session, 1002));
        Assert.Equal(39, await Coin(scope, session, 1001));
        await AssertNoGrant(scope, session);
        var originalFailure = await FailedReceipt(scope, session);
        await SeedCoins(scope, session, 1000, 1000);
        clock.SetUtcNow(NovemberBoundary);
        var replay = await Assert.ThrowsAsync<ProtocolException>(() => Buy(flow, session, 1, "failed-funding", NovemberBoundary));
        Assert.Equal(failure.Code, replay.Code);
        Assert.Equal(failure.Message, replay.Message);
        var conflict = await Assert.ThrowsAsync<ProtocolException>(() => Buy(flow, session, 2, "failed-funding", NovemberBoundary));
        Assert.Equal("shop_request_conflict", conflict.Code);
        Assert.Equal(originalFailure, await FailedReceipt(scope, session));
        Assert.Equal(1, await Operations(scope, session, "failed"));
        Assert.Equal(1000, await Coin(scope, session, 1002));
        Assert.Equal(1000, await Coin(scope, session, 1001));
        Assert.Equal("0", CommonLimit(await List(flow, session, NovemberBoundary)));
        await AssertNoGrant(scope, session);
        await Buy(flow, session, 1, "new-after-funding", NovemberBoundary);
        Assert.Equal(1, await Keys(scope, session));
        Assert.Equal(900, await Coin(scope, session, 1002));
        Assert.Equal(1000, await Coin(scope, session, 1001));
    }

    [Fact]
    public async Task RealMonthBoundaryResetsListAndPurchaseLimitOnlyAtJstFiveAm()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory();
        using var client = factory.CreateClient();
        var session = await MercenarySupportTestScope.LoginAsync(new ProtocolTestClient(client), "/api");
        await SeedCoins(scope, session, 3000, 700);
        var before = NovemberBoundary.AddSeconds(-1);
        var clock = new MutableClock(before);
        var flow = Flow(factory.Services, clock);
        var first = await Buy(flow, session, 10, "october-ten", before);
        Assert.Equal("0", first["shop_item"]!["enable_item"]!.ToString());
        var exhausted = await List(flow, session, before);
        Assert.Equal("10", CommonLimit(exhausted));
        Assert.Empty(exhausted["shop"]!["enable_item_ids"]!.AsArray());
        var denied = await Assert.ThrowsAsync<ProtocolException>(() => Buy(flow, session, 1, "october-eleven", before));
        Assert.Equal("shop_purchase_limit", denied.Code);
        Assert.Equal(2000, await Coin(scope, session, 1002));
        clock.SetUtcNow(NovemberBoundary);
        var reset = await List(flow, session, before); // Deliberately stale caller timestamp.
        Assert.Equal("0", CommonLimit(reset));
        Assert.Equal("940410001", Assert.Single(reset["shop"]!["enable_item_ids"]!.AsArray())!.ToString());
        Assert.Equal("1", reset["shop"]!["items"]![0]!["enable_item"]!.ToString());
        var failedReplay = await Assert.ThrowsAsync<ProtocolException>(() => Buy(flow, session, 1, "october-eleven", NovemberBoundary));
        Assert.Equal(denied.Code, failedReplay.Code);
        Assert.Equal("0", CommonLimit(await List(flow, session, NovemberBoundary)));
        var second = await Buy(flow, session, 10, "november-ten", before);
        Assert.Equal("10", ReceiptLimit(second));
        AssertDeposit(second, 1000, 700);
        Assert.Equal("10", CommonLimit(await List(flow, session, NovemberBoundary)));
        var novemberDenied = await Assert.ThrowsAsync<ProtocolException>(() => Buy(flow, session, 1, "november-eleven", NovemberBoundary));
        Assert.Equal("shop_purchase_limit", novemberDenied.Code);
        Assert.Equal(20, await Keys(scope, session));
        Assert.Equal(2, await Transactions(scope, session));
        Assert.Equal(-2000, await CoinLedger(scope, session, 1002));
        Assert.Equal(0, await CoinLedger(scope, session, 1001));
    }

    [Fact]
    public async Task SuccessfulExplicitRequestReplaysAcrossMonthsWithoutSpendingOrUsingNewMonthlyQuota()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory();
        using var client = factory.CreateClient();
        var session = await MercenarySupportTestScope.LoginAsync(new ProtocolTestClient(client), "/api");
        await SeedCoins(scope, session, 500, 1000);
        var clock = new MutableClock(October);
        var receipt = await Buy(Flow(factory.Services, clock), session, 10, "cross-month-replay", October);
        AssertDeposit(receipt, 0, 500);
        clock.SetUtcNow(NovemberBoundary);
        var renewed = await MercenarySupportTestScope.LoginAsync(new ProtocolTestClient(client), "/api", session.Uuid);
        var flow = Flow(factory.Services, clock);
        Assert.True(JsonNode.DeepEquals(receipt, await Buy(flow, renewed, 10, "cross-month-replay", NovemberBoundary)));
        Assert.Equal("0", CommonLimit(await List(flow, renewed, NovemberBoundary)));
        Assert.Equal(10, await Keys(scope, renewed));
        Assert.Equal(0, await Coin(scope, renewed, 1002));
        Assert.Equal(500, await Coin(scope, renewed, 1001));
        Assert.Equal(1, await Transactions(scope, renewed));
        Assert.Equal(1, await Operations(scope, renewed, "completed"));
        var conflict = await Assert.ThrowsAsync<ProtocolException>(() => Buy(flow, renewed, 1, "cross-month-replay", NovemberBoundary));
        Assert.Equal("shop_request_conflict", conflict.Code);
        await Buy(flow, renewed, 1, "november-new-request", NovemberBoundary);
        Assert.Equal(11, await Keys(scope, renewed));
        Assert.Equal(400, await Coin(scope, renewed, 1001));
        Assert.Equal("1", CommonLimit(await List(flow, renewed, NovemberBoundary)));
    }

    [Fact]
    public async Task ConcurrentPurchasesCannotExceedTenKeysInOneMonth()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory();
        using var client = factory.CreateClient();
        var session = await MercenarySupportTestScope.LoginAsync(new ProtocolTestClient(client), "/api");
        await SeedCoins(scope, session, 1000, 1000);
        var flow = Flow(factory.Services, new MutableClock(October));
        async Task<string> Attempt(string operation)
        {
            try { await Buy(flow, session, 6, operation, October); return "ok"; }
            catch (ProtocolException exception) { return exception.Code; }
        }
        var outcomes = await Task.WhenAll(Attempt("concurrent-left"), Attempt("concurrent-right"));
        Assert.Equal(1, outcomes.Count(code => code == "ok"));
        Assert.Equal(1, outcomes.Count(code => code == "shop_purchase_limit"));
        Assert.Equal(6, await Keys(scope, session));
        Assert.Equal(400, await Coin(scope, session, 1002));
        Assert.Equal(1000, await Coin(scope, session, 1001));
        await Buy(flow, session, 4, "remaining-four", October);
        var denied = await Assert.ThrowsAsync<ProtocolException>(() => Buy(flow, session, 1, "eleventh", October));
        Assert.Equal("shop_purchase_limit", denied.Code);
        Assert.Equal(10, await Keys(scope, session));
        Assert.Equal(0, await Coin(scope, session, 1002));
        Assert.Equal(1000, await Coin(scope, session, 1001));
        Assert.Equal(2, await Transactions(scope, session));
        Assert.Equal(2, await Operations(scope, session, "completed"));
        Assert.Equal(-1000, await CoinLedger(scope, session, 1002));
        Assert.Equal(0, await CoinLedger(scope, session, 1001));
    }

    [Theory]
    [InlineData(200L, 300L)]
    [InlineData(30L, 300L)]
    public async Task InventoryInt64OverflowRollsBackBothCoinKindsAndTheGrant(long free, long paid)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory();
        using var client = factory.CreateClient();
        var session = await MercenarySupportTestScope.LoginAsync(new ProtocolTestClient(client), "/api");
        await SeedCoins(scope, session, free, paid);
        await scope.ExecuteAsync("INSERT INTO player_asset_balances(user_id,assortment_type,asset_id,amount,updated_at) " +
            "VALUES(@user_id,2201,40020001,9223372036854775807,NOW());", session.Id);
        var flow = Flow(factory.Services, new MutableClock(October));
        var failure = await Assert.ThrowsAsync<ProtocolException>(() => Buy(flow, session, 1, "inventory-overflow", October));
        Assert.Equal("shop_asset_limit", failure.Code);
        Assert.Equal(long.MaxValue, await Keys(scope, session));
        Assert.Equal(free, await Coin(scope, session, 1002));
        Assert.Equal(paid, await Coin(scope, session, 1001));
        Assert.Equal(0, await Transactions(scope, session));
        Assert.Equal(0, await LedgerCount(scope, session));
        Assert.Equal(1, await Operations(scope, session, "failed"));
        Assert.Equal("0", CommonLimit(await List(flow, session, October)));
        await scope.ExecuteAsync("UPDATE player_asset_balances SET amount=0 WHERE user_id=@user_id " +
            "AND assortment_type=2201 AND asset_id=40020001;", session.Id);
        var replay = await Assert.ThrowsAsync<ProtocolException>(() => Buy(flow, session, 1, "inventory-overflow", October));
        Assert.Equal(failure.Code, replay.Code);
        Assert.Equal(0, await Keys(scope, session));
        Assert.Equal(free, await Coin(scope, session, 1002));
        Assert.Equal(paid, await Coin(scope, session, 1001));
        await Buy(flow, session, 1, "inventory-repaired-new-request", October);
        Assert.Equal(1, await Keys(scope, session));
        Assert.Equal(1, await Transactions(scope, session));
    }

    [Fact]
    public async Task EventKeyLifetimeQuotaAndPointsRemainIndependentOfMonthlyCommonKeys()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory();
        using var client = factory.CreateClient();
        var session = await MercenarySupportTestScope.LoginAsync(new ProtocolTestClient(client), "/api");
        await SeedCoins(scope, session, 2000, 1000);
        await scope.ExecuteAsync("INSERT INTO player_event_progress(user_id,event_group_id,event_point,total_event_point,updated_at) " +
            "VALUES(@user_id,53,5000,5000,NOW());", session.Id);
        var clock = new MutableClock(October);
        var flow = Flow(factory.Services, clock);
        var eventReceipt = await flow.BuyAsync(session.StoreSession, new JsonObject
        {
            ["shop_item_id"] = 940400001, ["shop_category"] = "5", ["purchase_num"] = 5
        }, "event-lifetime-five", October, CancellationToken.None);
        Assert.Equal("5", eventReceipt["user_limit_items"]![0]!["count"]!.ToString());
        AssertDeposit(eventReceipt, 2000, 1000);
        await Buy(flow, session, 10, "common-october", October);
        clock.SetUtcNow(NovemberBoundary);
        var list = await List(flow, session, NovemberBoundary);
        Assert.Equal("0", CommonLimit(list));
        Assert.Equal("5", list["event_shop"]!["user_limit_items"]!.AsArray()
            .Single(item => item!["event_shop_item_id"]!.ToString() == "940400001")!["count"]!.ToString());
        Assert.DoesNotContain(list["event_shop"]!["enable_item_ids"]!.AsArray(), id => id!.ToString() == "940400001");
        var denied = await Assert.ThrowsAsync<ProtocolException>(() => flow.BuyAsync(session.StoreSession, new JsonObject
        {
            ["shop_item_id"] = 940400001, ["shop_category"] = "5", ["purchase_num"] = 1
        }, "event-next-month-sixth", NovemberBoundary, CancellationToken.None));
        Assert.Equal("shop_purchase_limit", denied.Code);
        await Buy(flow, session, 10, "common-november", NovemberBoundary);
        Assert.Equal(20, await Keys(scope, session));
        Assert.Equal(5, await Keys(scope, session, 40010001));
        Assert.Equal(2500, await scope.ScalarAsync("SELECT event_point FROM player_event_progress " +
            "WHERE user_id=@user_id AND event_group_id=53;", session.Id));
        Assert.Equal(0, await Coin(scope, session, 1002));
        Assert.Equal(1000, await Coin(scope, session, 1001));
    }

    [Fact]
    public async Task PurchaseWaitingForAssetLockUsesTheMonthAfterItObtainsTheLock()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory();
        using var client = factory.CreateClient();
        var session = await MercenarySupportTestScope.LoginAsync(new ProtocolTestClient(client), "/api");
        await SeedCoins(scope, session, 2000, 0);
        var before = NovemberBoundary.AddSeconds(-1);
        var clock = new MutableClock(before);
        var flow = Flow(factory.Services, clock);
        await Buy(flow, session, 10, "locked-october-ten", before);
        await using var held = new NpgsqlConnection(scope.ConnectionString);
        await held.OpenAsync();
        await using var transaction = await held.BeginTransactionAsync();
        await PostgresPlayerAssetLock.AcquireAsync(held, transaction, session.Id, CancellationToken.None);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var waiting = flow.BuyAsync(session.StoreSession, Body(1), "locked-new-month", before, timeout.Token);
        try
        {
            await WaitForAssetLockWaiter(scope, session, held.ProcessID);
            Assert.False(waiting.IsCompleted);
            clock.SetUtcNow(NovemberBoundary);
        }
        catch
        {
            await timeout.CancelAsync();
            try { await waiting; } catch { /* Observe the canceled purchase before fixture cleanup. */ }
            throw;
        }
        finally { await transaction.RollbackAsync(); }
        var receipt = await waiting;
        Assert.Equal("1", ReceiptLimit(receipt));
        AssertDeposit(receipt, 900, 0);
        Assert.Equal(11, await Keys(scope, session));
        Assert.Equal("1", CommonLimit(await List(flow, session, NovemberBoundary)));
        Assert.Equal(1, await scope.ScalarAsync("SELECT COUNT(*) FROM player_operations WHERE user_id=@user_id " +
            "AND route='ruin/shop_buy_item' AND operation_id='locked-new-month' " +
            "AND created_at=TIMESTAMPTZ '2026-10-31 20:00:00+00' AND state='completed';", session.Id));
    }

    private static RuinKeyShopService Flow(IServiceProvider services, TimeProvider clock) =>
        new(services.GetRequiredService<IConfiguration>(), new RuinKeyShopCatalog(),
            Options.Create(new GameplayPublicationOptions()), clock, services.GetRequiredService<PostgresPlayerAssetStore>());

    private static JsonObject Body(int quantity) => new()
    {
        ["shop_item_id"] = OfferId, ["shop_category"] = "3", ["purchase_num"] = quantity
    };

    private static Task<JsonObject> Buy(RuinKeyShopService flow, SupportTestSession session, int quantity,
        string operation, DateTimeOffset now) => flow.BuyAsync(session.StoreSession, Body(quantity), operation, now, CancellationToken.None);

    private static Task<JsonObject> List(RuinKeyShopService flow, SupportTestSession session, DateTimeOffset now) =>
        flow.ListAsync(session.StoreSession, new JsonObject { ["shop_categories"] = new JsonArray("3", "5") }, now, CancellationToken.None);

    private static Task SeedCoins(MercenarySupportTestScope scope, SupportTestSession session, long free, long paid) =>
        scope.ExecuteAsync($"INSERT INTO player_asset_balances(user_id,assortment_type,asset_id,amount,updated_at) " +
            $"VALUES(@user_id,1002,0,{free},NOW()),(@user_id,1001,0,{paid},NOW()) " +
            "ON CONFLICT(user_id,assortment_type,asset_id) DO UPDATE SET amount=EXCLUDED.amount,updated_at=EXCLUDED.updated_at;", session.Id);

    private static Task<long> Coin(MercenarySupportTestScope scope, SupportTestSession session, int kind) =>
        scope.ScalarAsync($"SELECT COALESCE(SUM(amount),0) FROM player_asset_balances WHERE user_id=@user_id AND assortment_type={kind} AND asset_id=0;", session.Id);

    private static Task<long> Keys(MercenarySupportTestScope scope, SupportTestSession session, int item = KeyId) =>
        scope.ScalarAsync($"SELECT COALESCE(SUM(amount),0) FROM player_asset_balances WHERE user_id=@user_id AND assortment_type=2201 AND asset_id={item};", session.Id);

    private static Task<long> CoinLedger(MercenarySupportTestScope scope, SupportTestSession session, int kind) =>
        scope.ScalarAsync($"SELECT COALESCE(SUM(delta),0) FROM player_asset_ledger WHERE user_id=@user_id AND source_kind='ruin_key_shop' AND assortment_type={kind} AND asset_id=0;", session.Id);

    private static Task<long> CoinLedgerCount(MercenarySupportTestScope scope, SupportTestSession session, int kind) =>
        scope.ScalarAsync($"SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id AND source_kind='ruin_key_shop' AND assortment_type={kind} AND asset_id=0;", session.Id);

    private static Task<long> Transactions(MercenarySupportTestScope scope, SupportTestSession session) =>
        scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_transactions WHERE user_id=@user_id AND source_kind='ruin_key_shop';", session.Id);

    private static Task<long> Operations(MercenarySupportTestScope scope, SupportTestSession session, string state) =>
        scope.ScalarAsync($"SELECT COUNT(*) FROM player_operations WHERE user_id=@user_id AND route='ruin/shop_buy_item' AND state='{state}';", session.Id);

    private static Task<long> LedgerCount(MercenarySupportTestScope scope, SupportTestSession session) =>
        scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id AND source_kind='ruin_key_shop';", session.Id);

    private static async Task AssertNoGrant(MercenarySupportTestScope scope, SupportTestSession session)
    {
        Assert.Equal(0, await Keys(scope, session));
        Assert.Equal(0, await Transactions(scope, session));
        Assert.Equal(0, await LedgerCount(scope, session));
    }

    private static void AssertDeposit(JsonObject response, long free, long paid)
    {
        Assert.Equal(free.ToString(CultureInfo.InvariantCulture), response["user_deposit_amount"]!["free_coin"]!.ToString());
        Assert.Equal(paid.ToString(CultureInfo.InvariantCulture), response["user_deposit_amount"]!["charge_coin"]!.ToString());
    }

    private static string CommonLimit(JsonObject response) => response["shop"]!["user_limit_items"]!.AsArray()
        .Single(item => item!["shop_item_id"]!.ToString() == "940410001")!["count"]!.ToString();

    private static string ReceiptLimit(JsonObject response) => Assert.Single(response["user_limit_items"]!.AsArray())!["count"]!.ToString();

    private static async Task<string> FailedReceipt(MercenarySupportTestScope scope, SupportTestSession session)
    {
        await using var connection = new NpgsqlConnection(scope.ConnectionString);
        await connection.OpenAsync();
        await using var query = new NpgsqlCommand("SELECT request_fingerprint || ':' || response_json::text || ':' || error_code || ':' || created_at::text || ':' || updated_at::text " +
            "FROM player_operations WHERE user_id=@user AND route='ruin/shop_buy_item' AND operation_id='failed-funding';", connection);
        query.Parameters.AddWithValue("user", session.Id);
        return Assert.IsType<string>(await query.ExecuteScalarAsync());
    }

    private static async Task WaitForAssetLockWaiter(MercenarySupportTestScope scope, SupportTestSession session, int holderPid)
    {
        var sql = "SELECT COUNT(*) FROM pg_locks waiting JOIN pg_locks holding ON waiting.locktype=holding.locktype " +
            "AND waiting.classid=holding.classid AND waiting.objid=holding.objid AND waiting.objsubid=holding.objsubid " +
            "AND waiting.database IS NOT DISTINCT FROM holding.database " +
            "JOIN pg_stat_activity activity ON activity.pid=waiting.pid " +
            $"WHERE holding.pid={holderPid} AND holding.locktype='advisory' AND holding.granted AND NOT waiting.granted " +
            $"AND activity.application_name=(SELECT application_name FROM pg_stat_activity WHERE pid={holderPid});";
        for (var attempt = 0; attempt < 100; attempt++)
        {
            if (await scope.ScalarAsync(sql, session.Id) > 0) return;
            await Task.Delay(50);
        }
        Assert.Fail("The purchase did not wait for the held player asset lock within five seconds.");
    }

    private sealed class MutableClock(DateTimeOffset utcNow) : TimeProvider
    {
        private long ticks = utcNow.UtcDateTime.Ticks;
        public override DateTimeOffset GetUtcNow() => new(Interlocked.Read(ref ticks), TimeSpan.Zero);
        public void SetUtcNow(DateTimeOffset value) => Interlocked.Exchange(ref ticks, value.UtcDateTime.Ticks);
    }
}
