using System.Net;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Hosting;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class PostgresPermanentShopBatchTests
{
    [Theory]
    [InlineData("/api", 4, 101)]
    [InlineData("/api0000", 4, 101)]
    [InlineData("/api", 4, 200)]
    [InlineData("/api0000", 4, 200)]
    [InlineData("/api", 9, 101)]
    [InlineData("/api0000", 9, 101)]
    [InlineData("/api", 9, 200)]
    [InlineData("/api0000", 9, 200)]
    public async Task NativeLargeStackedPurchasesKeepLimitsAtomicityAndReplayAcrossRebuild(
        string prefix, int category, int quantity)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        var item = category == 4 ? 960040017 : 960090002;
        var currency = category == 4 ? 5000 : 1040;
        var price = category == 4 ? 100 : 10;
        var rewardType = category == 4 ? 2201 : 2501;
        var rewardId = category == 4 ? 30000006 : 32001;
        var rewardAmount = category == 4 ? 1 : 5;
        var operationRoute = category == 4 ? "specialized/expedition_shop_buy_item" : "specialized/rescue_shop_buy_item";
        SupportTestSession session;
        JsonObject first;
        JsonObject Body(int id, int count, string? requestId = null)
        {
            var body = new JsonObject { ["shop_category"] = category, ["shop_item_id"] = id, ["purchase_num"] = count };
            if (requestId is not null) body["request_id"] = requestId;
            return body;
        }
        using (var app = scope.Factory(b => b.UseSetting("GameplayPublication:EnforceWindow", "false")))
        using (var client = app.CreateClient())
        {
            var protocol = new ProtocolTestClient(client);
            session = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
            await scope.ExecuteAsync($"""
                INSERT INTO player_asset_balances(user_id,assortment_type,asset_id,amount,updated_at)
                VALUES(@user_id,{currency},0,1000000,NOW()),(@user_id,{rewardType},{rewardId},0,NOW())
                ON CONFLICT(user_id,assortment_type,asset_id) DO UPDATE SET amount=EXCLUDED.amount;
                """, session.Id);
            Task<long> Balance(int type, int id) => scope.ScalarAsync(
                $"SELECT amount FROM player_asset_balances WHERE user_id=@user_id AND assortment_type={type} AND asset_id={id};", session.Id);
            Task<ProtocolHttpResponse> Post(JsonObject body) => protocol.PostEncryptedAsync(
                prefix + "/shop/buy_item", session.Key, body, session.UserId, session.Token, session.SessionId);
            JsonObject Successful(ProtocolHttpResponse response, int count)
            {
                Assert.True(response.StatusCode == HttpStatusCode.OK, response.Envelope["error"]?.ToJsonString());
                var result = protocol.DecryptResponseBody(response, session.Key);
                Assert.Equal(count.ToString(), result["purchase_num"]?.ToString());
                Assert.Equal(item.ToString(), result["shop_item"]?["id"]?.ToString());
                return result;
            }
            async Task Rejected(JsonObject body, string code)
            {
                var response = await Post(body);
                Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
                Assert.Equal(code, response.Envelope["error"]?["code"]?.ToString());
            }

            var concurrent = await Task.WhenAll(Post(Body(item, quantity, "large-first")), Post(Body(item, quantity, "large-first")));
            first = Successful(concurrent[0], quantity);
            Assert.True(JsonNode.DeepEquals(first, Successful(concurrent[1], quantity)));
            Assert.Equal(1000000 - price * quantity, await Balance(currency, 0));
            Assert.Equal(rewardAmount * quantity, await Balance(rewardType, rewardId));
            var second = Successful(await Post(Body(item, quantity, "large-second")), quantity);
            Assert.Equal((2 * quantity).ToString(), Assert.Single(second["user_limit_items"]!.AsArray())!["count"]!.ToString());

            var legacy = Successful(await Post(Body(item, quantity)), quantity);
            var list = await protocol.PostEncryptedAsync(prefix + "/shop/list", session.Key,
                new JsonObject { ["shop_categories"] = new JsonArray(category) }, session.UserId, session.Token, session.SessionId);
            Assert.Equal(HttpStatusCode.OK, list.StatusCode);
            Assert.True(JsonNode.DeepEquals(legacy, Successful(await Post(Body(item, quantity)), quantity)));
            var expectedBalance = 1000000 - 3 * price * quantity;
            Assert.Equal(expectedBalance, await Balance(currency, 0));
            Assert.Equal(3 * rewardAmount * quantity, await Balance(rewardType, rewardId));
            if (category == 9)
                Assert.Equal(expectedBalance, await scope.ScalarAsync("SELECT rescue_point FROM player_rescue_profiles WHERE user_id=@user_id;", session.Id));
            Assert.Equal(3, await scope.ScalarAsync($"SELECT COUNT(*) FROM player_operations WHERE user_id=@user_id AND route='{operationRoute}' AND state='completed';", session.Id));
            var ledger = await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id AND source_kind='specialized_shop';", session.Id);
            Assert.Equal(6, ledger);

            await Rejected(Body(item, quantity + 1, "large-first"), "shop_request_conflict");
            await Rejected(Body(category == 4 ? 960090002 : 960040017, quantity, "cross-shop"), "shop_item_not_available");
            await Rejected(Body(category == 4 ? 960040001 : 180010004, quantity, "stock-limit"), "shop_purchase_limit");
            foreach (var value in new JsonNode[] { JsonValue.Create(0)!, JsonValue.Create(-1)!, JsonValue.Create(1.5)!, JsonValue.Create(2147483648L)! })
            {
                var invalid = Body(item, quantity, "invalid-count");
                invalid["purchase_num"] = value;
                await Rejected(invalid, "invalid_specialized_shop_body");
            }
            await scope.ExecuteAsync($"UPDATE player_asset_balances SET amount=0 WHERE user_id=@user_id AND assortment_type={currency} AND asset_id=0;", session.Id);
            await Rejected(Body(item, quantity, "shortage"), "shop_insufficient_point");
            await scope.ExecuteAsync($"UPDATE player_asset_balances SET amount={expectedBalance} WHERE user_id=@user_id AND assortment_type={currency} AND asset_id=0;", session.Id);
            await Rejected(Body(item, quantity, "shortage"), "shop_insufficient_point");
            if (category == 9)
            {
                await scope.ExecuteAsync($"UPDATE player_asset_balances SET amount=2147483647 WHERE user_id=@user_id AND assortment_type={rewardType} AND asset_id={rewardId};", session.Id);
                await Rejected(Body(item, quantity, "inventory-overflow"), "shop_asset_limit");
            }
            await Rejected(Body(item, int.MaxValue, "purchase-count-overflow"), "shop_purchase_limit");
            Assert.Equal(expectedBalance, await Balance(currency, 0));
            Assert.Equal(category == 9 ? int.MaxValue : 3L * rewardAmount * quantity, await Balance(rewardType, rewardId));
            Assert.Equal(ledger, await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id AND source_kind='specialized_shop';", session.Id));
            Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_equipments WHERE user_id=@user_id;", session.Id));
        }
        using var rebuilt = scope.Factory(b => b.UseSetting("GameplayPublication:EnforceWindow", "false"));
        using var rebuiltClient = rebuilt.CreateClient();
        var replay = new ProtocolTestClient(rebuiltClient);
        var resumed = await MercenarySupportTestScope.LoginAsync(replay, prefix, session.Uuid);
        var response = await replay.PostEncryptedAsync(prefix + "/shop/buy_item", resumed.Key,
            Body(item, quantity, "large-first"), resumed.UserId, resumed.Token, resumed.SessionId);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(JsonNode.DeepEquals(first, replay.DecryptResponseBody(response, resumed.Key)));
        Assert.Equal(1000000 - 3 * price * quantity, await scope.ScalarAsync(
            $"SELECT amount FROM player_asset_balances WHERE user_id=@user_id AND assortment_type={currency} AND asset_id=0;", resumed.Id));
        Assert.Equal(6, await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id AND source_kind='specialized_shop';", resumed.Id));
    }
}
