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
using Npgsql;
using Xunit;

namespace LostFlag.Server.Tests;

/// <summary>
/// The 木札 counter against a real database. The catalog tests prove the shelf
/// is the approved one; these prove the two routes the client actually calls
/// move the ledger exactly once and answer in the shape
/// ShopListResponseData / ShopBuyItemResponseData parse.
/// </summary>
public sealed partial class PostgresMiniGameShopEndpointIntegrationTests
{
    private const string LedgerSourceKind = "koikoi_shop";

    private static readonly KoikoiMasterCatalog Master =
        KoikoiMasterCatalog.LoadFromContentRoot(ServerContentRoot);

    private static readonly KoikoiShopCatalog Shop = KoikoiShopCatalog.LoadEmbedded(Master);

    /// <summary>
    /// The three pieces every account is handed on first entry. They stay on the
    /// shelf but can never be bought, so every count below is measured against
    /// this set rather than against the raw offer count.
    /// </summary>
    private static readonly IReadOnlySet<long> StarterItems = Master.DefaultItems
        .Where(grant => grant.AssortmentType == KoikoiMasterCatalog.ItemAssortmentType &&
            grant.Amount > 0)
        .Select(grant => grant.AssetId)
        .ToHashSet();

    private static readonly IReadOnlyList<KoikoiShopOffer> Purchasable = Shop.Offers
        .Where(offer => !StarterItems.Contains(offer.ItemId))
        .ToArray();

    /// <summary>
    /// 木札 that come with the same starter assortment group. The account is
    /// seeded on its first mini-game call, not at sign-up, so every balance below
    /// is reached by priming the account first and then topping up the
    /// difference rather than by assuming a fresh account starts at zero.
    /// </summary>
    private static readonly long StarterPoints = Master.DefaultItems
        .Where(grant => grant.AssortmentType == KoikoiMasterCatalog.MinigamePointAssortmentType)
        .Sum(grant => (long)grant.Amount);

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task TutorialCheckpointRestoresNativeManagerAfterReentryAndApplicationRebuild(string prefix)
    {
        await using var scope = await PostgresMiniGameShopScope.CreateAsync();
        SessionCredentials session;
        using (var app = scope.CreateFactory())
        {
            using var client = app.CreateClient();
            var protocol = new ProtocolTestClient(client);
            session = await EstablishSessionAsync(protocol, prefix);
            JsonObject? firstCheckpointResponse = null;
            var firstOperation = $"koikoi-tutorial-{Guid.NewGuid():N}";
            foreach (var (checkpoint, expected) in new[] { (0, 0), (1, 1), (2, 2), (1, 2), (0, 2) })
            {
                var response = await protocol.PostEncryptedAsync($"{prefix}/minigamekoikoi/checkpoint",
                    session.CryptoKey, new JsonObject { ["tutorial_type"] = 1, ["checkpoint"] = checkpoint },
                    session.UserId, session.AccessToken, session.SessionId,
                    operationId: firstCheckpointResponse is null && checkpoint == 1 ? firstOperation : null);
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                AssertTutorial(protocol.DecryptResponseBody(response, session.CryptoKey), expected);
                if (firstCheckpointResponse is null && checkpoint == 1)
                    firstCheckpointResponse = protocol.DecryptResponseBody(response, session.CryptoKey);
            }
            var replay = await protocol.PostEncryptedAsync($"{prefix}/minigamekoikoi/checkpoint",
                session.CryptoKey, new JsonObject { ["tutorial_type"] = 1, ["checkpoint"] = 1 },
                session.UserId, session.AccessToken, session.SessionId, operationId: firstOperation);
            Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
            Assert.Equal(firstCheckpointResponse!.ToJsonString(),
                protocol.DecryptResponseBody(replay, session.CryptoKey).ToJsonString());
        }

        using var rebuilt = scope.CreateFactory();
        using var rebuiltClient = rebuilt.CreateClient();
        var resumed = new ProtocolTestClient(rebuiltClient);
        var newSession = await EstablishSessionAsync(resumed, prefix, session.DeviceUuid);
        Assert.Equal(session.UserId, newSession.UserId);
        foreach (var route in new[] { "user/preload", "minigamekoikoi/top", "minigamekoikoi/retire" })
        {
            var response = await resumed.PostEncryptedAsync($"{prefix}/{route}", newSession.CryptoKey,
                new JsonObject(), newSession.UserId, newSession.AccessToken, newSession.SessionId);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            AssertTutorial(resumed.DecryptResponseBody(response, newSession.CryptoKey), 2);
        }
        // One starter transaction contains several asset ledger rows.
        await using var connection = new NpgsqlConnection(scope.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "SELECT COUNT(*) FROM player_asset_transactions WHERE user_id=@user AND source_kind='koikoi';", connection);
        command.Parameters.AddWithValue("user", long.Parse(session.UserId));
        Assert.Equal(1L, (long)(await command.ExecuteScalarAsync())!);
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task TutorialCheckpointRejectsWrongTutorialAndLocalCursorWithoutChangingProgress(string prefix)
    {
        await using var scope = await PostgresMiniGameShopScope.CreateAsync();
        using var app = scope.CreateFactory();
        using var client = app.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);
        foreach (var (tutorial, checkpoint) in new[] { (0, 2), (2, 2), (1, -1), (1, 3), (1, 5100), (1, 6000) })
        {
            var response = await protocol.PostEncryptedAsync($"{prefix}/minigamekoikoi/checkpoint",
                session.CryptoKey, new JsonObject { ["tutorial_type"] = tutorial, ["checkpoint"] = checkpoint },
                session.UserId, session.AccessToken, session.SessionId);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Equal("invalid_koikoi_checkpoint", response.Envelope["error"]!["code"]!.GetValue<string>());
        }
        var top = await protocol.PostEncryptedAsync($"{prefix}/minigamekoikoi/top", session.CryptoKey,
            new JsonObject(), session.UserId, session.AccessToken, session.SessionId);
        Assert.Equal(HttpStatusCode.OK, top.StatusCode);
        AssertTutorial(protocol.DecryptResponseBody(top, session.CryptoKey), 0);
    }

