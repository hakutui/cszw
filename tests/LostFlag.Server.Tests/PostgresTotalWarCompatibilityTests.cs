using System.Net;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class PostgresTotalWarCompatibilityTests
{
    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task EveryFirstPeriodDustRewardGrantsOnceAndBusinessRejectionsStayInScene(string prefix)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory(builder =>
        {
            builder.UseSetting("GameplayPublication:EnforceWindow", "false");
            builder.UseSetting("GameplayPublication:EnableTotalWar", "true");
            builder.UseSetting("GameplayPublication:TotalWarId", "1");
        });
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        var offers = factory.Services.GetRequiredService<SpecializedGameplayShopCatalog>().ForTotalWar(1)
            .Where(o => o.ShopCategory == 303).OrderBy(o => o.ShopItemId).ToArray();
        Assert.Equal(35, offers.Length);
        Assert.Equal(new[] { 2201, 2501, 3201, 11012 }, offers.Select(o => o.RewardType).Distinct().Order().ToArray());
        await scope.ExecuteAsync("""
            INSERT INTO player_totalwar_statuses(user_id,totalwar_id,totalwar_point,total_totalwar_point,
                another_point,total_another_point,created_at,updated_at)
            VALUES(@user_id,1,0,0,0,0,NOW(),NOW());
            INSERT INTO player_event_progress(user_id,event_group_id,event_point,total_event_point,updated_at)
            VALUES(@user_id,70,100,100,NOW());
            """, session.Id);
        // Additional insufficient-balance case, not the reported user's state.
        // Contribution and dust stay separate; a rejected purchase stays in scene.
        var skillPoints = offers.Single(o => o.RewardType == 3201 && o.Price == 10);
        await Rejected("totalwar/shop_buy_item", BuyBody(skillPoints.ShopItemId), "shop_insufficient_point");
        Assert.Equal(0, await Balance());
        Assert.Equal(100, await Scalar("SELECT event_point FROM player_event_progress WHERE user_id=@user_id AND event_group_id=70;"));
        await scope.ExecuteAsync("UPDATE player_totalwar_statuses SET another_point=4090,total_another_point=4090 WHERE user_id=@user_id;", session.Id);
        var expensive = offers.First(o => o.Price > 4090 && o.RequiresItemId is null);
        await Rejected("totalwar/shop_buy_item", BuyBody(expensive.ShopItemId), "shop_insufficient_point");
        Assert.Equal(4090, await Balance());
        Assert.Equal(0, await Scalar("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id AND source_kind='specialized_shop';"));
        await Rejected("totalwar/commit_score", new JsonObject { ["totalwar_id"] = 1, ["event_phase"] = 1 }, "totalwar_stages_incomplete");
        var malformed = await Post("totalwar/commit_score_skip", new JsonObject
            { ["totalwar_id"] = 1, ["event_phase"] = 1, ["skip_num"] = 11 });
        Assert.Equal(HttpStatusCode.BadRequest, malformed.StatusCode);
        Assert.Equal("invalid_totalwar_skip_count", malformed.Envelope["error"]!["code"]!.ToString());
        await scope.ExecuteAsync("UPDATE player_totalwar_statuses SET another_point=10000000,total_another_point=10000000 WHERE user_id=@user_id;", session.Id);
        foreach (var offer in offers)
        {
            var inventory = offer.RewardType == 11012
                ? "SELECT COUNT(*) FROM player_totalwar_pieces WHERE user_id=@user_id AND totalwar_id=1;"
                : $"SELECT COALESCE((SELECT amount FROM player_asset_balances WHERE user_id=@user_id AND assortment_type={offer.RewardType} AND asset_id={offer.EquipmentId}),0);";
            var balance = await Balance();
            var owned = await Scalar(inventory);
            // Later tiers require the preceding finite offer to be exhausted.
            var purchaseCount = offer.Limit > 0 && offers.Any(next => next.RequiresItemId == offer.ShopItemId)
                ? offer.Limit : 1;
            var operation = $"dust-{offer.ShopItemId}";
            var response = await Post("totalwar/shop_buy_item", BuyBody(offer.ShopItemId, purchaseCount), operation);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.True(response.Envelope["error"] is null, response.Envelope["error"]?.ToJsonString());
            var body = protocol.DecryptResponseBody(response, session.Key);
            Assert.Equal(offer.ShopItemId.ToString(), body["shop_item"]!["id"]!.ToString());
            Assert.Equal(balance - offer.Price * purchaseCount, await Balance());
            Assert.Equal(owned + (offer.RewardType == 11012 ? 1 : offer.RewardAmount) * purchaseCount, await Scalar(inventory));
            var replay = await Post("totalwar/shop_buy_item", BuyBody(offer.ShopItemId, purchaseCount), operation);
            Assert.True(JsonNode.DeepEquals(body, protocol.DecryptResponseBody(replay, session.Key)));
            Assert.Equal(balance - offer.Price * purchaseCount, await Balance());
            Assert.Equal(owned + (offer.RewardType == 11012 ? 1 : offer.RewardAmount) * purchaseCount, await Scalar(inventory));
        }

        JsonObject BuyBody(int id, int count = 1) => new() { ["totalwar_id"] = 1, ["totalwar_shop_item_id"] = id, ["purchase_num"] = count };
        Task<long> Scalar(string sql) => scope.ScalarAsync(sql, session.Id);
        Task<long> Balance() => Scalar("SELECT another_point FROM player_totalwar_statuses WHERE user_id=@user_id AND totalwar_id=1;");
        Task<ProtocolHttpResponse> Post(string route, JsonObject body, string? operation = null) => protocol.PostEncryptedAsync(
            prefix + "/" + route, session.Key, body, session.UserId, session.Token, session.SessionId, operationId: operation);
        async Task Rejected(string route, JsonObject body, string reason)
        {
            var response = await Post(route, body);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var error = response.Envelope["error"]!;
            Assert.Equal("4200", error["code"]!.ToString());
            Assert.Equal(reason, error["reason"]!.ToString());
            Assert.Equal("50", error["btns"]![0]!["type"]!.ToString());
            Assert.Equal(reason, protocol.DecryptResponseBody(response, session.Key)["lostflag_error_reason"]!.ToString());
        }
    }
}
