using System.Net;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class PoolShopRebalancePostgresTests
{
    [Theory]
    [InlineData(9, "/api", 204, 1802, 21013, 0)]
    [InlineData(9, "/api0000", 204, 1802, 21013, 0)]
    [InlineData(17, "/api", 6005, 10101, 31060, 31062)]
    [InlineData(17, "/api0000", 6005, 10101, 31060, 31062)]
    [InlineData(25, "/api", 4804, 6204, 31086, 31087)]
    [InlineData(25, "/api0000", 4804, 6204, 31086, 31087)]
    public async Task ApprovedAssetsUseOnlyTheirEventPointsAndPersistOneStock(
        int groupId, string prefix, int firstUnit, int secondUnit, int firstMirror, int secondMirror)
    {
        await using var scope = await EventStageBattlePostgresIntegrationTests.PostgresEventStageBattleScope.CreateAsync();
        var root = Path.Combine(AppContext.BaseDirectory, "Content");
        var group = LaunchEventStageCatalog.LoadFromContentRoot(root,
            "launch-event-stage-closure-followup-v1.json").Groups.Single(g => g.EventGroupId == groupId);
        var now = DateTimeOffset.UtcNow;
        var characters = new[] { firstUnit, secondUnit }.Select((unit, index) => new CharacterShopOffer
        {
            Id = 970100000 + groupId * 100 + index + 1, Category = 5, EventGroupId = groupId,
            UnitId = unit, Name = "已批准活动角色", PaymentType = 9102, Price = 100000,
            StartsAtUtc = now.AddHours(-1), EndsAtUtc = now.AddDays(8)
        }).ToArray();
        using var app = scope.CreateLaunchFactory(groupId, group.EventTopGroupId, group.StageIds.ToArray())
            .WithWebHostBuilder(builder =>
            {
                builder.UseSetting("Events:RecoveredCatalogFileName", "recovered-followup-events-740.json");
                builder.UseSetting("Events:LaunchStageClosureFileName", "launch-event-stage-closure-followup-v1.json");
                builder.UseSetting("Events:EnableStaticDefinitionFallback", "false");
                builder.UseSetting("Story:EnableEventStoryArchiveBattles", "false");
                builder.ConfigureTestServices(services =>
                {
                    services.RemoveAll<TimeProvider>(); services.AddSingleton(TimeProvider.System);
                    services.AddSingleton(sp => new CharacterShopCatalog(
                        new CharacterShopOptions { Enabled = true, Offers = characters },
                        sp.GetRequiredService<AlphaPlayableUnitCatalog>()));
                });
            });
        var events = app.Services.GetRequiredService<IEventReleaseStore>();
        var revision = await events.CreateProtocolVerifiedRevisionAsync(groupId, now.AddMinutes(-15),
            CancellationToken.None, publishedStageIds: group.StageIds.ToArray());
        var deployment = await events.PublishAsync(revision.RevisionId, now.AddHours(-1), now.AddDays(6),
            now.AddMinutes(-10), CancellationToken.None);
        var config = EventShopPolicy.GetConfigForEventGroup(LaunchEventShopCatalog.GetFollowupConfigVersion(groupId),
            groupId, deployment.StartsAtUtc);
        var shops = app.Services.GetRequiredService<IEventShopStore>();
        var shop = await shops.CreateDraftAsync(groupId, config.ConfigVersion, now.AddMinutes(-9), CancellationToken.None);
        await shops.SetStateAsync(shop.RevisionId, EventShopRevisionState.Published, now.AddMinutes(-8), CancellationToken.None);
        await app.Services.GetRequiredService<IContentReleaseStore>().PublishContentReleaseAsync(
            "pool-shop-rebalance", revision.RevisionId.ToString("D"), now.AddMinutes(-6), CancellationToken.None,
            shopRevision: ShopReleaseRevisionBundle.Create(shop.RevisionId, NormalShopCatalog.ProductLedgerRevisionV3));
        using var client = app.CreateClient(); var protocol = new ProtocolTestClient(client);
        var session = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        async Task<long> Sql(string sql)
        {
            await using var c = new NpgsqlConnection(scope.ConnectionString); await c.OpenAsync();
            await using var cmd = new NpgsqlCommand(sql, c); cmd.Parameters.AddWithValue("user", session.Id);
            return Convert.ToInt64(await cmd.ExecuteScalarAsync());
        }
        await Sql($"INSERT INTO player_event_progress(user_id,event_group_id,event_point,total_event_point,updated_at) VALUES(@user,{groupId},500000,500000,NOW()),(@user,5,765432,765432,NOW()) ON CONFLICT(user_id,event_group_id) DO UPDATE SET event_point=EXCLUDED.event_point,total_event_point=EXCLUDED.total_event_point;");
        async Task<ProtocolHttpResponse> Buy(int id, string key) => await protocol.PostEncryptedAsync(
            prefix + "/shop/buy_item", session.Key, new JsonObject
            { ["shop_category"] = 5, ["shop_item_id"] = id, ["purchase_num"] = 1, ["request_id"] = key },
            session.UserId, session.Token, session.SessionId);
        var mirrorIds = new[] { firstMirror, secondMirror }.Where(id => id != 0).ToArray();
        var mirrorOffers = mirrorIds.Select(id => config.Offers.Single(o =>
            EventPtShopSupplements.IsSupplement(o.ShopItemId) && o.RewardAssetId == id)).ToArray();
        var list = await protocol.PostEncryptedAsync(prefix + "/shop/list", session.Key,
            new JsonObject { ["shop_categories"] = new JsonArray(5) }, session.UserId, session.Token, session.SessionId);
        Assert.Equal(HttpStatusCode.OK, list.StatusCode);
        var shelf = protocol.DecryptResponseBody(list, session.Key)["event_shop"]!["items"]!.AsArray();
        foreach (var id in characters.Select(o => o.Id).Concat(mirrorOffers.Select(o => o.ShopItemId)))
            Assert.Contains(shelf, o => o!["id"]!.ToString() == id.ToString());
        foreach (var offer in characters)
        {
            var first = await Buy(offer.Id, "unit-" + offer.UnitId);
            Assert.True(first.StatusCode == HttpStatusCode.OK, first.Envelope.ToJsonString());
            Assert.True(JsonNode.DeepEquals(protocol.DecryptResponseBody(first, session.Key),
                protocol.DecryptResponseBody(await Buy(offer.Id, "unit-" + offer.UnitId), session.Key)));
            Assert.Equal("character_shop_already_owned", (await Buy(offer.Id, "owned-" + offer.UnitId)).Envelope["error"]!["code"]!.ToString());
            Assert.Equal(1, await Sql($"SELECT COUNT(*) FROM player_units WHERE user_id=@user AND unit_id={offer.UnitId};"));
        }
        foreach (var offer in mirrorOffers)
        {
            Assert.Equal(1, offer.AccountLimit);
            var first = await Buy(offer.ShopItemId, "mirror-" + offer.RewardAssetId);
            Assert.True(first.StatusCode == HttpStatusCode.OK, first.Envelope.ToJsonString());
            Assert.True(JsonNode.DeepEquals(protocol.DecryptResponseBody(first, session.Key),
                protocol.DecryptResponseBody(await Buy(offer.ShopItemId, "mirror-" + offer.RewardAssetId), session.Key)));
            Assert.Equal("event_shop_purchase_limit_reached", (await Buy(offer.ShopItemId, "limit-" + offer.RewardAssetId)).Envelope["error"]!["code"]!.ToString());
            Assert.Equal(1, await Sql($"SELECT COUNT(*) FROM player_equipments WHERE user_id=@user AND equipment_id={offer.RewardAssetId};"));
        }
        Assert.Equal(500000 - 200000 - 10000 * mirrorOffers.Length,
            await Sql($"SELECT event_point FROM player_event_progress WHERE user_id=@user AND event_group_id={groupId};"));
        Assert.Equal(500000, await Sql($"SELECT total_event_point FROM player_event_progress WHERE user_id=@user AND event_group_id={groupId};"));
        Assert.Equal(765432, await Sql("SELECT event_point FROM player_event_progress WHERE user_id=@user AND event_group_id=5;"));
        session = await MercenarySupportTestScope.LoginAsync(protocol, prefix, session.Uuid);
        Assert.Equal("event_shop_purchase_limit_reached", (await Buy(mirrorOffers[0].ShopItemId, "relogin-limit")).Envelope["error"]!["code"]!.ToString());
    }
}
