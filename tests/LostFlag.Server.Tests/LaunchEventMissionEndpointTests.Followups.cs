using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using Xunit;
using static LostFlag.Server.Tests.PostgresNormalShopEndpointIntegrationTests;

namespace LostFlag.Server.Tests;

public sealed partial class LaunchEventMissionEndpointTests
{
    public static IEnumerable<object[]> FollowupShopAndMissionGroupCases =>
        LaunchEventStageCatalog.LoadFromContentRoot(Path.Combine(ServerContentRoot, "Content"),
            "launch-event-stage-closure-followup-v1.json").Groups
            .Where(group => group.EventGroupId >= 7)
            .Select(group => new object[] { group.EventGroupId });

    [Theory]
    [MemberData(nameof(FollowupShopAndMissionGroupCases))]
    public async Task EveryFollowupShopListsAndBuysRepresentativeRewardsAndClaimsRealMissionAcrossRebuild(
        int eventGroupId)
    {
        var closure = LaunchEventStageCatalog.LoadFromContentRoot(Path.Combine(ServerContentRoot, "Content"),
            "launch-event-stage-closure-followup-v1.json");
        var followupGroups = closure.Groups.Where(group => group.EventGroupId >= 7).ToArray();
        Assert.Equal(48, followupGroups.Length);
        Assert.Equal(2048, followupGroups.Sum(group =>
            EventShopPolicy.GetConfig(LaunchEventShopCatalog.GetFollowupConfigVersion(group.EventGroupId)).Offers.Count));
        Assert.Equal(92, followupGroups.Sum(group =>
            EventShopPolicy.GetConfig(LaunchEventShopCatalog.GetFollowupConfigVersion(group.EventGroupId)).Offers
                .Count(offer => offer.RewardAssortmentType == 2201 && offer.RewardAssetId == 5000001)));
        var group = Assert.Single(closure.Groups, candidate => candidate.EventGroupId == eventGroupId);
        await using var scope = await EventStageBattlePostgresIntegrationTests.PostgresEventStageBattleScope.CreateAsync();
        WebApplicationFactory<Program> CreateApp() => scope.CreateLaunchFactory(
            group.EventGroupId, group.EventTopGroupId, group.StageIds.ToArray()).WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Events:RecoveredCatalogFileName", "recovered-followup-events-740.json");
            builder.UseSetting("Events:LaunchStageClosureFileName", "launch-event-stage-closure-followup-v1.json");
            builder.UseSetting("Events:EnableStaticDefinitionFallback", "false");
            builder.UseSetting("Story:EnableEventStoryArchiveBattles", "false");
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<TimeProvider>();
                services.AddSingleton(TimeProvider.System);
            });
        });

        var prefix = eventGroupId % 2 == 0 ? "/api0000" : "/api";
        var replayPrefix = prefix == "/api" ? "/api0000" : "/api";
        var pointFamily = LaunchEventMissionCatalog.ResolveMissionFamily(eventGroupId);
        const long fundedPoints = 100_000_000;
        SessionCredentials session;
        long userId;
        EventReleaseDeployment deployment;
        EventShopRevision shop;
        EventShopConfig config;
        LaunchEventMission mission;
        string missionReceipt;
        PlayerAssetBalances finalAssets;
        IReadOnlyList<PlayerEquipmentRecord> finalEquipment;
        var receipts = new List<(EventShopOffer Offer, int Count, string RequestId, string ResponseJson)>();
        var purchased = new Dictionary<int, int>();
        long spent = 0;

        using (var app = CreateApp())
        {
            var now = app.Services.GetRequiredService<TimeProvider>().GetUtcNow();
            var events = app.Services.GetRequiredService<IEventReleaseStore>();
            var revision = await events.CreateProtocolVerifiedRevisionAsync(eventGroupId, now.AddMinutes(-15),
                CancellationToken.None, publishedStageIds: group.StageIds.ToArray());
            deployment = await events.PublishAsync(revision.RevisionId,
                eventGroupId == 93 ? now.AddDays(-42) : now.AddDays(-25),
                eventGroupId == 93 ? now.AddHours(1) : now.AddDays(5),
                now.AddMinutes(-10), CancellationToken.None);
            config = EventShopPolicy.GetConfigForEventGroup(
                LaunchEventShopCatalog.GetFollowupConfigVersion(eventGroupId), eventGroupId, deployment.StartsAtUtc);
            // Apply the existing economy boundary using the actual deployment start.
            // Historical windows retain their limits; post-rollout windows use stock x10.
            var originalConfig = EventShopPolicy.GetConfig(config.ConfigVersion);
            foreach (var offer in config.Offers.Where(offer => offer.HasAccountLimit))
            {
                var original = originalConfig.Offers.Single(item => item.ShopItemId == offer.ShopItemId);
                var expected = original.AccountLimit * (deployment.StartsAtUtc >= EventEconomyPolicy.EffectiveFromUtc ? 10 : 1);
                if (deployment.StartsAtUtc >= EventEconomyPolicy.EffectiveFromUtc && EventEconomyPolicy.IsLevelOneContractMaterial(original))
                    expected = Math.Max(300, expected);
                Assert.Equal(expected, offer.AccountLimit);
            }
            var rolloutConfig = EventShopPolicy.GetConfigForEventGroup(config.ConfigVersion, eventGroupId,
                EventEconomyPolicy.EffectiveFromUtc);
            Assert.Equal(originalConfig.Offers.Select(offer => offer with
                { AccountLimit = offer.HasAccountLimit ? Math.Max(EventEconomyPolicy.IsLevelOneContractMaterial(offer) ? 300 : 0,
                    checked(offer.AccountLimit * 10)) : offer.AccountLimit }).ToArray(),
                rolloutConfig.Offers.ToArray());
            Assert.Equal(2, EventEconomyPolicy.PointMultiplier(EventEconomyPolicy.EffectiveFromUtc));
            Assert.Equal(1, EventEconomyPolicy.PointMultiplier(EventEconomyPolicy.EffectiveFromUtc.AddTicks(-1)));
            var shops = app.Services.GetRequiredService<IEventShopStore>();
            shop = await shops.CreateDraftAsync(eventGroupId, config.ConfigVersion, now.AddMinutes(-9), CancellationToken.None);
            await shops.SetStateAsync(shop.RevisionId, EventShopRevisionState.Published, now.AddMinutes(-8), CancellationToken.None);
            await app.Services.GetRequiredService<IContentReleaseStore>().PublishContentReleaseAsync(
                $"followup-shop-mission-{eventGroupId}", revision.RevisionId.ToString("D"), now.AddMinutes(-6),
                CancellationToken.None, rewardRevision: RewardReleaseCatalog.LaunchRevision,
                missionRevision: LaunchEventMissionCatalog.ReleaseRevision,
                shopRevision: ShopReleaseRevisionBundle.Create(shop.RevisionId, NormalShopCatalog.ProductLedgerRevisionV3));
            using var client = app.CreateClient();
            var protocol = new ProtocolTestClient(client);
            session = await EstablishSessionAsync(protocol, prefix);
            userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);
            var assets = app.Services.GetRequiredService<IPlayerAssetReader>();
            var equipment = app.Services.GetRequiredService<IPlayerEquipmentReader>();
            var points = app.Services.GetRequiredService<IPlayerEventProgressReader>();
            var before = await assets.GetAssetsAsync(userId, CancellationToken.None);
            var initialEquipment = await equipment.GetEquipmentsAsync(userId, CancellationToken.None);
            var emptyState = await shops.GetPlayerStateAsync(userId, shop, CancellationToken.None);
            Assert.Equal(0, emptyState.CurrencyBalance);
            await AssertFollowupShopListingAsync(protocol, session, prefix, config, emptyState, deployment, now);

            mission = app.Services.GetRequiredService<LaunchEventMissionCatalog>().Missions
                .Where(candidate => candidate.ConditionType == (eventGroupId == 93 ? 302 : 301) && candidate.PrerequisiteMissionId is null &&
                    candidate.ResetType == 0 && LaunchEventMissionCatalog.IsAvailable(candidate, deployment, now))
                .OrderBy(candidate => candidate.MissionId).First();
            var witnessStageId = mission.ConditionType == 302 ? mission.ConditionStageIds.First() : mission.ConditionId;
            Assert.Contains(witnessStageId, group.StageIds);
            Assert.Equal(pointFamily, LaunchEventMissionCatalog.ResolveMissionFamily(mission.EventGroupId));
            var unfinished = FindMission(await ListAsync(protocol, prefix, session), mission.MissionId);
            Assert.Equal("1", RequiredString(unfinished, "status"));
            Assert.Equal("0", RequiredString(unfinished, "progress"));
            var premature = await ClaimAsync(protocol, prefix, session, [mission.MissionId], "followup-premature");
            Assert.Equal("mission_not_completed", premature.Envelope["error"]!["code"]!.GetValue<string>());
            Assert.Equal(0, await CountClaimsAsync(scope.ConnectionString, userId, mission.MissionId));
            AssertAssetsEqual(before, await assets.GetAssetsAsync(userId, CancellationToken.None));

            var available = config.Offers.Where(offer => EventShopPolicy.IsOfferAvailable(config, offer, emptyState,
                deployment.StartsAtUtc, now, deployment.EndsAtUtc)).ToArray();
            var insufficientOffer = available.First();
            var insufficient = await BuyFollowupAsync(protocol, session, prefix, insufficientOffer, 1, "followup-insufficient");
            Assert.Equal("event_shop_insufficient_currency", insufficient.Envelope["error"]!["code"]!.GetValue<string>());
            Assert.Equal(0, await scope.CountAsync("SELECT COUNT(*) FROM event_shop_orders WHERE user_id=@user_id;", userId));
            AssertAssetsEqual(before, await assets.GetAssetsAsync(userId, CancellationToken.None));
            Assert.Equal(initialEquipment.ToArray(), (await equipment.GetEquipmentsAsync(userId, CancellationToken.None)).ToArray());
            var tier = config.Offers.Where(offer => offer.PrerequisiteShopItemId is not null &&
                available.Any(root => root.ShopItemId == offer.PrerequisiteShopItemId && root.PrerequisiteShopItemId is null))
                .OrderByDescending(offer => offer.ResetsDaily).ThenBy(offer => offer.SortNo).FirstOrDefault();
            if (tier is not null)
            {
                var locked = await BuyFollowupAsync(protocol, session, prefix, tier, 1, "followup-locked-tier");
                Assert.Equal("event_shop_item_unavailable", locked.Envelope["error"]!["code"]!.GetValue<string>());
            }

            // Test fixture seeds the normal persisted stage-clear evidence, never a claim or mission status.
            await SeedCompletedStageAsync(scope.ConnectionString, userId, witnessStageId, mission.ConditionTarget, now);
            var completed = FindMission(await ListAsync(protocol, prefix, session), mission.MissionId);
            Assert.Equal("2", RequiredString(completed, "status"));
            Assert.Equal(mission.ConditionTarget.ToString(CultureInfo.InvariantCulture), RequiredString(completed, "progress"));
            var claim = await ClaimAsync(protocol, prefix, session, [mission.MissionId], "followup-mission");
            Assert.True(claim.StatusCode == HttpStatusCode.OK, claim.Envelope.ToJsonString());
            var claimBody = protocol.DecryptResponseBody(claim, session.CryptoKey);
            missionReceipt = claimBody.ToJsonString();
            Assert.Equal("3", RequiredString(FindMission(await ListAsync(protocol, prefix, session), mission.MissionId), "status"));
            Assert.Equal(mission.Rewards.Count, claimBody["rewards"]!.AsArray().Count);
            foreach (var reward in mission.Rewards)
                Assert.Contains(claimBody["rewards"]!.AsArray(), node =>
                    RequiredString(node!.AsObject(), "any_type") == reward.AnyType.ToString(CultureInfo.InvariantCulture) &&
                    RequiredString(node.AsObject(), "any_id") == reward.AnyId.ToString(CultureInfo.InvariantCulture) &&
                    RequiredString(node.AsObject(), "any_num") == reward.Amount.ToString(CultureInfo.InvariantCulture));
            Assert.All(mission.Rewards, reward => Assert.True(reward.AnyType is 1002 or 1030));
            var afterClaim = await assets.GetAssetsAsync(userId, CancellationToken.None);
            AssertAssetsEqual(before with { FreeCoin = before.FreeCoin + mission.Rewards.Where(r => r.AnyType == 1002).Sum(r => r.Amount) }, afterClaim);
            var claimPoints = mission.Rewards.Where(reward => reward.AnyType == 1030).Sum(reward => reward.Amount);
            Assert.Equal(claimPoints, (await points.GetEventProgressAsync(userId, pointFamily, CancellationToken.None))?.EventPoint ?? 0);
            var claimReplay = await ClaimAsync(protocol, replayPrefix, session, [mission.MissionId], "followup-mission");
            Assert.Equal(HttpStatusCode.OK, claimReplay.StatusCode);
            Assert.Equal(missionReceipt, protocol.DecryptResponseBody(claimReplay, session.CryptoKey).ToJsonString());
            AssertAssetsEqual(afterClaim, await assets.GetAssetsAsync(userId, CancellationToken.None));
            Assert.Equal(1, await CountClaimsAsync(scope.ConnectionString, userId, mission.MissionId));

            await SeedFollowupPointsAsync(scope.ConnectionString, userId, pointFamily, fundedPoints, now);
            async Task PurchaseAsync(EventShopOffer offer, int count)
            {
                var beforeAssets = await assets.GetAssetsAsync(userId, CancellationToken.None);
                var beforeEquipment = await equipment.GetEquipmentsAsync(userId, CancellationToken.None);
                var requestId = $"followup-purchase-{receipts.Count}";
                var response = await BuyFollowupAsync(protocol, session, prefix, offer, count, requestId);
                Assert.True(response.StatusCode == HttpStatusCode.OK, $"{eventGroupId}/{offer.ShopItemId}: {response.Envelope}");
                var body = protocol.DecryptResponseBody(response, session.CryptoKey);
                var responseJson = body.ToJsonString();
                var afterAssets = await assets.GetAssetsAsync(userId, CancellationToken.None);
                var afterEquipment = await equipment.GetEquipmentsAsync(userId, CancellationToken.None);
                AssertFollowupRewardGrant(offer, count, beforeAssets, afterAssets, beforeEquipment, afterEquipment, body);
                spent += checked(offer.PriceAmount * count);
                purchased[offer.ShopItemId] = purchased.GetValueOrDefault(offer.ShopItemId) + count;
                var progress = await points.GetEventProgressAsync(userId, pointFamily, CancellationToken.None);
                Assert.Equal(fundedPoints - spent, progress!.EventPoint);
                Assert.Equal(fundedPoints, progress.TotalEventPoint);
                var replay = await BuyFollowupAsync(protocol, session, replayPrefix, offer, count, requestId);
                Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
                Assert.Equal(responseJson, protocol.DecryptResponseBody(replay, session.CryptoKey).ToJsonString());
                AssertAssetsEqual(afterAssets, await assets.GetAssetsAsync(userId, CancellationToken.None));
                Assert.Equal(afterEquipment.ToArray(), (await equipment.GetEquipmentsAsync(userId, CancellationToken.None)).ToArray());
                receipts.Add((offer, count, requestId, responseJson));
            }

            // Every universal-ticket offer is bought, including the later native window.
            // Other reward kinds use representative available root offers; this is not an all-offers purchase test.
            var selected = available.Where(offer => offer.RewardAssortmentType == 2201 && offer.RewardAssetId == 5000001)
                .Concat(available.Where(offer => offer.ResetsDaily))
                .Concat(available.Where(offer => offer.PrerequisiteShopItemId is null)
                    .GroupBy(offer => (offer.RewardAssortmentType,
                        Native: EventShopPolicy.IsNativeEquipmentInstance(offer.RewardAssortmentType, offer.RewardAssetId),
                        Ticket: offer.RewardAssortmentType == 2201 && offer.RewardAssetId == 5000001))
                    .Select(kind => kind.First())).DistinctBy(offer => offer.ShopItemId).ToArray();
            Assert.Equal(config.Offers.Count(offer => offer.RewardAssortmentType == 2201 && offer.RewardAssetId == 5000001),
                selected.Count(offer => offer.RewardAssortmentType == 2201 && offer.RewardAssetId == 5000001));
            Assert.Contains(selected, offer => EventShopPolicy.IsNativeEquipmentInstance(offer.RewardAssortmentType, offer.RewardAssetId));
            foreach (var offer in selected) await PurchaseAsync(offer, 1);

            if (tier is not null)
            {
                var prerequisite = config.Offers.Single(offer => offer.ShopItemId == tier.PrerequisiteShopItemId);
                var remaining = prerequisite.AccountLimit - purchased.GetValueOrDefault(prerequisite.ShopItemId);
                if (remaining > 0) await PurchaseAsync(prerequisite, remaining);
                var capped = await BuyFollowupAsync(protocol, session, prefix, prerequisite, 1, "followup-stock-cap");
                Assert.Equal("event_shop_purchase_limit_reached", capped.Envelope["error"]!["code"]!.GetValue<string>());
                await PurchaseAsync(tier, 1);
            }
            else
            {
                var cappedOffer = selected.First(offer => offer.HasAccountLimit);
                var remaining = cappedOffer.AccountLimit - purchased.GetValueOrDefault(cappedOffer.ShopItemId);
                if (remaining > 0) await PurchaseAsync(cappedOffer, remaining);
                var capped = await BuyFollowupAsync(protocol, session, prefix, cappedOffer, 1, "followup-stock-cap");
                Assert.Equal("event_shop_purchase_limit_reached", capped.Envelope["error"]!["code"]!.GetValue<string>());
            }
            var finalState = await shops.GetPlayerStateAsync(userId, shop, CancellationToken.None);
            await AssertFollowupShopListingAsync(protocol, session, replayPrefix, config, finalState, deployment,
                app.Services.GetRequiredService<TimeProvider>().GetUtcNow());
            finalAssets = await assets.GetAssetsAsync(userId, CancellationToken.None);
            finalEquipment = await equipment.GetEquipmentsAsync(userId, CancellationToken.None);
        }

        using var rebuilt = CreateApp();
        using var rebuiltClient = rebuilt.CreateClient();
        var rebuiltProtocol = new ProtocolTestClient(rebuiltClient);
        var fresh = await ReauthenticateAsync(rebuiltProtocol, replayPrefix, session.DeviceUuid);
        var rebuiltBoard = await ListAsync(rebuiltProtocol, replayPrefix, fresh);
        Assert.Equal("3", RequiredString(FindMission(rebuiltBoard, mission.MissionId), "status"));
        var replayedMission = await ClaimAsync(rebuiltProtocol, prefix, fresh, [mission.MissionId], "followup-mission");
        Assert.Equal(HttpStatusCode.OK, replayedMission.StatusCode);
        var missionReplayBody = rebuiltProtocol.DecryptResponseBody(replayedMission, fresh.CryptoKey);
        AssertLiveMissionNotifications(missionReplayBody, rebuiltBoard);
        var immutableMissionReplay = (JsonObject)missionReplayBody.DeepClone();
        var immutableMissionReceipt = JsonNode.Parse(missionReceipt)!.AsObject();
        // Production refreshes badge counts on every retry, after later purchases.
        immutableMissionReplay.Remove("notifications");
        immutableMissionReceipt.Remove("notifications");
        Assert.Equal(immutableMissionReceipt.ToJsonString(), immutableMissionReplay.ToJsonString());
        foreach (var receipt in receipts)
        {
            var replay = await BuyFollowupAsync(rebuiltProtocol, fresh, replayPrefix, receipt.Offer, receipt.Count, receipt.RequestId);
            Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
            Assert.Equal(receipt.ResponseJson, rebuiltProtocol.DecryptResponseBody(replay, fresh.CryptoKey).ToJsonString());
        }

        // New store instances establish independent connections to the persisted current state.
        var configuration = rebuilt.Services.GetRequiredService<IConfiguration>();
        var independentAssets = new PostgresPlayerAssetStore(configuration);
        var independentEquipment = new PostgresPlayerEquipmentStore(configuration, independentAssets);
        var independentShop = new PostgresEventShopStore(configuration);
        var independentPoints = new PostgresBattleSettlementStore(configuration);
        AssertAssetsEqual(finalAssets, await independentAssets.GetAssetsAsync(userId, CancellationToken.None));
        Assert.Equal(finalEquipment.ToArray(), (await independentEquipment.GetEquipmentsAsync(userId, CancellationToken.None)).ToArray());
        var persisted = await independentShop.GetPlayerStateAsync(userId, shop, CancellationToken.None);
        Assert.Equal(fundedPoints - spent, persisted.CurrencyBalance);
        var persistedPoints = await independentPoints.GetEventProgressAsync(userId, pointFamily, CancellationToken.None);
        Assert.Equal(fundedPoints - spent, persistedPoints!.EventPoint);
        Assert.Equal(fundedPoints, persistedPoints.TotalEventPoint);
        Assert.Equal(purchased.OrderBy(pair => pair.Key).ToArray(), persisted.PurchasedByItemId.OrderBy(pair => pair.Key).ToArray());
        await AssertFollowupShopListingAsync(rebuiltProtocol, fresh, prefix, config, persisted, deployment,
            rebuilt.Services.GetRequiredService<TimeProvider>().GetUtcNow());
        Assert.Equal(1, await CountClaimsAsync(scope.ConnectionString, userId, mission.MissionId));
        Assert.Equal(receipts.Count, await scope.CountAsync("SELECT COUNT(*) FROM event_shop_orders WHERE user_id=@user_id;", userId));
        var ledger = await scope.ReadEventShopLedgerAsync(userId);
        Assert.Equal(receipts.Count * 2, ledger.Count);
        Assert.Equal(-spent, ledger.Where(entry => entry.EntryKind == "currency_debit").Sum(entry => entry.Delta));
        var expectedCredits = receipts.Select(receipt => (receipt.Offer.RewardAssortmentType,
            receipt.Offer.RewardAssetId, Amount: receipt.Offer.RewardAmount * receipt.Count)).Order().ToArray();
        Assert.Equal(expectedCredits, ledger.Where(entry => entry.EntryKind == "reward_credit")
            .Select(entry => (entry.AssortmentType, entry.AssetId, Amount: entry.Delta)).Order().ToArray());
        if (eventGroupId == 8)
            Assert.Equal(0, await scope.CountAsync("SELECT COUNT(*) FROM player_event_progress WHERE user_id=@user_id AND event_group_id=8;", userId));
        var evidence = Environment.GetEnvironmentVariable("LOSTFLAG_TEST_ACTIVITY_EVIDENCE");
        if (!string.IsNullOrWhiteSpace(evidence))
            File.AppendAllText(Path.Combine(evidence, "followup-shop-missions.jsonl"), JsonSerializer.Serialize(new
            {
                eventGroupId, missionId = mission.MissionId, phase = "independent-postgres-rebuild-passed",
                configuredOffers = config.Offers.Count, purchases = receipts.Select(receipt => new
                {
                    shopItemId = receipt.Offer.ShopItemId, rewardType = receipt.Offer.RewardAssortmentType,
                    rewardId = receipt.Offer.RewardAssetId, count = receipt.Count
                }), atUtc = DateTimeOffset.UtcNow
            }) + Environment.NewLine);
    }

    private static void AssertLiveMissionNotifications(JsonObject response, JsonObject board)
    {
        var notifications = response["notifications"]!.AsArray();
        foreach (var (type, category, section) in new[]
        {
            ("10", "1", "daily_missions"), ("10", "2", "normal_missions"),
            ("10", "3", "campaign_missions"), ("11", "0", "event_missions")
        })
        {
            var notification = notifications.Single(node => RequiredString(node!.AsObject(), "type") == type)!;
            var property = notification["data"]!.AsArray().Single(node => RequiredString(node!.AsObject(), "category") == category)!;
            var expected = board["missions"]![section]!.AsArray().Count(node => RequiredString(node!.AsObject(), "status") == "2");
            Assert.Equal(expected.ToString(CultureInfo.InvariantCulture), RequiredString(property.AsObject(), "count"));
        }
    }

    private static Task<ProtocolHttpResponse> BuyFollowupAsync(ProtocolTestClient protocol, SessionCredentials session,
        string prefix, EventShopOffer offer, int count, string requestId) => protocol.PostEncryptedAsync(
        prefix + "/shop/buy_item", session.CryptoKey, new JsonObject
        {
            ["shop_category"] = 5, ["shop_item_id"] = offer.ShopItemId, ["purchase_num"] = count, ["request_id"] = requestId
        }, session.UserId, session.AccessToken, session.SessionId);

    private static async Task AssertFollowupShopListingAsync(ProtocolTestClient protocol, SessionCredentials session,
        string prefix, EventShopConfig config, EventShopPlayerState state, EventReleaseDeployment deployment, DateTimeOffset now)
    {
        var response = await protocol.PostEncryptedAsync(prefix + "/shop/list", session.CryptoKey,
            new JsonObject { ["shop_categories"] = new JsonArray(5) }, session.UserId, session.AccessToken, session.SessionId);
        Assert.True(response.StatusCode == HttpStatusCode.OK, response.Envelope.ToJsonString());
        var section = protocol.DecryptResponseBody(response, session.CryptoKey)["event_shop"]!.AsObject();
        var expected = config.Offers.Where(offer => EventShopPolicy.IsOfferAvailable(config, offer, state,
            deployment.StartsAtUtc, now, deployment.EndsAtUtc)).ToArray();
        var allRows = section["items"]!.AsArray().Select(node => node!.AsObject()).ToArray();
        var activityIds = config.Offers.Select(offer => offer.ShopItemId.ToString(CultureInfo.InvariantCulture)).ToHashSet();
        var rows = allRows.Where(row => activityIds.Contains(RequiredString(row, "id"))).ToArray();
        // Production merges the existing ruin-key catalog into category 5.
        // Keep those offers visible while checking the exact activity subset.
        var keys = new RuinKeyShopCatalog().Offers;
        var keyRows = allRows.Where(row => !activityIds.Contains(RequiredString(row, "id"))).ToArray();
        Assert.Equal(keys.Select(offer => offer.ToNativeItem().ToJsonString()).ToArray(),
            keyRows.Select(row => row.ToJsonString()).ToArray());
        Assert.Equal(expected.Select(offer => offer.ShopItemId.ToString(CultureInfo.InvariantCulture)).ToArray(),
            rows.Select(row => RequiredString(row, "id")).ToArray());
        Assert.Equal(allRows.Select(row => RequiredString(row, "id")).ToArray(),
            section["enable_item_ids"]!.AsArray().Select(node => node!.GetValue<string>()).ToArray());
        Assert.Equal(expected.Length + keys.Count, section["user_limit_items"]!.AsArray().Count);
        Assert.Equal(allRows.Length, allRows.Select(row => RequiredString(row, "id")).Distinct().Count());
        foreach (var key in keys)
        {
            var limit = section["user_limit_items"]!.AsArray().Single(node =>
                RequiredString(node!.AsObject(), "event_shop_item_id") == key.ShopItemId.ToString(CultureInfo.InvariantCulture))!;
            Assert.Equal("0", RequiredString(limit.AsObject(), "count"));
        }
        foreach (var offer in expected)
        {
            var row = rows.Single(row => RequiredString(row, "id") == offer.ShopItemId.ToString(CultureInfo.InvariantCulture));
            Assert.Equal(LaunchEventMissionCatalog.ResolveMissionFamily(config.EventGroupId).ToString(CultureInfo.InvariantCulture), RequiredString(row, "event_group_id"));
            Assert.Equal(offer.PriceAmount.ToString(CultureInfo.InvariantCulture), RequiredString(row, "use_item_price"));
            Assert.Equal(offer.RewardAssortmentType.ToString(CultureInfo.InvariantCulture), RequiredString(row, "sale_any_type"));
            Assert.Equal(offer.RewardAssetId.ToString(CultureInfo.InvariantCulture), RequiredString(row, "sale_any_id"));
            Assert.Equal(offer.RewardAmount.ToString(CultureInfo.InvariantCulture), RequiredString(row, "sale_any_num"));
            Assert.Equal((offer.HasAccountLimit ? offer.AccountLimit : 0).ToString(CultureInfo.InvariantCulture), RequiredString(row, "limit_count"));
            var limit = section["user_limit_items"]!.AsArray().Single(node =>
                RequiredString(node!.AsObject(), "event_shop_item_id") == offer.ShopItemId.ToString(CultureInfo.InvariantCulture))!.AsObject();
            Assert.Equal(EventShopPolicy.PurchasedCount(config, offer, state, deployment.StartsAtUtc, now,
                deployment.EndsAtUtc).ToString(CultureInfo.InvariantCulture), RequiredString(limit, "count"));
        }
    }

    private static void AssertFollowupRewardGrant(EventShopOffer offer, int count, PlayerAssetBalances before,
        PlayerAssetBalances after, IReadOnlyList<PlayerEquipmentRecord> beforeEquipment,
        IReadOnlyList<PlayerEquipmentRecord> afterEquipment, JsonObject body)
    {
        var amount = checked(offer.RewardAmount * count);
        if (EventShopPolicy.IsNativeEquipmentInstance(offer.RewardAssortmentType, offer.RewardAssetId))
        {
            AssertAssetsEqual(before, after);
            var newEquipment = afterEquipment.Where(item => beforeEquipment.All(old => old.AuthId != item.AuthId)).ToArray();
            Assert.Equal(amount, newEquipment.LongLength);
            Assert.All(newEquipment, item =>
            {
                Assert.Equal(offer.RewardAssetId, item.EquipmentId);
                Assert.Equal(1, item.Level);
                Assert.Equal(0, item.Exp);
                Assert.Equal(0, item.ExtendedCount);
                Assert.Contains(body["user_equipments"]!.AsArray(), node =>
                    RequiredString(node!.AsObject(), "auth_id") == item.AuthId.ToString(CultureInfo.InvariantCulture));
            });
            return;
        }
        Assert.Equal(beforeEquipment.ToArray(), afterEquipment.ToArray());
        long Balance(PlayerAssetBalances assets) => offer.RewardAssortmentType switch
        {
            1002 => assets.FreeCoin,
            1101 => assets.OrdinaryCoin,
            3201 => assets.SkillPoints,
            2201 => assets.Items.Where(item => item.ItemId == offer.RewardAssetId).Sum(item => item.Amount),
            2501 => assets.GrowthEquipments.Where(item => item.EquipmentId == offer.RewardAssetId).Sum(item => (long)item.Amount),
            _ => assets.RuinAssets.Where(item => item.AssortmentType == offer.RewardAssortmentType &&
                item.AssetId == offer.RewardAssetId).Sum(item => item.Amount)
        };
        Assert.Equal(Balance(before) + amount, Balance(after));
        if (offer.RewardAssortmentType == 2201)
            Assert.Contains(body["user_items"]!.AsArray(), node =>
                RequiredString(node!.AsObject(), "item_id") == offer.RewardAssetId.ToString(CultureInfo.InvariantCulture) &&
                RequiredString(node.AsObject(), "item_num") == Balance(after).ToString(CultureInfo.InvariantCulture));
        if (offer.RewardAssortmentType == 10201) Assert.NotEmpty(body["user_treasures"]!.AsArray());
    }

    private static async Task SeedFollowupPointsAsync(string connectionString, long userId, int pointFamily,
        long amount, DateTimeOffset now)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("""
            INSERT INTO player_event_progress(user_id,event_group_id,event_point,total_event_point,updated_at)
            VALUES(@user,@group,@amount,@amount,@now)
            ON CONFLICT(user_id,event_group_id) DO UPDATE SET event_point=@amount,total_event_point=@amount,updated_at=@now;
            """, connection);
        command.Parameters.AddWithValue("user", userId);
        command.Parameters.AddWithValue("group", pointFamily);
        command.Parameters.AddWithValue("amount", amount);
        command.Parameters.AddWithValue("now", now);
        Assert.Equal(1, await command.ExecuteNonQueryAsync());
    }
}
