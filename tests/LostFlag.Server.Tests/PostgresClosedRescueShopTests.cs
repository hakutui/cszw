using System.Net;
using System.Text.Json.Nodes;
using LostFlag.Server.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class PostgresClosedRescueShopTests
{
    [Theory]
    [InlineData("/api", "before")]
    [InlineData("/api0000", "before")]
    [InlineData("/api", "expired")]
    [InlineData("/api0000", "expired")]
    [InlineData("/api", "disabled")]
    [InlineData("/api0000", "disabled")]
    [InlineData("/api", "open")]
    [InlineData("/api0000", "open")]
    [InlineData("/api", "permanent")]
    [InlineData("/api0000", "permanent")]
    public async Task MixedShelvesRemainReadableWhileClosedRescuePurchasesStayRejected(string prefix, string state)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory();
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        await scope.ExecuteAsync("""
            INSERT INTO player_rescue_profiles(user_id,rescue_point,total_rescue_count,updated_at)
            VALUES(@user_id,500,7,NOW());
            INSERT INTO player_asset_balances(user_id,assortment_type,asset_id,amount,updated_at)
            VALUES(@user_id,1040,0,500,NOW());
            """, session.Id);
        var options = factory.Services.GetRequiredService<IOptions<GameplayPublicationOptions>>().Value;
        var now = DateTimeOffset.UtcNow;
        options.EnforceWindow = true;
        options.EnableRescue = state != "disabled";
        options.EnablePermanentRescue = state == "permanent";
        options.StartsAtUtc = state == "before" ? now.AddHours(1) : now.AddMonths(-1);
        options.EndsAtUtc = state is "expired" or "permanent" ? now.AddHours(-1) : now.AddHours(1);

        foreach (var categories in new[] { new JsonArray(1, 2, 3, 4, 5, 7, 9), new JsonArray("9") })
        {
            var response = await protocol.PostEncryptedAsync(prefix + "/shop/list", session.Key,
                new JsonObject { ["shop_categories"] = categories }, session.UserId, session.Token, session.SessionId);
            Assert.True(response.StatusCode == HttpStatusCode.OK && response.Envelope["error"] is null, response.Envelope.ToJsonString());
            var body = protocol.DecryptResponseBody(response, session.Key);
            var items = body["shop"]!["items"]!.AsArray();
            var rescue = items.Where(item => item!["shop_category"]!.ToString() == "9");
            if (state is "open" or "permanent") Assert.Equal(39, rescue.Count());
            else
            {
                Assert.Empty(rescue);
                Assert.DoesNotContain(body["shop"]!["user_limit_items"]!.AsArray(),
                    item => item!["shop_category"]?.ToString() == "9");
            }
            if (categories.Count > 1)
            {
                Assert.Contains(items, item => item!["shop_category"]!.ToString() == "1");
                Assert.NotEmpty(body["daily_shop"]!["items"]!.AsArray());
                Assert.Contains(items, item => item!["shop_category"]!.ToString() == "4");
            }
            Assert.Equal("500", body["updated_user_data"]!["user_rescue_status"]!["rescue_point"]!.ToString());
        }
        if (state is not ("open" or "permanent"))
        {
            var buy = await protocol.PostEncryptedAsync(prefix + "/shop/buy_item", session.Key, new JsonObject
            {
                ["shop_category"] = 9, ["shop_item_id"] = 180010004,
                ["purchase_num"] = 1, ["request_id"] = "closed-rescue-" + state
            }, session.UserId, session.Token, session.SessionId);
            var error = buy.Envelope["error"]!.AsObject();
            Assert.Equal("gameplay_not_published", (error["reason"] ?? error["code"])!.ToString());
        }
        Assert.Equal(500, await scope.ScalarAsync("SELECT amount FROM player_asset_balances WHERE user_id=@user_id AND assortment_type=1040 AND asset_id=0;", session.Id));
        Assert.Equal(7, await scope.ScalarAsync("SELECT total_rescue_count FROM player_rescue_profiles WHERE user_id=@user_id;", session.Id));
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id AND source_kind='specialized_shop';", session.Id));
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_operations WHERE user_id=@user_id AND route='specialized/rescue_shop_buy_item' AND state='completed';", session.Id));
    }
}