    private static void AssertTutorial(JsonObject body, int checkpoint)
    {
        Assert.Equal("1", body["user_sub_tutorial"]!["tutorial_type"]!.GetValue<string>());
        Assert.Equal(Text(checkpoint), body["user_sub_tutorial"]!["checkpoint"]!.GetValue<string>());
        Assert.Equal("", body["user_sub_tutorial"]!["finished_time"]!.GetValue<string>());
        Assert.Equal(Text(checkpoint), body["user_koikoi_status"]!["koikoi_tutorial_status"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task HomeMediaGrantsSurviveKoiKoiEntryShopAndSettings(string prefix)
    {
        await using var scope = await PostgresMiniGameShopScope.CreateAsync();
        using var factory = scope.CreateFactory();
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);
        var playerStore = factory.Services.GetRequiredService<IPlayerStore>();
        var player = (await playerStore.GetByUserIdAsync(int.Parse(session.UserId), CancellationToken.None))!;
        var background = player.HomeBackgroundEntitlementItemIds.Last();
        var bgm = player.HomeBgmEntitlementItemIds.Last();
        Assert.DoesNotContain(background, StarterItems.Select(id => (int)id));
        Assert.DoesNotContain(bgm, StarterItems.Select(id => (int)id));
        await playerStore.SetHomeBackgroundAsync(player.UserId, session.AccessToken,
            session.SessionId, background, CancellationToken.None);
        await playerStore.SetHomeBgmAsync(player.UserId, session.AccessToken,
            session.SessionId, bgm, CancellationToken.None);
        var profile = new PlayerProfileSettingRecord("", "", 1, background, bgm,
            [new PlayerProfileCharacterRecord(0, 201, 0, 0, 0, 0, 0, 0, 100, 0, 0, 0)]);
        Assert.NotNull(await playerStore.SetProfileSettingAsync(player.UserId,
            session.AccessToken, session.SessionId, profile, CancellationToken.None));

        foreach (var (route, request) in new (string, JsonObject)[]
        {
            ("minigamekoikoi/top", new JsonObject()),
            ("minigame/shop_list", Identity(session)),
            ("minigamekoikoi/setting", new JsonObject
            {
                ["item_ids"] = new JsonArray(JsonValue.Create(background), JsonValue.Create(bgm)),
                ["is_bgm_change"] = false
            })
        })
        {
            var response = await protocol.PostEncryptedAsync($"{prefix}/{route}", session.CryptoKey,
                request, session.UserId, session.AccessToken, session.SessionId);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var body = protocol.DecryptResponseBody(response, session.CryptoKey);
            Assert.Equal(player.HomeBackgroundEntitlementItemIds.Select(id => Text(id)),
                body["user_item_list"]!["background"]!.AsArray().Select(id => id!.GetValue<string>()));
            Assert.Equal(player.HomeBgmEntitlementItemIds.Select(id => Text(id)),
                body["user_item_list"]!["bgm"]!.AsArray().Select(id => id!.GetValue<string>()));
            if (route == "minigame/shop_list")
            {
                var cardBacks = body["shop"]!["items"]!.AsArray()
                    .Where(item => Master.GetItemCategory(long.Parse(item!["id"]!.GetValue<string>())) ==
                        KoikoiMasterCatalog.CardBackCategory)
                    .Select(item => long.Parse(item!["id"]!.GetValue<string>())).ToArray();
                Assert.Equal(Master.CardBacks.Order(), cardBacks.Order());
            }
        }

        var after = (await playerStore.GetByUserIdAsync(player.UserId, CancellationToken.None))!;
        Assert.Equal(background, after.HomeBackgroundId);
        Assert.Equal(bgm, after.HomeBgmId);
        Assert.True(JsonNode.DeepEquals(ProfileSettingProtocolProjection.Build(after),
            ProfileSettingProtocolProjection.Build(after with { ProfileSetting = profile })));
        foreach (var removed in new[] { background, bgm })
        {
            var response = await protocol.PostEncryptedAsync($"{prefix}/minigame/shop_buy_item",
                session.CryptoKey, BuyRequest(session, removed, 1), session.UserId,
                session.AccessToken, session.SessionId);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Equal("koikoi_shop_item_unavailable",
                RequiredString(response.Envelope["error"]!.AsObject(), "code"));
        }
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task EncryptedShopListPublishesTheShelfAndBuyItemExchangesExactlyOnce(
        string prefix)
    {
        await using var scope = await PostgresMiniGameShopScope.CreateAsync();
        using var factory = scope.CreateFactory();
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);
        var userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);
        await PrimeWithPointsAsync(
            scope, protocol, session, prefix, KoikoiShopCatalog.OfferPrice * 2);

        var offer = Purchasable[0];

        // The native body carries minigame_type, user_id and uuid in the encrypted envelope.
        // A shelf that only answers hand-made probe bodies is the exact failure
        // that took the expedition item routes down, so it is exercised here.
        var listed = await protocol.PostEncryptedAsync(
            $"{prefix}/minigame/shop_list",
            session.CryptoKey,
            Identity(session, minigameType: 1),
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.OK, listed.StatusCode);
        var listedBody = protocol.DecryptResponseBody(listed, session.CryptoKey);
        var shelf = listedBody["shop"]!.AsObject();
        Assert.Equal(Shop.Offers.Count, shelf["items"]!.AsArray().Count);
        Assert.Equal(Shop.Offers.Count, shelf["user_limit_items"]!.AsArray().Count);
        Assert.Equal(Purchasable.Count, shelf["enable_item_ids"]!.AsArray().Count);
        AssertEmptySection(listedBody, "daily_shop");
        AssertEmptySection(listedBody, "event_shop");
        AssertOfferProjection(shelf["items"]!.AsArray(), offer);
        Assert.Equal("0", LimitCountOf(shelf, offer.ItemId));
        Assert.Contains(
            shelf["enable_item_ids"]!.AsArray(),
            id => id!.GetValue<string>() == Text(offer.ItemId));
        // The starter pieces are listed but not buyable, which is what proves the
        // enable set is derived from the balance rather than from the ledger.
        foreach (var starter in StarterItems.Where(item => Shop.TryGetOffer(item, out _)))
        {
            Assert.Equal(KoikoiShopCatalog.OfferPlayerLimit.ToString(CultureInfo.InvariantCulture),
                LimitCountOf(shelf, starter));
            Assert.DoesNotContain(
                shelf["enable_item_ids"]!.AsArray(),
                id => id!.GetValue<string>() == Text(starter));
        }

        Assert.Equal(
            Text(KoikoiShopCatalog.OfferPrice * 2),
            RequiredString(listedBody["user_minigame_status"]!.AsObject(), "minigame_point"));

        var bought = await protocol.PostEncryptedAsync(
            $"{prefix}/minigame/shop_buy_item",
            session.CryptoKey,
            BuyRequest(session, offer.ItemId, offer.PlayerLimit),
            session.UserId,
            session.AccessToken,
            session.SessionId,
            operationId: $"koikoi-shop-buy-{Guid.NewGuid():N}");
        Assert.Equal(HttpStatusCode.OK, bought.StatusCode);
        var boughtBody = protocol.DecryptResponseBody(bought, session.CryptoKey);
        var ownedItem = Assert.Single(boughtBody["user_items"]!.AsArray(), item =>
            item!["item_id"]!.GetValue<string>() == Text(offer.ItemId))!;
        Assert.Equal(Text(offer.PlayerLimit), ownedItem["item_num"]!.GetValue<string>());
        AssertOfferProjection(new JsonArray(boughtBody["shop_item"]!.DeepClone()), offer);
        // ShopBuyItemResponseData carries three parallel item slots; only the one
        // matching shop_category may be populated.
        Assert.Null(boughtBody["daily_item"]);
        Assert.Null(boughtBody["event_item"]);
        Assert.Equal(
            Text(KoikoiShopCatalog.ShopCategory),
            RequiredString(boughtBody, "shop_category"));
        Assert.Equal(
            Text(KoikoiShopCatalog.OfferPrice),
            RequiredString(boughtBody["user_minigame_status"]!.AsObject(), "minigame_point"));
        Assert.Contains(
            boughtBody["user_item_list"]![BucketOf(offer)]!.AsArray(),
            id => id!.GetValue<string>() == Text(offer.ItemId));

        Assert.Equal(
            KoikoiShopCatalog.OfferPrice,
            await scope.ReadAssetAmountAsync(
                userId, KoikoiMasterCatalog.MinigamePointAssortmentType, 0));
        Assert.Equal(
            KoikoiShopCatalog.OfferPlayerLimit,
            await scope.ReadAssetAmountAsync(
                userId, KoikoiMasterCatalog.ItemAssortmentType, offer.ItemId));
        Assert.Equal(2, await scope.CountLedgerAsync(userId, LedgerSourceKind));

        var relisted = await protocol.PostEncryptedAsync(
            $"{prefix}/minigame/shop_list",
            session.CryptoKey,
            new JsonObject(),
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.OK, relisted.StatusCode);
        var relistedShelf = protocol
            .DecryptResponseBody(relisted, session.CryptoKey)["shop"]!.AsObject();
        Assert.Equal(Shop.Offers.Count, relistedShelf["items"]!.AsArray().Count);
        Assert.Equal(Purchasable.Count - 1, relistedShelf["enable_item_ids"]!.AsArray().Count);
        Assert.Equal(
            KoikoiShopCatalog.OfferPlayerLimit.ToString(CultureInfo.InvariantCulture),
            LimitCountOf(relistedShelf, offer.ItemId));
        Assert.DoesNotContain(
            relistedShelf["enable_item_ids"]!.AsArray(),
            id => id!.GetValue<string>() == Text(offer.ItemId));
    }

    [Fact]
    public async Task ShopBuyItemRefusesShortageOwnershipUnknownOffersAndWrongQuantities()
    {
        await using var scope = await PostgresMiniGameShopScope.CreateAsync();
        using var factory = scope.CreateFactory();
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api");
        var userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);
        var offer = Purchasable[0];
        var other = Purchasable[1];

        // One 木札 short of the wiki price. The counter must decline rather than
        // drive the balance negative.
        await PrimeWithPointsAsync(
            scope, protocol, session, "/api", KoikoiShopCatalog.OfferPrice - 1);
        await AssertRefusedAsync(
            protocol, session, offer.ItemId, offer.PlayerLimit, "koikoi_shop_point_shortage");
        Assert.Equal(
            KoikoiShopCatalog.OfferPrice - 1,
            await scope.ReadAssetAmountAsync(
                userId, KoikoiMasterCatalog.MinigamePointAssortmentType, 0));

        // Exactly the price: the boundary must buy, and must leave nothing behind.
        await scope.SeedMinigamePointAsync(userId, 1);
        var exact = await protocol.PostEncryptedAsync(
            "/api/minigame/shop_buy_item",
            session.CryptoKey,
            BuyRequest(session, offer.ItemId, offer.PlayerLimit),
            session.UserId,
            session.AccessToken,
            session.SessionId,
            operationId: $"koikoi-shop-exact-{Guid.NewGuid():N}");
        Assert.Equal(HttpStatusCode.OK, exact.StatusCode);
        Assert.Equal(
            0,
            await scope.ReadAssetAmountAsync(
                userId, KoikoiMasterCatalog.MinigamePointAssortmentType, 0));

        await scope.SeedMinigamePointAsync(userId, KoikoiShopCatalog.OfferPrice * 3);
        var funded = KoikoiShopCatalog.OfferPrice * 3;

        // Already owned — both the piece just bought and a starter piece the
        // account never paid for.
        await AssertRefusedAsync(
            protocol, session, offer.ItemId, offer.PlayerLimit, "koikoi_shop_item_owned");
        var starter = StarterItems.First(item => Shop.TryGetOffer(item, out _));
        await AssertRefusedAsync(
            protocol, session, starter, KoikoiShopCatalog.OfferPlayerLimit,
            "koikoi_shop_item_owned");

        // Not on the shelf: a voice id that exists in the master but was never
        // published, and an id that exists nowhere at all.
        await AssertRefusedAsync(
            protocol, session, Master.Voices[0], 1, "koikoi_shop_item_unavailable");
        await AssertRefusedAsync(protocol, session, 1, 1, "koikoi_shop_item_unavailable");

        // The exchange limit is one; the client has no way to ask for more, so a
        // body that does is refused rather than clamped.
        await AssertRefusedAsync(
            protocol, session, other.ItemId, 2, "invalid_koikoi_shop_num");
        await AssertRefusedAsync(
            protocol, session, other.ItemId, 0, "invalid_koikoi_shop_num");
        await AssertRefusedAsync(
            protocol, session, other.ItemId, -1, "invalid_koikoi_shop_num");

        await AssertRejectedAsync(
            protocol,
            session,
            new JsonObject { ["item_id"] = other.ItemId },
            "invalid_koikoi_request");
        await AssertRejectedAsync(
            protocol,
            session,
            new JsonObject
            {
                ["item_id"] = other.ItemId,
                ["item_num"] = 1,
                ["minigame_type"] = 1,
                ["unexpected"] = true
            },
            "invalid_koikoi_request");

        var unsupportedType = BuyRequest(session, other.ItemId, 1);
        unsupportedType["minigame_type"] = 2;
        await AssertRejectedAsync(protocol, session, unsupportedType, "invalid_koikoi_request");
        await AssertRejectedAsync(
            protocol,
            session,
            new JsonObject
            {
                ["item_id"] = "not-a-number",
                ["item_num"] = 1
            },
            "invalid_koikoi_request");

        // Every refusal above must have left the ledger exactly where the two
        // successful purchases put it.
        Assert.Equal(
            funded,
            await scope.ReadAssetAmountAsync(
                userId, KoikoiMasterCatalog.MinigamePointAssortmentType, 0));
        Assert.Equal(
            0,
            await scope.ReadAssetAmountAsync(
                userId, KoikoiMasterCatalog.ItemAssortmentType, other.ItemId));
        Assert.Equal(2, await scope.CountLedgerAsync(userId, LedgerSourceKind));
    }

