using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using Xunit;
using static LostFlag.Server.Tests.PostgresNormalShopEndpointIntegrationTests;

namespace LostFlag.Server.Tests;

public sealed partial class LaunchEventShopEndpointTests
{
    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task DecemberEconomyDiscountedPurchases(string prefix)
    {
        await using var scope = await EventStageBattlePostgresIntegrationTests.PostgresEventStageBattleScope.CreateAsync();
        var start = DateTimeOffset.Parse("2026-12-25T00:00:00+08:00").ToUniversalTime();
        var now = start.AddDays(4);
        var connection = new NpgsqlConnectionStringBuilder(scope.ConnectionString);
        await using (var c = new NpgsqlConnection(scope.ConnectionString))
        {
            await c.OpenAsync();
            await using var clock = new NpgsqlCommand("CREATE FUNCTION clock_timestamp() RETURNS timestamptz LANGUAGE sql AS " +
                $"'SELECT ''{now:O}''::timestamptz';", c);
            await clock.ExecuteNonQueryAsync();
        }
        connection.SearchPath += ",pg_catalog";
        var group = LaunchEventStageCatalog.LoadFromContentRoot(Path.Combine(Root(), "src", "LostFlag.Server", "Content"),
            "launch-event-stage-closure-followup-v1.json").Groups.Single(g => g.EventGroupId == 65);
        WebApplicationFactory<Program> CreateApp() => App(scope, group).WithWebHostBuilder(builder =>
        {
            builder.UseSetting("ConnectionStrings:LostFlag", connection.ConnectionString);
            builder.UseSetting("Events:RecoveredCatalogFileName", "recovered-followup-events-740.json");
            builder.UseSetting("Events:LaunchStageClosureFileName", "launch-event-stage-closure-followup-v1.json");
            builder.ConfigureServices(services =>
            {
                var server = Path.Combine(Root(),"src","LostFlag.Server");
                var units = AlphaPlayableUnitCatalog.LoadFromContentRoot(server);
                services.AddSingleton(units);
                services.AddSingleton(UnitSkillLevelUpCatalog.LoadFromContentRoot(server,units));
                services.AddSingleton(new CharacterShopCatalog(new CharacterShopOptions { Enabled = true, Offers =
                    [new CharacterShopOffer { Id=970106501, UnitId=10501, Name="Test", Category=5,
                        PaymentType=9102, EventGroupId=65, Price=500000 }] },units));
                services.RemoveAll<TimeProvider>();
                services.AddSingleton<TimeProvider>(new EconomyClock(now));
            });
        });
        SessionCredentials session;
        long user;
        using (var app = CreateApp())
        {
            var events = app.Services.GetRequiredService<IEventReleaseStore>();
            var revision = await events.CreateProtocolVerifiedRevisionAsync(65, start.AddMinutes(-5), CancellationToken.None,
                publishedStageIds: group.Stages.Select(s => s.StageId).ToArray());
            var deployment = await events.PublishAsync(revision.RevisionId, start, start.AddDays(7), start, CancellationToken.None);
            var shops = app.Services.GetRequiredService<IEventShopStore>();
            var shop = await shops.CreateDraftAsync(65, LaunchEventShopCatalog.GetFollowupConfigVersion(65), start, CancellationToken.None);
            await shops.SetStateAsync(shop.RevisionId, EventShopRevisionState.Published, start, CancellationToken.None);
            await app.Services.GetRequiredService<IContentReleaseStore>().PublishContentReleaseAsync(
                "price-test", revision.RevisionId.ToString("D"), start, CancellationToken.None,
                rewardRevision: RewardReleaseCatalog.LaunchRevision, missionRevision: LaunchEventMissionCatalog.ReleaseRevision,
                shopRevision: ShopReleaseRevisionBundle.Create(shop.RevisionId, NormalShopCatalog.ProductLedgerRevisionV2));
            using var client = app.CreateClient();
            var protocol = new ProtocolTestClient(client, clientVersion: prefix == "/api" ? 222 : 223);
            session = await EstablishSessionAsync(protocol, prefix);
            user = long.Parse(session.UserId, CultureInfo.InvariantCulture);

            async Task<JsonObject> List()
            {
                var result = await Post(protocol, session, prefix, "/shop/list", new JsonObject { ["shop_categories"] = new JsonArray(1,5) });
                Assert.True(result.StatusCode == HttpStatusCode.OK, result.Envelope.ToJsonString());
                return protocol.DecryptResponseBody(result, session.CryptoKey);
            }
            async Task<long> Sql(string sql)
            {
                await using var c = new NpgsqlConnection(scope.ConnectionString);
                await c.OpenAsync();
                await using var cmd = new NpgsqlCommand(sql,c);
                cmd.Parameters.AddWithValue("user",user);
                return Convert.ToInt64(await cmd.ExecuteScalarAsync());
            }
            const string points = "SELECT event_point FROM player_event_progress WHERE user_id=@user AND event_group_id=65";
            await SetPoints(scope.ConnectionString,user,65,585000);
            var listing = await List();
            JsonNode Row(int id) => Assert.Single(listing["event_shop"]!["items"]!.AsArray(), a => a!["id"]!.ToString()==id.ToString())!;
            Assert.Equal("450000",Row(970106501)["use_item_price"]!.ToString());
            Assert.Equal("4500",Row(90650003)["use_item_price"]!.ToString());
            Assert.Equal("45000",Row(990106501)["use_item_price"]!.ToString());
            var purchase=await Buy(protocol,session,prefix,970106501,1,"character");
            Assert.True(purchase.StatusCode==HttpStatusCode.OK,purchase.Envelope["error"]?.ToString());
            Assert.Equal(135000,await Sql(points));
            Assert.Equal(HttpStatusCode.OK,(await Buy(protocol,session,prefix,990106501,1,"mirror")).StatusCode);
            Assert.Equal(90000,await Sql(points));
            Assert.Equal(HttpStatusCode.OK,(await Buy(protocol,session,prefix,990106501,1,"mirror")).StatusCode);
            Assert.Equal(90000,await Sql(points));
            listing=await List();
            const int next=1010000000+6501*32+1;
            Assert.Equal("90000",Row(next)["use_item_price"]!.ToString());
            Assert.Equal(HttpStatusCode.OK,(await Buy(protocol,session,prefix,next,1,"second")).StatusCode);
            Assert.Equal(0,await Sql(points));
        }
    }
}
