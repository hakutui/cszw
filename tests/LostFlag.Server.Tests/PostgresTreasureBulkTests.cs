using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class PostgresTreasureBulkTests
{
    private static WebApplicationFactory<Program> Factory(MercenarySupportTestScope scope, bool enabled = true) => scope.Factory(b =>
    {
        b.UseSetting("Warehouse193:Enabled", enabled.ToString());
        b.UseSetting("Ruin:EnableExploration", "true");
        // Production publishes the native wall clock with a non-UTC offset.
        b.UseSetting("LostFlag:CompatibilityServerTime", "2030-05-06T03:00:00+09:00");
    });
    private static ProtocolTestClient Client(WebApplicationFactory<Program> f, int version = 216) => new(f.CreateClient(), clientVersion: version);
    private static Task<ProtocolHttpResponse> Post(ProtocolTestClient c, SupportTestSession s, string action,
        JsonObject body, string prefix = "/api") =>
        c.PostEncryptedAsync(prefix + "/treasure/open_all/" + action, s.Key, body, s.UserId, s.Token, s.SessionId);
    private static JsonObject Ok(ProtocolTestClient c, SupportTestSession s, ProtocolHttpResponse r)
    { Assert.Equal(HttpStatusCode.OK, r.StatusCode); Assert.Null(r.Envelope["error"]); return c.DecryptResponseBody(r, s.Key); }
    private static void Error(ProtocolHttpResponse r, string code, bool bulk = true)
    {
        var recoverable = bulk && code is "treasure_bulk_refresh" or "treasure_bulk_empty" or
            "treasure_bulk_active" or "treasure_bulk_retry" or "inventory_asset_limit" or "inventory_insufficient" or "warehouse193_disabled";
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
    private static JsonObject Request(string id) => new() { ["request_id"] = id };
    private static JsonObject Confirm(string quote, string id = "confirm") => new() { ["quote_id"] = quote, ["request_id"] = id };
    private static JsonObject Execute(string job, int sequence) => new() { ["job_id"] = job, ["sequence"] = sequence };
    private static JsonObject Status(string job, int after = -1) => new() { ["job_id"] = job, ["after_sequence"] = after };
    private static async Task Seed(WebApplicationFactory<Program> f, SupportTestSession s, int type, long id, long amount)
    {
        var op = Guid.NewGuid().ToString("N");
        Assert.Equal(PlayerAssetTransactionStatus.Completed, (await f.Services.GetRequiredService<IPlayerAssetTransactionStore>()
            .TransactAsync(new(s.Id, op, op, "fixture", 1, [new(type, id, amount)], "{}", DateTimeOffset.UtcNow), default)).Status);
    }
    private static Task<PlayerAssetBalances> Assets(WebApplicationFactory<Program> f, SupportTestSession s) =>
        f.Services.GetRequiredService<IPlayerAssetReader>().GetAssetsAsync(s.Id, default);
    private static async Task<SupportTestSession> Login(ProtocolTestClient c, string prefix = "/api")
    {
        var s = await MercenarySupportTestScope.LoginAsync(c, prefix);
        Ok(c, s, await c.PostEncryptedAsync(prefix + "/user/preload", s.Key, new(), s.UserId, s.Token, s.SessionId));
        return s;
    }
    private static long TreasureCount(PlayerAssetBalances a, long id) => a.RuinAssets.Where(i => i.AssortmentType == 10201 && i.AssetId == id).Sum(i => i.Amount);
    private static async Task<string> DbText(MercenarySupportTestScope scope, long user, string sql)
    {
        await using var c = new NpgsqlConnection(scope.ConnectionString); await c.OpenAsync();
        await using var q = new NpgsqlCommand(sql, c); q.Parameters.AddWithValue("user_id", user);
        return (string)(await q.ExecuteScalarAsync())!;
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task AllKindsRunIn99BatchesWithConcurrentReplayRestartAndFreshInventory(string prefix)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        SupportTestSession s; string immutableFirst; int[] ids; long total;
        using (var f = Factory(scope))
        {
            var c = Client(f); s = await Login(c, prefix);
            var catalog = f.Services.GetRequiredService<RecoveredTreasureCatalog>();
            ids = catalog.Treasures.Select(i => int.Parse(i["id"]!.ToString())).Order().Take(2).ToArray();
            await Seed(f, s, 10201, ids[0], 205); await Seed(f, s, 10201, ids[1], 3); total = 208;
            var quote = Ok(c, s, await Post(c, s, "preview", Request("all"), prefix));
            Assert.Equal(total, quote["total_count"]!.GetValue<long>()); Assert.Equal(2, quote["lines"]!.AsArray().Count);
            Assert.Equal(205, TreasureCount(await Assets(f, s), ids[0]));
            Ok(c, s, await Post(c, s, "confirm", Confirm("all"), prefix));
            var raw = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => Post(c, s, "execute", Execute("all", 0), prefix)));
            var replies = raw.Select(r => Ok(c, s, r)).ToArray();
            Assert.Single(replies, r => !r["replayed"]!.GetValue<bool>());
            Assert.All(replies, r => { Assert.Equal(99, r["batch_count"]!.GetValue<int>()); Assert.Equal(99, r["job"]!["opened_count"]!.GetValue<long>()); });
            foreach (var r in replies) TreasureOpenRewardContractAssertions.AssertNativePairing(r, catalog.Resolve(ids[0]));
            immutableFirst = replies[0]["rewards"]!.ToJsonString();
            Assert.All(replies, r => Assert.Equal(immutableFirst, r["rewards"]!.ToJsonString()));
            var legacy = await c.PostEncryptedAsync(prefix + "/treasure/open", s.Key,
                new JsonObject { ["open_treasure_id"] = ids[0], ["open_num"] = 1 }, s.UserId, s.Token, s.SessionId);
            Error(legacy, "treasure_bulk_active", bulk: false);
            // New stock is outside the already-confirmed selection and must survive completion.
            await Seed(f, s, 10201, ids[0], 2);
            Error(await Post(c, s, "preview", Request("second"), prefix), "treasure_bulk_active");
        }
        using var rebuilt = Factory(scope, enabled: false); var next = Client(rebuilt);
        var state = Ok(next, s, await Post(next, s, "status", new(), prefix));
        Assert.Equal("all", state["job_id"]!.GetValue<string>()); Assert.Equal(1, state["next_sequence"]!.GetValue<int>());
        Assert.Equal(immutableFirst, state["receipts"]![0]!["rewards"]!.ToJsonString());
        foreach (var seq in new[] { 1, 2, 3 })
        {
            var receipt = Ok(next, s, await Post(next, s, "execute", Execute("all", seq), prefix));
            Assert.InRange(receipt["batch_count"]!.GetValue<int>(), 1, 99);
        }
        var complete = Ok(next, s, await Post(next, s, "status", Status("all"), prefix));
        Assert.Equal("completed", complete["status"]!.GetValue<string>());
        Assert.Equal(total, complete["opened_count"]!.GetValue<long>()); Assert.Equal(4, complete["receipts"]!.AsArray().Count);
        Assert.False(complete["has_more_receipts"]!.GetValue<bool>());
        var beforeReplay = JsonSerializer.Serialize(await Assets(rebuilt, s));
        var replay = Ok(next, s, await Post(next, s, "execute", Execute("all", 0), prefix));
        Assert.Equal(immutableFirst, replay["rewards"]!.ToJsonString());
        Assert.Equal(4, replay["job"]!["next_sequence"]!.GetValue<int>());
        Assert.Equal(beforeReplay, JsonSerializer.Serialize(await Assets(rebuilt, s)));
        Assert.Equal(2, TreasureCount(await Assets(rebuilt, s), ids[0])); Assert.Equal(0, TreasureCount(await Assets(rebuilt, s), ids[1]));
        Assert.Equal("none", Ok(next, s, await Post(next, s, "status", new(), prefix))["status"]!.GetValue<string>());
        Assert.Equal("completed", Ok(next, s, await Post(next, s, "confirm", Confirm("all", "new-request"), prefix))["status"]!.GetValue<string>());
        Assert.Equal(4, await scope.ScalarAsync("SELECT COUNT(*) FROM warehouse_treasure_batches WHERE user_id=@user_id AND settled_at IS NOT NULL;", s.Id));
    }

    [Fact]
    public async Task PreparedRandomOutcomeSurvivesFailedSettlementAndRestart()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        SupportTestSession s; string prepared; PlayerAssetBalances before; const int id = 245201;
        using (var f = Factory(scope))
        {
            var c = Client(f); s = await Login(c); await Seed(f, s, 10201, id, 100);
            Ok(c, s, await Post(c, s, "preview", Request("failure"))); Ok(c, s, await Post(c, s, "confirm", Confirm("failure")));
            before = await Assets(f, s);
            await scope.ExecuteAsync("""
                CREATE FUNCTION reject_treasure_settle() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN IF NEW.settled_at IS NOT NULL THEN RAISE EXCEPTION 'injected settlement failure'; END IF; RETURN NEW; END $$;
                CREATE TRIGGER reject_treasure_settle BEFORE UPDATE ON warehouse_treasure_batches
                FOR EACH ROW EXECUTE FUNCTION reject_treasure_settle();
                """, s.Id);
            Error(await Post(c, s, "execute", Execute("failure", 0)), "treasure_bulk_retry");
            Assert.Equal(JsonSerializer.Serialize(before), JsonSerializer.Serialize(await Assets(f, s)));
            Assert.Equal(1, await scope.ScalarAsync("SELECT COUNT(*) FROM warehouse_treasure_batches WHERE user_id=@user_id AND settled_at IS NULL;", s.Id));
            prepared = await DbText(scope, s.Id, "SELECT draw_json FROM warehouse_treasure_batches WHERE user_id=@user_id;");
            Assert.Equal(0, Ok(c, s, await Post(c, s, "status", Status("failure")))["opened_count"]!.GetValue<long>());
            await scope.ExecuteAsync("DROP TRIGGER reject_treasure_settle ON warehouse_treasure_batches; DROP FUNCTION reject_treasure_settle();", s.Id);
        }
        using var rebuilt = Factory(scope); var next = Client(rebuilt);
        var receipt = Ok(next, s, await Post(next, s, "execute", Execute("failure", 0)));
        var expected = JsonSerializer.Deserialize<TreasureOpenResult>(prepared)!;
        Assert.Equal(expected.ElementIds.Select(i => i.ToString()), receipt["reward_treasure_element_ids"]!.AsArray().Select(i => i!.ToString()));
        Assert.Equal(prepared, await DbText(scope, s.Id, "SELECT draw_json FROM warehouse_treasure_batches WHERE user_id=@user_id;"));
        Assert.Equal(99, receipt["job"]!["opened_count"]!.GetValue<long>()); Assert.Equal(1, TreasureCount(await Assets(rebuilt, s), id));
        var after = JsonSerializer.Serialize(await Assets(rebuilt, s));
        Ok(next, s, await Post(next, s, "execute", Execute("failure", 0)));
        Assert.Equal(after, JsonSerializer.Serialize(await Assets(rebuilt, s)));
    }

    [Fact]
    public async Task StaleQuoteForeignJobOutOfOrderAndConflictingRequestDoNotSpend()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var f = Factory(scope); var c = Client(f); var s = await Login(c); var other = await Login(c);
        await Seed(f, s, 10201, 245201, 3);
        Ok(c, s, await Post(c, s, "preview", Request("old"))); await Seed(f, s, 10201, 245201, 1);
        Error(await Post(c, s, "confirm", Confirm("old")), "treasure_bulk_refresh");
        Ok(c, s, await Post(c, s, "preview", Request("new"))); Ok(c, s, await Post(c, s, "confirm", Confirm("new")));
        Error(await Post(c, s, "execute", Execute("new", 1)), "treasure_bulk_conflict");
        Error(await Post(c, s, "confirm", Confirm("old")), "treasure_bulk_conflict");
        Error(await Post(c, other, "execute", Execute("new", 0)), "treasure_bulk_not_found");
        Error(await Post(c, other, "status", Status("new")), "treasure_bulk_not_found");
        Assert.Equal(4, TreasureCount(await Assets(f, s), 245201));
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM warehouse_treasure_batches WHERE user_id=@user_id;", s.Id));
    }

    [Theory]
    [InlineData(false, 216, "warehouse193_disabled")]
    [InlineData(true, 215, "warehouse193_update_required")]
    public async Task DisabledAndOldClientsCannotStart(bool enabled, int version, string code)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var f = Factory(scope, enabled); var c = Client(f, version); var s = await Login(c);
        Error(await Post(c, s, "preview", Request("disabled")), code);
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM warehouse_treasure_jobs WHERE user_id=@user_id;", s.Id));
    }

    [Fact]
    public async Task EmptyExpiredAndUnexpectedSelectionRequireNewConfirmation()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var f = Factory(scope); var c = Client(f); var s = await Login(c);
        var empty = Ok(c, s, await Post(c, s, "preview", Request("empty"))); Assert.False(empty["can_open"]!.GetValue<bool>());
        Error(await Post(c, s, "confirm", Confirm("empty")), "treasure_bulk_empty");
        await Seed(f, s, 10201, 245201, 2); Ok(c, s, await Post(c, s, "preview", Request("expired")));
        await scope.ExecuteAsync("UPDATE player_operations SET response_json=jsonb_set(response_json::jsonb,'{ExpiresAt}',to_jsonb('2000-01-01T00:00:00+00:00'::text))::text WHERE user_id=@user_id AND route='treasure/open_all/preview';", s.Id);
        Error(await Post(c, s, "confirm", Confirm("expired")), "treasure_bulk_refresh");
        var forged = Request("forged"); forged["treasure_id"] = 245201;
        Error(await Post(c, s, "preview", forged), "treasure_bulk_invalid");
        Assert.Equal(2, TreasureCount(await Assets(f, s), 245201));
    }

    [Fact]
    public async Task StatusPaginatesPersistedRewardsWithoutReopeningOrRewarding()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var f = Factory(scope); var c = Client(f); var s = await Login(c);
        await Seed(f, s, 10201, 245201, 1090);
        Ok(c, s, await Post(c, s, "preview", Request("pages"))); Ok(c, s, await Post(c, s, "confirm", Confirm("pages")));
        for (var i = 0; i < 12; i++) Ok(c, s, await Post(c, s, "execute", Execute("pages", i)));
        var before = JsonSerializer.Serialize(await Assets(f, s));
        var first = Ok(c, s, await Post(c, s, "status", Status("pages")));
        Assert.Equal(10, first["receipts"]!.AsArray().Count); Assert.True(first["has_more_receipts"]!.GetValue<bool>());
        var second = Ok(c, s, await Post(c, s, "status", Status("pages", first["last_receipt_sequence"]!.GetValue<int>())));
        Assert.Equal(2, second["receipts"]!.AsArray().Count); Assert.False(second["has_more_receipts"]!.GetValue<bool>());
        Assert.Equal(1090, second["opened_count"]!.GetValue<long>());
        Assert.Equal(before, JsonSerializer.Serialize(await Assets(f, s)));
    }

    [Theory]
    [InlineData("/api", 214)]
    [InlineData("/api0000", 215)]
    public async Task UpgradeFrom180PreservesPlayerDataAndLegacyOpenWhenBulkDisabled(string prefix, int version)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync(180);
        const long sentinel = 900001;
        await scope.ExecuteAsync("""
            INSERT INTO players(user_id,device_uuid,alias_id,user_name,crypto_key,access_token,is_created)
            VALUES(@user_id,'migration-fixture','migration-fixture','before-upgrade','fixture','fixture',true);
            INSERT INTO player_asset_balances(user_id,assortment_type,asset_id,amount)
            VALUES(@user_id,10201,245201,5),(@user_id,2201,2000001,7);
            """, sentinel);
        const string rows = "SELECT row_to_json(p)::text || (SELECT jsonb_agg(to_jsonb(a) ORDER BY assortment_type,asset_id)::text FROM player_asset_balances a WHERE user_id=@user_id) FROM players p WHERE user_id=@user_id;";
        const string history = "SELECT string_agg(version::text || ':' || checksum,',' ORDER BY version) FROM schema_migrations WHERE version<=180;";
        var before = await DbText(scope, sentinel, rows);
        var checksums = await DbText(scope, sentinel, history);
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        { ["ConnectionStrings:LostFlag"] = scope.ConnectionString }).Build();
        await PostgresTestEnvironment.MigrateAsync(configuration, default);
        await PostgresTestEnvironment.MigrateAsync(configuration, default);
        Assert.Equal(before, await DbText(scope, sentinel, rows));
        Assert.Equal(checksums, await DbText(scope, sentinel, history));
        Assert.Equal(1, await scope.ScalarAsync("SELECT COUNT(*) FROM schema_migrations WHERE version=181 AND name='warehouse_treasure_jobs';", sentinel));
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM warehouse_treasure_jobs;", sentinel));

        using var f = Factory(scope, enabled: false); var c = Client(f, version); var s = await Login(c, prefix);
        await Seed(f, s, 10201, 245201, 2);
        var body = new JsonObject { ["open_treasure_id"] = 245201, ["open_num"] = 1 };
        var first = Ok(c, s, await c.PostEncryptedAsync(prefix + "/treasure/open", s.Key, body,
            s.UserId, s.Token, s.SessionId, operationId: "legacy-after-upgrade"));
        Assert.Equal(1, TreasureCount(await Assets(f, s), 245201));
        var assets = JsonSerializer.Serialize(await Assets(f, s));
        var replay = Ok(c, s, await c.PostEncryptedAsync(prefix + "/treasure/open", s.Key, body,
            s.UserId, s.Token, s.SessionId, operationId: "legacy-after-upgrade"));
        Assert.True(JsonNode.DeepEquals(first, replay));
        Assert.Equal(assets, JsonSerializer.Serialize(await Assets(f, s)));
        Error(await Post(c, s, "preview", Request("new"), prefix), "warehouse193_update_required");
    }

    [Fact]
    public async Task OverflowRetainsDrawAndLaterGrantsEveryTitleAndCompanionExactlyOnce()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var f = Factory(scope).WithWebHostBuilder(b => b.ConfigureServices(services =>
        {
            services.RemoveAll<RecoveredTreasureCatalog>();
            services.AddSingleton(new RecoveredTreasureCatalog(JsonNode.Parse("""
                {
                  "treasures": [{"id":"100001","name":"Fixture","treasure_element_group_id":"100001",
                    "pick_num":"2","treasure_importance_group_id":"100001","rarity":"3"}],
                  "elements": [{"id":"10000101","treasure_element_group_id":"100001","element_type":"2602",
                    "element_id":"11001","element_num":"3","weight":"1","treasure_importance":"1"}],
                  "importances": [{"id":"1","treasure_importance_group_id":"100001"}], "assortments": []
                }
                """)!.AsObject()));
        }));
        var c = Client(f); var s = await Login(c);
        await Seed(f, s, 10201, 100001, 100); await Seed(f, s, 2201, 21000001, long.MaxValue);
        Ok(c, s, await Post(c, s, "preview", Request("overflow")));
        Ok(c, s, await Post(c, s, "confirm", Confirm("overflow")));
        var before = JsonSerializer.Serialize(await Assets(f, s));
        Error(await Post(c, s, "execute", Execute("overflow", 0)), "inventory_asset_limit");
        Assert.Equal(before, JsonSerializer.Serialize(await Assets(f, s)));
        var draw = await DbText(scope, s.Id, "SELECT draw_json FROM warehouse_treasure_batches WHERE user_id=@user_id;");
        Assert.Equal(0, await scope.ScalarAsync("SELECT opened_count FROM warehouse_treasure_jobs WHERE user_id=@user_id;", s.Id));
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id AND source_kind='treasure-open-all';", s.Id));
        await scope.ExecuteAsync("UPDATE player_asset_balances SET amount=7 WHERE user_id=@user_id AND assortment_type=2201 AND asset_id=21000001;", s.Id);
        Ok(c, s, await Post(c, s, "execute", Execute("overflow", 0)));
        Assert.Equal(draw, await DbText(scope, s.Id, "SELECT draw_json FROM warehouse_treasure_batches WHERE user_id=@user_id;"));
        Assert.Equal(1, TreasureCount(await Assets(f, s), 100001));
        Assert.Equal(594, await scope.ScalarAsync("SELECT amount FROM player_asset_balances WHERE user_id=@user_id AND assortment_type=2602 AND asset_id=11001;", s.Id));
        Assert.Equal(601, await scope.ScalarAsync("SELECT amount FROM player_asset_balances WHERE user_id=@user_id AND assortment_type=2201 AND asset_id=21000001;", s.Id));
        var after = JsonSerializer.Serialize(await Assets(f, s));
        Ok(c, s, await Post(c, s, "execute", Execute("overflow", 0)));
        Assert.Equal(after, JsonSerializer.Serialize(await Assets(f, s)));
        Ok(c, s, await Post(c, s, "execute", Execute("overflow", 1)));
        Assert.Equal(0, TreasureCount(await Assets(f, s), 100001));
        Assert.Equal(600, await scope.ScalarAsync("SELECT amount FROM player_asset_balances WHERE user_id=@user_id AND assortment_type=2602 AND asset_id=11001;", s.Id));
        Assert.Equal(607, await scope.ScalarAsync("SELECT amount FROM player_asset_balances WHERE user_id=@user_id AND assortment_type=2201 AND asset_id=21000001;", s.Id));
    }
}