    [Fact]
    public async Task ShopListRejectsAnUnexpectedKeyAndBothRoutesRequireASession()
    {
        await using var scope = await PostgresMiniGameShopScope.CreateAsync();
        using var factory = scope.CreateFactory();
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api");

        var malformed = await protocol.PostEncryptedAsync(
            "/api/minigame/shop_list",
            session.CryptoKey,
            new JsonObject { ["minigame_type"] = 1, ["unexpected"] = true },
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.BadRequest, malformed.StatusCode);
        Assert.Equal(
            "invalid_minigame_shop_list_body",
            RequiredString(malformed.Envelope["error"]!.AsObject(), "code"));

        var invalidType = await protocol.PostEncryptedAsync(
            "/api/minigame/shop_list",
            session.CryptoKey,
            new JsonObject { ["minigame_type"] = 2 },
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.BadRequest, invalidType.StatusCode);
        Assert.Equal(
            "invalid_minigame_shop_list_body",
            RequiredString(invalidType.Envelope["error"]!.AsObject(), "code"));

        // Identity fields alone are not an unexpected key: this is the body the
        // device actually posts for a zero-argument call.
        var native = await protocol.PostEncryptedAsync(
            "/api/minigame/shop_list",
            session.CryptoKey,
            Identity(session),
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.OK, native.StatusCode);

        var numericString = await protocol.PostEncryptedAsync(
            "/api/minigame/shop_list",
            session.CryptoKey,
            new JsonObject { ["minigame_type"] = "1" },
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.OK, numericString.StatusCode);

        foreach (var route in new[] { "shop_list", "shop_buy_item" })
        {
            var forged = await protocol.PostEncryptedAsync(
                $"/api/minigame/{route}",
                session.CryptoKey,
                new JsonObject { ["item_id"] = Purchasable[0].ItemId, ["item_num"] = 1 },
                session.UserId,
                session.AccessToken,
                $"invalid-{Guid.NewGuid():N}");
            Assert.Equal(HttpStatusCode.BadRequest, forged.StatusCode);
            Assert.Equal(
                "unauthorized",
                RequiredString(forged.Envelope["error"]!.AsObject(), "code"));
        }

        // A body claiming someone else's account is refused even though the
        // envelope itself is valid.
        var impersonated = await protocol.PostEncryptedAsync(
            "/api/minigame/shop_buy_item",
            session.CryptoKey,
            new JsonObject
            {
                ["item_id"] = Purchasable[0].ItemId,
                ["item_num"] = 1,
                ["user_id"] = long.Parse(session.UserId, CultureInfo.InvariantCulture) + 1
            },
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.BadRequest, impersonated.StatusCode);
        Assert.Equal(
            "unauthorized",
            RequiredString(impersonated.Envelope["error"]!.AsObject(), "code"));
    }

