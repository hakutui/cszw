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

public sealed class PostgresShopPurchaseRetentionTests
{
    private const string Route = "specialized/totalwar_shop_buy_item";
    private const int Item = 980050001;

    [Fact]
    public void RecoveryFingerprintMatchesTheOriginalPersistedJournalFormat()
    {
        Assert.Equal("45320E2ABC8B90C1ABFEC9359A62C753FAF75769050A8486A89F35024CFC05E2",
            SpecializedGameplayShopPurchaseHistory.Fingerprint(5, Item, 1));
        Assert.Equal("1123073F86D0C0D449737EB0D7E8F899AA54B4D3989B4E5AA87BB791E6953829",
            SpecializedGameplayShopPurchaseHistory.Fingerprint(5, Item, 5));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(5)]
    [InlineData(100000)]
    [InlineData(int.MaxValue)]
    public void RecoveryUsesVerifiedPaidQuantityWithoutCappingPreviouslyOversoldStock(int quantity)
    {
        var offer = new SpecializedGameplayShopCatalog().ForTotalWar(5).Single(o => o.ShopItemId == Item);
        Assert.Equal(quantity, SpecializedGameplayShopPurchaseHistory.RecoverQuantity(offer, Item,
            -offer.Price * quantity, SpecializedGameplayShopPurchaseHistory.Fingerprint(5, Item, quantity)));
    }

    [Theory]
    [InlineData("missing-catalog")]
    [InlineData("missing-item")]
    [InlineData("different-item")]
    [InlineData("missing-debit")]
    [InlineData("credit")]
    [InlineData("zero")]
    [InlineData("overflow")]
    [InlineData("fractional")]
    [InlineData("wrong-quantity")]
    [InlineData("wrong-period")]
    [InlineData("changed-price")]
    public void UnverifiableHistoryNeverGuessesTheQuantity(string problem)
    {
        SpecializedGameplayShopOffer? offer = new SpecializedGameplayShopCatalog().ForTotalWar(5).Single(o => o.ShopItemId == Item);
        long? item = Item;
        long? debit = -offer.Price;
        var fingerprint = SpecializedGameplayShopPurchaseHistory.Fingerprint(5, Item, 1);
        switch (problem)
        {
            case "missing-catalog": offer = null; break;
            case "missing-item": item = null; break;
            case "different-item": item++; break;
            case "missing-debit": debit = null; break;
            case "credit": debit = 5; break;
            case "zero": debit = 0; break;
            case "overflow": debit = long.MinValue; break;
            case "fractional": debit = -6; break;
            case "wrong-quantity": debit = -10; break;
            case "wrong-period": fingerprint = SpecializedGameplayShopPurchaseHistory.Fingerprint(4, Item, 1); break;
            case "changed-price": offer = offer with { Price = 1 }; break;
        }
        var error = Assert.Throws<ProtocolException>(() =>
            SpecializedGameplayShopPurchaseHistory.RecoverQuantity(offer, item, debit, fingerprint));
        Assert.Equal("shop_purchase_history_unavailable", error.Code);
    }

