using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Configuration;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class ShopEndpointsIntegrationTests :
    IClassFixture<LostFlagFactory>, IDisposable
{
    private readonly WebApplicationFactory<Program> factory;

    public ShopEndpointsIntegrationTests(LostFlagFactory baseFactory)
    {
        factory = baseFactory.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            // Registration gifts are outside this shop fixture. Avoid the baseline
            // identity/present-box constructor cycle without changing production DI.

        }));
    }

    [Theory]
    [InlineData("/api", 1)]
    [InlineData("/api0000", 1)]
    [InlineData("/api", 2)]
    [InlineData("/api0000", 2)]
    [InlineData("/api", 3)]
    [InlineData("/api0000", 3)]
    public async Task BulkShopRoutesQuoteAllStockCommitAndReplayNativeSnapshot(string prefix, int category)
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);
        var userId = long.Parse(session.UserId);
        await GrantOrdinaryCoinAsync(userId, 1_000_000_000);
        await GrantFreeCoinAsync(userId, 1_000_000_000);
        async Task<ProtocolHttpResponse> Post(string route, JsonObject body) => await protocol.PostEncryptedAsync(
            prefix + route, session.CryptoKey, body, session.UserId, session.AccessToken, session.SessionId);
        var quoted = await Post("/shop/bulk_quote", new JsonObject { ["shop_category"] = category });
        Assert.Equal(HttpStatusCode.OK, quoted.StatusCode);
        var quote = protocol.DecryptResponseBody(quoted, session.CryptoKey);
        Assert.True(quote["can_purchase"]!.GetValue<bool>());
        Assert.NotEmpty(quote["items"]!.AsArray());
        Assert.NotEmpty(quote["costs"]!.AsArray());
        var request = new JsonObject { ["shop_category"] = category, ["quote_id"] = quote["quote_id"]!.ToString(), ["request_id"] = "bulk-endpoint-190" };
        var bought = await Post("/shop/bulk_buy", request);
        Assert.True(bought.StatusCode == HttpStatusCode.OK, bought.Envelope["error"]?.ToJsonString());
        var body = protocol.DecryptResponseBody(bought, session.CryptoKey);
        Assert.NotNull(body["shop_item"]);
        Assert.NotNull(body["user_status"]);
        Assert.NotNull(body["user_items"]);
        Assert.Equal(quote["items"]!.AsArray().Count, body["purchased_items"]!.AsArray().Count);
        Assert.NotNull(body[category == 2 ? "daily_shop" : "shop"]);
        Assert.False(body.ContainsKey("_shop_stamina_snapshot_version"));
        var replay = await Post("/shop/bulk_buy", request.DeepClone().AsObject());
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        Assert.True(JsonNode.DeepEquals(body, protocol.DecryptResponseBody(replay, session.CryptoKey)));
        var invalid = await Post("/shop/bulk_quote", new JsonObject { ["shop_category"] = 4 });
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        Assert.Equal("normal_shop_bulk_category_invalid", invalid.Envelope["error"]?["code"]?.ToString());
    }

    public void Dispose() => factory.Dispose();

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task MikujiListAndPurchasesPublishNativeTypesLimitsAndRealCurrency(string prefix)
    {
        var protocol = new ProtocolTestClient(factory.CreateClient());
        var session = await EstablishSessionAsync(protocol, prefix);
        var userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);
        async Task<ProtocolHttpResponse> Buy(int id, int num, string operation) => await protocol.PostEncryptedAsync(
            prefix+"/shop/buy_item", session.CryptoKey,
            new JsonObject { ["shop_category"] = 7, ["shop_item_id"] = id, ["purchase_num"] = num },
            session.UserId, session.AccessToken, session.SessionId, operationId: operation);
        var poor = await Buy(970700002, 1, "mikuji-poor");
        Assert.Equal(HttpStatusCode.OK, poor.StatusCode);
        AssertMikujiRejection(protocol, session, poor, "normal_shop_insufficient_mikuji");
        var assets = factory.Services.GetRequiredService<IPlayerAssetTransactionStore>();
        await assets.TransactAsync(new PlayerAssetTransactionCommand(userId, "mikuji-gift", "mikuji-gift", "test", 1,
            [new(9000, 0, 2000)], "{}", DateTimeOffset.UtcNow), default);
        var listed = await protocol.PostEncryptedAsync(prefix+"/shop/list", session.CryptoKey,
            new JsonObject { ["shop_categories"] = new JsonArray("7") }, session.UserId, session.AccessToken, session.SessionId);
        Assert.Equal(HttpStatusCode.OK, listed.StatusCode);
        var offers = protocol.DecryptResponseBody(listed, session.CryptoKey)["shop"]!["items"]!.AsArray();
        Assert.Equal(5, offers.Count);
        Assert.All(offers, item => Assert.Equal("9000", item!["use_item_type"]!.ToString()));
        var gold = offers.Single(item => item!["id"]!.ToString() == "970700001")!;
        Assert.Equal("2501", gold["sale_any_type"]!.ToString());
        Assert.Equal("3", gold["reset_type"]!.ToString());
        var unlimited = offers.Single(item => item!["id"]!.ToString() == "970700003")!;
        Assert.Equal("0", unlimited["limit_count"]!.ToString());
        var bought = await Buy(970700002, 300, "mikuji-common300");
        Assert.Equal(HttpStatusCode.OK, bought.StatusCode);
        var common = protocol.DecryptResponseBody(bought, session.CryptoKey);
        Assert.Equal("500", common["user_status"]!["dust"]!.ToString());
        Assert.False(common.ContainsKey("user_growth_equipments"));
        var soldOut = await Buy(970700002, 1, "mikuji-common301");
        Assert.Equal(HttpStatusCode.OK, soldOut.StatusCode);
        AssertMikujiRejection(protocol, session, soldOut, "normal_shop_purchase_limit_reached");
        var material = await Buy(970700001, 1, "mikuji-gold-ring");
        Assert.Equal(HttpStatusCode.OK, material.StatusCode);
        var body = protocol.DecryptResponseBody(material, session.CryptoKey);
        Assert.Equal("200", body["user_status"]!["dust"]!.ToString());
        Assert.Equal("1", Assert.Single(body["user_growth_equipments"]!.AsArray(), row => row?["equipment_id"]?.ToString() == "33001")!["num"]!.ToString());
        Assert.Equal("7", body["shop_item"]!["shop_category"]!.ToString());
    }

    [Theory]
    [InlineData("/api", 1, 0)]
    [InlineData("/api0000", 1, 7)]
    [InlineData("/api", 2, 7)]
    [InlineData("/api0000", 2, 0)]
    [InlineData("/api", 3, 182)]
    [InlineData("/api0000", 3, 7)]
    public async Task PurchaseSnapshotsPreserveRealStaminaAndReplay(
        string prefix, int category, int currentStamina)
    {
        var reader = new MutableShopStaminaReader(new BattleStaminaState(137, currentStamina, 0, 83));
        using var scopedFactory = factory.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            services.RemoveAll<IPlayerStaminaReader>();
            services.AddSingleton<IPlayerStaminaReader>(reader);
        }));
        var protocol = new ProtocolTestClient(scopedFactory.CreateClient());
        var session = await EstablishSessionAsync(protocol, prefix);
        var userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);
        var assets = scopedFactory.Services.GetRequiredService<IPlayerAssetTransactionStore>();
        var grant = await assets.TransactAsync(new PlayerAssetTransactionCommand(
            userId, "stamina-shop-grant", "stamina-shop-grant", "shop_test", 0,
            [new PlayerAssetMutation(1101, 0, 1000), new PlayerAssetMutation(1002, 0, 1000)],
            "{}", DateTimeOffset.UtcNow), CancellationToken.None);
        Assert.Equal(PlayerAssetTransactionStatus.Completed, grant.Status);
        var list = await protocol.PostEncryptedAsync(
            $"{prefix}/shop/list", session.CryptoKey,
            new JsonObject { ["shop_categories"] = new JsonArray(category) },
            session.UserId, session.AccessToken, session.SessionId);
        Assert.Equal(HttpStatusCode.OK, list.StatusCode);
        var section = category == 2 ? "daily_shop" : "shop";
        var offer = protocol.DecryptResponseBody(list, session.CryptoKey)[section]!["items"]!
            .AsArray().First(item => category == 2 ||
                item!["shop_category"]!.GetValue<string>() == category.ToString())!;
        var body = new JsonObject
        {
            ["shop_category"] = category,
            ["shop_item_id"] = int.Parse(offer["id"]!.GetValue<string>(), CultureInfo.InvariantCulture),
            ["purchase_num"] = 1,
            ["request_id"] = "stamina-shop-purchase"
        };
        var first = await protocol.PostEncryptedAsync($"{prefix}/shop/buy_item", session.CryptoKey,
            body, session.UserId, session.AccessToken, session.SessionId);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        var purchased = protocol.DecryptResponseBody(first, session.CryptoKey);
        Assert.Equal("137", purchased["user_status"]!["max_stamina"]!.GetValue<string>());
        Assert.Equal(currentStamina.ToString(CultureInfo.InvariantCulture),
            purchased["user_status"]!["stamina"]!.GetValue<string>());
        AssertRecoveryTimes(purchased["user_status"]!.AsObject(), 137, currentStamina, 83);
        Assert.False(purchased.ContainsKey("_shop_stamina_snapshot_version"));
        var after = System.Text.Json.JsonSerializer.Serialize(await assets.GetAssetsAsync(userId, CancellationToken.None));
        reader.State = new BattleStaminaState(150, 1, 0);
        var replay = await protocol.PostEncryptedAsync($"{prefix}/shop/buy_item", session.CryptoKey,
            body, session.UserId, session.AccessToken, session.SessionId);
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        Assert.Equal(purchased.ToJsonString(), protocol.DecryptResponseBody(replay, session.CryptoKey).ToJsonString());
        Assert.Equal(after, System.Text.Json.JsonSerializer.Serialize(await assets.GetAssetsAsync(userId, CancellationToken.None)));
    }

    internal static void AssertRecoveryTimes(JsonObject status, int max, int current, int elapsed)
    {
        var last = DateTime.ParseExact(status["stamina_last_recovery_time"]!.GetValue<string>(),
            ProtocolCodec.ServerTimeFormat, CultureInfo.InvariantCulture);
        var full = DateTime.ParseExact(status["stamina_full_recovery_time"]!.GetValue<string>(),
            ProtocolCodec.ServerTimeFormat, CultureInfo.InvariantCulture);
        Assert.Equal(TimeSpan.FromSeconds(elapsed +
            StaminaNaturalRecoveryPolicy.SecondsUntilFull(current, max, elapsed)), full - last);
    }

    internal sealed class MutableShopStaminaReader(BattleStaminaState state) : IPlayerStaminaReader
    {
        public BattleStaminaState State { get; set; } = state;
        public Task<BattleStaminaState> GetStaminaAsync(long userId, CancellationToken cancellationToken) =>
            Task.FromResult(State);
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task ShopListProjectsPublishedNormalAndDailyOffersForBothPrefixes(
        string prefix)
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);

        var response = await protocol.PostEncryptedAsync(
            $"{prefix}/shop/list",
            session.CryptoKey,
            new JsonObject { ["shop_categories"] = new JsonArray(1, 2, 3) },
            session.UserId,
            session.AccessToken,
            session.SessionId);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = protocol.DecryptResponseBody(response, session.CryptoKey);
        var normal = RequiredSection(body, "shop");
        Assert.Equal(49, normal["items"]!.AsArray().Count);
        Assert.DoesNotContain(normal["items"]!.AsArray(), item =>
            RequiredString(item!.AsObject(), "id") is "830025" or "830026");
        Assert.Equal(
            "兵法指南书：初传",
            RequiredString(normal["items"]![0]!.AsObject(), "name"));
        var normalItem = normal["items"]![0]!.AsObject();
        Assert.Equal("1101", RequiredString(normalItem, "use_item_type"));
        Assert.Equal("0", RequiredString(normalItem, "use_item_id"));
        Assert.Equal("20", RequiredString(normalItem, "use_item_price"));
        var itemShopItem = normal["items"]!.AsArray()
            .Select(item => item!.AsObject())
            .Single(item => RequiredString(item, "shop_category") == "3" &&
                RequiredString(item, "id") == "830001");
        Assert.Equal("1002", RequiredString(itemShopItem, "use_item_type"));
        Assert.Equal("0", RequiredString(itemShopItem, "use_item_id"));
        Assert.Equal("2", RequiredString(itemShopItem, "use_item_price"));
        Assert.Contains("宝珠兑换", RequiredString(itemShopItem, "name"));
        Assert.DoesNotContain(
            normal["items"]!.AsArray(),
            item => RequiredString(item!.AsObject(), "id") == "810099");
        Assert.All(normal["items"]!.AsArray(), item => AssertNativePermanentPeriod(item!.AsObject()));

        var daily = RequiredSection(body, "daily_shop");
        Assert.Equal(2, daily["items"]!.AsArray().Count);
        Assert.All(
            daily["items"]!.AsArray(),
            item =>
            {
                var dailyItem = item!.AsObject();
                Assert.Matches("[\\u4e00-\\u9fff]", RequiredString(dailyItem, "name"));
                Assert.NotEmpty(RequiredString(dailyItem, "daily_shop_item_id"));
                Assert.NotEmpty(RequiredString(dailyItem, "use_ordinary_coin"));
                Assert.Equal("0", RequiredString(dailyItem, "last_purchase_date"));
                Assert.NotEmpty(RequiredString(dailyItem, "expired_time"));
            });
        Assert.All(daily["user_limit_items"]!.AsArray(), limit =>
        {
            var row = limit!.AsObject();
            Assert.Equal("0", RequiredString(row, "last_purchase_date"));
            var expires = ParseNativeShopDate(row, "expired_time");
            Assert.Equal(TimeSpan.FromHours(6), expires.TimeOfDay);
        });
        AssertEmptySection(body, "event_shop");
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task ShopListAcceptsAdditionalReadOnlyClientContext(string prefix)
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);

        var response = await protocol.PostEncryptedAsync(
            $"{prefix}/shop/list",
            session.CryptoKey,
            new JsonObject
            {
                ["shop_categories"] = new JsonArray(1),
                ["client_context"] = new JsonObject { ["reload"] = true }
            },
            session.UserId,
            session.AccessToken,
            session.SessionId);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = protocol.DecryptResponseBody(response, session.CryptoKey);
        Assert.Equal(24, RequiredSection(body, "shop")["items"]!.AsArray().Count);
        AssertEmptySection(body, "daily_shop");
        AssertEmptySection(body, "event_shop");
    }

    // The client stringifies every integer it sends, so the live request carries
    // ["1","2","3"] rather than [1,2,3]. Both forms have to select the same categories.
    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task ShopListAcceptsStringifiedCategoriesTheClientActuallySends(string prefix)
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);

        var response = await protocol.PostEncryptedAsync(
            $"{prefix}/shop/list",
            session.CryptoKey,
            new JsonObject { ["shop_categories"] = new JsonArray("1", "2", "3") },
            session.UserId,
            session.AccessToken,
            session.SessionId);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = protocol.DecryptResponseBody(response, session.CryptoKey);
        Assert.Equal(49, RequiredSection(body, "shop")["items"]!.AsArray().Count);
        Assert.Equal(2, RequiredSection(body, "daily_shop")["items"]!.AsArray().Count);
        AssertEmptySection(body, "event_shop");
    }

    [Theory]
    [MemberData(
        nameof(EventReleaseSnapshotStore.UnavailableEvent1ActivityRevisionScenarios),
        MemberType = typeof(EventReleaseSnapshotStore))]
    public async Task EventShopRejectsDirtyOrStoryOnlyActivityRevisions(
        string _,
        int[] publishedStageIds,
        int[] publishedEpisodeIds)
    {
        var contentReleases = new InMemoryContentReleaseStore();
        var eventReleases = new EventReleaseSnapshotStore();
        var eventShops = new InMemoryEventShopStore();
        using var releaseFactory = factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Runtime:Tier", "PublicBeta");
            builder.UseSetting("Resources:RequireNativeCombatClosure", "false");
            builder.UseSetting("PublicBeta:EventShopEnabled", "true");
            builder.UseSetting("PublicBeta:Enabled", "false");
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IContentReleaseStore>();
                services.AddSingleton<IContentReleaseStore>(contentReleases);
                services.RemoveAll<IEventReleaseStore>();
                services.AddSingleton<IEventReleaseStore>(eventReleases);
                services.RemoveAll<IEventShopStore>();
                services.AddSingleton<IEventShopStore>(eventShops);
            });
        });
        var now = DateTimeOffset.UtcNow;
        var (revision, deployment) = EventReleaseSnapshotStore.CreateCurrentEvent1(
            releaseFactory.Services.GetRequiredService<RecoveredEventCatalog>(),
            now,
            publishedStageIds,
            publishedEpisodeIds);
        eventReleases.SetCurrent(revision, deployment);
        var shopRevision = await eventShops.CreateDraftAsync(
            Event1PointMissionCatalog.EventGroupId,
            EventShopPolicy.PublicBetaV1,
            now,
            CancellationToken.None);
        Assert.NotNull(await eventShops.SetStateAsync(
            shopRevision.RevisionId,
            EventShopRevisionState.Published,
            now,
            CancellationToken.None));
        await PublishEventShopContentReleaseAsync(
            contentReleases,
            revision.RevisionId,
            shopRevision.RevisionId,
            now.AddMinutes(-10));

        using var client = releaseFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api");

        var list = await protocol.PostEncryptedAsync(
            "/api/shop/list",
            session.CryptoKey,
            new JsonObject { ["shop_categories"] = new JsonArray(5) },
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.BadRequest, list.StatusCode);
        Assert.Equal(
            "content_release_shop_unavailable",
            RequiredString(list.Envelope["error"]!.AsObject(), "code"));

        var buy = await protocol.PostEncryptedAsync(
            "/api/shop/buy_item",
            session.CryptoKey,
            new JsonObject
            {
                ["shop_category"] = 5,
                ["shop_item_id"] = 910001,
                ["purchase_num"] = 1,
                ["request_id"] = $"event1-gate-{Guid.NewGuid():N}"
            },
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.BadRequest, buy.StatusCode);
        Assert.Equal(
            "content_release_shop_unavailable",
            buy.Envelope["error"]!["code"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task DailyShopUpdateProjectsDeterministicDailyOffers(
        string prefix)
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);

        var response = await protocol.PostEncryptedAsync(
            $"{prefix}/shop/daily_shop_update",
            session.CryptoKey,
            new JsonObject(),
            session.UserId,
            session.AccessToken,
            session.SessionId);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = protocol.DecryptResponseBody(response, session.CryptoKey);
        Assert.Equal(2, body.Count);
        Assert.IsType<JsonArray>(body["opened_event_ids"]);
        Assert.Equal(2, RequiredSection(body, "daily_shop")["items"]!.AsArray().Count);
    }

    [Fact]
    public async Task DailyShopUpdateRejectsNonEmptyBodiesAndForgedSessions()
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api");

        var malformed = await protocol.PostEncryptedAsync(
            "/api/shop/daily_shop_update",
            session.CryptoKey,
            new JsonObject { ["unexpected"] = true },
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.BadRequest, malformed.StatusCode);
        Assert.Equal(
            "invalid_daily_shop_update_body",
            RequiredString(malformed.Envelope["error"]!.AsObject(), "code"));

        var forgedSession = await protocol.PostEncryptedAsync(
            "/api/shop/daily_shop_update",
            session.CryptoKey,
            new JsonObject(),
            session.UserId,
            session.AccessToken,
            $"invalid-{Guid.NewGuid():N}");
        Assert.Equal(HttpStatusCode.BadRequest, forgedSession.StatusCode);
        Assert.Equal(
            "unauthorized",
            RequiredString(forgedSession.Envelope["error"]!.AsObject(), "code"));
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task ShopListRejectsInvalidSessions(string prefix)
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);

        var response = await protocol.PostEncryptedAsync(
            $"{prefix}/shop/list",
            session.CryptoKey,
            new JsonObject { ["shop_categories"] = new JsonArray() },
            session.UserId,
            session.AccessToken,
            $"invalid-{Guid.NewGuid():N}");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(
            "unauthorized",
            RequiredString(response.Envelope["error"]!.AsObject(), "code"));
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task ShopListRejectsMalformedBodies(string prefix)
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);

        var response = await protocol.PostEncryptedAsync(
            $"{prefix}/shop/list",
            session.CryptoKey,
            new JsonObject { ["shop_categories"] = new JsonArray("invalid") },
            session.UserId,
            session.AccessToken,
            session.SessionId);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(
            "invalid_shop_list_body",
            RequiredString(response.Envelope["error"]!.AsObject(), "code"));
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task NormalShopPurchaseDebitsCoinsAndGrantsOnlyThePublishedStackableItem(
        string prefix)
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);
        var userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);
        await GrantOrdinaryCoinAsync(userId, 100);

        var response = await BuyAsync(protocol, prefix, session, 1, 810001, 1);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = protocol.DecryptResponseBody(response, session.CryptoKey);
        Assert.Equal("1", RequiredString(body, "shop_category"));
        Assert.Equal(
            "兵法指南书：初传",
            RequiredString(body["shop_item"]!.AsObject(), "name"));
        AssertPurchaseResponseShape(body, "shop_item");
        var assets = await factory.Services
            .GetRequiredService<IPlayerAssetTransactionStore>()
            .GetAssetsAsync(userId, CancellationToken.None);
        Assert.Equal(80, assets.OrdinaryCoin);
        Assert.Contains(assets.Items, item => item is { ItemId: 3000001, Amount: 1 });
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task ItemShopPurchaseDebitsFreePreciousCoinAndReturnsNativeShopItem(
        string prefix)
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);
        var userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);
        var offer = new NormalShopCatalog().GetItemOffers()[0];
        await GrantFreeCoinAsync(userId, offer.OrdinaryCoinPrice);

        var response = await BuyAsync(
            protocol,
            prefix,
            session,
            NormalShopCatalog.ItemShopCategory,
            offer.ShopItemId,
            1);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = protocol.DecryptResponseBody(response, session.CryptoKey);
        Assert.Equal("3", RequiredString(body, "shop_category"));
        AssertPurchaseResponseShape(body, "shop_item");
        var shopItem = body["shop_item"]!.AsObject();
        Assert.Equal("3", RequiredString(shopItem, "shop_category"));
        Assert.Equal("1002", RequiredString(shopItem, "use_item_type"));
        Assert.Equal("0", RequiredString(shopItem, "use_item_id"));
        Assert.Equal(
            offer.OrdinaryCoinPrice.ToString(CultureInfo.InvariantCulture),
            RequiredString(shopItem, "use_item_price"));

        var assets = await factory.Services
            .GetRequiredService<IPlayerAssetTransactionStore>()
            .GetAssetsAsync(userId, CancellationToken.None);
        Assert.Equal(0, assets.FreeCoin);
        Assert.Contains(assets.Items, item => item is { Amount: 1 } &&
            item.ItemId == offer.RewardItemId);
    }

    [Fact]
    public async Task DailyShopPurchaseUsesThePlayerSpecificPublishedDailyOffer()
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api");
        var userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);
        await GrantOrdinaryCoinAsync(userId, 100);

        var list = await protocol.PostEncryptedAsync(
            "/api/shop/list",
            session.CryptoKey,
            new JsonObject { ["shop_categories"] = new JsonArray(2) },
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.OK, list.StatusCode);
        var offer = protocol.DecryptResponseBody(list, session.CryptoKey)["daily_shop"]!["items"]![0]!
            .AsObject();
        var offerId = int.Parse(
            RequiredString(offer, "daily_shop_item_id"),
            CultureInfo.InvariantCulture);
        var cost = long.Parse(
            RequiredString(offer, "use_ordinary_coin"),
            CultureInfo.InvariantCulture);
        var rewardItemId = long.Parse(RequiredString(offer, "sale_any_id"), CultureInfo.InvariantCulture);

        var purchase = await BuyAsync(protocol, "/api", session, 2, offerId, 1);

        Assert.Equal(HttpStatusCode.OK, purchase.StatusCode);
        var purchaseBody = protocol.DecryptResponseBody(purchase, session.CryptoKey);
        Assert.Equal("2", RequiredString(purchaseBody, "shop_category"));
        AssertPurchaseResponseShape(purchaseBody, "daily_item");
        var assets = await factory.Services
            .GetRequiredService<IPlayerAssetTransactionStore>()
            .GetAssetsAsync(userId, CancellationToken.None);
        Assert.Equal(100 - cost, assets.OrdinaryCoin);
        Assert.Contains(assets.Items, item => item is { Amount: 1 } && item.ItemId == rewardItemId);
    }

    [Fact]
    public async Task NormalShopRejectsInsufficientCoinAndUnpublishedItemsInChinese()
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api");

        var insufficient = await BuyAsync(protocol, "/api", session, 1, 810001, 1);
        Assert.Equal(HttpStatusCode.BadRequest, insufficient.StatusCode);
        Assert.Equal(
            "normal_shop_insufficient_coin",
            RequiredString(insufficient.Envelope["error"]!.AsObject(), "code"));
        Assert.Contains(
            "普通金币不足",
            RequiredString(insufficient.Envelope["error"]!.AsObject(), "mes"));

        var itemOffer = new NormalShopCatalog().GetItemOffers()[0];
        var insufficientFree = await BuyAsync(
            protocol,
            "/api",
            session,
            NormalShopCatalog.ItemShopCategory,
            itemOffer.ShopItemId,
            1);
        Assert.Equal(HttpStatusCode.BadRequest, insufficientFree.StatusCode);
        Assert.Equal(
            "normal_shop_insufficient_free_coin",
            RequiredString(insufficientFree.Envelope["error"]!.AsObject(), "code"));
        Assert.Contains(
            "免费宝珠不足",
            RequiredString(insufficientFree.Envelope["error"]!.AsObject(), "mes"));

        var unpublished = await BuyAsync(protocol, "/api", session, 1, 810099, 1);
        Assert.Equal(HttpStatusCode.BadRequest, unpublished.StatusCode);
        Assert.Equal(
            "normal_shop_item_unavailable",
            RequiredString(unpublished.Envelope["error"]!.AsObject(), "code"));
        Assert.Contains(
            "当前未上架",
            RequiredString(unpublished.Envelope["error"]!.AsObject(), "mes"));
    }

    [Fact]
    public async Task NormalShopImmediateTransportRetryReturnsTheStoredFirstResponse()
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api0000");
        var userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);
        await GrantOrdinaryCoinAsync(userId, 100);

        var first = await BuyAsync(protocol, "/api0000", session, 1, 810001, 1);
        var replay = await BuyAsync(protocol, "/api0000", session, 1, 810001, 1);

        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        Assert.Equal(
            protocol.DecryptResponseBody(first, session.CryptoKey).ToJsonString(),
            protocol.DecryptResponseBody(replay, session.CryptoKey).ToJsonString());
        var assets = await factory.Services
            .GetRequiredService<IPlayerAssetTransactionStore>()
            .GetAssetsAsync(userId, CancellationToken.None);
        Assert.Equal(80, assets.OrdinaryCoin);
        Assert.Contains(assets.Items, item => item is { ItemId: 3000001, Amount: 1 });
    }

    [Fact]
    public async Task NormalShopOperationIdReplaysPermanentlyAndRejectsChangedPurchases()
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api");
        var userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);
        await GrantOrdinaryCoinAsync(userId, 100);
        var now = new DateTimeOffset(2026, 8, 27, 12, 0, 0, TimeSpan.Zero);
        var flow = CreateTimedFlow(() => now);
        var player = await factory.Services.GetRequiredService<IPlayerStore>()
            .GetByUserIdAsync(userId, CancellationToken.None)
            ?? throw new InvalidOperationException("Expected the authenticated test player.");
        const string operationId = "normal-shop-operation-001";

        var first = await flow.BuyAsync(
            ShopRequest(session, player, 1, 810001, 1) with { OperationId = operationId },
            CancellationToken.None);
        now += NormalShopCatalog.TransportReplayWindow + TimeSpan.FromDays(1);
        var replay = await flow.BuyAsync(
            ShopRequest(session, player, 1, 810001, 1) with { OperationId = operationId },
            CancellationToken.None);
        var conflict = await Assert.ThrowsAsync<ProtocolException>(() => flow.BuyAsync(
            ShopRequest(session, player, 1, 810001, 2) with { OperationId = operationId },
            CancellationToken.None));

        Assert.Equal(first.Body.ToJsonString(), replay.Body.ToJsonString());
        Assert.Equal("normal_shop_operation_conflict", conflict.Code);
        Assert.Contains("操作编号", conflict.Message);
        var assets = await factory.Services
            .GetRequiredService<IPlayerAssetTransactionStore>()
            .GetAssetsAsync(userId, CancellationToken.None);
        Assert.Equal(80, assets.OrdinaryCoin);
        Assert.Contains(assets.Items, item => item is { ItemId: 3000001, Amount: 1 });
    }

    [Fact]
    public async Task NormalShopOperationIdPersistsInsufficientCoinFailure()
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api");
        var userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);
        var now = new DateTimeOffset(2026, 8, 27, 12, 0, 0, TimeSpan.Zero);
        var flow = CreateTimedFlow(() => now);
        var player = await factory.Services.GetRequiredService<IPlayerStore>()
            .GetByUserIdAsync(userId, CancellationToken.None)
            ?? throw new InvalidOperationException("Expected the authenticated test player.");
        const string operationId = "normal-shop-insufficient-001";

        var firstFailure = await Assert.ThrowsAsync<ProtocolException>(() => flow.BuyAsync(
            ShopRequest(session, player, 1, 810001, 1) with { OperationId = operationId },
            CancellationToken.None));
        await GrantOrdinaryCoinAsync(userId, 100);
        now += NormalShopCatalog.TransportReplayWindow + TimeSpan.FromDays(1);
        var replayedFailure = await Assert.ThrowsAsync<ProtocolException>(() => flow.BuyAsync(
            ShopRequest(session, player, 1, 810001, 1) with { OperationId = operationId },
            CancellationToken.None));
        var laterPurchase = await flow.BuyAsync(
            ShopRequest(session, player, 1, 810001, 1) with
            {
                OperationId = "normal-shop-insufficient-002"
            },
            CancellationToken.None);

        Assert.Equal("normal_shop_insufficient_coin", firstFailure.Code);
        Assert.Equal(firstFailure.Code, replayedFailure.Code);
        Assert.Equal("1", RequiredString(laterPurchase.Body, "shop_category"));
        var assets = await factory.Services
            .GetRequiredService<IPlayerAssetTransactionStore>()
            .GetAssetsAsync(userId, CancellationToken.None);
        Assert.Equal(80, assets.OrdinaryCoin);
        Assert.Contains(assets.Items, item => item is { ItemId: 3000001, Amount: 1 });
    }

    [Fact]
    public async Task DailyShopOperationIdReplaysTheFirstPurchaseAcrossServerDates()
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api");
        var userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);
        await GrantOrdinaryCoinAsync(userId, 200);
        var now = new DateTimeOffset(2026, 8, 27, 12, 0, 0, TimeSpan.Zero);
        var flow = CreateTimedFlow(() => now);
        var player = await factory.Services.GetRequiredService<IPlayerStore>()
            .GetByUserIdAsync(userId, CancellationToken.None)
            ?? throw new InvalidOperationException("Expected the authenticated test player.");
        var update = await flow.DailyUpdateAsync(
            DailyUpdateRequest(session, player),
            CancellationToken.None);
        var itemId = int.Parse(
            RequiredString(
                update.Body["daily_shop"]!["items"]![0]!.AsObject(),
                "daily_shop_item_id"),
            CultureInfo.InvariantCulture);
        const string operationId = "daily-shop-operation-001";

        var first = await flow.BuyAsync(
            ShopRequest(session, player, 2, itemId, 1) with { OperationId = operationId },
            CancellationToken.None);
        now += TimeSpan.FromDays(1);
        var replay = await flow.BuyAsync(
            ShopRequest(session, player, 2, itemId, 1) with { OperationId = operationId },
            CancellationToken.None);

        Assert.Equal(first.Body.ToJsonString(), replay.Body.ToJsonString());
        var assets = await factory.Services
            .GetRequiredService<IPlayerAssetTransactionStore>()
            .GetAssetsAsync(userId, CancellationToken.None);
        var offer = new NormalShopCatalog().FindDailyCandidate(itemId)
            ?? throw new InvalidOperationException("Expected the selected daily offer.");
        Assert.Equal(200 - offer.OrdinaryCoinPrice, assets.OrdinaryCoin);
        Assert.Contains(
            assets.Items,
            item => item is { Amount: 1 } && item.ItemId == offer.RewardItemId);
    }

    [Fact]
    public async Task NormalShopOperationIdPersistsUnavailableAndLimitFailures()
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api");
        var userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);
        await GrantOrdinaryCoinAsync(userId, 500);
        var now = new DateTimeOffset(2026, 8, 27, 12, 0, 0, TimeSpan.Zero);
        var flow = CreateTimedFlow(() => now);
        var player = await factory.Services.GetRequiredService<IPlayerStore>()
            .GetByUserIdAsync(userId, CancellationToken.None)
            ?? throw new InvalidOperationException("Expected the authenticated test player.");

        var unavailable = await Assert.ThrowsAsync<ProtocolException>(() => flow.BuyAsync(
            ShopRequest(session, player, 1, 899999, 1) with
            {
                OperationId = "normal-shop-unavailable-001"
            },
            CancellationToken.None));
        now += TimeSpan.FromDays(1);
        var unavailableReplay = await Assert.ThrowsAsync<ProtocolException>(() => flow.BuyAsync(
            ShopRequest(session, player, 1, 899999, 1) with
            {
                OperationId = "normal-shop-unavailable-001"
            },
            CancellationToken.None));

        await flow.BuyAsync(
            ShopRequest(session, player, 1, 810001, 5),
            CancellationToken.None);
        now += NormalShopCatalog.TransportReplayWindow + TimeSpan.FromSeconds(1);
        var limit = await Assert.ThrowsAsync<ProtocolException>(() => flow.BuyAsync(
            ShopRequest(session, player, 1, 810001, 1) with
            {
                OperationId = "normal-shop-limit-001"
            },
            CancellationToken.None));
        now += TimeSpan.FromDays(1);
        var limitReplay = await Assert.ThrowsAsync<ProtocolException>(() => flow.BuyAsync(
            ShopRequest(session, player, 1, 810001, 1) with
            {
                OperationId = "normal-shop-limit-001"
            },
            CancellationToken.None));

        Assert.Equal("normal_shop_item_unavailable", unavailable.Code);
        Assert.Equal(unavailable.Code, unavailableReplay.Code);
        Assert.Equal("normal_shop_purchase_limit_reached", limit.Code);
        Assert.Equal(limit.Code, limitReplay.Code);
    }

    [Fact]
    public async Task NormalShopAllowsLaterRepeatButEnforcesTheIndependentPlayerLimit()
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api");
        var userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);
        await GrantOrdinaryCoinAsync(userId, 200);
        var now = new DateTimeOffset(2026, 8, 27, 12, 0, 0, TimeSpan.Zero);
        var flow = CreateTimedFlow(() => now);
        var player = await factory.Services.GetRequiredService<IPlayerStore>()
            .GetByUserIdAsync(userId, CancellationToken.None)
            ?? throw new InvalidOperationException("Expected the authenticated test player.");

        var first = await flow.BuyAsync(
            ShopRequest(session, player, 1, 810001, 4),
            CancellationToken.None);
        Assert.Equal("1", RequiredString(first.Body, "shop_category"));

        now += NormalShopCatalog.TransportReplayWindow + TimeSpan.FromSeconds(1);
        var later = await flow.BuyAsync(
            ShopRequest(session, player, 1, 810001, 1),
            CancellationToken.None);
        Assert.Equal("1", RequiredString(later.Body, "shop_category"));

        now += NormalShopCatalog.TransportReplayWindow + TimeSpan.FromSeconds(1);
        var limit = await Assert.ThrowsAsync<ProtocolException>(() => flow.BuyAsync(
            ShopRequest(session, player, 1, 810001, 1),
            CancellationToken.None));
        Assert.Equal("normal_shop_purchase_limit_reached", limit.Code);
        Assert.Contains("个人购买上限", limit.Message);
    }

    [Fact]
    public async Task DailyShopPurchaseUsesPersistedOfferAndEnforcesDailyLimit()
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api");
        var userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);
        var now = new DateTimeOffset(2026, 8, 27, 12, 0, 0, TimeSpan.Zero);
        var flow = CreateTimedFlow(() => now);
        var player = await factory.Services.GetRequiredService<IPlayerStore>()
            .GetByUserIdAsync(userId, CancellationToken.None)
            ?? throw new InvalidOperationException("Expected the authenticated test player.");

        var update = await flow.DailyUpdateAsync(
            DailyUpdateRequest(session, player),
            CancellationToken.None);
        var dailyItem = update.Body["daily_shop"]!["items"]![0]!.AsObject();
        var itemId = int.Parse(
            RequiredString(dailyItem, "daily_shop_item_id"),
            CultureInfo.InvariantCulture);
        var offer = new NormalShopCatalog().FindDailyCandidate(itemId)!;
        await GrantOrdinaryCoinAsync(userId, offer.OrdinaryCoinPrice * (offer.PlayerLimit + 1L));

        var purchased = await flow.BuyAsync(
            ShopRequest(session, player, 2, itemId, offer.PlayerLimit),
            CancellationToken.None);
        AssertPurchaseResponseShape(purchased.Body, "daily_item");
        Assert.Equal(
            ProtocolTime.Format(now),
            RequiredString(purchased.Body["daily_item"]!.AsObject(), "last_purchase_date"));
        Assert.Equal(new DateTime(2026, 8, 28, 6, 0, 0),
            ParseNativeShopDate(purchased.Body["daily_item"]!.AsObject(), "expired_time"));

        now += NormalShopCatalog.TransportReplayWindow + TimeSpan.FromSeconds(1);
        var limit = await Assert.ThrowsAsync<ProtocolException>(() => flow.BuyAsync(
            ShopRequest(session, player, 2, itemId, 1),
            CancellationToken.None));
        Assert.Equal("normal_shop_purchase_limit_reached", limit.Code);
        Assert.Contains("个人购买上限", limit.Message);
    }

    [Fact]
    public async Task DailyShopSnapshotAndLimitChangeAtBeijingFiveInTheMorning()
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api");
        var userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);
        var now = new DateTimeOffset(2026, 8, 26, 20, 59, 59, TimeSpan.Zero);
        var flow = CreateTimedFlow(() => now);
        var player = await factory.Services.GetRequiredService<IPlayerStore>()
            .GetByUserIdAsync(userId, CancellationToken.None)
            ?? throw new InvalidOperationException("Expected the authenticated test player.");
        var catalog = new NormalShopCatalog();
        var beforeDate = ShopBusinessCalendar.GetBusinessDate(now);
        var afterDate = ShopBusinessCalendar.GetBusinessDate(now.AddSeconds(1));
        var beforeOffers = catalog.CreateDailyOfferSet(userId, beforeDate);
        var afterOffers = catalog.CreateDailyOfferSet(userId, afterDate);
        var sharedItemId = beforeOffers.Select(offer => offer.ShopItemId)
            .Intersect(afterOffers.Select(offer => offer.ShopItemId))
            .First();
        var offer = catalog.FindDailyCandidate(sharedItemId)
            ?? throw new InvalidOperationException("Expected the shared daily offer.");
        await GrantOrdinaryCoinAsync(userId, offer.OrdinaryCoinPrice * (offer.PlayerLimit * 2L + 1));

        var beforeUpdate = await flow.DailyUpdateAsync(
            DailyUpdateRequest(session, player),
            CancellationToken.None);
        Assert.Equal(
            beforeOffers.Select(entry => entry.ShopItemId),
            RequiredSection(beforeUpdate.Body, "daily_shop")["items"]!.AsArray()
                .Select(item => int.Parse(
                    RequiredString(item!.AsObject(), "daily_shop_item_id"),
                    CultureInfo.InvariantCulture)));
        var first = await flow.BuyAsync(
            ShopRequest(session, player, 2, sharedItemId, offer.PlayerLimit),
            CancellationToken.None);

        Assert.Equal(new DateTime(2026, 8, 27, 6, 0, 0),
            ParseNativeShopDate(RequiredSection(beforeUpdate.Body, "daily_shop")
                ["user_limit_items"]![0]!.AsObject(), "expired_time"));

        now = now.AddSeconds(1);
        var afterUpdate = await flow.DailyUpdateAsync(
            DailyUpdateRequest(session, player),
            CancellationToken.None);
        Assert.Equal(new DateTime(2026, 8, 28, 6, 0, 0),
            ParseNativeShopDate(RequiredSection(afterUpdate.Body, "daily_shop")
                ["user_limit_items"]![0]!.AsObject(), "expired_time"));
        Assert.Equal(
            afterOffers.Select(entry => entry.ShopItemId),
            RequiredSection(afterUpdate.Body, "daily_shop")["items"]!.AsArray()
                .Select(item => int.Parse(
                    RequiredString(item!.AsObject(), "daily_shop_item_id"),
                    CultureInfo.InvariantCulture)));
        var boundaryReplay = await flow.BuyAsync(
            ShopRequest(session, player, 2, sharedItemId, offer.PlayerLimit),
            CancellationToken.None);
        Assert.Equal(first.Body.ToJsonString(), boundaryReplay.Body.ToJsonString());

        now += NormalShopCatalog.TransportReplayWindow + TimeSpan.FromSeconds(1);
        await flow.BuyAsync(
            ShopRequest(session, player, 2, sharedItemId, offer.PlayerLimit),
            CancellationToken.None);

        now += NormalShopCatalog.TransportReplayWindow + TimeSpan.FromSeconds(1);
        var limit = await Assert.ThrowsAsync<ProtocolException>(() => flow.BuyAsync(
            ShopRequest(session, player, 2, sharedItemId, 1),
            CancellationToken.None));

        Assert.Equal("normal_shop_purchase_limit_reached", limit.Code);
        var assets = await factory.Services
            .GetRequiredService<IPlayerAssetTransactionStore>()
            .GetAssetsAsync(userId, CancellationToken.None);
        Assert.Equal(offer.OrdinaryCoinPrice, assets.OrdinaryCoin);
        Assert.Contains(
            assets.Items,
            item => item.ItemId == offer.RewardItemId &&
                item.Amount == offer.RewardAmount * offer.PlayerLimit * 2L);
    }

    [Fact]
    public async Task NormalShopLimitResetsAtBeijingTuesdayFiveAndKeepsBoundaryReplay()
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api");
        var userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);
        await GrantOrdinaryCoinAsync(userId, 220);
        var now = new DateTimeOffset(2026, 8, 31, 20, 59, 59, TimeSpan.Zero);
        var flow = CreateTimedFlow(() => now);
        var player = await factory.Services.GetRequiredService<IPlayerStore>()
            .GetByUserIdAsync(userId, CancellationToken.None)
            ?? throw new InvalidOperationException("Expected the authenticated test player.");

        var first = await flow.BuyAsync(
            ShopRequest(session, player, 1, 810001, 5),
            CancellationToken.None);
        now = new DateTimeOffset(2026, 8, 31, 21, 0, 0, TimeSpan.Zero);
        var boundaryReplay = await flow.BuyAsync(
            ShopRequest(session, player, 1, 810001, 5),
            CancellationToken.None);
        Assert.Equal(first.Body.ToJsonString(), boundaryReplay.Body.ToJsonString());

        now += NormalShopCatalog.TransportReplayWindow + TimeSpan.FromSeconds(1);
        await flow.BuyAsync(
            ShopRequest(session, player, 1, 810001, 5),
            CancellationToken.None);
        now += NormalShopCatalog.TransportReplayWindow + TimeSpan.FromSeconds(1);
        var limit = await Assert.ThrowsAsync<ProtocolException>(() => flow.BuyAsync(
            ShopRequest(session, player, 1, 810001, 1),
            CancellationToken.None));

        Assert.Equal("normal_shop_purchase_limit_reached", limit.Code);
        var assets = await factory.Services
            .GetRequiredService<IPlayerAssetTransactionStore>()
            .GetAssetsAsync(userId, CancellationToken.None);
        Assert.Equal(20, assets.OrdinaryCoin);
        Assert.Contains(
            assets.Items,
            item => item is { ItemId: 3000001, Amount: 10 });
    }

    private static DateTime ParseNativeShopDate(JsonObject row, string field) =>
        DateTime.ParseExact(RequiredString(row, field), "yyyy-MM-dd HH:mm:ss",
            CultureInfo.InvariantCulture, DateTimeStyles.None);

    private static void AssertNativePermanentPeriod(JsonObject item)
    {
        // Native detail/countdown code parses these even when period display is off.
        // TimeConversionHelper.IsNotLimitedTime recognizes this exact end date.
        var starts = ParseNativeShopDate(item, "period_start_time");
        var ends = ParseNativeShopDate(item, "period_end_time");
        Assert.True(starts < new DateTime(2019, 12, 30));
        Assert.Equal(new DateTime(2037, 12, 31, 23, 59, 59), ends);
        Assert.Equal("0", RequiredString(item, "public_period_view_type"));
    }

    private ShopFlowService CreateTimedFlow(Func<DateTimeOffset> utcNow) =>
        new(
            factory.Services.GetRequiredService<IPlayerStore>(),
            factory.Services.GetRequiredService<IEventReleaseStore>(),
            factory.Services.GetRequiredService<IEventShopStore>(),
            factory.Services.GetRequiredService<IOptions<PublicBetaOptions>>(),
            factory.Services.GetRequiredService<IOptions<LostFlagOptions>>(),
            factory.Services.GetRequiredService<IPlayerAssetTransactionStore>(),
            factory.Services.GetRequiredService<IConfiguration>(),
            factory.Services.GetRequiredService<ContentReleaseRequestSnapshotAccessor>(),
            factory.Services.GetRequiredService<RecoveredEventCatalog>(),
            factory.Services.GetRequiredService<EventNativeCombatDependencyLedgerCatalog>(),
            factory.Services.GetRequiredService<EquipmentProtocolProjection>(),
            factory.Services.GetRequiredService<IPlayerStaminaReader>(),
            utcNow);

    private static ProtocolRequest ShopRequest(
        SessionCredentials session,
        PlayerRecord player,
        int shopCategory,
        int shopItemId,
        int purchaseNum) =>
        new(
            new ProtocolHeader
            {
                UserId = session.UserId,
                AccessToken = session.AccessToken,
                SessionId = session.SessionId,
                CryptoKey = session.CryptoKey
            },
            new JsonObject
            {
                ["shop_category"] = shopCategory,
                ["shop_item_id"] = shopItemId,
                ["purchase_num"] = purchaseNum
            },
            IsEncrypted: true,
            EncryptionKey: session.CryptoKey,
            Player: player);

    private static ProtocolRequest DailyUpdateRequest(
        SessionCredentials session,
        PlayerRecord player) =>
        new(
            new ProtocolHeader
            {
                UserId = session.UserId,
                AccessToken = session.AccessToken,
                SessionId = session.SessionId,
                CryptoKey = session.CryptoKey
            },
            new JsonObject(),
            IsEncrypted: true,
            EncryptionKey: session.CryptoKey,
            Player: player);

    private static Task<ProtocolHttpResponse> BuyAsync(
        ProtocolTestClient protocol,
        string prefix,
        SessionCredentials session,
        int shopCategory,
        int shopItemId,
        int purchaseNum) =>
        protocol.PostEncryptedAsync(
            $"{prefix}/shop/buy_item",
            session.CryptoKey,
            new JsonObject
            {
                ["shop_category"] = shopCategory,
                ["shop_item_id"] = shopItemId,
                ["purchase_num"] = purchaseNum
            },
            session.UserId,
            session.AccessToken,
            session.SessionId);

    private async Task GrantOrdinaryCoinAsync(long userId, long amount)
    {
        var key = $"normal-shop-test-grant:{Guid.NewGuid():N}";
        var result = await factory.Services
            .GetRequiredService<IPlayerAssetTransactionStore>()
            .TransactAsync(
                new PlayerAssetTransactionCommand(
                    userId,
                    key,
                    key,
                    "normal_shop_test",
                    0,
                    [new PlayerAssetMutation(
                        NormalShopCatalog.OrdinaryCoinAssortmentType,
                        0,
                        amount)],
                    "{}",
                    DateTimeOffset.UtcNow),
                CancellationToken.None);
        Assert.Equal(PlayerAssetTransactionStatus.Completed, result.Status);
    }

    private async Task GrantFreeCoinAsync(long userId, long amount)
    {
        var key = $"normal-shop-test-free-coin:{Guid.NewGuid():N}";
        var result = await factory.Services
            .GetRequiredService<IPlayerAssetTransactionStore>()
            .TransactAsync(
                new PlayerAssetTransactionCommand(
                    userId,
                    key,
                    key,
                    "normal_shop_test",
                    0,
                    [new PlayerAssetMutation(
                        NormalShopCatalog.FreePreciousCoinAssortmentType,
                        NormalShopCatalog.FreePreciousCoinAssetId,
                        amount)],
                    "{}",
                    DateTimeOffset.UtcNow),
                CancellationToken.None);
        Assert.Equal(PlayerAssetTransactionStatus.Completed, result.Status);
    }

    private static async Task PublishEventShopContentReleaseAsync(
        IContentReleaseStore releases,
        Guid activityRevisionId,
        Guid shopRevisionId,
        DateTimeOffset createdAtUtc)
    {
        var draft = await releases.CreateDraftAsync(
            new ContentReleaseSnapshot(
                $"event-shop-gate-{Guid.NewGuid():N}",
                "client-test",
                "master-test",
                "resource-test",
                "translation-test",
                MainlineReleaseCatalog.Revision,
                activityRevisionId.ToString("D"),
                GachaOptions.AlphaRevision,
                ShopReleaseRevisionBundle.Create(shopRevisionId),
                MissionReleaseCatalog.Revision,
                RewardReleaseCatalog.Revision),
            "test-operator",
            createdAtUtc,
            CancellationToken.None);
        await releases.AdvanceAsync(
            draft.RevisionId,
            ContentReleaseState.Imported,
            "test-operator",
            createdAtUtc.AddSeconds(1),
            null,
            null,
            CancellationToken.None);
        await releases.AdvanceAsync(
            draft.RevisionId,
            ContentReleaseState.ResourceComplete,
            "test-operator",
            createdAtUtc.AddSeconds(2),
            new ContentReleaseEvidence(
                "event-shop-gate/resources",
                createdAtUtc.AddSeconds(2)),
            null,
            CancellationToken.None);
        await releases.AdvanceAsync(
            draft.RevisionId,
            ContentReleaseState.ProtocolVerified,
            "test-operator",
            createdAtUtc.AddSeconds(3),
            null,
            new ContentReleaseEvidence(
                "event-shop-gate/protocol",
                createdAtUtc.AddSeconds(3)),
            CancellationToken.None);
        await releases.PublishAsync(
            draft.RevisionId,
            "test-publisher",
            createdAtUtc.AddSeconds(4),
            CancellationToken.None);
    }

    private static JsonObject RequiredSection(JsonObject body, string propertyName) =>
        body[propertyName]?.AsObject()
        ?? throw new InvalidOperationException($"Expected '{propertyName}' section.");

    private static void AssertPurchaseResponseShape(
        JsonObject body,
        string populatedProperty)
    {
        // Durable purchase snapshots are stored before the common endpoint adds
        // opened_event_ids; this helper also validates those stored snapshots.
        Assert.Equal(8, body.Count - (body.ContainsKey("opened_event_ids") ? 1 : 0));
        if (body.ContainsKey("opened_event_ids")) Assert.IsType<JsonArray>(body["opened_event_ids"]);
        Assert.True(body.ContainsKey("shop_item"));
        Assert.True(body.ContainsKey("daily_item"));
        Assert.True(body.ContainsKey("event_item"));
        Assert.True(body.ContainsKey("shop_category"));
        Assert.NotNull(body[populatedProperty]);
        Assert.True(JsonNode.DeepEquals(body[populatedProperty], body["shop_item"]));
        Assert.NotNull(body["shop_item"]!["sale_any_type"]);
        Assert.NotNull(body["user_status"]);
        Assert.NotNull(body["user_deposit_amount"]);
        Assert.NotNull(body["user_items"]);
        Assert.NotNull(body["user_treasures"]);
        if (populatedProperty == "shop_item")
            AssertNativePermanentPeriod(body[populatedProperty]!.AsObject());
    }

    private static void AssertEmptySection(JsonObject body, string propertyName)
    {
        var section = RequiredSection(body, propertyName);
        Assert.Empty(section["items"]!.AsArray());
        Assert.Empty(section["user_limit_items"]!.AsArray());
        Assert.Empty(section["enable_item_ids"]!.AsArray());
    }

    private static void AssertMikujiRejection(
        ProtocolTestClient protocol, SessionCredentials session, ProtocolHttpResponse response, string reason)
    {
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var error = response.Envelope["error"]!.AsObject();
        Assert.Equal("4200", error["code"]!.ToString());
        Assert.Equal(reason, error["reason"]!.ToString());
        Assert.Equal("御签兑换未完成", error["cap"]!.ToString());
        Assert.False(string.IsNullOrWhiteSpace(error["mes"]!.ToString()));
        Assert.Null(error["debug"]);
        var button = Assert.Single(error["btns"]!.AsArray())!;
        Assert.Equal("50", button["type"]!.ToString());
        Assert.Equal("", button["url"]!.ToString());
        var body = protocol.DecryptResponseBody(response, session.CryptoKey);
        Assert.Equal(reason, body["lostflag_error_reason"]!.ToString());
        Assert.Single(body);
    }

    private static async Task<SessionCredentials> EstablishSessionAsync(
        ProtocolTestClient protocol,
        string prefix)
    {
        var uuid = $"shop-{Guid.NewGuid():N}";
        var auth = await protocol.PostEncryptedAsync(
            $"{prefix}/user/auth",
            ProtocolCrypto.FixedKey,
            new JsonObject { ["uuid"] = uuid });
        Assert.Equal(HttpStatusCode.OK, auth.StatusCode);
        var authBody = protocol.DecryptResponseBody(auth, ProtocolCrypto.FixedKey);
        var userId = RequiredString(authBody, "user_id");
        var cryptoKey = RequiredString(authBody, "crypto_key");
        var accessToken = RequiredString(auth.Envelope["header"]!.AsObject(), "access_token");

        var login = await protocol.PostEncryptedAsync(
            $"{prefix}/user/login",
            cryptoKey,
            new JsonObject { ["uuid"] = uuid },
            userId,
            accessToken);
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        var loginBody = protocol.DecryptResponseBody(login, cryptoKey);

        return new SessionCredentials(
            userId,
            cryptoKey,
            RequiredString(login.Envelope["header"]!.AsObject(), "access_token"),
            RequiredString(loginBody["user_login"]!.AsObject(), "session_id"));
    }

    private static string RequiredString(JsonObject objectNode, string propertyName) =>
        objectNode[propertyName]?.GetValue<string>()
        ?? throw new InvalidOperationException($"Expected '{propertyName}' to be a string.");

    private sealed record SessionCredentials(
        string UserId,
        string CryptoKey,
        string AccessToken,
        string SessionId);
}
