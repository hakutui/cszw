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
    [InlineData("/api", 20, 30)]
    [InlineData("/api0000", 20, 30)]
    [InlineData("/api", 0, 100)]
    [InlineData("/api0000", 0, 100)]
    [InlineData("/api", 80, 80)]
    [InlineData("/api0000", 80, 80)]
    public async Task RecruitmentAllowancePreservesOldOrdersAndEnforcesOneSharedHundred(string prefix, int first, int second)
    {
        await using var scope = await EventStageBattlePostgresIntegrationTests.PostgresEventStageBattleScope.CreateAsync();
        var start = EventEconomyPolicy.RecruitmentAllowanceEffectiveFromUtc;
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
            "launch-event-stage-closure-followup-v1.json").Groups.Single(g => g.EventGroupId == 11);
        WebApplicationFactory<Program> CreateApp() => App(scope, group).WithWebHostBuilder(builder =>
        {
            builder.UseSetting("ConnectionStrings:LostFlag", connection.ConnectionString);
            builder.UseSetting("Events:RecoveredCatalogFileName", "recovered-followup-events-740.json");
            builder.UseSetting("Events:LaunchStageClosureFileName", "launch-event-stage-closure-followup-v1.json");
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<TimeProvider>();
                services.AddSingleton<TimeProvider>(new EconomyClock(now));
            });
        });
        SessionCredentials session;
        long user;
        string oldReceipt;
        using (var app = CreateApp())
        {
            var events = app.Services.GetRequiredService<IEventReleaseStore>();
            var revision = await events.CreateProtocolVerifiedRevisionAsync(11, start.AddMinutes(-5), CancellationToken.None,
                publishedStageIds: group.Stages.Select(s => s.StageId).ToArray());
            var deployment = await events.PublishAsync(revision.RevisionId, start.AddSeconds(-1), start.AddDays(7), start, CancellationToken.None);
            var shops = app.Services.GetRequiredService<IEventShopStore>();
            var shop = await shops.CreateDraftAsync(11, LaunchEventShopCatalog.GetFollowupConfigVersion(11), start, CancellationToken.None);
            await shops.SetStateAsync(shop.RevisionId, EventShopRevisionState.Published, start, CancellationToken.None);
            await app.Services.GetRequiredService<IContentReleaseStore>().PublishContentReleaseAsync(
                "recruitment-allowance", revision.RevisionId.ToString("D"), start, CancellationToken.None,
                rewardRevision: RewardReleaseCatalog.LaunchRevision, missionRevision: LaunchEventMissionCatalog.ReleaseRevision,
                shopRevision: ShopReleaseRevisionBundle.Create(shop.RevisionId, NormalShopCatalog.ProductLedgerRevisionV2));
            using var client = app.CreateClient();
            var protocol = new ProtocolTestClient(client);
            session = await EstablishSessionAsync(protocol, prefix);
            user = long.Parse(session.UserId, CultureInfo.InvariantCulture);
            await SetPoints(scope.ConnectionString, user, 11, 200_000);
            if (first > 0)
                Assert.Equal(HttpStatusCode.OK, (await Buy(protocol, session, prefix, 90110010, first, "old-first")).StatusCode);
            var old = await Buy(protocol, session, prefix, 90110011, second, "old-second");
            Assert.True(old.StatusCode == HttpStatusCode.OK, old.Envelope.ToJsonString());
            oldReceipt = protocol.DecryptResponseBody(old, session.CryptoKey).ToJsonString();
            // Only this isolated fixture moves across the policy boundary so real
            // pre-change orders can be replayed by the new rule without fake receipts.
            await using var c = new NpgsqlConnection(scope.ConnectionString);
            await c.OpenAsync();
            await using var activate = new NpgsqlCommand("UPDATE event_release_deployments SET starts_at=@start WHERE deployment_id=@id", c);
            activate.Parameters.AddWithValue("start", start);
            activate.Parameters.AddWithValue("id", deployment.DeploymentId);
            Assert.Equal(1, await activate.ExecuteNonQueryAsync());
        }
        using var rebuilt = CreateApp();
        using var rebuiltClient = rebuilt.CreateClient();
        var p = new ProtocolTestClient(rebuiltClient);
        async Task<JsonObject> List()
        {
            var response = await Post(p, session, prefix, "/shop/list", new() { ["shop_categories"] = new JsonArray(5) });
            Assert.True(response.StatusCode == HttpStatusCode.OK, response.Envelope.ToJsonString());
            return p.DecryptResponseBody(response, session.CryptoKey)["event_shop"]!.AsObject();
        }
        var list = await List();
        var ticket = Assert.Single(list["items"]!.AsArray(), n => n!["sale_any_id"]!.ToString() == "5000001")!;
        Assert.Equal("90110010", ticket["id"]!.ToString());
        Assert.Equal("100", ticket["limit_count"]!.ToString());
        Assert.DoesNotContain(list["enable_item_ids"]!.AsArray(), n => n!.ToString() == "90110011");
        var used = Math.Min(100, first + second);
        Assert.Equal(used.ToString(), Assert.Single(list["user_limit_items"]!.AsArray(),
            n => n!["event_shop_item_id"]!.ToString() == "90110010")!["count"]!.ToString());
        var replay = await Buy(p, session, prefix, 90110011, second, "old-second");
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        Assert.Equal(oldReceipt, p.DecryptResponseBody(replay, session.CryptoKey).ToJsonString());
        var removed = await Buy(p, session, prefix, 90110011, 1, "removed-new");
        Assert.Equal("event_shop_item_unavailable", removed.Envelope["error"]!["code"]!.ToString());
        var remaining = 100 - used;
        if (remaining > 0)
        {
            // Two distinct last-ticket purchases serialize under the player lock.
            Assert.Equal(HttpStatusCode.OK, (await Buy(p, session, prefix, 90110010, remaining - 1, "remaining")).StatusCode);
            var store = rebuilt.Services.GetRequiredService<IEventShopStore>();
            var revision = (await store.ListRevisionsAsync(CancellationToken.None)).Single(r => r.EventGroupId == 11);
            var deployment = (await rebuilt.Services.GetRequiredService<IEventReleaseStore>()
                .ListDeploymentHistoryAsync(CancellationToken.None)).Single(d => d.EventGroupId == 11);
            var results = await Task.WhenAll(Enumerable.Range(1, 2).Select(i => store.PurchaseAsync(new(
                user, deployment.DeploymentId, revision.RevisionId, 11, 90110010, 1, $"last-{i}", now), CancellationToken.None)));
            Assert.Single(results, r => r.Status == EventShopPurchaseStatus.Completed);
            Assert.Single(results, r => r.Status == EventShopPurchaseStatus.LimitReached);
        }
        var capped = await Buy(p, session, prefix, 90110010, 1, "over-cap");
        Assert.Equal("event_shop_purchase_limit_reached", capped.Envelope["error"]!["code"]!.ToString());
        var assets = await rebuilt.Services.GetRequiredService<IPlayerAssetReader>().GetAssetsAsync(user, CancellationToken.None);
        Assert.Equal(first + second + remaining, Assert.Single(assets.Items, i => i.ItemId == 5_000_001).Amount);
        Assert.Equal(200_000 - (first + second + remaining) * 500,
            (await rebuilt.Services.GetRequiredService<IPlayerEventProgressReader>().GetEventProgressAsync(user, 11, CancellationToken.None))!.EventPoint);
        await using var verify = new NpgsqlConnection(scope.ConnectionString);
        await verify.OpenAsync();
        await using var count = new NpgsqlCommand("SELECT purchase_count FROM event_shop_purchase_limits WHERE user_id=@user AND event_group_id=11 AND shop_item_id=90110011", verify);
        count.Parameters.AddWithValue("user", user);
        Assert.Equal(second, (int)(await count.ExecuteScalarAsync())!);
    }
}