    [Fact]
    public async Task MigrationPreservesAccountStockWhileAllowingReceiptRepairAndExplicitDelete()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync(213);
        await using var connection = new NpgsqlConnection(scope.ConnectionString);
        await connection.OpenAsync();
        await Sql(connection, """
            INSERT INTO player_operations(user_id,route,operation_id,request_fingerprint,state,response_json,
                created_at,updated_at,completed_at)
            VALUES(700001,'specialized/totalwar_shop_buy_item','stock','original','completed',
                '{"shop_item":{"id":"980050001","raid_id":"0","totalwar_id":"5"},"purchase_num":"3"}',
                '2026-11-01Z','2026-11-01Z','2026-11-01Z');
            """);
        var config = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["ConnectionStrings:LostFlag"] = scope.ConnectionString }).Build();
        await PostgresTestEnvironment.MigrateAsync(config, default);
        await Sql(connection, """
            UPDATE player_operations SET response_json='{"$lostflag_operation_response_expired":1}'
            WHERE user_id=700001;
            UPDATE player_operations SET updated_at=updated_at+interval '1 second' WHERE user_id=700001;
            """);
        Assert.Equal(3, await Count(scope, 700001));
        Assert.Equal(3, await scope.ScalarAsync("SELECT SUM(purchase_count) FROM commerce_shop_purchase_days WHERE user_id=@user_id;", 700001));
        Assert.Equal(1, await scope.ScalarAsync("SELECT COUNT(*) FROM commerce_shop_purchase_lines WHERE user_id=@user_id;", 700001));
        await Sql(connection, """
            UPDATE player_operations SET response_json=
                '{"shop_item":{"id":"980050001","raid_id":"0","totalwar_id":"5"},"purchase_num":"4"}'
            WHERE user_id=700001;
            """);
        Assert.Equal(4, await Count(scope, 700001));
        await Sql(connection, "DELETE FROM player_operations WHERE user_id=700001;");
        Assert.Equal(0, await Count(scope, 700001));
    }

    [Fact]
    public async Task RetainedAndPreviouslyLostStockSurviveReloginAndCannotBePurchasedAgain()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory(SelectLatest);
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var first = await MercenarySupportTestScope.LoginAsync(protocol, "/api");
        var second = await MercenarySupportTestScope.LoginAsync(protocol, "/api");
        var flow = factory.Services.GetRequiredService<SpecializedGameplayShopService>();
        foreach (var session in new[] { first, second }) await SeedBalance(scope, session.Id);
        await Buy(flow, first, "sold-out", 5);
        await Buy(flow, second, "other-user", 1);
        await Expire(scope, first.Id);
        Assert.Equal(5, await Count(scope, first.Id));
        await AssertLimit(flow, first, "retained-stock");
        // Reproduce damage left by the pre-214 retention trigger. The operation
        // identity, original fingerprint, debit ledger and owned rewards survive.
        await scope.ExecuteAsync("DELETE FROM commerce_shop_purchase_lines WHERE user_id=@user_id;", first.Id);
        Assert.Equal(0, await Count(scope, first.Id));
        await AssertLimit(flow, first, "damaged-direct-purchase");
        Assert.Equal(5, await Count(scope, first.Id));
        var debitEntries = await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id;", first.Id);
        first = await MercenarySupportTestScope.LoginAsync(protocol, "/api", first.Uuid);
        var shelves = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => flow.ExecuteAsync(first.StoreSession,
            "totalwar_shop_list", new JsonObject { ["totalwar_id"] = 5 }, null, DateTimeOffset.UtcNow, default)));
        foreach (var shelf in shelves)
        {
            var item = shelf["shop"]!["items"]!.AsArray().Single(row => row!["id"]!.ToString() == Item.ToString());
            Assert.Equal("5", item!["purchase_count"]!.ToString());
            Assert.DoesNotContain(shelf["shop"]!["enable_item_ids"]!.AsArray(), row => row!.ToString() == Item.ToString());
        }
        Assert.Equal(5, await Count(scope, first.Id));
        Assert.Equal(1, await Count(scope, second.Id));
        await AssertLimit(flow, first, "after-relogin");
        var replay = await Assert.ThrowsAsync<ProtocolException>(() => Buy(flow, first, "sold-out", 5));
        Assert.Equal("operation_conflict", replay.Code);
        Assert.Equal(debitEntries, await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id;", first.Id));
        Assert.Equal(975, await scope.ScalarAsync("SELECT totalwar_point FROM player_totalwar_statuses WHERE user_id=@user_id AND totalwar_id=5;", first.Id));
        Assert.Equal(50, await scope.ScalarAsync("SELECT amount FROM player_asset_balances WHERE user_id=@user_id AND assortment_type=2201 AND asset_id=2000001;", first.Id));
    }

    [Fact]
    public async Task RecoveredStockKeepsOriginalTimeForResetWindowsAndRollsBackWithThePurchase()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory(SelectLatest);
        using var client = factory.CreateClient();
        var session = await MercenarySupportTestScope.LoginAsync(new ProtocolTestClient(client), "/api");
        var flow = factory.Services.GetRequiredService<SpecializedGameplayShopService>();
        await SeedBalance(scope, session.Id);
        await Buy(flow, session, "old-stock", 2);
        await scope.ExecuteAsync("""
            UPDATE player_operations SET completed_at='2026-11-01Z'
            WHERE user_id=@user_id AND route='specialized/totalwar_shop_buy_item';
            """, session.Id);
        await Expire(scope, session.Id);
        await scope.ExecuteAsync("DELETE FROM commerce_shop_purchase_lines WHERE user_id=@user_id;", session.Id);
        await using var connection = new NpgsqlConnection(scope.ConnectionString);
        await connection.OpenAsync();
        var catalog = new SpecializedGameplayShopCatalog();
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await PostgresPlayerAssetLock.AcquireAsync(connection, transaction, session.Id, default);
            await SpecializedGameplayShopPurchaseHistory.RestoreAsync(connection, transaction, session.Id, catalog, default);
            var lifetime = await SpecializedGameplayShopService.ReadPurchasesAsync(connection, transaction,
                session.Id, Route, 5, [], DateTimeOffset.UtcNow, default);
            var afterBoundary = await SpecializedGameplayShopService.ReadPurchasesAsync(connection, transaction,
                session.Id, Route, 5, [Item], DateTimeOffset.Parse("2026-11-02Z"), default);
            Assert.Equal(2, lifetime[Item]);
            Assert.Equal(0, afterBoundary[Item]);
            await transaction.RollbackAsync();
        }
        Assert.Equal(0, await Count(scope, session.Id));
        await flow.ExecuteAsync(session.StoreSession, "totalwar_shop_list", new JsonObject { ["totalwar_id"] = 5 },
            null, DateTimeOffset.UtcNow, default);
        Assert.Equal(2, await Count(scope, session.Id));
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task InvalidHistoricalDebitBlocksANewPurchaseWithoutWritingStockOrGrantingRewards(string prefix)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory(SelectLatest);
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        var flow = factory.Services.GetRequiredService<SpecializedGameplayShopService>();
        await SeedBalance(scope, session.Id);
        await Buy(flow, session, "bad-history", 1);
        await Expire(scope, session.Id);
        await scope.ExecuteAsync("""
            DELETE FROM commerce_shop_purchase_lines WHERE user_id=@user_id;
            UPDATE player_asset_ledger SET delta=-10 WHERE user_id=@user_id AND source_key LIKE '%:debit';
            """, session.Id);
        var error = await Assert.ThrowsAsync<ProtocolException>(() => Buy(flow, session, "must-not-buy", 1));
        Assert.Equal("shop_purchase_history_unavailable", error.Code);
        var native = await protocol.PostEncryptedAsync(prefix + "/totalwar/shop_buy_item", session.Key,
            new JsonObject { ["totalwar_id"] = "5", ["totalwar_shop_item_id"] = Item.ToString(),
                ["purchase_num"] = "1", ["request_id"] = "native-history-check" },
            session.UserId, session.Token, session.SessionId);
        Assert.Equal(System.Net.HttpStatusCode.OK, native.StatusCode);
        Assert.Equal("4200", native.Envelope["error"]!["code"]!.ToString());
        Assert.Contains("历史购买", native.Envelope["error"]!["mes"]!.ToString());
        var body = JsonNode.Parse(new ProtocolCrypto(TestMessageCipher.Instance).Decrypt(native.Envelope["body"]!.GetValue<string>(), session.Key))!;
        Assert.Equal("shop_purchase_history_unavailable", body["lostflag_error_reason"]!.ToString());
        Assert.Equal(0, await Count(scope, session.Id));
        Assert.Equal(995, await scope.ScalarAsync("SELECT totalwar_point FROM player_totalwar_statuses WHERE user_id=@user_id AND totalwar_id=5;", session.Id));
        Assert.Equal(10, await scope.ScalarAsync("SELECT amount FROM player_asset_balances WHERE user_id=@user_id AND assortment_type=2201 AND asset_id=2000001;", session.Id));
    }

    private static Task<long> Count(MercenarySupportTestScope scope, long user) => scope.ScalarAsync(
        "SELECT COALESCE(SUM(purchase_count),0) FROM commerce_shop_purchase_totals WHERE user_id=@user_id AND route='specialized/totalwar_shop_buy_item';", user);
    private static Task SeedBalance(MercenarySupportTestScope scope, long user) => scope.ExecuteAsync("""
        INSERT INTO player_totalwar_statuses(user_id,totalwar_id,totalwar_point,total_totalwar_point,created_at,updated_at)
        VALUES(@user_id,5,1000,1000,NOW(),NOW());
        """, user);
    private static Task Expire(MercenarySupportTestScope scope, long user) => scope.ExecuteAsync("""
        UPDATE player_operations SET response_json='{"$lostflag_operation_response_expired":1}'
        WHERE user_id=@user_id AND route='specialized/totalwar_shop_buy_item' AND state='completed';
        """, user);
    private static Task<JsonObject> Buy(SpecializedGameplayShopService flow, SupportTestSession session,
        string operation, int quantity) => flow.ExecuteAsync(session.StoreSession, "totalwar_shop_buy_item", new JsonObject
        { ["totalwar_id"] = 5, ["totalwar_shop_item_id"] = Item, ["purchase_num"] = quantity }, operation, DateTimeOffset.UtcNow, default);
    private static async Task AssertLimit(SpecializedGameplayShopService flow, SupportTestSession session, string operation)
    {
        var error = await Assert.ThrowsAsync<ProtocolException>(() => Buy(flow, session, operation, 1));
        Assert.Equal("shop_purchase_limit", error.Code);
    }
    private static async Task Sql(NpgsqlConnection connection, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }
    private static void SelectLatest(IWebHostBuilder builder)
    {
        builder.UseSetting("GameplayPublication:EnforceWindow", "false");
        builder.UseSetting("GameplayPublication:TotalWarId", "5");
    }
}
