using System.Net;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class PostgresEventPtMirrorTests
{
    [Theory]
    [InlineData(21009, "/api")] [InlineData(21009, "/api0000")]
    [InlineData(31026, "/api")] [InlineData(31026, "/api0000")]
    public async Task PtSupplementsGrantOneRealMirrorAndKeepReceiptsAcrossExpiry(int mirrorId, string prefix)
    {
        await using var scope = await EventStageBattlePostgresIntegrationTests.PostgresEventStageBattleScope.CreateAsync();
        var group = LaunchEventStageCatalog.LoadFromContentRoot(Path.Combine(AppContext.BaseDirectory, "Content"))
            .Groups.Single(g => g.EventGroupId == 5);
        using var app = scope.CreateLaunchFactory(5, group.EventTopGroupId, group.Stages.Select(s => s.StageId).ToArray())
            .WithWebHostBuilder(b =>
            {
                b.UseSetting("Events:EnableStaticDefinitionFallback", "false");
                b.ConfigureServices(s => { s.RemoveAll<TimeProvider>(); s.AddSingleton(TimeProvider.System); });
            });
        using var client = app.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        async Task<long> Sql(string sql)
        {
            await using var c = new NpgsqlConnection(scope.ConnectionString); await c.OpenAsync();
            await using var cmd = new NpgsqlCommand(sql, c); cmd.Parameters.AddWithValue("user", session.Id);
            return Convert.ToInt64(await cmd.ExecuteScalarAsync());
        }
        var now = DateTimeOffset.UtcNow;
        var releases = app.Services.GetRequiredService<IEventReleaseStore>();
        var revision = await releases.CreateProtocolVerifiedRevisionAsync(5, now.AddMinutes(-15), CancellationToken.None,
            publishedStageIds: group.Stages.Select(s => s.StageId).ToArray());
        await releases.PublishAsync(revision.RevisionId, now.AddDays(-1), now.AddDays(6), now.AddMinutes(-10), CancellationToken.None);
        var shops = app.Services.GetRequiredService<IEventShopStore>();
        var shop = await shops.CreateDraftAsync(5, EventShopPolicy.LaunchEvent5SharedV2, now.AddMinutes(-9), CancellationToken.None);
        await shops.SetStateAsync(shop.RevisionId, EventShopRevisionState.Published, now.AddMinutes(-8), CancellationToken.None);
        await app.Services.GetRequiredService<IContentReleaseStore>().PublishContentReleaseAsync(
            "pt-mirror-test", revision.RevisionId.ToString("D"), now.AddMinutes(-6), CancellationToken.None,
            shopRevision: ShopReleaseRevisionBundle.Create(shop.RevisionId, NormalShopCatalog.ProductLedgerRevisionV2));
        var offer = EventShopPolicy.GetConfig(EventShopPolicy.LaunchEvent5SharedV2).Offers
            .Single(o => EventPtShopSupplements.IsSupplement(o.ShopItemId) && o.RewardAssetId == mirrorId);
        await Sql("INSERT INTO player_event_progress(user_id,event_group_id,event_point,total_event_point,updated_at) VALUES(@user,5,9999,99999,NOW()),(@user,3,77777,88888,NOW());");
        Task<ProtocolHttpResponse> Buy(string key, int quantity = 1) => protocol.PostEncryptedAsync(prefix + "/shop/buy_item", session.Key,
            new JsonObject { ["shop_category"] = 5, ["shop_item_id"] = offer.ShopItemId, ["purchase_num"] = quantity, ["request_id"] = key },
            session.UserId, session.Token, session.SessionId);
        Assert.NotEqual(HttpStatusCode.OK, (await Buy("insufficient")).StatusCode);
        Assert.Equal(0, await Sql("SELECT COUNT(*) FROM player_equipments WHERE user_id=@user;"));
        await Sql("UPDATE player_event_progress SET event_point=20000 WHERE user_id=@user AND event_group_id=5;");
        var list = await protocol.PostEncryptedAsync(prefix + "/shop/list", session.Key, new JsonObject { ["shop_categories"] = new JsonArray(5) }, session.UserId, session.Token, session.SessionId);
        Assert.Equal(HttpStatusCode.OK, list.StatusCode);
        var row = Assert.Single(protocol.DecryptResponseBody(list, session.Key)["event_shop"]!["items"]!.AsArray(), n => n!["id"]!.ToString() == offer.ShopItemId.ToString())!;
        Assert.Equal("10000", row["use_item_price"]!.ToString());
        Assert.Equal("1", row["limit_count"]!.ToString());
        Assert.NotEqual(HttpStatusCode.OK, (await Buy("quantity", 2)).StatusCode);
        var response = await Buy("buy");
        Assert.True(response.StatusCode == HttpStatusCode.OK, response.Envelope.ToJsonString());
        var receipt = protocol.DecryptResponseBody(response, session.Key);
        var mirror = Assert.Single(receipt["user_equipments"]!.AsArray(), n => n!["equipment_id"]!.ToString() == mirrorId.ToString())!;
        Assert.Equal("1", mirror["level"]!.ToString());
        Assert.Equal("0", mirror["extended_count"]!.ToString());
        Assert.Equal(10000, await Sql("SELECT event_point FROM player_event_progress WHERE user_id=@user AND event_group_id=5;"));
        Assert.Equal(99999, await Sql("SELECT total_event_point FROM player_event_progress WHERE user_id=@user AND event_group_id=5;"));
        Assert.Equal(77777, await Sql("SELECT event_point FROM player_event_progress WHERE user_id=@user AND event_group_id=3;"));
        Assert.Equal(0, await Sql($"SELECT COUNT(*) FROM player_asset_balances WHERE user_id=@user AND assortment_type=2501 AND asset_id={mirrorId};"));
        Assert.NotEqual(HttpStatusCode.OK, (await Buy("limit")).StatusCode);
        Assert.True(JsonNode.DeepEquals(receipt, protocol.DecryptResponseBody(await Buy("buy"), session.Key)));
        session = await MercenarySupportTestScope.LoginAsync(protocol, prefix, session.Uuid);
        Assert.True(JsonNode.DeepEquals(receipt, protocol.DecryptResponseBody(await Buy("buy"), session.Key)));
        await Sql("UPDATE event_release_deployments SET starts_at=NOW()-INTERVAL '12 days',ends_at=NOW()-INTERVAL '8 days' WHERE event_group_id=5;");
        Assert.NotEqual(HttpStatusCode.OK, (await Buy("expired")).StatusCode);
        Assert.True(JsonNode.DeepEquals(receipt, protocol.DecryptResponseBody(await Buy("buy"), session.Key)));
        Assert.Equal(1, await Sql($"SELECT COUNT(*) FROM player_equipments WHERE user_id=@user AND equipment_id={mirrorId};"));
    }
}