    [Fact]
    public async Task ShopBuyItemReplaysOneOperationAndRefusesAChangedFingerprint()
    {
        await using var scope = await PostgresMiniGameShopScope.CreateAsync();
        using var factory = scope.CreateFactory();
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api");
        var userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);
        await PrimeWithPointsAsync(
            scope, protocol, session, "/api", KoikoiShopCatalog.OfferPrice * 3);
        var offer = Purchasable[0];
        var operationId = $"koikoi-shop-replay-{Guid.NewGuid():N}";

        var first = await protocol.PostEncryptedAsync(
            "/api/minigame/shop_buy_item",
            session.CryptoKey,
            BuyRequest(session, offer.ItemId, offer.PlayerLimit),
            session.UserId,
            session.AccessToken,
            session.SessionId,
            operationId: operationId);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        var firstJson = protocol.DecryptResponseBody(first, session.CryptoKey).ToJsonString();

        // A retried purchase (flaky network, backgrounded app) must return the
        // stored response rather than charge a second time.
        var replayBody = BuyRequest(session, offer.ItemId, offer.PlayerLimit);
        replayBody["minigame_type"] = "1";
        var replay = await protocol.PostEncryptedAsync(
            "/api/minigame/shop_buy_item",
            session.CryptoKey,
            replayBody,
            session.UserId,
            session.AccessToken,
            session.SessionId,
            operationId: operationId);
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        Assert.Equal(
            firstJson,
            protocol.DecryptResponseBody(replay, session.CryptoKey).ToJsonString());

