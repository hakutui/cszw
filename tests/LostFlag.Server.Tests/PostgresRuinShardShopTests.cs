using System.Net;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Configuration;
using Npgsql;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class PostgresRuinShardShopTests
{
    [Fact]
    public async Task UpgradeFrom175PreservesLegacyPurchaseReceiptAndUniqueLimits()
    {
        await using var scope=await MercenarySupportTestScope.CreateAsync(175);
        await scope.ExecuteAsync("""
            INSERT INTO players(user_id,device_uuid,alias_id,user_name,crypto_key,access_token)
            VALUES(1,'shard-upgrade','shard-upgrade','upgrade','local-test-key','local-test-token');
            INSERT INTO ruin_shard_shop_purchases(user_id,shop_item_id,currency_id,step,operation_id,catalog_revision,purchased_at)
            VALUES(1,940420101,24010101,1,'legacy','ruin-shard-exchange-evidence-20261021-v1','2026-10-21T00:00:00Z');
            INSERT INTO player_operations(user_id,route,operation_id,request_fingerprint,state,response_json,completed_at)
            VALUES(1,'ruin/shard_shop_buy_item','legacy','legacy-fingerprint','completed','{"old_receipt":true}',NOW());
            """,1);
        var configuration=new Microsoft.Extensions.Configuration.ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string,string?> { ["ConnectionStrings:LostFlag"]=scope.ConnectionString }).Build();
        await PostgresTestEnvironment.MigrateAsync(configuration,default);
        Assert.True(await scope.ScalarAsync("SELECT MAX(version) FROM schema_migrations",1) >= 176);
        Assert.Equal(1,await scope.ScalarAsync("SELECT COUNT(*) FROM ruin_shard_shop_purchases WHERE user_id=@user_id AND shop_item_id=940420101 AND step=1 AND operation_id='legacy' AND catalog_revision='ruin-shard-exchange-evidence-20261021-v1' AND purchased_at='2026-10-21T00:00:00Z'",1));
        Assert.Equal(1,await scope.ScalarAsync("SELECT COUNT(*) FROM player_operations WHERE user_id=@user_id AND operation_id='legacy' AND response_json='{\"old_receipt\":true}' AND state='completed'",1));
        await scope.ExecuteAsync("INSERT INTO ruin_shard_shop_purchases(user_id,shop_item_id,currency_id,step,operation_id,catalog_revision,purchased_at) VALUES(@user_id,940421010,24010110,10,'tenth','test',NOW());",1);
        var duplicate=await Assert.ThrowsAsync<PostgresException>(() => scope.ExecuteAsync("INSERT INTO ruin_shard_shop_purchases(user_id,shop_item_id,currency_id,step,operation_id,catalog_revision,purchased_at) VALUES(@user_id,940421011,24010110,10,'duplicate','test',NOW());",1));
        Assert.Equal(PostgresErrorCodes.UniqueViolation,duplicate.SqlState);
        var excessive=await Assert.ThrowsAsync<PostgresException>(() => scope.ExecuteAsync("INSERT INTO ruin_shard_shop_purchases(user_id,shop_item_id,currency_id,step,operation_id,catalog_revision,purchased_at) VALUES(@user_id,940421011,24010110,11,'eleventh','test',NOW());",1));
        Assert.Equal(PostgresErrorCodes.CheckViolation,excessive.SqlState);
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task NativeItemTabAllowsExpensiveThenCheapWithDurableLimits(string prefix)
    {
        await using var scope=await MercenarySupportTestScope.CreateAsync();
        SupportTestSession session;
        JsonObject receipt;
        using(var factory=scope.Factory(builder => builder.UseSetting("GameplayPublication:EnforceWindow","false")))
        {
            using var client=factory.CreateClient(); var protocol=new ProtocolTestClient(client);
            session=await MercenarySupportTestScope.LoginAsync(protocol,prefix);
            await scope.ExecuteAsync("""
                INSERT INTO player_asset_balances(user_id,assortment_type,asset_id,amount,updated_at)
                VALUES(@user_id,2201,24010101,10000,NOW()),(@user_id,2201,24010102,10000,NOW())
                ON CONFLICT(user_id,assortment_type,asset_id) DO UPDATE SET amount=EXCLUDED.amount;
                """,session.Id);
            async Task<JsonObject> Post(string route,JsonObject body,string? op=null)
            {
                body["uuid"]=session.Uuid; body["user_id"]=session.Id;
                var reply=await protocol.PostEncryptedAsync(prefix+"/shop/"+route,session.Key,body,session.UserId,session.Token,session.SessionId,operationId:op);
                Assert.True(reply.StatusCode==HttpStatusCode.OK,reply.Envelope.ToJsonString());
                return protocol.DecryptResponseBody(reply,session.Key);
            }
            var catalog=factory.Services.GetRequiredService<RuinShardShopCatalog>();
            bool IsShard(JsonNode? node) => int.TryParse(node?.ToString(),out var id) && catalog.Find(id) is not null;
            var list=await Post("list",new(){["shop_categories"]=new JsonArray("3")});
            Assert.Equal(catalog.Offers.Count,list["shop"]!["items"]!.AsArray().Count(item => IsShard(item?["shop_item_id"])));
            Assert.Contains(list["shop"]!["items"]!.AsArray(),item => !IsShard(item?["shop_item_id"]));
            Assert.Equal(catalog.Offers.Count,list["shop"]!["enable_item_ids"]!.AsArray().Count(IsShard));
            Assert.Equal(28,list["lostflag_ruin_shard_currencies"]!.AsArray().Count);
            Assert.Equal(catalog.Currencies.Count-catalog.Offers.Select(o => o.CurrencyId).Distinct().Count(),list["lostflag_ruin_shard_currencies"]!.AsArray().Count(item => !item!["exchange_available"]!.GetValue<bool>()));
            var normalQuote=await Post("bulk_quote",new(){["shop_category"]=3});
            Assert.DoesNotContain(normalQuote["items"]!.AsArray(),item => IsShard(item?["shop_item_id"]));
            var flow=factory.Services.GetRequiredService<RuinShardShopService>();
            receipt=await Post("buy_item",Body(940420104),"fourth");
            Assert.Equal(8000,await Shards(scope,session,24010101));
            Assert.Equal(10000,await Shards(scope,session,24010102));
            Assert.Equal(catalog.Offers.Count-1,receipt["shop"]!["enable_item_ids"]!.AsArray().Count);
            var firstOperation=new string('a',PlayerOperationIdPolicy.MaxLength);
            var first=await Post("buy_item",Body(940420101),firstOperation);
            Assert.Single(first["user_equipments"]!.AsArray());
            Assert.Equal(7000,await Shards(scope,session,24010101));
            Assert.True(JsonNode.DeepEquals(first,await Post("buy_item",Body(940420101),firstOperation)));
            await Reject(940420102,firstOperation,"ruin_shard_operation_conflict");
            var malformed=Body(940420102);malformed["purchase_num"]=2;
            var invalid=await protocol.PostEncryptedAsync(prefix+"/shop/buy_item",session.Key,malformed,session.UserId,session.Token,session.SessionId,operationId:"invalid-quantity");
            Assert.Equal(HttpStatusCode.BadRequest,invalid.StatusCode);
            Assert.Equal("invalid_ruin_shard_shop_body",invalid.Envelope["error"]!["code"]!.ToString());
            var unauthorized=await protocol.PostEncryptedAsync(prefix+"/shop/buy_item",session.Key,Body(940420102),session.UserId,session.Token,"invalid-session",operationId:"invalid-session");
            Assert.Equal(HttpStatusCode.BadRequest,unauthorized.StatusCode);
            Assert.Equal("unauthorized",unauthorized.Envelope["error"]!["code"]!.ToString());
            Assert.Equal(7000,await Shards(scope,session,24010101));
            var soldout=await Assert.ThrowsAsync<ProtocolException>(() => flow.BuyAsync(session.StoreSession,Body(940420101),"duplicate",default));
            Assert.Equal("ruin_shard_sold_out",soldout.Code);
            await Reject(940420101,"soldout-native","ruin_shard_sold_out");
            await Post("buy_item",Body(940420103),"third");
            var last=await Post("buy_item",Body(940420102),"second");
            Assert.Equal(4250,await Shards(scope,session,24010101));
            Assert.Equal(2,await scope.ScalarAsync("SELECT COUNT(*) FROM player_equipments WHERE user_id=@user_id AND equipment_id=31160",session.Id));
            Assert.Equal(2,await scope.ScalarAsync("SELECT amount FROM player_asset_balances WHERE user_id=@user_id AND assortment_type=2501 AND asset_id=33001",session.Id));
            Assert.Equal(4,await scope.ScalarAsync("SELECT COUNT(*) FROM ruin_shard_shop_purchases WHERE user_id=@user_id",session.Id));
            Assert.Equal(catalog.Offers.Count-4,last["shop"]!["enable_item_ids"]!.AsArray().Count);
            // Independent event currency cannot pay the first series, and rollback leaves its instance/count untouched.
            await scope.ExecuteAsync("UPDATE player_asset_balances SET amount=0 WHERE user_id=@user_id AND asset_id=24010102 AND assortment_type=2201",session.Id);
            var insufficient=await Assert.ThrowsAsync<ProtocolException>(() => flow.BuyAsync(session.StoreSession,Body(940420201),"poor",default));
            Assert.Equal("ruin_shard_insufficient",insufficient.Code);
            await Reject(940420204,"poor-native","ruin_shard_insufficient");
            Assert.Equal(4,await scope.ScalarAsync("SELECT COUNT(*) FROM ruin_shard_shop_purchases WHERE user_id=@user_id",session.Id));
            await scope.ExecuteAsync("UPDATE player_asset_balances SET amount=10000 WHERE user_id=@user_id AND asset_id=24010102 AND assortment_type=2201",session.Id);
            await scope.ExecuteAsync("CREATE FUNCTION reject_shard_purchase() RETURNS trigger LANGUAGE plpgsql AS $$ " +
                "BEGIN RAISE EXCEPTION 'injected shard purchase failure'; END; $$; " +
                "CREATE TRIGGER reject_shard_purchase BEFORE INSERT ON ruin_shard_shop_purchases " +
                "FOR EACH ROW EXECUTE FUNCTION reject_shard_purchase();",session.Id);
            await Assert.ThrowsAsync<PostgresException>(() => flow.BuyAsync(session.StoreSession,Body(940420201),"atomic",default));
            Assert.Equal(10000,await Shards(scope,session,24010102));
            Assert.Equal(0,await scope.ScalarAsync("SELECT COUNT(*) FROM player_equipments WHERE user_id=@user_id AND equipment_id=31177",session.Id));
            Assert.Equal(0,await scope.ScalarAsync("SELECT COUNT(*) FROM player_operations WHERE user_id=@user_id AND operation_id='atomic'",session.Id));
            Assert.Equal(4,await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_transactions WHERE user_id=@user_id AND source_kind='ruin_shard_shop'",session.Id));
            await scope.ExecuteAsync("DROP TRIGGER reject_shard_purchase ON ruin_shard_shop_purchases; DROP FUNCTION reject_shard_purchase();",session.Id);
            var independent=await Task.WhenAll(flow.BuyAsync(session.StoreSession,Body(940420201),"atomic",default),
                flow.BuyAsync(session.StoreSession,Body(940420201),"atomic",default));
            Assert.True(JsonNode.DeepEquals(independent[0],independent[1]));
            Assert.Equal(9000,await Shards(scope,session,24010102));
            Assert.Equal(1,await scope.ScalarAsync("SELECT COUNT(*) FROM player_equipments WHERE user_id=@user_id AND equipment_id=31177",session.Id));
            Assert.Equal(5,await scope.ScalarAsync("SELECT COUNT(*) FROM ruin_shard_shop_purchases WHERE user_id=@user_id",session.Id));
            // Native item updates merge by ID. Exhausted currency must be explicit
            // both in the purchase delta and a later current shop refresh.
            await scope.ExecuteAsync("UPDATE player_asset_balances SET amount=1250 WHERE user_id=@user_id AND asset_id=24010102 AND assortment_type=2201",session.Id);
            var exhausted=await Post("buy_item",Body(940420202),"exhaust-currency");
            Assert.Equal(0,await Shards(scope,session,24010102));
            Assert.Equal("0",Assert.Single(exhausted["user_items"]!.AsArray(),row => row?["item_id"]?.ToString()=="24010102")!["item_num"]!.ToString());
            var refreshed=await Post("list",new(){["shop_categories"]=new JsonArray("3")});
            Assert.Equal("0",Assert.Single(refreshed["user_items"]!.AsArray(),row => row?["item_id"]?.ToString()=="24010102")!["item_num"]!.ToString());
            Assert.Equal(catalog.Offers.Select(o => o.Id.ToString()).Except(new[]{"940420101","940420102","940420103","940420104","940420201","940420202"}),
                refreshed["shop"]!["enable_item_ids"]!.AsArray().Where(IsShard).Select(item => item!.ToString()));
            async Task Reject(int id,string op,string reason)
            {
                var reply=await protocol.PostEncryptedAsync(prefix+"/shop/buy_item",session.Key,Body(id),session.UserId,session.Token,session.SessionId,operationId:op);
                Assert.Equal(HttpStatusCode.OK,reply.StatusCode);
                Assert.Equal("4200",reply.Envelope["error"]!["code"]!.ToString());
                Assert.Equal(reason,reply.Envelope["error"]!["reason"]!.ToString());
                Assert.Equal("50",reply.Envelope["error"]!["btns"]![0]!["type"]!.ToString());
            }
        }
        using(var factory=scope.Factory())
        {
            using var client=factory.CreateClient(); var protocol=new ProtocolTestClient(client);
            session=await MercenarySupportTestScope.LoginAsync(protocol,prefix,session.Uuid);
            var reply=await protocol.PostEncryptedAsync(prefix+"/shop/buy_item",session.Key,Body(940420104),session.UserId,session.Token,session.SessionId,operationId:"fourth");
            Assert.Equal(HttpStatusCode.OK,reply.StatusCode);
            Assert.True(JsonNode.DeepEquals(receipt,protocol.DecryptResponseBody(reply,session.Key)));
            Assert.Equal(4250,await Shards(scope,session,24010101));
            var list=await protocol.PostEncryptedAsync(prefix+"/shop/list",session.Key,new(){["shop_categories"]=new JsonArray("3")},session.UserId,session.Token,session.SessionId);
            Assert.Equal(HttpStatusCode.OK,list.StatusCode);
            var shardIds=protocol.DecryptResponseBody(list,session.Key)["shop"]!["enable_item_ids"]!.AsArray().Select(item => item!.ToString()).Where(id => id is "940420101" or "940420102" or "940420103" or "940420104" or "940420201" or "940420202" or "940420203" or "940420204");
            Assert.Equal(new[]{"940420203","940420204"},shardIds);
        }
    }
    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task EveryConfiguredOfferUsesItsOwnCurrencyAndSurvivesRefresh(string prefix)
    {
        await using var scope=await MercenarySupportTestScope.CreateAsync();
        using var factory=scope.Factory(builder => builder.UseSetting("GameplayPublication:EnforceWindow","false"));
        using var client=factory.CreateClient(); var protocol=new ProtocolTestClient(client);
        var session=await MercenarySupportTestScope.LoginAsync(protocol,prefix);
        var catalog=factory.Services.GetRequiredService<RuinShardShopCatalog>();
        var flow=factory.Services.GetRequiredService<RuinShardShopService>();
        foreach(var series in catalog.Offers.GroupBy(o => o.CurrencyId))
            await scope.ExecuteAsync($"INSERT INTO player_asset_balances(user_id,assortment_type,asset_id,amount,updated_at) " +
                $"VALUES(@user_id,2201,{series.Key},{series.Sum(o => o.Price)},NOW()) " +
                "ON CONFLICT(user_id,assortment_type,asset_id) DO UPDATE SET amount=EXCLUDED.amount;",session.Id);
        foreach(var offer in catalog.Offers.OrderByDescending(o => o.Step))
        {
            var receipt=await flow.BuyAsync(session.StoreSession,Body(offer.Id),"all-"+offer.Id,default);
            Assert.Equal(offer.Id.ToString(),receipt["shop_item"]!["shop_item_id"]!.ToString());
            Assert.Equal(offer.CurrencyId.ToString(),receipt["shop_item"]!["use_item_id"]!.ToString());
            Assert.True(JsonNode.DeepEquals(receipt,await flow.BuyAsync(session.StoreSession,Body(offer.Id),"all-"+offer.Id,default)));
        }
        foreach(var currency in catalog.Offers.Select(o => o.CurrencyId).Distinct())
            Assert.Equal(0,await Shards(scope,session,currency));
        foreach(var rewards in catalog.Offers.Where(o => o.EquipmentType==1).GroupBy(o => o.EquipmentId))
            Assert.Equal(rewards.Count(),await scope.ScalarAsync($"SELECT COUNT(*) FROM player_equipments WHERE user_id=@user_id AND equipment_id={rewards.Key}",session.Id));
        Assert.Equal(catalog.Offers.Count(o => o.EquipmentType==3),await scope.ScalarAsync(
            "SELECT amount FROM player_asset_balances WHERE user_id=@user_id AND assortment_type=2501 AND asset_id=33001",session.Id));
        Assert.Equal(catalog.Offers.Count,await scope.ScalarAsync("SELECT COUNT(*) FROM ruin_shard_shop_purchases WHERE user_id=@user_id",session.Id));
        var response=await protocol.PostEncryptedAsync(prefix+"/shop/list",session.Key,new(){["shop_categories"]=new JsonArray("3")},session.UserId,session.Token,session.SessionId);
        Assert.Equal(HttpStatusCode.OK,response.StatusCode);
        var list=protocol.DecryptResponseBody(response,session.Key);
        Assert.DoesNotContain(list["shop"]!["enable_item_ids"]!.AsArray(),n => catalog.Find(int.Parse(n!.ToString())) is not null);
        Assert.All(list["shop"]!["items"]!.AsArray().Where(n => catalog.Find(int.Parse(n!["shop_item_id"]!.ToString())) is not null),
            n => Assert.Equal("1",n!["bought_count"]!.ToString()));
    }

    private static JsonObject Body(int id) => new(){["shop_category"]="3",["shop_item_id"]=id,["purchase_num"]=1};
    private static Task<long> Shards(MercenarySupportTestScope scope,SupportTestSession session,int id) => scope.ScalarAsync(
        $"SELECT amount FROM player_asset_balances WHERE user_id=@user_id AND assortment_type=2201 AND asset_id={id}",session.Id);
}
