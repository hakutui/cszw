using System.Net;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Hosting;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class PostgresFiveShopMirrorTests
{
    [Theory]
    [InlineData("/api", 4, 960040019, 5000, 100000)]
    [InlineData("/api0000", 4, 960040019, 5000, 100000)]
    [InlineData("/api", 1, 960010001, 1101, 10000000)]
    [InlineData("/api0000", 1, 960010001, 1101, 10000000)]
    [InlineData("/api", 7, 960070001, 9000, 1000)]
    [InlineData("/api0000", 7, 960070001, 9000, 1000)]
    [InlineData("/api", 8, 960080001, 1050, 2000)]
    [InlineData("/api0000", 8, 960080001, 1050, 2000)]
    [InlineData("/api", 9, 960090006, 1040, 5000)]
    [InlineData("/api0000", 9, 960090006, 1040, 5000)]
    public async Task ExactCurrencyPermanentLimitReplayAndNativeDetails(string prefix, int category, int offer, int currency, int price)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory(builder =>
        {
            builder.UseSetting("GameplayPublication:EnableRescue", "true");
            builder.UseSetting("GameplayPublication:EnablePermanentRescue", "true");
            builder.UseSetting("TubeJade:Enabled", "true");
            builder.UseSetting("TubeJade:StartsAtUtc", "2020-01-01T00:00:00Z");
        });
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        await scope.ExecuteAsync($"""
            INSERT INTO player_asset_balances(user_id,assortment_type,asset_id,amount,updated_at)
            VALUES(@user_id,{currency},0,{price * 2L},NOW())
            ON CONFLICT(user_id,assortment_type,asset_id) DO UPDATE SET amount={price * 2L};
            """, session.Id);
        var list = await protocol.PostEncryptedAsync(prefix + "/shop/list", session.Key,
            new JsonObject { ["shop_categories"] = new JsonArray(category) }, session.UserId, session.Token, session.SessionId);
        Assert.True(list.StatusCode == HttpStatusCode.OK && list.Envelope["error"] is null, list.Envelope.ToJsonString());
        var item = Assert.Single(protocol.DecryptResponseBody(list, session.Key)["shop"]!["items"]!.AsArray(),
            i => i!["id"]!.ToString() == offer.ToString())!;
        Assert.Equal("31050", item["sale_any_id"]!.ToString());
        Assert.Equal("2501", item["sale_any_type"]!.ToString());
        Assert.Equal(price.ToString(), item["use_item_price"]!.ToString());
        Assert.Equal(currency.ToString(), item["use_item_type"]!.ToString());
        Assert.Equal("1", item["limit_count"]!.ToString());
        Assert.Equal("0", item["reset_type"]!.ToString());
        var body = new JsonObject { ["shop_category"] = category, ["shop_item_id"] = offer,
            ["purchase_num"] = 1, ["request_id"] = "mirror-once" };
        for (var i = 0; i < 2; i++)
        {
            var purchase = await protocol.PostEncryptedAsync(prefix + "/shop/buy_item", session.Key, body,
                session.UserId, session.Token, session.SessionId);
            Assert.True(purchase.StatusCode == HttpStatusCode.OK && purchase.Envelope["error"] is null, purchase.Envelope.ToJsonString());
            Assert.Contains(protocol.DecryptResponseBody(purchase, session.Key)["user_equipments"]!.AsArray(),
                e => e!["equipment_id"]!.ToString() == "31050");
        }
        Assert.Equal(price, await scope.ScalarAsync($"SELECT amount FROM player_asset_balances WHERE user_id=@user_id AND assortment_type={currency} AND asset_id=0;", session.Id));
        Assert.Equal(1, await scope.ScalarAsync("SELECT COUNT(*) FROM player_equipments WHERE user_id=@user_id AND equipment_id=31050;", session.Id));
        Assert.Equal(50, await scope.ScalarAsync("SELECT level FROM player_equipments WHERE user_id=@user_id AND equipment_id=31050;", session.Id));
        var route = category == 9 ? "rescue" : "expedition";
        Assert.Equal(1, await scope.ScalarAsync($"SELECT purchase_count FROM commerce_shop_purchase_totals WHERE user_id=@user_id AND route='specialized/{route}_shop_buy_item' AND shop_item_id={offer};", session.Id));
        body["request_id"] = "mirror-second";
        var denied = await protocol.PostEncryptedAsync(prefix + "/shop/buy_item", session.Key, body,
            session.UserId, session.Token, session.SessionId);
        Assert.NotNull(denied.Envelope["error"]);
        Assert.Contains("shop_purchase_limit", denied.Envelope.ToJsonString());
        Assert.Equal(price, await scope.ScalarAsync($"SELECT amount FROM player_asset_balances WHERE user_id=@user_id AND assortment_type={currency} AND asset_id=0;", session.Id));
    }
}
