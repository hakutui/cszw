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
    public async Task EndedGroupThreeKeepsItsOwnExchangeDuringGroupFive(string prefix)
    {
        await using var scope = await EventStageBattlePostgresIntegrationTests.PostgresEventStageBattleScope.CreateAsync();
        var closure = LaunchEventStageCatalog.LoadFromContentRoot(Path.Combine(Root(), "src", "LostFlag.Server", "Content"));
        var oldGroup = closure.Groups.Single(item => item.EventGroupId == 3);
        var newGroup = closure.Groups.Single(item => item.EventGroupId == 5);
        using var app = App(scope, newGroup).WithWebHostBuilder(builder =>
            builder.UseSetting("Events:EnableReadOnlyEventTop", "true"));
        var now = DateTimeOffset.UtcNow;
        var events = app.Services.GetRequiredService<IEventReleaseStore>();
        var releases = app.Services.GetRequiredService<IContentReleaseStore>();
        var shops = app.Services.GetRequiredService<IEventShopStore>();
        var oldRevision = await events.CreateProtocolVerifiedRevisionAsync(3, now.AddDays(-7), CancellationToken.None,
            publishedStageIds: oldGroup.Stages.Select(item => item.StageId).ToArray());
        var oldDeployment = await events.PublishAsync(oldRevision.RevisionId, now.AddDays(-6), now.AddDays(-2), now.AddDays(-6).AddMinutes(1), CancellationToken.None);
        var oldShop = await shops.CreateDraftAsync(3, EventShopPolicy.LaunchEvent3SharedV2, now.AddDays(-7), CancellationToken.None);
        await shops.SetStateAsync(oldShop.RevisionId, EventShopRevisionState.Published, now.AddDays(-7), CancellationToken.None);
        await releases.PublishContentReleaseAsync("grace-three", oldRevision.RevisionId.ToString("D"), now.AddDays(-7), CancellationToken.None,
            shopRevision: ShopReleaseRevisionBundle.Create(oldShop.RevisionId));
        var newRevision = await events.CreateProtocolVerifiedRevisionAsync(5, now.AddMinutes(-50), CancellationToken.None,
            publishedStageIds: newGroup.Stages.Select(item => item.StageId).ToArray());
        await events.PublishAsync(newRevision.RevisionId, now.AddMinutes(-30), now.AddDays(6), now.AddMinutes(-29), CancellationToken.None);
        var newShop = await shops.CreateDraftAsync(5, EventShopPolicy.LaunchEvent5SharedV2, now.AddMinutes(-40), CancellationToken.None);
        await shops.SetStateAsync(newShop.RevisionId, EventShopRevisionState.Published, now.AddMinutes(-40), CancellationToken.None);
        await releases.PublishContentReleaseAsync("grace-five", newRevision.RevisionId.ToString("D"), now.AddMinutes(-35), CancellationToken.None,
            shopRevision: ShopReleaseRevisionBundle.Create(newShop.RevisionId));
        using var client = app.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);
        var user = long.Parse(session.UserId, CultureInfo.InvariantCulture);
        await SetPoints(scope.ConnectionString, user, 3, 50000);
        await SetPoints(scope.ConnectionString, user, 5, 60000);
        var top = await Post(protocol, session, prefix, "/event/top", new JsonObject
            { ["user_id"] = user, ["uuid"] = session.DeviceUuid, ["event_top_group_id"] = 303 });
        Assert.True(top.StatusCode == HttpStatusCode.OK, top.Envelope.ToJsonString());
        var summary = protocol.DecryptResponseBody(top, session.CryptoKey);
        Assert.Empty(summary["user_stages"]!.AsArray());
        Assert.Equal("31", summary["join_event_ids"]![0]!.GetValue<string>());
        var list = await Post(protocol, session, prefix, "/shop/list", new JsonObject { ["shop_categories"] = new JsonArray(5) });
        Assert.Equal(HttpStatusCode.OK, list.StatusCode);
        var listBody = protocol.DecryptResponseBody(list, session.CryptoKey);
        var listed = listBody["event_shop"]!["items"]!.AsArray();
        Assert.Contains(listed, item => item!["event_group_id"]!.GetValue<string>() == "3");
        Assert.Contains(listed, item => item!["event_group_id"]!.GetValue<string>() == "5");
        var offer = EventShopPolicy.GetConfig(oldShop.ConfigVersion).Offers.First(item =>
            item.PrerequisiteShopItemId is null && item.AvailableAfterDeploymentStart is null && item.UnavailableReason is null);
        var bought = await Buy(protocol, session, prefix, offer.ShopItemId, 1, "grace-pg-old");
        Assert.True(bought.StatusCode == HttpStatusCode.OK, bought.Envelope.ToJsonString());
        Assert.Equal(50000 - offer.PriceAmount, (await app.Services.GetRequiredService<IPlayerEventProgressReader>()
            .GetEventProgressAsync(user, 3, CancellationToken.None))!.EventPoint);
        Assert.Equal(60000, (await app.Services.GetRequiredService<IPlayerEventProgressReader>()
            .GetEventProgressAsync(user, 5, CancellationToken.None))!.EventPoint);
        var replay = await Buy(protocol, session, prefix, offer.ShopItemId, 1, "grace-pg-old");
        Assert.Equal(protocol.DecryptResponseBody(bought, session.CryptoKey).ToJsonString(),
            protocol.DecryptResponseBody(replay, session.CryptoKey).ToJsonString());
        var wrongIdentity = await Post(protocol, session, prefix, "/event/top", new JsonObject
            { ["user_id"] = user + 1, ["uuid"] = session.DeviceUuid, ["event_top_group_id"] = 303 });
        Assert.Equal("invalid_event_top_identity", wrongIdentity.Envelope["error"]!["code"]!.GetValue<string>());
        await using (var connection = new NpgsqlConnection(scope.ConnectionString))
        {
            await connection.OpenAsync();
            await using var expire = new NpgsqlCommand("UPDATE event_release_deployments SET ends_at=@end WHERE deployment_id=@id;", connection);
            expire.Parameters.AddWithValue("end", now.AddDays(-4));
            expire.Parameters.AddWithValue("id", oldDeployment.DeploymentId);
            await expire.ExecuteNonQueryAsync();
        }
        var expiredTop = await Post(protocol, session, prefix, "/event/top", new JsonObject
            { ["user_id"] = user, ["uuid"] = session.DeviceUuid, ["event_top_group_id"] = 303 });
        Assert.Equal("event_top_group_not_active", expiredTop.Envelope["error"]!["code"]!.GetValue<string>());
        var expiredBuy = await Buy(protocol, session, prefix, offer.ShopItemId, 1, "grace-expired-new");
        Assert.Equal("content_release_shop_unavailable", expiredBuy.Envelope["error"]!["code"]!.GetValue<string>());
        var expiredReplay = await Buy(protocol, session, prefix, offer.ShopItemId, 1, "grace-pg-old");
        Assert.Equal(protocol.DecryptResponseBody(bought, session.CryptoKey).ToJsonString(),
            protocol.DecryptResponseBody(expiredReplay, session.CryptoKey).ToJsonString());
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task FollowupDailyTiersAndTreasureUseRealTransactionsAndSurviveRebuild(string prefix)
    {
        await using var scope = await EventStageBattlePostgresIntegrationTests.PostgresEventStageBattleScope.CreateAsync();
        var group = LaunchEventStageCatalog.LoadFromContentRoot(Path.Combine(Root(), "src", "LostFlag.Server", "Content"),
            "launch-event-stage-closure-followup-v1.json").Groups.Single(g => g.EventGroupId == 63);
        WebApplicationFactory<Program> CreateApp() => App(scope, group).WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Events:RecoveredCatalogFileName", "recovered-followup-events-740.json");
            builder.UseSetting("Events:LaunchStageClosureFileName", "launch-event-stage-closure-followup-v1.json");
        });
        var now = DateTimeOffset.UtcNow;
        var config = EventShopPolicy.GetConfigForEventGroup(LaunchEventShopCatalog.GetFollowupConfigVersion(63), 63, now.AddDays(-1));
        var first = config.Offers.First(o => o.ResetsDaily && o.PrerequisiteShopItemId is null);
        var second = config.Offers.Single(o => o.ResetsDaily && o.PrerequisiteShopItemId == first.ShopItemId);
        var treasure = config.Offers.First(o => o.RewardAssortmentType == 10201);
        SessionCredentials session;
        long user;
        EventReleaseDeployment deployment;
        EventShopRevision shop;
        using (var app = CreateApp())
        {
            var events = app.Services.GetRequiredService<IEventReleaseStore>();
            var revision = await events.CreateProtocolVerifiedRevisionAsync(63, now.AddMinutes(-15), CancellationToken.None,
                publishedStageIds: group.Stages.Select(s => s.StageId).ToArray());
            deployment = await events.PublishAsync(revision.RevisionId, now.AddDays(-1), now.AddDays(6), now.AddMinutes(-10), CancellationToken.None);
            var shops = app.Services.GetRequiredService<IEventShopStore>();
            shop = await shops.CreateDraftAsync(63, config.ConfigVersion, now.AddMinutes(-9), CancellationToken.None);
            await shops.SetStateAsync(shop.RevisionId, EventShopRevisionState.Published, now.AddMinutes(-8), CancellationToken.None);
            await app.Services.GetRequiredService<IContentReleaseStore>().PublishContentReleaseAsync(
                "followup-shop-contract", revision.RevisionId.ToString("D"), now.AddMinutes(-6), CancellationToken.None,
                rewardRevision: RewardReleaseCatalog.LaunchRevision, missionRevision: LaunchEventMissionCatalog.ReleaseRevision,
                shopRevision: ShopReleaseRevisionBundle.Create(shop.RevisionId, NormalShopCatalog.ProductLedgerRevisionV2));
            using var client = app.CreateClient();
            var protocol = new ProtocolTestClient(client);
            session = await EstablishSessionAsync(protocol, prefix);
            user = long.Parse(session.UserId, CultureInfo.InvariantCulture);
            await SetPoints(scope.ConnectionString, user, 63, 100_000);
            var locked = await Buy(protocol, session, prefix, second.ShopItemId, 1, "tier-locked");
            Assert.Equal("event_shop_item_unavailable", locked.Envelope["error"]!["code"]!.GetValue<string>());
            var bought = await Buy(protocol, session, prefix, first.ShopItemId, first.AccountLimit, "daily-first");
            Assert.Equal(HttpStatusCode.OK, bought.StatusCode);
            var capped = await Buy(protocol, session, prefix, first.ShopItemId, 1, "daily-cap");
            Assert.Equal("event_shop_purchase_limit_reached", capped.Envelope["error"]!["code"]!.GetValue<string>());
            var treasureBought = await Buy(protocol, session, prefix, treasure.ShopItemId, 1, "treasure");
            Assert.Equal(HttpStatusCode.OK, treasureBought.StatusCode);
            var body = protocol.DecryptResponseBody(treasureBought, session.CryptoKey);
            Assert.NotEmpty(body["user_treasures"]!.AsArray());
        }
        using var rebuilt = CreateApp();
        var store = rebuilt.Services.GetRequiredService<IEventShopStore>();
        var nextDay = ShopBusinessCalendar.GetNextResetUtc(ShopBusinessCalendar.GetBusinessDate(now));
        var relocked = await store.PurchaseAsync(new(user, deployment.DeploymentId, shop.RevisionId, 63,
            second.ShopItemId, 1, "next-day-tier", nextDay), CancellationToken.None);
        Assert.Equal(EventShopPurchaseStatus.OfferUnavailable, relocked.Status);
        var command = new EventShopPurchaseCommand(user, deployment.DeploymentId, shop.RevisionId, 63,
            first.ShopItemId, first.AccountLimit, "next-day-first", nextDay);
        var refreshed = await store.PurchaseAsync(command, CancellationToken.None);
        Assert.Equal(EventShopPurchaseStatus.Completed, refreshed.Status);
        Assert.Equal(first.AccountLimit, EventShopPolicy.PurchasedCount(config, first, refreshed.PlayerState!,
            deployment.StartsAtUtc, nextDay, deployment.EndsAtUtc));
        var replay = await store.PurchaseAsync(command, CancellationToken.None);
        Assert.Equal(EventShopPurchaseStatus.Replayed, replay.Status);
        Assert.Equal(refreshed.Order, replay.Order);
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task EventPurchaseCompletesNativeCallbackAndRepairsLegacyReplayWithoutResettling(string prefix)
    {
        await using var scope = await EventStageBattlePostgresIntegrationTests.PostgresEventStageBattleScope.CreateAsync();
        var group = LaunchEventStageCatalog.LoadFromContentRoot(Path.Combine(Root(), "src", "LostFlag.Server", "Content"))
            .Groups.Single(g => g.EventGroupId == 3);
        var now = DateTimeOffset.UtcNow;
        SessionCredentials session;
        long user;
        JsonObject receipt;
        using (var app = App(scope, group))
        {
            var events = app.Services.GetRequiredService<IEventReleaseStore>();
            var revision = await events.CreateProtocolVerifiedRevisionAsync(3, now.AddMinutes(-15), CancellationToken.None,
                publishedStageIds: group.Stages.Select(s => s.StageId).ToArray());
            await events.PublishAsync(revision.RevisionId, now.AddDays(-1), now.AddDays(5), now.AddMinutes(-10), CancellationToken.None);
            var shops = app.Services.GetRequiredService<IEventShopStore>();
            var shop = await shops.CreateDraftAsync(3, EventShopPolicy.LaunchEvent3SharedV2, now.AddMinutes(-9), CancellationToken.None);
            await shops.SetStateAsync(shop.RevisionId, EventShopRevisionState.Published, now.AddMinutes(-8), CancellationToken.None);
            await app.Services.GetRequiredService<IContentReleaseStore>().PublishContentReleaseAsync(
                "native-shop-complete", revision.RevisionId.ToString("D"), now.AddMinutes(-6), CancellationToken.None,
                rewardRevision: RewardReleaseCatalog.LaunchRevision, missionRevision: LaunchEventMissionCatalog.ReleaseRevision,
                shopRevision: ShopReleaseRevisionBundle.Create(shop.RevisionId, NormalShopCatalog.ProductLedgerRevisionV2));
            using var client = app.CreateClient();
            var protocol = new ProtocolTestClient(client);
            session = await EstablishSessionAsync(protocol, prefix);
            user = long.Parse(session.UserId, CultureInfo.InvariantCulture);
            await SetPoints(scope.ConnectionString, user, 3, 78);
            var bought = await Buy(protocol, session, prefix, 9000332, 1, "native-complete");
            Assert.True(bought.StatusCode == HttpStatusCode.OK, bought.Envelope.ToJsonString());
            receipt = protocol.DecryptResponseBody(bought, session.CryptoKey);
            Assert.Equal("9000332", receipt["event_item"]!["id"]!.GetValue<string>());
            Assert.True(JsonNode.DeepEquals(receipt["event_item"], receipt["shop_item"]));
            Assert.Equal("2201", receipt["shop_item"]!["sale_any_type"]!.GetValue<string>());
            Assert.Equal("30000006", receipt["shop_item"]!["sale_any_id"]!.GetValue<string>());
            Assert.Equal("1", receipt["shop_item"]!["sale_any_num"]!.GetValue<string>());
            Assert.Null(receipt["daily_item"]);
        }

        // Only the disposable test database is changed to reproduce an older
        // successful receipt; production replay repairs the wire response only.
        await using var connection = new NpgsqlConnection(scope.ConnectionString);
        await connection.OpenAsync();
        await using (var legacy = new NpgsqlCommand("""
            UPDATE player_operations SET response_json = jsonb_set(response_json::jsonb,
                '{purchase_response,shop_item}', 'null'::jsonb)::text
            WHERE user_id=@user AND route='event_shop/buy_item' AND state='completed';
            """, connection))
        {
            legacy.Parameters.AddWithValue("user", user);
            Assert.Equal(1, await legacy.ExecuteNonQueryAsync());
        }
        using var rebuilt = App(scope, group);
        using var rebuiltClient = rebuilt.CreateClient();
        var replayProtocol = new ProtocolTestClient(rebuiltClient);
        var replay = await Buy(replayProtocol, session, prefix, 9000332, 1, "native-complete");
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        Assert.True(JsonNode.DeepEquals(receipt, replayProtocol.DecryptResponseBody(replay, session.CryptoKey)));
        Assert.Equal(58, (await rebuilt.Services.GetRequiredService<IPlayerEventProgressReader>()
            .GetEventProgressAsync(user, 3, CancellationToken.None))!.EventPoint);
        var assets = await rebuilt.Services.GetRequiredService<IPlayerAssetReader>().GetAssetsAsync(user, CancellationToken.None);
        Assert.Equal(1, assets.Items.Single(i => i.ItemId == 30000006).Amount);
        await using var unchanged = new NpgsqlCommand("""
            SELECT COUNT(*) FROM player_operations WHERE user_id=@user AND route='event_shop/buy_item'
                AND state='completed' AND response_json::jsonb #> '{purchase_response,shop_item}' = 'null'::jsonb;
            """, connection);
        unchanged.Parameters.AddWithValue("user", user);
        Assert.Equal(1L, (long)(await unchanged.ExecuteScalarAsync())!);
        await using var orders = new NpgsqlCommand("SELECT COUNT(*) FROM event_shop_orders WHERE user_id=@user;", connection);
        orders.Parameters.AddWithValue("user", user);
        Assert.Equal(1L, (long)(await orders.ExecuteScalarAsync())!);
    }

    [Theory]
    [InlineData("/api", -1, 10000)] [InlineData("/api0000", -1, 10000)]
    [InlineData("/api", 0, 50000)] [InlineData("/api0000", 0, 50000)]
    [InlineData("/api", 1, 50000)] [InlineData("/api0000", 1, 50000)]
    public async Task FuturePtMirrorBoundaryPersistsPriceGrantAndReplay(string prefix, int offset, long expectedPrice)
    {
        await using var scope = await EventStageBattlePostgresIntegrationTests.PostgresEventStageBattleScope.CreateAsync();
        const int groupId = 5;
        const int limit = 1;
        var starts = EventEconomyPolicy.PtShopPriceEffectiveFromUtc.AddSeconds(offset);
        var now = EventEconomyPolicy.PtShopPriceEffectiveFromUtc.AddHours(1);
        // A schema-local clock allows exercising a future production boundary in
        // a disposable database. pg_catalog remains explicit in the test search path.
        var connection = new NpgsqlConnectionStringBuilder(scope.ConnectionString);
        await using (var c = new NpgsqlConnection(scope.ConnectionString))
        {
            await c.OpenAsync();
            await using var clock = new NpgsqlCommand(
                "CREATE FUNCTION clock_timestamp() RETURNS timestamptz LANGUAGE sql AS " +
                $"'SELECT ''{now:O}''::timestamptz';", c);
            await clock.ExecuteNonQueryAsync();
        }
        connection.SearchPath += ",pg_catalog";
        await using (var c = new NpgsqlConnection(connection.ConnectionString))
        {
            await c.OpenAsync();
            await using var clock = new NpgsqlCommand("SELECT clock_timestamp();", c);
            Assert.Equal(now.UtcDateTime, (DateTime)(await clock.ExecuteScalarAsync())!);
        }
        var group = LaunchEventStageCatalog.LoadFromContentRoot(Path.Combine(Root(), "src", "LostFlag.Server", "Content"),
            "launch-event-stage-closure-followup-v1.json")
            .Groups.Single(g => g.EventGroupId == groupId);
        WebApplicationFactory<Program> CreateApp() => App(scope, group).WithWebHostBuilder(builder =>
        {
            builder.UseSetting("ConnectionStrings:LostFlag", connection.ConnectionString);
            if (groupId > 5)
            {
                builder.UseSetting("Events:RecoveredCatalogFileName", "recovered-followup-events-740.json");
                builder.UseSetting("Events:LaunchStageClosureFileName", "launch-event-stage-closure-followup-v1.json");
            }
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<TimeProvider>();
                services.AddSingleton<TimeProvider>(new EconomyClock(now));
            });
        });
        SessionCredentials session;
        string saved;
        long user;
        var configVersion = groupId > 5 ? LaunchEventShopCatalog.GetFollowupConfigVersion(groupId)
            : LaunchEventShopCatalog.GetSharedConfigVersion(groupId);
        var offer = EventShopPolicy.GetConfigForEventGroup(configVersion, groupId, starts).Offers
            .First(o => EventPtShopSupplements.IsSupplement(o.ShopItemId));
        Assert.Equal(expectedPrice, offer.PriceAmount);
        using (var app = CreateApp())
        {
            var events = app.Services.GetRequiredService<IEventReleaseStore>();
            var revision = await events.CreateProtocolVerifiedRevisionAsync(groupId, starts.AddMinutes(-5), CancellationToken.None,
                publishedStageIds: group.Stages.Select(s => s.StageId).ToArray());
            var deployment = await events.PublishAsync(revision.RevisionId, starts, starts.AddDays(7), starts, CancellationToken.None);
            var shops = app.Services.GetRequiredService<IEventShopStore>();
            var shop = await shops.CreateDraftAsync(groupId, configVersion, starts, CancellationToken.None);
            await shops.SetStateAsync(shop.RevisionId, EventShopRevisionState.Published, starts, CancellationToken.None);
            await app.Services.GetRequiredService<IContentReleaseStore>().PublishContentReleaseAsync(
                "economy-boundary", revision.RevisionId.ToString("D"), starts, CancellationToken.None,
                rewardRevision: RewardReleaseCatalog.LaunchRevision, missionRevision: LaunchEventMissionCatalog.ReleaseRevision,
                shopRevision: ShopReleaseRevisionBundle.Create(shop.RevisionId, NormalShopCatalog.ProductLedgerRevisionV2));
            using var client = app.CreateClient();
            var protocol = new ProtocolTestClient(client);
            session = await EstablishSessionAsync(protocol, prefix);
            user = long.Parse(session.UserId, CultureInfo.InvariantCulture);
            await SetPoints(scope.ConnectionString, user, groupId, 100000);
            var listing = await Post(protocol, session, prefix, "/shop/list", new JsonObject { ["shop_categories"] = new JsonArray(5) });
            Assert.Equal(HttpStatusCode.OK, listing.StatusCode);
            var listedItem = protocol.DecryptResponseBody(listing, session.CryptoKey)["event_shop"]!["items"]!
                .AsArray().Single(item => item!["id"]!.GetValue<string>() == offer.ShopItemId.ToString());
            Assert.Equal(limit.ToString(), listedItem!["limit_count"]!.GetValue<string>());
            Assert.Equal(offer.RewardAmount.ToString(), listedItem["sale_any_num"]!.GetValue<string>());
            Assert.Equal(offer.PriceAmount.ToString(), listedItem["use_item_price"]!.GetValue<string>());
            await Assert.ThrowsAsync<InvalidOperationException>(() => shops.PurchaseAsync(new EventShopPurchaseCommand(
                user, deployment.DeploymentId, shop.RevisionId, groupId, offer.ShopItemId, 1, "economy-rollback", now, starts,
                _ => throw new InvalidOperationException("Injected response failure")), CancellationToken.None));
            Assert.Equal(100000, (await app.Services.GetRequiredService<IPlayerEventProgressReader>()
                .GetEventProgressAsync(user, groupId, CancellationToken.None))!.EventPoint);
            await SetPoints(scope.ConnectionString, user, groupId, expectedPrice - 1);
            var shortBuy = await Buy(protocol, session, prefix, offer.ShopItemId, 1, "future-price-short");
            Assert.Equal("event_shop_insufficient_currency", shortBuy.Envelope["error"]!["code"]!.ToString());
            await SetPoints(scope.ConnectionString, user, groupId, 100000);
            var bought = await Buy(protocol, session, prefix, offer.ShopItemId, limit, "economy-buy");
            Assert.True(bought.StatusCode == HttpStatusCode.OK, bought.Envelope.ToJsonString());
            var body = protocol.DecryptResponseBody(bought, session.CryptoKey);
            Assert.Equal(limit.ToString(), body["event_item"]!["limit_count"]!.GetValue<string>());
            saved = body.ToJsonString();
            Assert.Equal(100000 - offer.PriceAmount * limit, (await app.Services.GetRequiredService<IPlayerEventProgressReader>()
                .GetEventProgressAsync(user, groupId, CancellationToken.None))!.EventPoint);
            var over = await Buy(protocol, session, prefix, offer.ShopItemId, 1, "economy-over");
            Assert.Equal("event_shop_purchase_limit_reached", over.Envelope["error"]!["code"]!.GetValue<string>());
        }
        using var rebuilt = CreateApp();
        using var rebuiltClient = rebuilt.CreateClient();
        var replayProtocol = new ProtocolTestClient(rebuiltClient);
        var replay = await Buy(replayProtocol, session, prefix, offer.ShopItemId, limit, "economy-buy");
        Assert.Equal(saved, replayProtocol.DecryptResponseBody(replay, session.CryptoKey).ToJsonString());
        Assert.Equal(100000 - offer.PriceAmount * limit, (await rebuilt.Services.GetRequiredService<IPlayerEventProgressReader>()
            .GetEventProgressAsync(user, groupId, CancellationToken.None))!.EventPoint);
        await using var verifyConnection = new NpgsqlConnection(scope.ConnectionString);
        await verifyConnection.OpenAsync();
        await using var verify = new NpgsqlCommand("SELECT COUNT(*) FROM player_equipments WHERE user_id=@user AND equipment_id=@equipment;", verifyConnection);
        verify.Parameters.AddWithValue("user", user);
        verify.Parameters.AddWithValue("equipment", checked((int)offer.RewardAssetId));
        Assert.Equal(1L, (long)(await verify.ExecuteScalarAsync())!);
    }

    [Theory]
    [InlineData("/api", -1, 1, 5)]
    [InlineData("/api0000", -1, 1, 5)]
    [InlineData("/api", 0, 10, 5)]
    [InlineData("/api0000", 0, 10, 5)]
    [InlineData("/api", 0, 2000, 3)]
    [InlineData("/api0000", 0, 2000, 3)]
    [InlineData("/api", 0, 10, 5, 4001603)]
    [InlineData("/api0000", 0, 10, 5, 4001603)]
    [InlineData("/api", 0, 300, 3, 4000101)]
    [InlineData("/api0000", 0, 300, 3, 4000101)]
    [InlineData("/api", 0, 300, 5, 4000201)]
    [InlineData("/api0000", 0, 300, 5, 4000201)]
    [InlineData("/api", -1, 10, 5, 4000101)]
    [InlineData("/api0000", -1, 10, 5, 4000101)]
    [InlineData("/api", 0, 10, 7, 4001603)]
    [InlineData("/api0000", 0, 10, 7, 4001603)]
    [InlineData("/api", 0, 10, 17, 4001603)]
    [InlineData("/api0000", 0, 10, 17, 4001603)]
    [InlineData("/api", 0, 300, 17, 4000101)]
    [InlineData("/api0000", 0, 300, 17, 4000101)]
    [InlineData("/api", 0, 1000, 7, 4000101)]
    [InlineData("/api0000", 0, 1000, 7, 4000101)]
    public async Task EconomyBoundaryPersistsLimitPriceGrantAndReplay(string prefix, int offset, int limit, int groupId, long assetId = 0)
    {
        await using var scope = await EventStageBattlePostgresIntegrationTests.PostgresEventStageBattleScope.CreateAsync();
        var starts = EventEconomyPolicy.EffectiveFromUtc.AddSeconds(offset);
        var now = EventEconomyPolicy.EffectiveFromUtc.AddHours(1);
        // A schema-local clock allows exercising a future production boundary in
        // a disposable database. pg_catalog remains explicit in the test search path.
        var connection = new NpgsqlConnectionStringBuilder(scope.ConnectionString);
        await using (var c = new NpgsqlConnection(scope.ConnectionString))
        {
            await c.OpenAsync();
            await using var clock = new NpgsqlCommand(
                "CREATE FUNCTION clock_timestamp() RETURNS timestamptz LANGUAGE sql AS " +
                $"'SELECT ''{now:O}''::timestamptz';", c);
            await clock.ExecuteNonQueryAsync();
        }
        connection.SearchPath += ",pg_catalog";
        await using (var c = new NpgsqlConnection(connection.ConnectionString))
        {
            await c.OpenAsync();
            await using var clock = new NpgsqlCommand("SELECT clock_timestamp();", c);
            Assert.Equal(now.UtcDateTime, (DateTime)(await clock.ExecuteScalarAsync())!);
        }
        var group = LaunchEventStageCatalog.LoadFromContentRoot(Path.Combine(Root(), "src", "LostFlag.Server", "Content"),
            "launch-event-stage-closure-followup-v1.json")
            .Groups.Single(g => g.EventGroupId == groupId);
        WebApplicationFactory<Program> CreateApp() => App(scope, group).WithWebHostBuilder(builder =>
        {
            builder.UseSetting("ConnectionStrings:LostFlag", connection.ConnectionString);
            if (groupId > 5)
            {
                builder.UseSetting("Events:RecoveredCatalogFileName", "recovered-followup-events-740.json");
                builder.UseSetting("Events:LaunchStageClosureFileName", "launch-event-stage-closure-followup-v1.json");
            }
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<TimeProvider>();
                services.AddSingleton<TimeProvider>(new EconomyClock(now));
            });
        });
        SessionCredentials session;
        string saved;
        long user;
        var configVersion = groupId > 5 ? LaunchEventShopCatalog.GetFollowupConfigVersion(groupId)
            : LaunchEventShopCatalog.GetSharedConfigVersion(groupId);
        var offer = EventShopPolicy.GetConfig(configVersion).Offers.First(o => assetId != 0
            ? o.RewardAssortmentType == 2201 && o.RewardAssetId == assetId
            : groupId == 3
            ? o.ShopItemId == 9000332
            : o.RewardAssortmentType == 2201 && o.AccountLimit == 1 && o.PriceAmount == 3000);
        using (var app = CreateApp())
        {
            var events = app.Services.GetRequiredService<IEventReleaseStore>();
            var revision = await events.CreateProtocolVerifiedRevisionAsync(groupId, starts.AddMinutes(-5), CancellationToken.None,
                publishedStageIds: group.Stages.Select(s => s.StageId).ToArray());
            var deployment = await events.PublishAsync(revision.RevisionId, starts, starts.AddDays(7), starts, CancellationToken.None);
            var shops = app.Services.GetRequiredService<IEventShopStore>();
            var shop = await shops.CreateDraftAsync(groupId, configVersion, starts, CancellationToken.None);
            await shops.SetStateAsync(shop.RevisionId, EventShopRevisionState.Published, starts, CancellationToken.None);
            await app.Services.GetRequiredService<IContentReleaseStore>().PublishContentReleaseAsync(
                "economy-boundary", revision.RevisionId.ToString("D"), starts, CancellationToken.None,
                rewardRevision: RewardReleaseCatalog.LaunchRevision, missionRevision: LaunchEventMissionCatalog.ReleaseRevision,
                shopRevision: ShopReleaseRevisionBundle.Create(shop.RevisionId, NormalShopCatalog.ProductLedgerRevisionV2));
            using var client = app.CreateClient();
            var protocol = new ProtocolTestClient(client);
            session = await EstablishSessionAsync(protocol, prefix);
            user = long.Parse(session.UserId, CultureInfo.InvariantCulture);
            await SetPoints(scope.ConnectionString, user, groupId, 100000);
            var listing = await Post(protocol, session, prefix, "/shop/list", new JsonObject { ["shop_categories"] = new JsonArray(5) });
            Assert.Equal(HttpStatusCode.OK, listing.StatusCode);
            var listedItem = protocol.DecryptResponseBody(listing, session.CryptoKey)["event_shop"]!["items"]!
                .AsArray().Single(item => item!["id"]!.GetValue<string>() == offer.ShopItemId.ToString());
            Assert.Equal(limit.ToString(), listedItem!["limit_count"]!.GetValue<string>());
            Assert.Equal(offer.RewardAmount.ToString(), listedItem["sale_any_num"]!.GetValue<string>());
            Assert.Equal(offer.PriceAmount.ToString(), listedItem["use_item_price"]!.GetValue<string>());
            await Assert.ThrowsAsync<InvalidOperationException>(() => shops.PurchaseAsync(new EventShopPurchaseCommand(
                user, deployment.DeploymentId, shop.RevisionId, groupId, offer.ShopItemId, 1, "economy-rollback", now, starts,
                _ => throw new InvalidOperationException("Injected response failure")), CancellationToken.None));
            Assert.Equal(100000, (await app.Services.GetRequiredService<IPlayerEventProgressReader>()
                .GetEventProgressAsync(user, groupId, CancellationToken.None))!.EventPoint);
            var bought = await Buy(protocol, session, prefix, offer.ShopItemId, limit, "economy-buy");
            Assert.True(bought.StatusCode == HttpStatusCode.OK, bought.Envelope.ToJsonString());
            var body = protocol.DecryptResponseBody(bought, session.CryptoKey);
            Assert.Equal(limit.ToString(), body["event_item"]!["limit_count"]!.GetValue<string>());
            saved = body.ToJsonString();
            Assert.Equal(100000 - offer.PriceAmount * limit, (await app.Services.GetRequiredService<IPlayerEventProgressReader>()
                .GetEventProgressAsync(user, groupId, CancellationToken.None))!.EventPoint);
            var over = await Buy(protocol, session, prefix, offer.ShopItemId, 1, "economy-over");
            Assert.Equal("event_shop_purchase_limit_reached", over.Envelope["error"]!["code"]!.GetValue<string>());
        }
        using var rebuilt = CreateApp();
        using var rebuiltClient = rebuilt.CreateClient();
        var replayProtocol = new ProtocolTestClient(rebuiltClient);
        var replay = await Buy(replayProtocol, session, prefix, offer.ShopItemId, limit, "economy-buy");
        Assert.Equal(saved, replayProtocol.DecryptResponseBody(replay, session.CryptoKey).ToJsonString());
        Assert.Equal(100000 - offer.PriceAmount * limit, (await rebuilt.Services.GetRequiredService<IPlayerEventProgressReader>()
            .GetEventProgressAsync(user, groupId, CancellationToken.None))!.EventPoint);
        var assets = await rebuilt.Services.GetRequiredService<IPlayerAssetReader>().GetAssetsAsync(user, CancellationToken.None);
        Assert.Equal(offer.RewardAmount * limit, assets.Items.Single(i => i.ItemId == offer.RewardAssetId).Amount);
    }

    private sealed class EconomyClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    public static IEnumerable<object[]> Cases => new[] { "/api", "/api0000" }
        .SelectMany(prefix => new[] { 1, 2, 3, 4, 5 }.SelectMany(group => new[]
        {
            $"launch-event-{group}-wiki-v1",
            LaunchEventShopCatalog.GetSharedConfigVersion(group)
        }.Select(configVersion => new object[] { prefix, group, configVersion })));

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task PublishedShopBuysRealEquipmentAndItemsAndKeepsOrdersLimitsAcrossRebuild(
        string prefix, int groupId, string configVersion)
    {
        await using var scope = await EventStageBattlePostgresIntegrationTests.PostgresEventStageBattleScope.CreateAsync();
        var config = EventShopPolicy.GetConfig(configVersion);
        var equipment = config.Offers.First(o => EventShopPolicy.IsNativeEquipmentInstance(o.RewardAssortmentType, o.RewardAssetId));
        var closure = LaunchEventStageCatalog.LoadFromContentRoot(Path.Combine(Root(), "src", "LostFlag.Server", "Content"));
        var group = closure.Groups.Single(g => g.EventGroupId == groupId);
        var now = DateTimeOffset.UtcNow;
        SessionCredentials session;
        long userId;
        int equipmentAuthId;
        string purchaseJson;
        using (var factory = App(scope, group))
        {
            var releases = factory.Services.GetRequiredService<IContentReleaseStore>();
            var events = factory.Services.GetRequiredService<IEventReleaseStore>();
            var revision = await events.CreateProtocolVerifiedRevisionAsync(groupId, now.AddMinutes(-15), CancellationToken.None,
                publishedStageIds: group.Stages.Select(s => s.StageId).ToArray());
            await events.PublishAsync(revision.RevisionId, now.AddDays(-25), now.AddDays(5), now.AddMinutes(-10), CancellationToken.None);
            var shops = factory.Services.GetRequiredService<IEventShopStore>();
            var shop = await shops.CreateDraftAsync(groupId, config.ConfigVersion, now.AddMinutes(-9), CancellationToken.None);
            await shops.SetStateAsync(shop.RevisionId, EventShopRevisionState.Published, now.AddMinutes(-8), CancellationToken.None);
            await releases.PublishContentReleaseAsync($"launch-shop-{groupId}", revision.RevisionId.ToString("D"),
                now.AddMinutes(-6), CancellationToken.None, rewardRevision: RewardReleaseCatalog.LaunchRevision, missionRevision: LaunchEventMissionCatalog.ReleaseRevision,
                shopRevision: ShopReleaseRevisionBundle.Create(shop.RevisionId, NormalShopCatalog.ProductLedgerRevisionV2));
            using var client = factory.CreateClient();
            var protocol = new ProtocolTestClient(client);
            session = await EstablishSessionAsync(protocol, prefix);
            userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);
            var listed = await Post(protocol, session, prefix, "/shop/list", new JsonObject { ["shop_categories"] = new JsonArray(5) });
            Assert.True(listed.StatusCode == HttpStatusCode.OK, listed.Envelope.ToJsonString());
            var listBody = protocol.DecryptResponseBody(listed, session.CryptoKey);
            Assert.Contains(config.Offers[0].ShopItemId.ToString(), listBody.ToJsonString());
            var item = config.Offers.Single(o => o.RewardAssortmentType == 2201 && o.RewardAssetId == 30000006);
            var insufficient = await Buy(protocol, session, prefix, item.ShopItemId, 1, "insufficient");
            Assert.Equal("event_shop_insufficient_currency", insufficient.Envelope["error"]!["code"]!.GetValue<string>());
            await SetPoints(scope.ConnectionString, userId, groupId, 50000);
            var deployment = (await events.GetCurrentAsync(now, CancellationToken.None))!;
            await Assert.ThrowsAsync<InvalidOperationException>(() => shops.PurchaseAsync(
                new EventShopPurchaseCommand(userId, deployment.DeploymentId, shop.RevisionId,
                    groupId, item.ShopItemId, 1, "response-failure", now, deployment.StartsAtUtc,
                    _ => throw new InvalidOperationException("Injected response failure.")), CancellationToken.None));
            Assert.Equal(50000, (await factory.Services.GetRequiredService<IPlayerEventProgressReader>()
                .GetEventProgressAsync(userId, groupId, CancellationToken.None))!.EventPoint);
            await using (var rollbackConnection = new NpgsqlConnection(scope.ConnectionString))
            {
                await rollbackConnection.OpenAsync();
                await using var rollbackCommand = new NpgsqlCommand(
                    "SELECT COUNT(*) FROM event_shop_orders WHERE user_id=@user;", rollbackConnection);
                rollbackCommand.Parameters.AddWithValue("user", userId);
                Assert.Equal(0L, (long)(await rollbackCommand.ExecuteScalarAsync())!);
            }
            Assert.True(EventShopPolicy.IsNativeEquipmentInstance(equipment.RewardAssortmentType, equipment.RewardAssetId));
            var bought = await Buy(protocol, session, prefix, equipment.ShopItemId, 1, "equipment");
            Assert.True(bought.StatusCode == HttpStatusCode.OK, bought.Envelope.ToJsonString());
            purchaseJson = protocol.DecryptResponseBody(bought, session.CryptoKey).ToJsonString();
            var replay = await Buy(protocol, session, prefix, equipment.ShopItemId, 1, "equipment");
            Assert.Equal(purchaseJson, protocol.DecryptResponseBody(replay, session.CryptoKey).ToJsonString());
            var received = (await factory.Services.GetRequiredService<IPlayerEquipmentReader>().GetEquipmentsAsync(userId, CancellationToken.None))
                .Single(e => e.EquipmentId == equipment.RewardAssetId);
            equipmentAuthId = received.AuthId;
            var purchaseBody = JsonNode.Parse(purchaseJson)!.AsObject();
            Assert.Contains(purchaseBody["user_equipments"]!.AsArray(), node =>
                node!["auth_id"]!.GetValue<string>() == equipmentAuthId.ToString(CultureInfo.InvariantCulture));
            var growthOffer = config.Offers.First(o => o.RewardAssortmentType == 2501 && o.RewardAssetId == 12001 && o.UnavailableReason is null);
            var beforeGrowth = await factory.Services.GetRequiredService<IPlayerAssetReader>().GetAssetsAsync(userId, CancellationToken.None);
            var growthPurchase = await Buy(protocol, session, prefix, growthOffer.ShopItemId, 1, "growth");
            Assert.True(growthPurchase.StatusCode == HttpStatusCode.OK, growthPurchase.Envelope.ToJsonString());
            var growthBody = protocol.DecryptResponseBody(growthPurchase, session.CryptoKey);
            var growthRow = growthBody["user_growth_equipments"]!.AsArray().Single(node => node!["equipment_id"]!.GetValue<string>() == "12001")!;
            Assert.Equal((beforeGrowth.GrowthEquipments.Where(g => g.EquipmentId == 12001).Sum(g => g.Amount) + growthOffer.RewardAmount).ToString(CultureInfo.InvariantCulture),
                growthRow["num"]!.GetValue<string>());
            var enhance = await Post(protocol, session, prefix, "/equipment/enhance", new JsonObject
            {
                ["user_id"] = checked((int)userId),
                ["uuid"] = session.DeviceUuid,
                ["base_auth_id"] = equipmentAuthId,
                ["material_auth_ids"] = new JsonArray(),
                ["growth_equipment_info"] = new JsonArray(new JsonObject { ["equipment_id"] = 12001, ["num"] = 1 })
            }, "shop-growth-enhance");
            Assert.True(enhance.StatusCode == HttpStatusCode.OK, enhance.Envelope.ToJsonString());
            Assert.Equal(40, (await factory.Services.GetRequiredService<IPlayerEquipmentReader>().GetEquipmentsAsync(userId, CancellationToken.None))
                .Single(e => e.AuthId == equipmentAuthId).Exp);
            var growthReplay = await Buy(protocol, session, prefix, growthOffer.ShopItemId, 1, "growth");
            Assert.Equal(growthBody.ToJsonString(), protocol.DecryptResponseBody(growthReplay, session.CryptoKey).ToJsonString());
            Assert.Equal(0, (await factory.Services.GetRequiredService<IPlayerAssetReader>().GetAssetsAsync(userId, CancellationToken.None))
                .GrowthEquipments.Where(e => e.EquipmentId == equipment.RewardAssetId).Sum(e => e.Amount));
            var limit = await Buy(protocol, session, prefix, equipment.ShopItemId, 1, "equipment-again");
            Assert.Equal("event_shop_purchase_limit_reached", limit.Envelope["error"]!["code"]!.GetValue<string>());
            var beforeItems = await factory.Services.GetRequiredService<IPlayerAssetReader>().GetAssetsAsync(userId, CancellationToken.None);
            var firstItem = await Buy(protocol, session, prefix, item.ShopItemId, 2, "items-one");
            var secondItem = await Buy(protocol, session, prefix, item.ShopItemId, 2, "items-two");
            Assert.Equal(HttpStatusCode.OK, firstItem.StatusCode);
            Assert.Equal(HttpStatusCode.OK, secondItem.StatusCode);
            var afterItems = await factory.Services.GetRequiredService<IPlayerAssetReader>().GetAssetsAsync(userId, CancellationToken.None);
            var itemBody = protocol.DecryptResponseBody(secondItem, session.CryptoKey);
            Assert.Equal(afterItems.Items.Single(i => i.ItemId == item.RewardAssetId).Amount.ToString(CultureInfo.InvariantCulture),
                itemBody["user_items"]!.AsArray().Single(n => n!["item_id"]!.GetValue<string>() == item.RewardAssetId.ToString(CultureInfo.InvariantCulture))!["item_num"]!.GetValue<string>());
            Assert.Equal(beforeItems.Items.Where(i => i.ItemId == 30000006).Sum(i => i.Amount) + 4, afterItems.Items.Where(i => i.ItemId == 30000006).Sum(i => i.Amount));
            var progress = await factory.Services.GetRequiredService<IPlayerEventProgressReader>().GetEventProgressAsync(userId, groupId, CancellationToken.None);
            Assert.Equal(50000 - equipment.PriceAmount - growthOffer.PriceAmount - 4 * item.PriceAmount, progress!.EventPoint);
            Assert.Equal(50000, progress.TotalEventPoint);
            var retryFailure = await Buy(protocol, session, prefix, item.ShopItemId, 1, "insufficient");
            Assert.Equal("event_shop_insufficient_currency", retryFailure.Envelope["error"]!["code"]!.GetValue<string>());
            var tier = config.Offers.FirstOrDefault(o => o.PrerequisiteShopItemId is not null && o.UnavailableReason is null &&
                config.Offers.Single(p => p.ShopItemId == o.PrerequisiteShopItemId).PrerequisiteShopItemId is null &&
                config.Offers.Single(p => p.ShopItemId == o.PrerequisiteShopItemId).UnavailableReason is null);
            Assert.NotNull(tier);
            var locked = await Buy(protocol, session, prefix, tier.ShopItemId, 1, "locked-tier");
            Assert.Equal("event_shop_item_unavailable", locked.Envelope["error"]!["code"]!.GetValue<string>());
            var prerequisite = config.Offers.Single(o => o.ShopItemId == tier.PrerequisiteShopItemId);
            Assert.Equal(HttpStatusCode.OK, (await Buy(protocol, session, prefix, prerequisite.ShopItemId, prerequisite.AccountLimit, "unlock-tier")).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await Buy(protocol, session, prefix, tier.ShopItemId, 1, "next-tier")).StatusCode);
        }
        using var rebuilt = App(scope, group);
        using var rebuiltClient = rebuilt.CreateClient();
        var rebuiltProtocol = new ProtocolTestClient(rebuiltClient);
        var replayAfterRebuild = await Buy(rebuiltProtocol, session, prefix, equipment.ShopItemId, 1, "equipment");
        Assert.Equal(purchaseJson, rebuiltProtocol.DecryptResponseBody(replayAfterRebuild, session.CryptoKey).ToJsonString());
        Assert.Single((await rebuilt.Services.GetRequiredService<IPlayerEquipmentReader>().GetEquipmentsAsync(userId, CancellationToken.None)),
            e => e.AuthId == equipmentAuthId);
        var fresh = await ReauthenticateAsync(rebuiltProtocol, prefix, session.DeviceUuid);
        var preload = await Post(rebuiltProtocol, fresh, prefix, "/user/home", new JsonObject());
        Assert.Equal(HttpStatusCode.OK, preload.StatusCode);
        Assert.Contains(equipmentAuthId.ToString(CultureInfo.InvariantCulture),
            rebuiltProtocol.DecryptResponseBody(preload, fresh.CryptoKey)["user_equipments"]!.ToJsonString());
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task Event5SharedV2PreservesV1ReplayAndStableLimitsWhileUsingNormalizedSoulTiers(string prefix)
    {
        await using var scope = await EventStageBattlePostgresIntegrationTests.PostgresEventStageBattleScope.CreateAsync();
        var v1 = EventShopPolicy.GetConfig(EventShopPolicy.LaunchEvent5WikiV1);
        var v2 = EventShopPolicy.GetConfig(EventShopPolicy.LaunchEvent5SharedV2);
        var closure = LaunchEventStageCatalog.LoadFromContentRoot(Path.Combine(Root(), "src", "LostFlag.Server", "Content"));
        var group = closure.Groups.Single(candidate => candidate.EventGroupId == 5);
        var now = DateTimeOffset.UtcNow;
        SessionCredentials session;
        long userId;
        string historicPurchaseJson;
        var stableOffer = v1.Offers[0];
        var firstSoulTier = v2.Offers.Single(offer => offer.SortNo == 2);
        var nextSoulTier = v2.Offers.Single(offer => offer.PrerequisiteShopItemId == firstSoulTier.ShopItemId);
        Assert.Equal(100, firstSoulTier.PriceAmount);
        Assert.Equal(10, firstSoulTier.RewardAmount);
        Assert.Equal(5, firstSoulTier.AccountLimit);

        using (var factory = App(scope, group))
        {
            var releases = factory.Services.GetRequiredService<IContentReleaseStore>();
            var events = factory.Services.GetRequiredService<IEventReleaseStore>();
            var eventRevision = await events.CreateProtocolVerifiedRevisionAsync(5, now.AddMinutes(-15), CancellationToken.None,
                publishedStageIds: group.Stages.Select(stage => stage.StageId).ToArray());
            await events.PublishAsync(eventRevision.RevisionId, now.AddDays(-25), now.AddDays(5), now.AddMinutes(-10), CancellationToken.None);
            var shops = factory.Services.GetRequiredService<IEventShopStore>();
            var v1Revision = await shops.CreateDraftAsync(5, v1.ConfigVersion, now.AddMinutes(-9), CancellationToken.None);
            await shops.SetStateAsync(v1Revision.RevisionId, EventShopRevisionState.Published, now.AddMinutes(-8), CancellationToken.None);
            await releases.PublishContentReleaseAsync("launch-shop-5-v1", eventRevision.RevisionId.ToString("D"),
                now.AddMinutes(-6), CancellationToken.None, rewardRevision: RewardReleaseCatalog.LaunchRevision,
                missionRevision: LaunchEventMissionCatalog.ReleaseRevision,
                shopRevision: ShopReleaseRevisionBundle.Create(v1Revision.RevisionId, NormalShopCatalog.ProductLedgerRevisionV2));

            using var client = factory.CreateClient();
            var protocol = new ProtocolTestClient(client);
            session = await EstablishSessionAsync(protocol, prefix);
            userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);
            await SetPoints(scope.ConnectionString, userId, 5, 50_000);
            var historicPurchase = await Buy(protocol, session, prefix, stableOffer.ShopItemId, 1, "historic-v1");
            Assert.Equal(HttpStatusCode.OK, historicPurchase.StatusCode);
            historicPurchaseJson = protocol.DecryptResponseBody(historicPurchase, session.CryptoKey).ToJsonString();

            var v2Revision = await shops.CreateDraftAsync(5, v2.ConfigVersion, now.AddMinutes(-5), CancellationToken.None);
            var checkpoint = await shops.PublishWithCheckpointAsync(v2Revision.RevisionId, now.AddMinutes(-4), CancellationToken.None);
            Assert.NotNull(checkpoint);
            Assert.NotNull(checkpoint!.DisplacedAfterPublication);
            Assert.Equal(EventShopRevisionState.Retired, checkpoint.DisplacedAfterPublication!.State);
            await releases.PublishContentReleaseAsync("launch-shop-5-shared-v2", eventRevision.RevisionId.ToString("D"),
                now.AddMinutes(-3), CancellationToken.None, rewardRevision: RewardReleaseCatalog.LaunchRevision,
                missionRevision: LaunchEventMissionCatalog.ReleaseRevision,
                shopRevision: ShopReleaseRevisionBundle.Create(v2Revision.RevisionId, NormalShopCatalog.ProductLedgerRevisionV2));

            var historicReplay = await Buy(protocol, session, prefix, stableOffer.ShopItemId, 1, "historic-v1");
            Assert.Equal(HttpStatusCode.OK, historicReplay.StatusCode);
            Assert.Equal(historicPurchaseJson, protocol.DecryptResponseBody(historicReplay, session.CryptoKey).ToJsonString());
            var changedQuantity = await Buy(protocol, session, prefix, stableOffer.ShopItemId, 2, "historic-v1");
            Assert.Equal("event_shop_request_conflict", changedQuantity.Envelope["error"]!["code"]!.GetValue<string>());
            var changedItem = await Buy(protocol, session, prefix, firstSoulTier.ShopItemId, 1, "historic-v1");
            Assert.Equal("event_shop_request_conflict", changedItem.Envelope["error"]!["code"]!.GetValue<string>());
            var changedDeployment = await shops.PurchaseAsync(new EventShopPurchaseCommand(
                userId, Guid.NewGuid(), v2Revision.RevisionId, 5, stableOffer.ShopItemId, 1, "historic-v1", now),
                CancellationToken.None);
            Assert.Equal(EventShopPurchaseStatus.Conflict, changedDeployment.Status);
            var retainedLimit = await Buy(protocol, session, prefix, stableOffer.ShopItemId, 1, "stable-limit-v2");
            Assert.Equal("event_shop_purchase_limit_reached", retainedLimit.Envelope["error"]!["code"]!.GetValue<string>());
            var nextTierBeforeUnlock = await Buy(protocol, session, prefix, nextSoulTier.ShopItemId, 1, "v2-next-locked");
            Assert.Equal("event_shop_item_unavailable", nextTierBeforeUnlock.Envelope["error"]!["code"]!.GetValue<string>());
            Assert.Equal(HttpStatusCode.OK, (await Buy(protocol, session, prefix, firstSoulTier.ShopItemId,
                firstSoulTier.AccountLimit, "v2-first-soul")).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await Buy(protocol, session, prefix, nextSoulTier.ShopItemId, 1,
                "v2-next-soul")).StatusCode);
        }

        using var rebuilt = App(scope, group);
        using var rebuiltClient = rebuilt.CreateClient();
        var rebuiltProtocol = new ProtocolTestClient(rebuiltClient);
        var replayAfterRebuild = await Buy(rebuiltProtocol, session, prefix, stableOffer.ShopItemId, 1, "historic-v1");
        Assert.Equal(historicPurchaseJson, rebuiltProtocol.DecryptResponseBody(replayAfterRebuild, session.CryptoKey).ToJsonString());
        var firstTierLimit = await Buy(rebuiltProtocol, session, prefix, firstSoulTier.ShopItemId, 1, "v2-first-soul-after-rebuild");
        Assert.Equal("event_shop_purchase_limit_reached", firstTierLimit.Envelope["error"]!["code"]!.GetValue<string>());
        var progress = await rebuilt.Services.GetRequiredService<IPlayerEventProgressReader>()
            .GetEventProgressAsync(userId, 5, CancellationToken.None);
        Assert.Equal(44_000, progress!.EventPoint);
    }

    private static WebApplicationFactory<Program> App(EventStageBattlePostgresIntegrationTests.PostgresEventStageBattleScope scope,
        LaunchEventStageGroup group) =>
        scope.CreateLaunchFactory(group.EventGroupId, group.EventTopGroupId, group.Stages.Select(s => s.StageId).ToArray())
        .WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Events:EnableStaticDefinitionFallback", "false");
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<TimeProvider>(); services.AddSingleton(TimeProvider.System);
            });
        });
    private static Task<ProtocolHttpResponse> Post(ProtocolTestClient p, SessionCredentials s, string prefix, string route, JsonObject body, string? operation = null) =>
        p.PostEncryptedAsync(prefix + route, s.CryptoKey, body, s.UserId, s.AccessToken, s.SessionId, operationId: operation);
    private static Task<ProtocolHttpResponse> Buy(ProtocolTestClient p, SessionCredentials s, string prefix, int id, int count, string operation) =>
        Post(p, s, prefix, "/shop/buy_item", new JsonObject { ["shop_category"] = 5, ["shop_item_id"] = id, ["purchase_num"] = count, ["request_id"] = operation });
    private static async Task SetPoints(string connectionString, long user, int group, long points)
    {
        await using var c = new NpgsqlConnection(connectionString); await c.OpenAsync();
        await using var cmd = new NpgsqlCommand("INSERT INTO player_event_progress(user_id,event_group_id,event_point,total_event_point,updated_at) VALUES(@user,@group,@points,@points,@now) ON CONFLICT(user_id,event_group_id) DO UPDATE SET event_point=@points,total_event_point=@points;", c);
        cmd.Parameters.AddWithValue("user", user); cmd.Parameters.AddWithValue("group", group); cmd.Parameters.AddWithValue("points", points); cmd.Parameters.AddWithValue("now", DateTimeOffset.UtcNow);
        await cmd.ExecuteNonQueryAsync();
    }
    private static string Root()
    {
        var configured = Environment.GetEnvironmentVariable("LOSTFLAG_TEST_REPOSITORY_PATH");
        if (!string.IsNullOrEmpty(configured) && File.Exists(Path.Combine(configured, "LostFlag.sln"))) return configured;
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d is not null; d = d.Parent)
            if (File.Exists(Path.Combine(d.FullName, "LostFlag.sln"))) return d.FullName;
        throw new DirectoryNotFoundException();
    }
}
