using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Configuration;
using LostFlag.Server.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Npgsql;
using Xunit;
using static LostFlag.Server.Tests.PostgresNormalShopEndpointIntegrationTests;

namespace LostFlag.Server.Tests;

public sealed partial class LaunchEventShopEndpointTests
{
    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task RaidTicketUsesCurrentPointsSharedLimitsAndDurableReplay(string prefix)
    {
        await using var scope = await EventStageBattlePostgresIntegrationTests.PostgresEventStageBattleScope.CreateAsync();
        var closure = LaunchEventStageCatalog.LoadFromContentRoot(Path.Combine(Root(), "src", "LostFlag.Server", "Content"));
        var group = closure.Groups.Single(g => g.EventGroupId == 5);
        var now = DateTimeOffset.UtcNow;
        using var app = App(scope, group).WithWebHostBuilder(builder =>
        {
            builder.UseSetting("GameplayPublication:EnableRaid", "true");
            builder.UseSetting("GameplayPublication:EnforceWindow", "true");
            builder.UseSetting("GameplayPublication:StartsAtUtc", now.AddDays(-2).ToString("O"));
            builder.UseSetting("GameplayPublication:EndsAtUtc", now.AddDays(-2).AddMonths(1).ToString("O"));
            builder.UseSetting("GameplayPublication:RaidSequenceStartAtUtc", now.AddDays(-2).ToString("O"));
            builder.UseSetting("GameplayPublication:RaidFirstBattleEndAtUtc", now.AddDays(40).ToString("O"));
        });
        // Exercise the in-assembly shop catalog; resource publication is checked separately.
        app.Services.GetRequiredService<IConfiguration>()["GameplayPublication:EnableRaidMonthlyCalendar"] = "true";
        foreach (var options in new[] { app.Services.GetRequiredService<IOptions<GameplayPublicationOptions>>().Value,
                     app.Services.GetRequiredService<IOptionsMonitor<GameplayPublicationOptions>>().CurrentValue })
            options.EnableRaidMonthlyCalendar = true;
        var events = app.Services.GetRequiredService<IEventReleaseStore>();
        var releases = app.Services.GetRequiredService<IContentReleaseStore>();
        var shops = app.Services.GetRequiredService<IEventShopStore>();
        var ev = await events.CreateProtocolVerifiedRevisionAsync(5, now.AddDays(-1), CancellationToken.None,
            publishedStageIds: group.Stages.Select(s => s.StageId).ToArray());
        var deployment = await events.PublishAsync(ev.RevisionId, now.AddDays(-1), now.AddDays(5),
            now.AddHours(-1), CancellationToken.None);
        var shop = await shops.CreateDraftAsync(5, EventShopPolicy.LaunchEvent5SharedV2, now.AddHours(-1), CancellationToken.None);
        await shops.SetStateAsync(shop.RevisionId, EventShopRevisionState.Published, now.AddMinutes(-50), CancellationToken.None);
        await releases.PublishContentReleaseAsync("raid-current-points", ev.RevisionId.ToString("D"), now.AddMinutes(-40),
            CancellationToken.None, shopRevision: ShopReleaseRevisionBundle.Create(shop.RevisionId));
        using var client = app.CreateClient();var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);
        var user = long.Parse(session.UserId, CultureInfo.InvariantCulture);
        await SetPoints(scope.ConnectionString, user, 5, 10000);
        await SetPoints(scope.ConnectionString, user, 3, 777);
        // The same raid previously sold two cheap tickets during ordinary event3.
        await using (var c = new NpgsqlConnection(scope.ConnectionString))
        {
            await c.OpenAsync();
            await using var seed = new NpgsqlCommand(
                "INSERT INTO event_shop_purchase_limits(user_id,event_group_id,shop_item_id,purchase_count,updated_at) " +
                "VALUES(@user,3,982010031,2,NOW());",c);
            seed.Parameters.AddWithValue("user",user);await seed.ExecuteNonQueryAsync();
            // Cumulative limits are retained for audit; daily stock is derived
            // from the real purchase orders across ordinary event groups.
            var older = await shops.CreateDraftAsync(3, EventShopPolicy.LaunchEvent3SharedV2, now, CancellationToken.None);
            await using var history = new NpgsqlCommand(
                "INSERT INTO event_shop_orders(order_id,user_id,revision_id,event_group_id,shop_item_id," +
                "request_key,purchase_num,currency_cost,created_at) VALUES(@id,@user,@revision,3,982010031," +
                "'raid-shared-history',2,1000,@at);",c);
            history.Parameters.AddWithValue("id",Guid.NewGuid());history.Parameters.AddWithValue("user",user);
            history.Parameters.AddWithValue("revision",older.RevisionId);history.Parameters.AddWithValue("at",now.AddMinutes(-1));
            await history.ExecuteNonQueryAsync();
        }
        const int first=982010051, second=982010052, third=982010053;
        async Task<JsonObject> List()
        {
            var r=await Post(protocol,session,prefix,"/shop/list",new(){["shop_categories"]=new JsonArray(5)});
            Assert.True(r.StatusCode==HttpStatusCode.OK,r.Envelope.ToJsonString());
            return protocol.DecryptResponseBody(r,session.CryptoKey);
        }
        var list=await List();
        var item=Assert.Single(list["event_shop"]!["items"]!.AsArray(),n=>n!["id"]!.ToString()==first.ToString())!;
        Assert.Equal("5",item["event_group_id"]!.ToString());
        Assert.Equal("19000161",item["sale_any_id"]!.ToString());
        Assert.Equal("3",item["limit_count"]!.ToString());
        Assert.Equal("2",Assert.Single(list["event_shop"]!["user_limit_items"]!.AsArray(),
            n=>n!["event_shop_item_id"]!.ToString()==first.ToString())!["count"]!.ToString());
        var locked=await Buy(protocol,session,prefix,second,1,"second-locked");
        Assert.Equal("event_shop_item_unavailable",locked.Envelope["error"]!["code"]!.ToString());
        var concurrent=await Task.WhenAll(Buy(protocol,session,prefix,first,1,"cheap-once"),
            Buy(protocol,session,prefix,first,1,"cheap-once"));
        Assert.All(concurrent,r=>Assert.Equal(HttpStatusCode.OK,r.StatusCode));
        Assert.Equal(protocol.DecryptResponseBody(concurrent[0],session.CryptoKey).ToJsonString(),
            protocol.DecryptResponseBody(concurrent[1],session.CryptoKey).ToJsonString());
        Assert.Equal("event_shop_purchase_limit_reached",(await Buy(protocol,session,prefix,first,1,"cheap-limit"))
            .Envelope["error"]!["code"]!.ToString());
        var staleDay = await shops.PurchaseAsync(new(user, deployment.DeploymentId, shop.RevisionId, 5,
            first, 1, "raid-stale-business-day", now.AddDays(-1)), CancellationToken.None);
        Assert.Equal(EventShopPurchaseStatus.LimitReached, staleDay.Status);
        Assert.Equal(HttpStatusCode.OK,(await Buy(protocol,session,prefix,second,3,"middle-three")).StatusCode);
        Assert.Equal(HttpStatusCode.OK,(await Buy(protocol,session,prefix,third,2,"unlimited-two")).StatusCode);
        var progress=app.Services.GetRequiredService<IPlayerEventProgressReader>();
        Assert.Equal(2500,(await progress.GetEventProgressAsync(user,5,CancellationToken.None))!.EventPoint);
        Assert.Equal(10000,(await progress.GetEventProgressAsync(user,5,CancellationToken.None))!.TotalEventPoint);
        Assert.Equal(777,(await progress.GetEventProgressAsync(user,3,CancellationToken.None))!.EventPoint);
        var assets=await app.Services.GetRequiredService<IPlayerAssetReader>().GetAssetsAsync(user,CancellationToken.None);
        Assert.Equal(6,assets.Items.Single(i=>i.ItemId==19000161).Amount);
        // A request waiting on the revision lock must recheck the raid clock.
        var publication = app.Services.GetRequiredService<IOptions<GameplayPublicationOptions>>().Value;
        var originalAnchor = publication.RaidSequenceStartAtUtc;
        var originalEnd = publication.RaidFirstBattleEndAtUtc;
        publication.RaidSequenceStartAtUtc = now.AddMonths(-2);
        publication.RaidFirstBattleEndAtUtc = DateTimeOffset.UtcNow.AddSeconds(6);
        await using (var blocker = new NpgsqlConnection(scope.ConnectionString))
        {
            await blocker.OpenAsync();
            await using var tx = await blocker.BeginTransactionAsync();
            await using var hold = new NpgsqlCommand("SELECT revision_id FROM event_shop_revisions " +
                "WHERE revision_id=@id FOR UPDATE;", blocker, tx);
            hold.Parameters.AddWithValue("id", shop.RevisionId);
            await hold.ExecuteScalarAsync();
            var pending = shops.PurchaseAsync(new(user, deployment.DeploymentId, shop.RevisionId, 5, third, 1,
                "raid-boundary-wait", now), CancellationToken.None);
            var deadline = DateTimeOffset.UtcNow.AddSeconds(4);
            var waiting = false;
            while (!waiting && DateTimeOffset.UtcNow < deadline)
            {
                await using var check = new NpgsqlCommand("SELECT EXISTS (SELECT 1 FROM pg_locks " +
                    "WHERE @pid=ANY(pg_blocking_pids(pid)));", blocker, tx);
                check.Parameters.AddWithValue("pid", blocker.ProcessID);
                waiting = await check.ExecuteScalarAsync() is true;
                if (!waiting) await Task.Delay(30);
            }
            if (!waiting) { await tx.RollbackAsync(); await pending; Assert.True(waiting, "Purchase did not wait for revision lock."); }
            await Task.Delay(publication.RaidFirstBattleEndAtUtc!.Value - DateTimeOffset.UtcNow + TimeSpan.FromMilliseconds(150));
            await tx.CommitAsync();
            Assert.Equal(EventShopPurchaseStatus.OfferUnavailable, (await pending).Status);
        }
        publication.RaidSequenceStartAtUtc = originalAnchor;
        publication.RaidFirstBattleEndAtUtc = originalEnd;
        Assert.Equal(2500,(await progress.GetEventProgressAsync(user,5,CancellationToken.None))!.EventPoint);
        Assert.Equal(6,(await app.Services.GetRequiredService<IPlayerAssetReader>()
            .GetAssetsAsync(user,CancellationToken.None)).Items.Single(i=>i.ItemId==19000161).Amount);
        // A stale request time cannot buy after the authoritative database deadline.
        await using (var c=new NpgsqlConnection(scope.ConnectionString))
        {
            await c.OpenAsync();
            await using var end=new NpgsqlCommand("UPDATE event_release_deployments SET ends_at=NOW()-INTERVAL '1 second' " +
                "WHERE deployment_id=@id;",c);end.Parameters.AddWithValue("id",deployment.DeploymentId);
            await end.ExecuteNonQueryAsync();
        }
        var after=await List();
        Assert.DoesNotContain(after["event_shop"]!["items"]!.AsArray(),n=>n!["id"]!.ToString()==third.ToString());
        var rejected=await shops.PurchaseAsync(new(user,deployment.DeploymentId,shop.RevisionId,5,third,1,
            "expired-stale-request",now),CancellationToken.None);
        Assert.Equal(EventShopPurchaseStatus.ItemNotFound,rejected.Status);
        var replay=await Buy(protocol,session,prefix,first,1,"cheap-once");
        Assert.Equal(HttpStatusCode.OK,replay.StatusCode);
        var originalReceipt = protocol.DecryptResponseBody(concurrent[0],session.CryptoKey);
        var replayReceipt = protocol.DecryptResponseBody(replay,session.CryptoKey);
        // Entry availability is live protocol metadata and changes at expiry;
        // all frozen settlement fields must still replay exactly.
        Assert.IsType<JsonArray>(originalReceipt["opened_event_ids"]);
        Assert.IsType<JsonArray>(replayReceipt["opened_event_ids"]);
        originalReceipt.Remove("opened_event_ids");replayReceipt.Remove("opened_event_ids");
        Assert.Equal(originalReceipt.ToJsonString(), replayReceipt.ToJsonString());
    }
}