        replayBody.Remove("minigame_type");
        var legacyReplay = await protocol.PostEncryptedAsync(
            "/api/minigame/shop_buy_item",
            session.CryptoKey,
            replayBody,
            session.UserId,
            session.AccessToken,
            session.SessionId,
            operationId: operationId);
        Assert.Equal(HttpStatusCode.OK, legacyReplay.StatusCode);
        Assert.Equal(
            firstJson,
            protocol.DecryptResponseBody(legacyReplay, session.CryptoKey).ToJsonString());

        var conflict = await protocol.PostEncryptedAsync(
            "/api/minigame/shop_buy_item",
            session.CryptoKey,
            BuyRequest(session, Purchasable[1].ItemId, Purchasable[1].PlayerLimit),
            session.UserId,
            session.AccessToken,
            session.SessionId,
            operationId: operationId);
        Assert.Equal(HttpStatusCode.BadRequest, conflict.StatusCode);
        Assert.Equal(
            "koikoi_operation_conflict",
            RequiredString(conflict.Envelope["error"]!.AsObject(), "code"));

        Assert.Equal(
            KoikoiShopCatalog.OfferPrice * 2,
            await scope.ReadAssetAmountAsync(
                userId, KoikoiMasterCatalog.MinigamePointAssortmentType, 0));
        Assert.Equal(
            0,
            await scope.ReadAssetAmountAsync(
                userId, KoikoiMasterCatalog.ItemAssortmentType, Purchasable[1].ItemId));
        Assert.Equal(2, await scope.CountLedgerAsync(userId, LedgerSourceKind));
    }

    [Fact]
    public async Task ShopBuyItemChargesOncePerItemEvenWhenTheOwnedCheckIsBypassed()
    {
        await using var scope = await PostgresMiniGameShopScope.CreateAsync();
        using var factory = scope.CreateFactory();
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api");
        var userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);
        await PrimeWithPointsAsync(
            scope, protocol, session, "/api", KoikoiShopCatalog.OfferPrice * 3);
        var offer = Purchasable[0];

        var first = await protocol.PostEncryptedAsync(
            "/api/minigame/shop_buy_item",
            session.CryptoKey,
            BuyRequest(session, offer.ItemId, offer.PlayerLimit),
            session.UserId,
            session.AccessToken,
            session.SessionId,
            operationId: $"koikoi-shop-unique-a-{Guid.NewGuid():N}");
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);

        // The balance check is the polite refusal; the exchange key is derived
        // from (revision, user, item) so player_asset_transactions'
        // UNIQUE (user_id, operation_key) is what actually holds the limit.
        // Zeroing the balance leaves only that constraint standing.
        await scope.ZeroItemBalanceAsync(userId, offer.ItemId);

        var second = await protocol.PostEncryptedAsync(
            "/api/minigame/shop_buy_item",
            session.CryptoKey,
            BuyRequest(session, offer.ItemId, offer.PlayerLimit),
            session.UserId,
            session.AccessToken,
            session.SessionId,
            operationId: $"koikoi-shop-unique-b-{Guid.NewGuid():N}");
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);

        // Replayed, not applied twice: one charge, one ledger row.
        Assert.Equal(
            KoikoiShopCatalog.OfferPrice * 2,
            await scope.ReadAssetAmountAsync(
                userId, KoikoiMasterCatalog.MinigamePointAssortmentType, 0));
        Assert.Equal(2, await scope.CountLedgerAsync(userId, LedgerSourceKind));
    }

    [Theory]
    [InlineData("/api", "shop_item_id")]
    [InlineData("/api0000", "shop_item_id")]
    [InlineData("/api", "minigame_shop_item_id")]
    [InlineData("/api0000", "minigame_shop_item_id")]
    public async Task ShopBuyItemAcceptsNativeAndNormalShopArgumentNames(string prefix, string itemKey)
    {
        await using var scope = await PostgresMiniGameShopScope.CreateAsync();
        using var factory = scope.CreateFactory();
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);
        var userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);
        await PrimeWithPointsAsync(
            scope, protocol, session, prefix, KoikoiShopCatalog.OfferPrice * 2);
        var offer = Purchasable[0];

        var operation = $"koikoi-shop-alias-{Guid.NewGuid():N}";
        var request = new JsonObject
        {
            [itemKey] = offer.ItemId, ["purchase_num"] = offer.PlayerLimit,
            ["user_id"] = userId, ["uuid"] = session.DeviceUuid, ["minigame_type"] = 1
        };
        var ambiguous = request.DeepClone().AsObject();
        ambiguous["item_id"] = Purchasable[1].ItemId;
        var rejected = await protocol.PostEncryptedAsync(prefix + "/minigame/shop_buy_item",
            session.CryptoKey, ambiguous, session.UserId, session.AccessToken, session.SessionId,
            operationId: operation + "-conflict");
        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        Assert.Equal(KoikoiShopCatalog.OfferPrice * 2, await scope.ReadAssetAmountAsync(
            userId, KoikoiMasterCatalog.MinigamePointAssortmentType, 0));
        var aliased = await protocol.PostEncryptedAsync(
            prefix + "/minigame/shop_buy_item",
            session.CryptoKey,
            request,
            session.UserId,
            session.AccessToken,
            session.SessionId,
            operationId: operation);
        Assert.Equal(HttpStatusCode.OK, aliased.StatusCode);
        var body = protocol.DecryptResponseBody(aliased, session.CryptoKey);
        var replay = await protocol.PostEncryptedAsync(prefix + "/minigame/shop_buy_item",
            session.CryptoKey, request.DeepClone().AsObject(), session.UserId, session.AccessToken,
            session.SessionId, operationId: operation);
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        Assert.Equal(body.ToJsonString(), protocol.DecryptResponseBody(replay, session.CryptoKey).ToJsonString());
        Assert.Equal(Text(offer.ItemId), RequiredString(body["shop_item"]!.AsObject(), "id"));
        Assert.Equal(
            KoikoiShopCatalog.OfferPlayerLimit,
            await scope.ReadAssetAmountAsync(
                userId, KoikoiMasterCatalog.ItemAssortmentType, offer.ItemId));

        // Strings are the wire form for every numeric field the client sends
        // back, so the same purchase must work when the ids arrive quoted.
        var quoted = await protocol.PostEncryptedAsync(
            prefix + "/minigame/shop_buy_item",
            session.CryptoKey,
            new JsonObject
            {
                ["item_id"] = Text(Purchasable[1].ItemId),
                ["item_num"] = Text(Purchasable[1].PlayerLimit)
            },
            session.UserId,
            session.AccessToken,
            session.SessionId,
            operationId: $"koikoi-shop-quoted-{Guid.NewGuid():N}");
        Assert.Equal(HttpStatusCode.OK, quoted.StatusCode);
        Assert.Equal(
            KoikoiShopCatalog.OfferPlayerLimit,
            await scope.ReadAssetAmountAsync(
                userId, KoikoiMasterCatalog.ItemAssortmentType, Purchasable[1].ItemId));
        Assert.Equal(
            0,
            await scope.ReadAssetAmountAsync(
                userId, KoikoiMasterCatalog.MinigamePointAssortmentType, 0));
    }

    /// <summary>
    /// Leaves the account holding exactly <paramref name="amount"/> 木札. The
    /// first mini-game call of an account's life hands out the starter
    /// assortment group, so the account is primed with one shelf read before the
    /// balance is topped up — seeding first would simply be stacked on top of a
    /// grant that has not happened yet.
    /// </summary>
    private static async Task PrimeWithPointsAsync(
        PostgresMiniGameShopScope scope,
        ProtocolTestClient protocol,
        SessionCredentials session,
        string prefix,
        long amount)
    {
        var userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);
        var primed = await protocol.PostEncryptedAsync(
            $"{prefix}/minigame/shop_list",
            session.CryptoKey,
            Identity(session),
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.OK, primed.StatusCode);
        Assert.Equal(
            StarterPoints,
            await scope.ReadAssetAmountAsync(
                userId, KoikoiMasterCatalog.MinigamePointAssortmentType, 0));

        if (amount != StarterPoints)
        {
            await scope.SeedMinigamePointAsync(userId, amount - StarterPoints);
        }
    }

    private static async Task AssertRefusedAsync(
        ProtocolTestClient protocol,
        SessionCredentials session,
        long itemId,
        int itemNum,
        string code) =>
        await AssertRejectedAsync(
            protocol,
            session,
            new JsonObject { ["item_id"] = itemId, ["item_num"] = itemNum },
            code);

    private static async Task AssertRejectedAsync(
        ProtocolTestClient protocol,
        SessionCredentials session,
        JsonObject body,
        string code)
    {
        var response = await protocol.PostEncryptedAsync(
            "/api/minigame/shop_buy_item",
            session.CryptoKey,
            body,
            session.UserId,
            session.AccessToken,
            session.SessionId,
            operationId: $"koikoi-shop-refused-{Guid.NewGuid():N}");
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(code, RequiredString(response.Envelope["error"]!.AsObject(), "code"));
    }

    private static void AssertOfferProjection(JsonArray items, KoikoiShopOffer offer)
    {
        var projected = items
            .Select(item => item!.AsObject())
            .Single(item => RequiredString(item, "id") == Text(offer.ItemId));

        // ShopItemResponseData parses every field as a string; a number here is
        // an immediate client-side cast failure.
        Assert.All(projected, property => Assert.True(
            property.Value!.AsValue().TryGetValue<string>(out _),
            $"'{property.Key}' must be a string on the wire."));
        Assert.Equal(18, projected.Count);
        Assert.Equal(Text(offer.ItemId), RequiredString(projected, "shop_item_id"));
        Assert.Equal(offer.Name, RequiredString(projected, "name"));
        Assert.Equal(offer.Description, RequiredString(projected, "description"));
        Assert.Equal(
            Text(KoikoiShopCatalog.ShopCategory),
            RequiredString(projected, "shop_category"));
        Assert.Equal(Text(offer.SortNo), RequiredString(projected, "sort_no"));
        Assert.Equal(string.Empty, RequiredString(projected, "image_path"));
        Assert.Equal(
            Text(KoikoiMasterCatalog.MinigamePointAssortmentType),
            RequiredString(projected, "use_item_type"));
        Assert.Equal("0", RequiredString(projected, "use_item_id"));
        Assert.Equal(Text(offer.Price), RequiredString(projected, "use_item_price"));
        Assert.Equal(
            Text(KoikoiMasterCatalog.ItemAssortmentType),
            RequiredString(projected, "sale_any_type"));
        Assert.Equal(Text(offer.ItemId), RequiredString(projected, "sale_any_id"));
        Assert.Equal("1", RequiredString(projected, "sale_any_num"));
        Assert.Equal(Text(offer.PlayerLimit), RequiredString(projected, "limit_count"));
        Assert.Equal("0", RequiredString(projected, "reset_type"));
        Assert.Equal("0", RequiredString(projected, "public_period_view_type"));
        Assert.Equal(offer.PeriodStartTime, RequiredString(projected, "period_start_time"));
        Assert.Equal(offer.PeriodEndTime, RequiredString(projected, "period_end_time"));
    }

    /// <summary>
    /// UserShopLimitItem resolves its item id by shop family, so the mini-game
    /// shelf is read through <c>minigame_shop_item_id</c> rather than the
    /// generic field.
    /// </summary>
    private static string LimitCountOf(JsonObject shelf, long itemId) =>
        shelf["user_limit_items"]!.AsArray()
            .Select(limit => limit!.AsObject())
            .Where(limit => RequiredString(limit, "minigame_shop_item_id") == Text(itemId))
            .Select(limit => RequiredString(limit, "count"))
            .Single();

    private static string BucketOf(KoikoiShopOffer offer) => offer.ItemCategory switch
    {
        KoikoiMasterCatalog.BackgroundCategory => "background",
        KoikoiMasterCatalog.BgmCategory => "bgm",
        KoikoiMasterCatalog.CardFrontCategory => "card_front",
        KoikoiMasterCatalog.CardBackCategory => "card_back",
        _ => throw new InvalidOperationException(
            $"Offer {offer.ItemId} has no user_item_list bucket.")
    };

    private static JsonObject BuyRequest(SessionCredentials session, long itemId, int itemNum) =>
        new()
        {
            ["item_id"] = itemId,
            ["item_num"] = itemNum,
            ["minigame_type"] = 1,
            ["user_id"] = long.Parse(session.UserId, CultureInfo.InvariantCulture),
            ["uuid"] = session.DeviceUuid
        };

    private static JsonObject Identity(SessionCredentials session, int? minigameType = null)
    {
        var body = new JsonObject
        {
            ["user_id"] = long.Parse(session.UserId, CultureInfo.InvariantCulture),
            ["uuid"] = session.DeviceUuid
        };
        if (minigameType is not null) body["minigame_type"] = minigameType.Value;
        return body;
    }

    private static void AssertEmptySection(JsonObject body, string propertyName)
    {
        var section = body[propertyName]!.AsObject();
        Assert.Empty(section["items"]!.AsArray());
        Assert.Empty(section["user_limit_items"]!.AsArray());
        Assert.Empty(section["enable_item_ids"]!.AsArray());
    }

    private static string Text(long value) => value.ToString(CultureInfo.InvariantCulture);

    private static async Task<SessionCredentials> EstablishSessionAsync(
        ProtocolTestClient protocol,
        string prefix,
        string? deviceUuid = null)
    {
        var uuid = deviceUuid ?? $"koikoi-shop-{Guid.NewGuid():N}";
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
            RequiredString(loginBody["user_login"]!.AsObject(), "session_id"),
            uuid);
    }

    private static string RequiredString(JsonObject node, string propertyName) =>
        node[propertyName]?.GetValue<string>()
        ?? throw new InvalidOperationException($"Expected '{propertyName}' to be a string.");

    private static string ServerContentRoot =>
        Path.Combine(FindProjectRoot(), "src", "LostFlag.Server");

    private static string FindProjectRoot()
    {
        var configured = Environment.GetEnvironmentVariable("LOSTFLAG_TEST_REPOSITORY_PATH");
        if (!string.IsNullOrWhiteSpace(configured) &&
            File.Exists(Path.Combine(configured, "src", "LostFlag.Server", "LostFlag.Server.csproj")))
        {
            return Path.GetFullPath(configured);
        }

        foreach (var startingDirectory in new[]
                 {
                     AppContext.BaseDirectory,
                     Directory.GetCurrentDirectory()
                 })
        {
            for (var directory = new DirectoryInfo(startingDirectory);
                 directory is not null;
                 directory = directory.Parent)
            {
                if (File.Exists(Path.Combine(
                        directory.FullName, "src", "LostFlag.Server", "LostFlag.Server.csproj")))
                {
                    return directory.FullName;
                }
            }
        }

        throw new InvalidOperationException("Could not locate the LostFlag.Server project root.");
    }

    private sealed record SessionCredentials(
        string UserId,
        string CryptoKey,
        string AccessToken,
        string SessionId,
        string DeviceUuid);

    private sealed class PostgresMiniGameShopScope : IAsyncDisposable
    {
        private readonly string schemaConnectionString;
        private readonly string schemaName;

        private PostgresMiniGameShopScope(
            string schemaConnectionString,
            string schemaName,
            string connectionString)
        {
            this.schemaConnectionString = schemaConnectionString;
            this.schemaName = schemaName;
            ConnectionString = connectionString;
        }

        public string ConnectionString { get; }

        public static async Task<PostgresMiniGameShopScope> CreateAsync()
        {
            var schemaConnectionString = PostgresTestEnvironment.RequireConnectionString();
            var schemaName = $"lostflag_koikoi_shop_{Guid.NewGuid():N}";
            try
            {
                await using var connection = new NpgsqlConnection(schemaConnectionString);
                await connection.OpenAsync();
                await using var command = new NpgsqlCommand(
                    $"CREATE SCHEMA \"{schemaName}\";",
                    connection);
                await command.ExecuteNonQueryAsync();

                var connectionString = new NpgsqlConnectionStringBuilder(schemaConnectionString)
                {
                    SearchPath = schemaName,
                    ApplicationName = schemaName
                }.ConnectionString;
                await PostgresTestEnvironment.MigrateAsync(
                    Configure(connectionString),
                    CancellationToken.None);
                return new PostgresMiniGameShopScope(
                    schemaConnectionString,
                    schemaName,
                    connectionString);
            }
            catch
            {
                await DropSchemaAsync(schemaConnectionString, schemaName);
                throw;
            }
        }

        public WebApplicationFactory<Program> CreateFactory() =>
            new PostgresMiniGameShopFactory(ConnectionString);

        public async Task SeedMinigamePointAsync(long userId, long amount)
        {
            var assets = new PostgresPlayerAssetStore(Configure(ConnectionString));
            await assets.InitializeAsync(CancellationToken.None);
            var operationId = $"koikoi-shop-seed-{Guid.NewGuid():N}";
            var result = await assets.TransactAsync(
                new PlayerAssetTransactionCommand(
                    userId,
                    operationId,
                    operationId,
                    "koikoi_shop_test_seed",
                    0,
                    [new PlayerAssetMutation(
                        KoikoiMasterCatalog.MinigamePointAssortmentType,
                        0,
                        amount)],
                    "{}",
                    DateTimeOffset.UtcNow),
                CancellationToken.None);
            Assert.Equal(PlayerAssetTransactionStatus.Completed, result.Status);
        }

        public async Task ZeroItemBalanceAsync(long userId, long itemId)
        {
            await using var connection = new NpgsqlConnection(ConnectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(
                """
                UPDATE player_asset_balances SET amount = 0
                WHERE user_id = @user_id
                  AND assortment_type = @assortment_type
                  AND asset_id = @asset_id;
                """,
                connection);
            command.Parameters.AddWithValue("user_id", userId);
            command.Parameters.AddWithValue(
                "assortment_type", KoikoiMasterCatalog.ItemAssortmentType);
            command.Parameters.AddWithValue("asset_id", itemId);
            Assert.Equal(1, await command.ExecuteNonQueryAsync());
        }

        public async Task<long> ReadAssetAmountAsync(
            long userId,
            int assortmentType,
            long assetId)
        {
            await using var connection = new NpgsqlConnection(ConnectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(
                """
                SELECT COALESCE(amount, 0) FROM player_asset_balances
                WHERE user_id = @user_id
                  AND assortment_type = @assortment_type
                  AND asset_id = @asset_id;
                """,
                connection);
            command.Parameters.AddWithValue("user_id", userId);
            command.Parameters.AddWithValue("assortment_type", assortmentType);
            command.Parameters.AddWithValue("asset_id", assetId);
            return Convert.ToInt64(
                await command.ExecuteScalarAsync() ?? 0L,
                CultureInfo.InvariantCulture);
        }

        public async Task<int> CountLedgerAsync(long userId, string sourceKind)
        {
            await using var connection = new NpgsqlConnection(ConnectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(
                """
                SELECT COUNT(*) FROM player_asset_ledger
                WHERE user_id = @user_id AND source_kind = @source_kind;
                """,
                connection);
            command.Parameters.AddWithValue("user_id", userId);
            command.Parameters.AddWithValue("source_kind", sourceKind);
            return Convert.ToInt32(
                await command.ExecuteScalarAsync(),
                CultureInfo.InvariantCulture);
        }

        public async ValueTask DisposeAsync() =>
            await DropSchemaAsync(schemaConnectionString, schemaName);

        private static IConfiguration Configure(string connectionString) =>
            new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ConnectionStrings:LostFlag"] = connectionString
                })
                .Build();

        private static async Task DropSchemaAsync(
            string schemaConnectionString,
            string schemaName)
        {
            await using var connection = new NpgsqlConnection(schemaConnectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(
                $"DROP SCHEMA IF EXISTS \"{schemaName}\" CASCADE;",
                connection);
            await command.ExecuteNonQueryAsync();
        }
    }

    private sealed class PostgresMiniGameShopFactory(string connectionString) :
        WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            TestMessageCipher.Register(builder);
            builder.UseSetting("Runtime:Tier", RuntimeTier.Diagnostic.ToString());
            builder.UseSetting("Storage:Provider", "Postgres");
            builder.UseSetting("ConnectionStrings:LostFlag", connectionString);
            builder.UseSetting("LostFlag:RequireSessionId", "true");
            builder.UseSetting("PublicBeta:Enabled", "false");
            builder.UseSetting("PublicBeta:EventShopEnabled", "false");

        }
    }
}
