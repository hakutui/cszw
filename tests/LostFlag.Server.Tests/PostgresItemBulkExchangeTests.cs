using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class PostgresItemBulkExchangeTests
{
    private const string Root = "/item/exchange_all/";
    private static WebApplicationFactory<Program> Factory(MercenarySupportTestScope scope, bool enabled = true) =>
        scope.Factory(b => b.UseSetting("Warehouse193:Enabled", enabled.ToString()));
    private static ProtocolTestClient Client(WebApplicationFactory<Program> f, int version = 216) => new(f.CreateClient(), clientVersion: version);
    private static JsonObject Body(SupportTestSession s, string request, string? quote = null)
    {
        var b = new JsonObject { ["user_id"] = s.Id, ["uuid"] = s.Uuid, ["request_id"] = request };
        if (quote is not null) b["quote_id"] = quote;
        return b;
    }
    private static Task<ProtocolHttpResponse> Post(ProtocolTestClient c, SupportTestSession s, string action,
        string request, string? quote = null, string prefix = "/api") =>
        c.PostEncryptedAsync(prefix + Root + action, s.Key, Body(s, request, quote), s.UserId, s.Token, s.SessionId);
    private static JsonObject Ok(ProtocolTestClient c, SupportTestSession s, ProtocolHttpResponse r)
    {
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        Assert.Null(r.Envelope["error"]);
        return c.DecryptResponseBody(r, s.Key);
    }
    private static void Error(ProtocolHttpResponse r, string code)
    {
        var recoverable = code is "item_exchange_all_refresh" or "item_exchange_all_empty" or
            "item_exchange_all_capacity" or "item_exchange_all_retry" or "warehouse193_disabled";
        if (recoverable)
        {
            Assert.Equal(HttpStatusCode.OK, r.StatusCode);
            Assert.Equal("4200", r.Envelope["error"]!["code"]!.GetValue<string>());
            Assert.Equal(code, r.Envelope["error"]!["reason"]!.GetValue<string>());
            Assert.Equal("50", Assert.Single(r.Envelope["error"]!["btns"]!.AsArray())!["type"]!.GetValue<string>());
        }
        else
        {
            Assert.NotEqual(HttpStatusCode.OK, r.StatusCode);
            Assert.Equal(code, r.Envelope["error"]!["code"]!.GetValue<string>());
        }
    }
    private static async Task Seed(WebApplicationFactory<Program> f, SupportTestSession s, params (long Id, long Num)[] values)
    {
        var store = f.Services.GetRequiredService<IPlayerAssetTransactionStore>();
        foreach (var chunk in values.Chunk(20))
        {
            var id = Guid.NewGuid().ToString("N");
            var r = await store.TransactAsync(new(s.Id, id, id, "fixture", 1,
                chunk.Select(x => new PlayerAssetMutation(2201, x.Id, x.Num)).ToArray(), "{}", DateTimeOffset.UtcNow), default);
            Assert.Equal(PlayerAssetTransactionStatus.Completed, r.Status);
        }
    }
    private static Task<PlayerAssetBalances> Assets(WebApplicationFactory<Program> f, SupportTestSession s) =>
        f.Services.GetRequiredService<IPlayerAssetReader>().GetAssetsAsync(s.Id, default);
    private static long Amount(PlayerAssetBalances a, long id) => a.Items.Where(x => x.ItemId == id).Sum(x => x.Amount);

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task EveryEligibleMaterialIsConvertedOnceWithDurableRecovery(string prefix)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        SupportTestSession s;
        long total;
        string quote;
        using (var f = Factory(scope))
        {
            var c = Client(f); s = await MercenarySupportTestScope.LoginAsync(c, prefix);
            var ids = f.Services.GetRequiredService<UnitRankUpCatalog>().Units.Select(u => (long)u.SegmentItemId).Distinct().ToArray();
            Assert.True(ids.Length > 20);
            await Seed(f, s, ids.Select((id, i) => (id, (long)i + 1)).Append((2000001L, 17L)).Append((999999L, 7L)).ToArray());
            total = ids.Length * (ids.Length + 1L) / 2;
            var preview = Ok(c, s, await Post(c, s, "preview", "quote-all", prefix: prefix));
            quote = preview["quote_id"]!.GetValue<string>();
            Assert.Equal(total, preview["total_num"]!.GetValue<long>());
            Assert.Equal(ids.Length, preview["lines"]!.AsArray().Count);
            Assert.Equal(17, Amount(await Assets(f, s), 2000001));
            var results = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Post(c, s, "confirm", "confirm-all", quote, prefix)));
            var receipts = results.Select(r => Ok(c, s, r)).ToArray();
            Assert.Single(receipts, r => !r["replayed"]!.GetValue<bool>());
            Assert.All(receipts, r => Assert.Equal(total, r["total_num"]!.GetValue<long>()));
            var after = await Assets(f, s);
            Assert.Equal(total + 17, Amount(after, 2000001));
            Assert.Equal(7, Amount(after, 999999));
            Assert.All(ids, id => Assert.Equal(0, Amount(after, id)));
            // Native merge needs explicit zeroes for every exhausted stack.
            Assert.All(ids, id => Assert.Contains(receipts[0]["user_items"]!.AsArray(), i =>
                i!["item_id"]!.GetValue<string>() == id.ToString() && i["item_num"]!.GetValue<string>() == "0"));
            await Seed(f, s, (ids[0], 9), (2000001, -5));
        }
        using var rebuilt = Factory(scope, enabled: false);
        var next = Client(rebuilt);
        foreach (var action in new[] { "confirm", "status" })
        {
            var receipt = Ok(next, s, await Post(next, s, action, "confirm-all", quote, prefix));
            Assert.True(receipt["replayed"]!.GetValue<bool>());
            Assert.Contains(receipt["user_items"]!.AsArray(), i => i!["item_id"]!.GetValue<string>() == "2000001" &&
                i["item_num"]!.GetValue<string>() == (total + 12).ToString());
        }
        Assert.True(Ok(next, s, await Post(next, s, "confirm", "different-request", quote, prefix))["replayed"]!.GetValue<bool>());
        Assert.Equal(total + 12, Amount(await Assets(rebuilt, s), 2000001));
        Assert.Equal(1, await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_transactions WHERE user_id=@user_id AND source_kind='item_exchange_all_v1';", s.Id));
    }

    [Theory]
    [InlineData("source")]
    [InlineData("common")]
    [InlineData("unrelated")]
    [InlineData("new_source")]
    public async Task AnyInventoryChangeRequiresAnewConfirmation(string change)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var f = Factory(scope); var c = Client(f); var s = await MercenarySupportTestScope.LoginAsync(c, "/api");
        await Seed(f, s, (2000101, 3));
        Ok(c, s, await Post(c, s, "preview", "stale-quote"));
        var id = change switch { "source" => 2000101, "common" => 2000001, "new_source" => 2000201, _ => 999999 };
        await Seed(f, s, (id, 1));
        var before = JsonSerializer.Serialize(await Assets(f, s));
        Error(await Post(c, s, "confirm", "stale-confirm", "stale-quote"), "item_exchange_all_refresh");
        Assert.Equal(before, JsonSerializer.Serialize(await Assets(f, s)));
        Assert.Equal("failed", Ok(c, s, await Post(c, s, "status", "stale-confirm", "stale-quote"))["status"]!.GetValue<string>());
        Ok(c, s, await Post(c, s, "preview", "fresh-quote"));
        Ok(c, s, await Post(c, s, "confirm", "fresh-confirm", "fresh-quote"));
    }

    [Fact]
    public async Task CompetingQuotesCannotConsumeTwiceAndRequestCannotChangeQuote()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var f = Factory(scope); var c = Client(f); var s = await MercenarySupportTestScope.LoginAsync(c, "/api");
        await Seed(f, s, (2000101, 13));
        Ok(c, s, await Post(c, s, "preview", "a")); Ok(c, s, await Post(c, s, "preview", "b"));
        var result = await Task.WhenAll(Post(c, s, "confirm", "ra", "a"), Post(c, s, "confirm", "rb", "b"));
        Assert.Single(result, r => r.Envelope["error"] is null);
        Error(Assert.Single(result, r => r.Envelope["error"] is not null), "item_exchange_all_refresh");
        Error(await Post(c, s, "confirm", "ra", "b"), "item_exchange_all_conflict");
        Error(await Post(c, s, "status", "ra", "b"), "item_exchange_all_conflict");
        Assert.Equal(13, Amount(await Assets(f, s), 2000001));
    }

    [Fact]
    public async Task FailedReceiptAndQuoteSurviveRestartWithoutConsumingNewInventory()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        SupportTestSession s;
        using (var f = Factory(scope))
        {
            var c = Client(f); s = await MercenarySupportTestScope.LoginAsync(c, "/api");
            var q = Ok(c, s, await Post(c, s, "preview", "empty")); Assert.False(q["can_exchange"]!.GetValue<bool>());
            Error(await Post(c, s, "confirm", "empty-confirm", "empty"), "item_exchange_all_empty");
            await Seed(f, s, (2000101, 4));
        }
        using var rebuilt = Factory(scope); var next = Client(rebuilt);
        Error(await Post(next, s, "confirm", "empty-confirm", "empty"), "item_exchange_all_empty");
        Assert.Equal("failed", Ok(next, s, await Post(next, s, "status", "empty-confirm", "empty"))["status"]!.GetValue<string>());
        Assert.Equal(4, Amount(await Assets(rebuilt, s), 2000101));
    }

    [Theory]
    [InlineData(false, 216, "warehouse193_disabled")]
    [InlineData(true, 215, "warehouse193_update_required")]
    [InlineData(true, 0, "warehouse193_update_required")]
    public async Task DisabledAndOldClientsCannotCreatePreview(bool enabled, int version, string code)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var f = Factory(scope, enabled); var c = Client(f, version); var s = await MercenarySupportTestScope.LoginAsync(c, "/api");
        Error(await Post(c, s, "preview", "blocked"), code);
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_operations WHERE user_id=@user_id AND route LIKE 'item/exchange_all/%';", s.Id));
    }

    [Fact]
    public async Task TestGateIsAccountScopedAndMissingStatusDoesNotStartAnOperation()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var first = Factory(scope, false); var c1 = Client(first); var s = await MercenarySupportTestScope.LoginAsync(c1, "/api");
        using var f = scope.Factory(b => { b.UseSetting("Warehouse193:Enabled", "false"); b.UseSetting("Warehouse193:TestUserIds:0", s.UserId); });
        var c = Client(f); var another = await MercenarySupportTestScope.LoginAsync(c, "/api");
        Ok(c, s, await Post(c, s, "preview", "only-test-user"));
        Error(await Post(c, another, "preview", "blocked"), "warehouse193_disabled");
        var status = Ok(c, s, await Post(c, s, "status", "missing", "only-test-user"));
        Assert.Equal("not_committed", status["status"]!.GetValue<string>());
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_operations WHERE user_id=@user_id AND route='item/exchange_all/confirm';", s.Id));
    }

    [Fact]
    public async Task ForeignQuoteExpiryAndForgedSelectionAreRejected()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var f = Factory(scope); var c = Client(f); var s = await MercenarySupportTestScope.LoginAsync(c, "/api");
        var other = await MercenarySupportTestScope.LoginAsync(c, "/api");
        await Seed(f, s, (2000101, 9)); await Seed(f, other, (2000101, 9));
        Ok(c, s, await Post(c, s, "preview", "owned"));
        Error(await Post(c, other, "confirm", "steal", "owned"), "item_exchange_all_refresh");
        await scope.ExecuteAsync("UPDATE player_operations SET response_json=jsonb_set(response_json::jsonb,'{ExpiresAt}',to_jsonb('2000-01-01T00:00:00+00:00'::text))::text WHERE user_id=@user_id AND route='item/exchange_all/preview';", s.Id);
        Error(await Post(c, s, "confirm", "expired", "owned"), "item_exchange_all_refresh");
        var forged = Body(s, "forged"); forged["items"] = new JsonArray(2000101);
        Error(await c.PostEncryptedAsync("/api" + Root + "preview", s.Key, forged, s.UserId, s.Token, s.SessionId), "item_exchange_all_invalid");
        Assert.Equal(9, Amount(await Assets(f, s), 2000101));
        Assert.Equal(9, Amount(await Assets(f, other), 2000101));
    }

    [Fact]
    public async Task ReceiptWriteFailureRollsBackAssetsAndCanSafelyResume()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var f = Factory(scope); var c = Client(f); var s = await MercenarySupportTestScope.LoginAsync(c, "/api");
        await Seed(f, s, (2000101, 7)); Ok(c, s, await Post(c, s, "preview", "rollback"));
        await scope.ExecuteAsync("""
            CREATE FUNCTION reject_bulk_receipt() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN IF NEW.route='item/exchange_all/confirm' AND NEW.state='completed' THEN
            RAISE EXCEPTION 'injected receipt failure'; END IF; RETURN NEW; END $$;
            CREATE TRIGGER reject_bulk_receipt BEFORE UPDATE ON player_operations
            FOR EACH ROW EXECUTE FUNCTION reject_bulk_receipt();
            """, s.Id);
        var failed = await Post(c, s, "confirm", "rollback-confirm", "rollback");
        Error(failed, "item_exchange_all_retry");
        Assert.Equal(7, Amount(await Assets(f, s), 2000101)); Assert.Equal(0, Amount(await Assets(f, s), 2000001));
        Assert.Equal("not_committed", Ok(c, s, await Post(c, s, "status", "rollback-confirm", "rollback"))["status"]!.GetValue<string>());
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_transactions WHERE user_id=@user_id AND source_kind='item_exchange_all_v1';", s.Id));
        await scope.ExecuteAsync("DROP TRIGGER reject_bulk_receipt ON player_operations; DROP FUNCTION reject_bulk_receipt();", s.Id);
        Ok(c, s, await Post(c, s, "confirm", "rollback-confirm", "rollback")); Assert.Equal(7, Amount(await Assets(f, s), 2000001));
    }

    [Fact]
    public async Task NativeInt32CapacityIsCheckedBeforeSpend()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var f = Factory(scope); var c = Client(f); var s = await MercenarySupportTestScope.LoginAsync(c, "/api");
        await Seed(f, s, (2000101, 2), (2000001, int.MaxValue - 1));
        Error(await Post(c, s, "preview", "overflow"), "item_exchange_all_capacity");
        Assert.Equal(2, Amount(await Assets(f, s), 2000101)); Assert.Equal(int.MaxValue - 1, Amount(await Assets(f, s), 2000001));
    }
}
