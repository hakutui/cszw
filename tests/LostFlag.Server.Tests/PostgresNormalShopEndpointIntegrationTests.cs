using System.Globalization;
using System.Net;
using System.Runtime.ExceptionServices;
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

public sealed class PostgresNormalShopEndpointIntegrationTests
{
    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task EncryptedShopPurchasesPersistThroughRebuildAndRelogin(string prefix)
    {
        await using var scope = await PostgresNormalShopEndpointScope.CreateAsync();
        SessionCredentials session;
        NormalShopOffer dailyOffer;
        long userId;
        const long startingOrdinaryCoin = 1000;
        const long startingFreeCoin = 100;

        using (var factory = scope.CreateFactory())
        {
            using var client = factory.CreateClient();
            var protocol = new ProtocolTestClient(client);
            session = await EstablishSessionAsync(protocol, prefix);
            userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);
            await using (var staminaConnection = new NpgsqlConnection(scope.ConnectionString))
            {
                await staminaConnection.OpenAsync();
                await using var seed = new NpgsqlCommand(
                    "INSERT INTO player_battle_stamina(user_id,max_stamina,current_stamina,reserved_stamina) VALUES(@user_id,137,7,0) ON CONFLICT(user_id) DO UPDATE SET max_stamina=137,current_stamina=7,reserved_stamina=0,updated_at=now();",
                    staminaConnection);
                seed.Parameters.AddWithValue("user_id", userId);
                Assert.Equal(1, await seed.ExecuteNonQueryAsync());
            }
            var assets = factory.Services.GetRequiredService<IPlayerAssetTransactionStore>();
            await GrantAsync(
                assets,
                userId,
                startingOrdinaryCoin,
                startingFreeCoin);

            var list = await protocol.PostEncryptedAsync(
                $"{prefix}/shop/list",
                session.CryptoKey,
                new JsonObject
                {
                    ["shop_categories"] = new JsonArray(1, 2, 3)
                },
                session.UserId,
                session.AccessToken,
                session.SessionId);
            Assert.Equal(HttpStatusCode.OK, list.StatusCode);
            var listBody = protocol.DecryptResponseBody(list, session.CryptoKey);
            var normal = RequiredSection(listBody, "shop");
            Assert.Equal(49, normal["items"]!.AsArray().Count);
            Assert.Single(normal["items"]!.AsArray(), item => item!["id"]!.ToString() == "940410001");
            Assert.All(
                normal["items"]!.AsArray(),
                item => Assert.Contains(
                    item!["name"]!.GetValue<string>(),
                    value => value >= '\u4e00' && value <= '\u9fff'));
            var daily = RequiredSection(listBody, "daily_shop");
            dailyOffer = ReadDailyOffer(daily["items"]!.AsArray()[0]!);

            var normalOffer = new NormalShopCatalog().FindNormalOffer(810001)
                ?? throw new InvalidOperationException("The normal shop fixture is missing 810001.");
            var normalPurchase = await BuyAsync(
                protocol,
                prefix,
                session,
                NormalShopCatalog.NormalShopCategory,
                normalOffer.ShopItemId,
                1,
                "postgres-normal-shop-endpoint-normal-001");
            Assert.Equal(HttpStatusCode.OK, normalPurchase.StatusCode);
            var normalBody = protocol.DecryptResponseBody(normalPurchase, session.CryptoKey);
            Assert.Equal("1", RequiredString(normalBody, "shop_category"));
            AssertPurchaseResponseShape(normalBody, "shop_item");
            Assert.Equal("137", normalBody["user_status"]!["max_stamina"]!.GetValue<string>());
            Assert.Equal("7", normalBody["user_status"]!["stamina"]!.GetValue<string>());
            Assert.Equal(normalOffer.RewardAmount.ToString(CultureInfo.InvariantCulture),
                normalBody["user_items"]!.AsArray().Single(n => n!["item_id"]!.GetValue<string>() == normalOffer.RewardItemId.ToString(CultureInfo.InvariantCulture))!["item_num"]!.GetValue<string>());

            var itemOffer = new NormalShopCatalog().FindItemOffer(830001)
                ?? throw new InvalidOperationException("The item shop fixture is missing 830001.");
            var itemPurchase = await BuyAsync(
                protocol,
                prefix,
                session,
                NormalShopCatalog.ItemShopCategory,
                itemOffer.ShopItemId,
                1,
                "postgres-normal-shop-endpoint-item-001");
            Assert.Equal(HttpStatusCode.OK, itemPurchase.StatusCode);
            var itemBody = protocol.DecryptResponseBody(itemPurchase, session.CryptoKey);
            Assert.Equal("3", RequiredString(itemBody, "shop_category"));
            AssertPurchaseResponseShape(itemBody, "shop_item");
            Assert.Equal((normalOffer.RewardAmount + itemOffer.RewardAmount).ToString(CultureInfo.InvariantCulture),
                itemBody["user_items"]!.AsArray().Single(n => n!["item_id"]!.GetValue<string>() == itemOffer.RewardItemId.ToString(CultureInfo.InvariantCulture))!["item_num"]!.GetValue<string>());
            Assert.Equal(
                "1002",
                RequiredString(itemBody["shop_item"]!.AsObject(), "use_item_type"));

            var dailyPurchase = await BuyAsync(
                protocol,
                prefix,
                session,
                NormalShopCatalog.DailyShopCategory,
                dailyOffer.ShopItemId,
                1,
                "postgres-normal-shop-endpoint-daily-001");
            Assert.Equal(HttpStatusCode.OK, dailyPurchase.StatusCode);
            var dailyBody = protocol.DecryptResponseBody(dailyPurchase, session.CryptoKey);
            Assert.Equal("2", RequiredString(dailyBody, "shop_category"));
            AssertPurchaseResponseShape(dailyBody, "daily_item");
            Assert.Equal(dailyOffer.RewardAmount.ToString(CultureInfo.InvariantCulture),
                dailyBody["user_items"]!.AsArray().Single(n => n!["item_id"]!.GetValue<string>() == dailyOffer.RewardItemId.ToString(CultureInfo.InvariantCulture))!["item_num"]!.GetValue<string>());

            var replay = await BuyAsync(
                protocol,
                prefix,
                session,
                NormalShopCatalog.NormalShopCategory,
                normalOffer.ShopItemId,
                1,
                "postgres-normal-shop-endpoint-normal-001");
            Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
            Assert.Equal(
                normalBody.ToJsonString(),
                protocol.DecryptResponseBody(replay, session.CryptoKey).ToJsonString());

            var afterAssets = await assets.GetAssetsAsync(userId, CancellationToken.None);
            Assert.Equal(
                startingOrdinaryCoin - normalOffer.OrdinaryCoinPrice - dailyOffer.OrdinaryCoinPrice,
                afterAssets.OrdinaryCoin);
            Assert.Equal(
                startingFreeCoin - itemOffer.OrdinaryCoinPrice,
                afterAssets.FreeCoin);
            Assert.Equal(
                normalOffer.RewardAmount + itemOffer.RewardAmount,
                ItemAmount(afterAssets, normalOffer.RewardItemId));
            Assert.Equal(
                dailyOffer.RewardAmount,
                ItemAmount(afterAssets, dailyOffer.RewardItemId));
        }

        using (var rebuiltFactory = scope.CreateFactory())
        {
            using var rebuiltClient = rebuiltFactory.CreateClient();
            var rebuiltProtocol = new ProtocolTestClient(rebuiltClient);
            var reauthenticated = await ReauthenticateAsync(
                rebuiltProtocol,
                prefix,
                session.DeviceUuid);

            var preload = await rebuiltProtocol.PostEncryptedAsync(
                $"{prefix}/user/preload",
                reauthenticated.CryptoKey,
                new JsonObject(),
                reauthenticated.UserId,
                reauthenticated.AccessToken,
                reauthenticated.SessionId);
            Assert.Equal(HttpStatusCode.OK, preload.StatusCode);
            var preloadBody = rebuiltProtocol.DecryptResponseBody(
                preload,
                reauthenticated.CryptoKey);
            var expectedOrdinaryCoin = startingOrdinaryCoin -
                (new NormalShopCatalog().FindNormalOffer(810001)?.OrdinaryCoinPrice ?? 0) -
                dailyOffer.OrdinaryCoinPrice;
            Assert.Equal(
                expectedOrdinaryCoin.ToString(CultureInfo.InvariantCulture),
                RequiredString(preloadBody["user_status"]!.AsObject(), "ordinary_coin"));
            Assert.Equal(
                (startingFreeCoin -
                    (new NormalShopCatalog().FindItemOffer(830001)?.OrdinaryCoinPrice ?? 0))
                .ToString(CultureInfo.InvariantCulture),
                RequiredString(
                    preloadBody["user_deposit_amount"]!.AsObject(),
                    "free_coin"));

            var list = await rebuiltProtocol.PostEncryptedAsync(
                $"{prefix}/shop/list",
                reauthenticated.CryptoKey,
                new JsonObject
                {
                    ["shop_categories"] = new JsonArray(1, 2, 3)
                },
                reauthenticated.UserId,
                reauthenticated.AccessToken,
                reauthenticated.SessionId);
            Assert.Equal(HttpStatusCode.OK, list.StatusCode);
            var listBody = rebuiltProtocol.DecryptResponseBody(
                list,
                reauthenticated.CryptoKey);
            Assert.Equal(
                "1",
                LimitCount(
                    RequiredSection(listBody, "shop"),
                    NormalShopCatalog.NormalShopCategory,
                    810001));
            Assert.Equal(
                "1",
                LimitCount(
                    RequiredSection(listBody, "shop"),
                    NormalShopCatalog.ItemShopCategory,
                    830001));
            Assert.Equal(
                "1",
                LimitCount(
                    RequiredSection(listBody, "daily_shop"),
                    NormalShopCatalog.DailyShopCategory,
                    dailyOffer.ShopItemId));

            var dailyLimit = RequiredSection(listBody, "daily_shop")["user_limit_items"]!
                .AsArray().Select(row => row!.AsObject()).Single(row =>
                    RequiredString(row, "daily_shop_item_id") == dailyOffer.ShopItemId.ToString());
            Assert.NotEqual("0", RequiredString(dailyLimit, "last_purchase_date"));
            Assert.True(ProtocolTime.TryParse(RequiredString(dailyLimit, "last_purchase_date"), out _));
            var expiry = DateTime.ParseExact(RequiredString(dailyLimit, "expired_time"),
                "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
            Assert.Equal(TimeSpan.FromHours(6), expiry.TimeOfDay);

            var replay = await BuyAsync(
                rebuiltProtocol,
                prefix,
                reauthenticated,
                NormalShopCatalog.NormalShopCategory,
                810001,
                1,
                "postgres-normal-shop-endpoint-normal-001");
            Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        }

        var persistedAssets = await scope.ReadAssetsAsync(userId);
        Assert.Equal(
            startingOrdinaryCoin -
                (new NormalShopCatalog().FindNormalOffer(810001)?.OrdinaryCoinPrice ?? 0) -
                dailyOffer.OrdinaryCoinPrice,
            persistedAssets.OrdinaryCoin);
        Assert.Equal(
            startingFreeCoin -
                (new NormalShopCatalog().FindItemOffer(830001)?.OrdinaryCoinPrice ?? 0),
            persistedAssets.FreeCoin);
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task InsufficientCoinFailureIsChineseAndTerminalAfterRebuild(string prefix)
    {
        await using var scope = await PostgresNormalShopEndpointScope.CreateAsync();
        SessionCredentials session;
        long userId;
        const string operationId = "postgres-normal-shop-endpoint-insufficient-001";

        using (var factory = scope.CreateFactory())
        {
            using var client = factory.CreateClient();
            var protocol = new ProtocolTestClient(client);
            session = await EstablishSessionAsync(protocol, prefix);
            userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);
            var first = await BuyAsync(
                protocol,
                prefix,
                session,
                NormalShopCatalog.NormalShopCategory,
                810001,
                1,
                operationId);
            Assert.Equal(HttpStatusCode.BadRequest, first.StatusCode);
            Assert.Equal(
                NormalShopStore.InsufficientCoinErrorCode,
                RequiredString(first.Envelope["error"]!.AsObject(), "code"));
            Assert.Contains(
                "普通金币不足",
                RequiredString(first.Envelope["error"]!.AsObject(), "mes"));

            await GrantAsync(
                factory.Services.GetRequiredService<IPlayerAssetTransactionStore>(),
                userId,
                100,
                0);
        }

        using (var rebuiltFactory = scope.CreateFactory())
        {
            using var rebuiltClient = rebuiltFactory.CreateClient();
            var protocol = new ProtocolTestClient(rebuiltClient);
            var reauthenticated = await ReauthenticateAsync(
                protocol,
                prefix,
                session.DeviceUuid);
            var replay = await BuyAsync(
                protocol,
                prefix,
                reauthenticated,
                NormalShopCatalog.NormalShopCategory,
                810001,
                1,
                operationId);
            Assert.Equal(HttpStatusCode.BadRequest, replay.StatusCode);
            Assert.Equal(
                NormalShopStore.InsufficientCoinErrorCode,
                RequiredString(replay.Envelope["error"]!.AsObject(), "code"));
            Assert.Contains(
                "普通金币不足",
                RequiredString(replay.Envelope["error"]!.AsObject(), "mes"));
        }

        var assets = await scope.ReadAssetsAsync(userId);
        Assert.Equal(100, assets.OrdinaryCoin);
        Assert.Empty(assets.Items);
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task EncryptedShopRefreshAndValidationKeepProtocolErrorsControlled(string prefix)
    {
        await using var scope = await PostgresNormalShopEndpointScope.CreateAsync();
        using var factory = scope.CreateFactory();
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);
        var userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);

        var dailyUpdate = await protocol.PostEncryptedAsync(
            $"{prefix}/shop/daily_shop_update",
            session.CryptoKey,
            new JsonObject(),
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.OK, dailyUpdate.StatusCode);
        Assert.Equal(
            2,
            RequiredSection(
                protocol.DecryptResponseBody(dailyUpdate, session.CryptoKey),
                "daily_shop")["items"]!.AsArray().Count);

        var invalidUpdate = await protocol.PostEncryptedAsync(
            $"{prefix}/shop/daily_shop_update",
            session.CryptoKey,
            new JsonObject { ["unexpected"] = true },
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.BadRequest, invalidUpdate.StatusCode);
        Assert.Equal(
            "invalid_daily_shop_update_body",
            RequiredString(invalidUpdate.Envelope["error"]!.AsObject(), "code"));

        var invalidPurchase = await protocol.PostEncryptedAsync(
            $"{prefix}/shop/buy_item",
            session.CryptoKey,
            new JsonObject { ["shop_category"] = 1 },
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.BadRequest, invalidPurchase.StatusCode);
        Assert.Equal(
            "invalid_shop_buy_body",
            RequiredString(invalidPurchase.Envelope["error"]!.AsObject(), "code"));

        var forgedSession = await protocol.PostEncryptedAsync(
            $"{prefix}/shop/list",
            session.CryptoKey,
            new JsonObject { ["shop_categories"] = new JsonArray(1) },
            session.UserId,
            session.AccessToken,
            $"invalid-{Guid.NewGuid():N}");
        Assert.Equal(HttpStatusCode.BadRequest, forgedSession.StatusCode);
        Assert.Equal(
            "unauthorized",
            RequiredString(forgedSession.Envelope["error"]!.AsObject(), "code"));

        await GrantAsync(
            factory.Services.GetRequiredService<IPlayerAssetTransactionStore>(),
            userId,
            100,
            0);
        var first = await BuyAsync(
            protocol,
            prefix,
            session,
            NormalShopCatalog.NormalShopCategory,
            810001,
            1,
            "postgres-normal-shop-endpoint-conflict-001");
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        var conflict = await BuyAsync(
            protocol,
            prefix,
            session,
            NormalShopCatalog.NormalShopCategory,
            810001,
            2,
            "postgres-normal-shop-endpoint-conflict-001");
        Assert.Equal(HttpStatusCode.BadRequest, conflict.StatusCode);
        Assert.Equal(
            "normal_shop_operation_conflict",
            RequiredString(conflict.Envelope["error"]!.AsObject(), "code"));

        var assets = await factory.Services
            .GetRequiredService<IPlayerAssetTransactionStore>()
            .GetAssetsAsync(userId, CancellationToken.None);
        Assert.Equal(80, assets.OrdinaryCoin);
        Assert.Equal(1, ItemAmount(assets, 3000001));
    }

    [Theory]
    [InlineData("/api", NormalShopCatalog.NormalShopCategory, 810004)]
    [InlineData("/api", NormalShopCatalog.ItemShopCategory, 830004)]
    [InlineData("/api", NormalShopCatalog.DailyShopCategory, 0)]
    [InlineData("/api0000", NormalShopCatalog.NormalShopCategory, 810004)]
    [InlineData("/api0000", NormalShopCatalog.ItemShopCategory, 830004)]
    [InlineData("/api0000", NormalShopCatalog.DailyShopCategory, 0)]
    public async Task ConcurrentEncryptedLimitedPurchasesReplayAcrossPrefixesAndReauthentication(
        string prefix,
        int shopCategory,
        int configuredShopItemId)
    {
        await using var scope = await PostgresNormalShopEndpointScope.CreateAsync();
        SessionCredentials session;
        long userId;
        int purchasedShopItemId;
        string completedOperationId;
        string failedOperationId;
        string completedBodyJson;
        string failedErrorJson;
        string persistenceBeforeReplay;

        using (var factory = scope.CreateFactory())
        {
            using var client = factory.CreateClient();
            var protocol = new ProtocolTestClient(client);
            session = await EstablishSessionAsync(protocol, prefix);
            userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);
            var offer = await ResolveRaceOfferAsync(
                protocol,
                prefix,
                session,
                shopCategory,
                configuredShopItemId);
            purchasedShopItemId = offer.ShopItemId;
            Assert.Equal(shopCategory == NormalShopCatalog.DailyShopCategory ? 100 : 1, offer.PlayerLimit);
            await GrantAsync(
                factory.Services.GetRequiredService<IPlayerAssetTransactionStore>(),
                userId,
                shopCategory == NormalShopCatalog.ItemShopCategory
                    ? 0
                    : offer.OrdinaryCoinPrice * offer.PlayerLimit * 2,
                shopCategory == NormalShopCatalog.ItemShopCategory
                    ? offer.OrdinaryCoinPrice * offer.PlayerLimit * 2
                    : 0);

            var operationStem = $"postgres-normal-shop-endpoint-race-{prefix.Trim('/')}-{shopCategory}";
            var firstOperationId = $"{operationStem}-a";
            var secondOperationId = $"{operationStem}-b";
            var heldPlayerLock = await scope.HoldPlayerAssetLockAsync(userId);
            var firstTask = BuyAsync(
                protocol,
                prefix,
                session,
                shopCategory,
                offer.ShopItemId,
                offer.PlayerLimit,
                firstOperationId);
            var secondTask = BuyAsync(
                protocol,
                prefix,
                session,
                shopCategory,
                offer.ShopItemId,
                offer.PlayerLimit,
                secondOperationId);
            var bothRequestsReachedPlayerLock = false;
            Exception? waitFailure = null;
            try
            {
                bothRequestsReachedPlayerLock = await scope.WaitForBlockedConnectionsAsync(
                    heldPlayerLock.ProcessId,
                    expectedCount: 2,
                    TimeSpan.FromSeconds(10));
            }
            catch (Exception exception)
            {
                waitFailure = exception;
            }
            finally
            {
                await heldPlayerLock.DisposeAsync();
            }

            var responses = await Task.WhenAll(firstTask, secondTask);
            if (waitFailure is not null)
            {
                ExceptionDispatchInfo.Capture(waitFailure).Throw();
            }
            Assert.True(
                bothRequestsReachedPlayerLock,
                "Both encrypted shop requests must reach the shared player advisory lock before it is released.");
            var attempts = new[]
            {
                (OperationId: firstOperationId, Response: responses[0]),
                (OperationId: secondOperationId, Response: responses[1])
            };
            var completed = Assert.Single(
                attempts,
                attempt => attempt.Response.StatusCode == HttpStatusCode.OK);
            var failed = Assert.Single(
                attempts,
                attempt => attempt.Response.StatusCode == HttpStatusCode.BadRequest);
            var completedBody = protocol.DecryptResponseBody(
                completed.Response,
                session.CryptoKey);
            AssertPurchasedOffer(completedBody, offer);
            var failedError = failed.Response.Envelope["error"]!.AsObject();
            AssertPurchaseLimitError(failedError);

            completedOperationId = completed.OperationId;
            failedOperationId = failed.OperationId;
            completedBodyJson = completedBody.ToJsonString();
            failedErrorJson = failedError.ToJsonString();
            await AssertConcurrentEndpointStateAsync(
                scope,
                userId,
                offer,
                completedOperationId,
                failedOperationId,
                completedBody);
            persistenceBeforeReplay = await scope.ReadConcurrentPurchasePersistenceSnapshotAsync(
                userId,
                shopCategory,
                offer.ShopItemId);

            await AssertRaceReplaysAsync(
                protocol,
                prefix,
                session,
                offer,
                completedOperationId,
                failedOperationId,
                completedBodyJson,
                failedErrorJson);
            Assert.Equal(
                persistenceBeforeReplay,
                await scope.ReadConcurrentPurchasePersistenceSnapshotAsync(
                    userId,
                    shopCategory,
                    offer.ShopItemId));
        }

        using (var rebuiltFactory = scope.CreateFactory())
        {
            using var rebuiltClient = rebuiltFactory.CreateClient();
            var rebuiltProtocol = new ProtocolTestClient(rebuiltClient);
            var replayPrefix = prefix == "/api" ? "/api0000" : "/api";
            var reauthenticated = await ReauthenticateAsync(
                rebuiltProtocol,
                replayPrefix,
                session.DeviceUuid);
            var catalog = new NormalShopCatalog();
            var replayOffer = shopCategory switch
            {
                NormalShopCatalog.NormalShopCategory =>
                    catalog.FindNormalOffer(configuredShopItemId),
                NormalShopCatalog.ItemShopCategory =>
                    catalog.FindItemOffer(configuredShopItemId),
                NormalShopCatalog.DailyShopCategory =>
                    catalog.FindDailyCandidate(purchasedShopItemId),
                _ => null
            } ?? throw new InvalidOperationException("The persisted race offer is missing from the catalog.");
            await AssertRaceReplaysAsync(
                rebuiltProtocol,
                replayPrefix,
                reauthenticated,
                replayOffer,
                completedOperationId,
                failedOperationId,
                completedBodyJson,
                failedErrorJson);
        }

        Assert.Equal(
            persistenceBeforeReplay,
            await scope.ReadConcurrentPurchasePersistenceSnapshotAsync(
                userId,
                shopCategory,
                purchasedShopItemId));
    }

    private static async Task<NormalShopOffer> ResolveRaceOfferAsync(
        ProtocolTestClient protocol,
        string prefix,
        SessionCredentials session,
        int shopCategory,
        int configuredShopItemId)
    {
        var catalog = new NormalShopCatalog();
        if (shopCategory == NormalShopCatalog.NormalShopCategory)
        {
            return catalog.FindNormalOffer(configuredShopItemId)
                ?? throw new InvalidOperationException("The normal shop race fixture is missing.");
        }

        if (shopCategory == NormalShopCatalog.ItemShopCategory)
        {
            return catalog.FindItemOffer(configuredShopItemId)
                ?? throw new InvalidOperationException("The item shop race fixture is missing.");
        }

        if (shopCategory != NormalShopCatalog.DailyShopCategory)
        {
            throw new InvalidOperationException("Unsupported shop race category.");
        }

        var list = await protocol.PostEncryptedAsync(
            $"{prefix}/shop/list",
            session.CryptoKey,
            new JsonObject
            {
                ["shop_categories"] = new JsonArray(NormalShopCatalog.DailyShopCategory)
            },
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.OK, list.StatusCode);
        var daily = RequiredSection(
            protocol.DecryptResponseBody(list, session.CryptoKey),
            "daily_shop");
        return ReadDailyOffer(daily["items"]!.AsArray()[0]!);
    }

    private static void AssertPurchasedOffer(JsonObject body, NormalShopOffer offer)
    {
        Assert.Equal(
            offer.ShopCategory.ToString(CultureInfo.InvariantCulture),
            RequiredString(body, "shop_category"));
        var propertyName = offer.ShopCategory == NormalShopCatalog.DailyShopCategory
            ? "daily_item"
            : "shop_item";
        var idName = offer.ShopCategory == NormalShopCatalog.DailyShopCategory
            ? "daily_shop_item_id"
            : "shop_item_id";
        AssertPurchaseResponseShape(body, propertyName);
        Assert.Equal(
            offer.ShopItemId.ToString(CultureInfo.InvariantCulture),
            RequiredString(body[propertyName]!.AsObject(), idName));
    }

    private static void AssertPurchaseLimitError(JsonObject error)
    {
        Assert.Equal(
            NormalShopStore.PurchaseLimitErrorCode,
            RequiredString(error, "code"));
        Assert.Equal(
            "该商品已达到个人购买上限。",
            RequiredString(error, "mes"));
    }

    private static async Task AssertRaceReplaysAsync(
        ProtocolTestClient protocol,
        string prefix,
        SessionCredentials session,
        NormalShopOffer offer,
        string completedOperationId,
        string failedOperationId,
        string completedBodyJson,
        string failedErrorJson)
    {
        var completedReplay = await BuyAsync(
            protocol,
            prefix,
            session,
            offer.ShopCategory,
            offer.ShopItemId,
            offer.PlayerLimit,
            completedOperationId);
        Assert.Equal(HttpStatusCode.OK, completedReplay.StatusCode);
        Assert.Equal(
            completedBodyJson,
            protocol.DecryptResponseBody(
                completedReplay,
                session.CryptoKey).ToJsonString());

        var failedReplay = await BuyAsync(
            protocol,
            prefix,
            session,
            offer.ShopCategory,
            offer.ShopItemId,
            offer.PlayerLimit,
            failedOperationId);
        Assert.Equal(HttpStatusCode.BadRequest, failedReplay.StatusCode);
        var error = failedReplay.Envelope["error"]!.AsObject();
        AssertPurchaseLimitError(error);
        Assert.Equal(failedErrorJson, error.ToJsonString());
    }

    private static async Task AssertConcurrentEndpointStateAsync(
        PostgresNormalShopEndpointScope scope,
        long userId,
        NormalShopOffer offer,
        string completedOperationId,
        string failedOperationId,
        JsonObject completedBody)
    {
        var assets = await scope.ReadAssetsAsync(userId);
        if (offer.ShopCategory == NormalShopCatalog.ItemShopCategory)
        {
            Assert.Equal(offer.OrdinaryCoinPrice * offer.PlayerLimit, assets.FreeCoin);
            Assert.Equal(0, assets.OrdinaryCoin);
        }
        else
        {
            Assert.Equal(offer.OrdinaryCoinPrice * offer.PlayerLimit, assets.OrdinaryCoin);
            Assert.Equal(0, assets.FreeCoin);
        }
        var reward = Assert.Single(
            assets.Items,
            item => item.ItemId == offer.RewardItemId);
        Assert.Equal(offer.RewardAmount * offer.PlayerLimit, reward.Amount);

        var snapshot = JsonNode.Parse(
            await scope.ReadConcurrentPurchasePersistenceSnapshotAsync(
                userId,
                offer.ShopCategory,
                offer.ShopItemId))!.AsObject();
        var dailySnapshots = snapshot["daily_snapshots"]!.AsArray();
        var dailySnapshot = Assert.Single(dailySnapshots)!.AsObject();
        var serverDate = DateOnly.Parse(
            RequiredString(dailySnapshot, "server_date"),
            CultureInfo.InvariantCulture);
        var expectedIds = new NormalShopCatalog()
            .CreateDailyOfferSet(userId, serverDate)
            .Select(candidate => candidate.ShopItemId);
        var actualIds = dailySnapshot["offer_ids"]!.AsArray()
            .Select(node => node!.GetValue<int>());
        Assert.Equal(expectedIds, actualIds);
        Assert.NotNull(dailySnapshot["created_at"]);

        var limit = Assert.Single(snapshot["limits"]!.AsArray())!.AsObject();
        Assert.Equal(offer.PlayerLimit, limit["purchase_count"]!.GetValue<int>());
        var order = Assert.Single(snapshot["orders"]!.AsArray())!.AsObject();
        Assert.Equal(offer.PlayerLimit, order["purchase_num"]!.GetValue<int>());
        // The protocol executor adds live entry availability after settlement;
        // the immutable receipt contains only the settled purchase response.
        var settledBody = completedBody.DeepClone().AsObject();
        Assert.IsType<JsonArray>(settledBody["opened_event_ids"]);
        settledBody.Remove("opened_event_ids");
        settledBody["_shop_stamina_snapshot_version"] = 1;
        AssertJsonEquals(
            settledBody,
            JsonNode.Parse(RequiredString(order, "response_json")));
        Assert.Single(snapshot["asset_transactions"]!.AsArray());
        var ledger = snapshot["asset_ledger"]!.AsArray();
        Assert.Equal(2, ledger.Count);
        Assert.Single(
            ledger,
            row => row!["assortment_type"]!.GetValue<int>() == offer.PaymentAssortmentType &&
                row["asset_id"]!.GetValue<long>() == offer.PaymentAssetId &&
                row["delta"]!.GetValue<long>() == -offer.OrdinaryCoinPrice * offer.PlayerLimit);
        Assert.Single(
            ledger,
            row => row!["assortment_type"]!.GetValue<int>() ==
                    NormalShopCatalog.ItemAssortmentType &&
                row["asset_id"]!.GetValue<long>() == offer.RewardItemId &&
                row["delta"]!.GetValue<long>() == offer.RewardAmount * offer.PlayerLimit);

        var operations = snapshot["operations"]!.AsArray();
        Assert.Equal(2, operations.Count);
        var completedOperation = operations.Single(row =>
            RequiredString(row!.AsObject(), "operation_id") == completedOperationId)!.AsObject();
        Assert.Equal("completed", RequiredString(completedOperation, "state"));
        Assert.Null(completedOperation["error_code"]);
        AssertJsonEquals(
            settledBody,
            JsonNode.Parse(RequiredString(completedOperation, "response_json")));
        var failedOperation = operations.Single(row =>
            RequiredString(row!.AsObject(), "operation_id") == failedOperationId)!.AsObject();
        Assert.Equal("failed", RequiredString(failedOperation, "state"));
        Assert.Equal(
            NormalShopStore.PurchaseLimitErrorCode,
            RequiredString(failedOperation, "error_code"));
        AssertJsonEquals(
            JsonNode.Parse(NormalShopStore.PurchaseLimitResponseJson),
            JsonNode.Parse(RequiredString(failedOperation, "response_json")));
    }

    private static void AssertJsonEquals(JsonNode? expected, JsonNode? actual) =>
        Assert.True(
            JsonNode.DeepEquals(expected, actual),
            $"Expected JSON {expected?.ToJsonString()} but found {actual?.ToJsonString()}.");

    internal static async Task GrantAsync(
        IPlayerAssetTransactionStore assets,
        long userId,
        long ordinaryCoin,
        long freeCoin)
    {
        var mutations = new List<PlayerAssetMutation>();
        if (ordinaryCoin != 0)
        {
            mutations.Add(new PlayerAssetMutation(
                NormalShopCatalog.OrdinaryCoinAssortmentType,
                0,
                ordinaryCoin));
        }

        if (freeCoin != 0)
        {
            mutations.Add(new PlayerAssetMutation(
                NormalShopCatalog.FreePreciousCoinAssortmentType,
                NormalShopCatalog.FreePreciousCoinAssetId,
                freeCoin));
        }

        var key = $"postgres-normal-shop-endpoint-seed:{Guid.NewGuid():N}";
        var result = await assets.TransactAsync(
            new PlayerAssetTransactionCommand(
                userId,
                key,
                key,
                "normal_shop_endpoint_test_seed",
                0,
                mutations,
                "{}",
                DateTimeOffset.UtcNow),
            CancellationToken.None);
        Assert.Equal(PlayerAssetTransactionStatus.Completed, result.Status);
    }

    internal static async Task<SessionCredentials> EstablishSessionAsync(
        ProtocolTestClient protocol,
        string prefix)
    {
        var uuid = $"postgres-normal-shop-endpoint-{Guid.NewGuid():N}";
        var auth = await protocol.PostEncryptedAsync(
            $"{prefix}/user/auth",
            ProtocolCrypto.FixedKey,
            new JsonObject { ["uuid"] = uuid });
        Assert.Equal(HttpStatusCode.OK, auth.StatusCode);
        var authBody = protocol.DecryptResponseBody(auth, ProtocolCrypto.FixedKey);
        var userId = RequiredString(authBody, "user_id");
        var cryptoKey = RequiredString(authBody, "crypto_key");
        var accessToken = RequiredString(auth.Envelope["header"]!.AsObject(), "access_token");

        var create = await protocol.PostEncryptedAsync(
            $"{prefix}/user/create",
            ProtocolCrypto.FixedKey,
            new JsonObject { ["uuid"] = uuid },
            userId,
            accessToken);
        Assert.Equal(HttpStatusCode.OK, create.StatusCode);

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

    internal static async Task<SessionCredentials> ReauthenticateAsync(
        ProtocolTestClient protocol,
        string prefix,
        string uuid)
    {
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

    internal static Task<ProtocolHttpResponse> BuyAsync(
        ProtocolTestClient protocol,
        string prefix,
        SessionCredentials session,
        int category,
        int itemId,
        int quantity,
        string operationId) =>
        protocol.PostEncryptedAsync(
            $"{prefix}/shop/buy_item",
            session.CryptoKey,
            new JsonObject
            {
                ["shop_category"] = category,
                ["shop_item_id"] = itemId,
                ["purchase_num"] = quantity
            },
            session.UserId,
            session.AccessToken,
            session.SessionId,
            operationId: operationId);

    private static NormalShopOffer ReadDailyOffer(JsonNode node)
    {
        var objectNode = node.AsObject();
        return new NormalShopOffer(
            int.Parse(RequiredString(objectNode, "daily_shop_item_id"), CultureInfo.InvariantCulture),
            NormalShopCatalog.DailyShopCategory,
            RequiredString(objectNode, "name"),
            RequiredString(objectNode, "description"),
            RequiredString(objectNode, "image_path"),
            long.Parse(RequiredString(objectNode, "use_ordinary_coin"), CultureInfo.InvariantCulture),
            long.Parse(RequiredString(objectNode, "sale_any_id"), CultureInfo.InvariantCulture),
            long.Parse(RequiredString(objectNode, "sale_any_num"), CultureInfo.InvariantCulture),
            int.Parse(RequiredString(objectNode, "limit_count"), CultureInfo.InvariantCulture),
            int.Parse(RequiredString(objectNode, "sort_no"), CultureInfo.InvariantCulture),
            true);
    }

    private static long ItemAmount(PlayerAssetBalances assets, long itemId) =>
        assets.Items.Single(item => item.ItemId == itemId).Amount;

    private static string LimitCount(JsonObject section, int category, int itemId)
    {
        var idName = category == NormalShopCatalog.DailyShopCategory
            ? "daily_shop_item_id"
            : "shop_item_id";
        return RequiredString(
            section["user_limit_items"]!.AsArray().Single(item =>
                RequiredString(item!.AsObject(), idName) == itemId.ToString(
                    CultureInfo.InvariantCulture))!.AsObject(),
            "count");
    }

    private static JsonObject RequiredSection(JsonObject body, string name) =>
        body[name]?.AsObject()
        ?? throw new InvalidOperationException($"Expected '{name}' section.");

    private static void AssertPurchaseResponseShape(JsonObject body, string populatedProperty)
    {
        // The common protocol layer adds opened event IDs to HTTP responses.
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
        {
            var item = body[populatedProperty]!.AsObject();
            Assert.True(ProtocolTime.TryParse(RequiredString(item, "period_start_time"), out _));
            Assert.Equal("2037-12-31 23:59:59", RequiredString(item, "period_end_time"));
        }
    }

    internal static string RequiredString(JsonObject node, string propertyName) =>
        node[propertyName]?.GetValue<string>()
        ?? throw new InvalidOperationException($"Expected '{propertyName}' to be a string.");

    internal sealed record SessionCredentials(
        string UserId,
        string CryptoKey,
        string AccessToken,
        string SessionId,
        string DeviceUuid);

    internal sealed class PostgresNormalShopEndpointScope : IAsyncDisposable
    {
        private readonly string schemaConnectionString;
        private readonly string schemaName;

        private PostgresNormalShopEndpointScope(
            string schemaConnectionString,
            string schemaName,
            string connectionString)
        {
            this.schemaConnectionString = schemaConnectionString;
            this.schemaName = schemaName;
            ConnectionString = connectionString;
        }

        public string ConnectionString { get; }

        public static async Task<PostgresNormalShopEndpointScope> CreateAsync()
        {
            var schemaConnectionString = PostgresTestEnvironment.RequireConnectionString();
            var schemaName = $"lostflag_normal_shop_endpoint_{Guid.NewGuid():N}";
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
                var configuration = new ConfigurationBuilder()
                    .AddInMemoryCollection(new Dictionary<string, string?>
                    {
                        ["ConnectionStrings:LostFlag"] = connectionString
                    })
                    .Build();
                await PostgresTestEnvironment.MigrateAsync(
                    configuration,
                    CancellationToken.None);
                return new PostgresNormalShopEndpointScope(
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
            new PostgresNormalShopEndpointFactory(ConnectionString);

        public async Task<PlayerAssetBalances> ReadAssetsAsync(long userId)
        {
            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ConnectionStrings:LostFlag"] = ConnectionString
                })
                .Build();
            var assets = new PostgresPlayerAssetStore(configuration);
            await assets.InitializeAsync(CancellationToken.None);
            return await assets.GetAssetsAsync(userId, CancellationToken.None);
        }

        public async Task<PlayerAssetLockLease> HoldPlayerAssetLockAsync(long userId)
        {
            var blockerConnectionString = new NpgsqlConnectionStringBuilder(
                schemaConnectionString)
            {
                SearchPath = schemaName,
                ApplicationName = $"{schemaName}-blocker"
            }.ConnectionString;
            var connection = new NpgsqlConnection(blockerConnectionString);
            await connection.OpenAsync();
            var transaction = await connection.BeginTransactionAsync();
            try
            {
                await PostgresPlayerAssetLock.AcquireAsync(
                    connection,
                    transaction,
                    userId,
                    CancellationToken.None);
                return new PlayerAssetLockLease(connection, transaction);
            }
            catch
            {
                await transaction.DisposeAsync();
                await connection.DisposeAsync();
                throw;
            }
        }

        public async Task<bool> WaitForBlockedConnectionsAsync(
            int blockerProcessId,
            int expectedCount,
            TimeSpan timeout)
        {
            var deadline = DateTimeOffset.UtcNow + timeout;
            await using var connection = new NpgsqlConnection(schemaConnectionString);
            await connection.OpenAsync();
            const string sql =
                """
                SELECT COUNT(DISTINCT activity.pid)
                FROM pg_stat_activity AS activity
                INNER JOIN pg_locks AS locks ON locks.pid = activity.pid
                WHERE activity.datname = current_database()
                  AND activity.application_name = @application_name
                  AND locks.locktype = 'advisory'
                  AND locks.granted = FALSE
                  AND @blocker_pid = ANY (pg_blocking_pids(activity.pid));
                """;
            await using var command = new NpgsqlCommand(sql, connection);
            command.Parameters.AddWithValue("application_name", schemaName);
            command.Parameters.AddWithValue("blocker_pid", blockerProcessId);
            while (DateTimeOffset.UtcNow < deadline)
            {
                if (Convert.ToInt32(await command.ExecuteScalarAsync()) >= expectedCount)
                {
                    return true;
                }

                await Task.Delay(TimeSpan.FromMilliseconds(25));
            }

            return false;
        }

        public Task<string> ReadConcurrentPurchasePersistenceSnapshotAsync(
            long userId,
            int shopCategory,
            int shopItemId) =>
            ScalarAsync<string>(
                """
                SELECT jsonb_build_object(
                    'daily_snapshots', COALESCE((
                        SELECT jsonb_agg(to_jsonb(snapshot_row) ORDER BY server_date)
                        FROM normal_shop_daily_snapshots AS snapshot_row
                        WHERE user_id = @user_id
                    ), '[]'::jsonb),
                    'balances', COALESCE((
                        SELECT jsonb_agg(to_jsonb(balance_row) ORDER BY assortment_type, asset_id)
                        FROM player_asset_balances AS balance_row
                        WHERE user_id = @user_id
                    ), '[]'::jsonb),
                    'limits', COALESCE((
                        SELECT jsonb_agg(to_jsonb(limit_row) ORDER BY scope_date, shop_item_id)
                        FROM normal_shop_purchase_limits AS limit_row
                        WHERE user_id = @user_id
                          AND shop_category = @shop_category
                          AND shop_item_id = @shop_item_id
                    ), '[]'::jsonb),
                    'orders', COALESCE((
                        SELECT jsonb_agg(to_jsonb(order_row) ORDER BY created_at, order_id)
                        FROM normal_shop_orders AS order_row
                        WHERE user_id = @user_id
                          AND shop_category = @shop_category
                          AND shop_item_id = @shop_item_id
                    ), '[]'::jsonb),
                    'asset_transactions', COALESCE((
                        SELECT jsonb_agg(to_jsonb(transaction_row) ORDER BY transaction_id)
                        FROM player_asset_transactions AS transaction_row
                        WHERE user_id = @user_id
                          AND source_kind = 'normal_shop'
                          AND source_id = @shop_item_id
                    ), '[]'::jsonb),
                    'asset_ledger', COALESCE((
                        SELECT jsonb_agg(to_jsonb(ledger_row) ORDER BY ledger_id)
                        FROM player_asset_ledger AS ledger_row
                        WHERE user_id = @user_id
                          AND source_kind = 'normal_shop'
                          AND source_id = @shop_item_id
                    ), '[]'::jsonb),
                    'operations', COALESCE((
                        SELECT jsonb_agg(to_jsonb(operation_row) ORDER BY operation_id)
                        FROM player_operations AS operation_row
                        WHERE user_id = @user_id
                          AND route = 'shop/buy_item'
                    ), '[]'::jsonb)
                )::text;
                """,
                new NpgsqlParameter("user_id", userId),
                new NpgsqlParameter("shop_category", shopCategory),
                new NpgsqlParameter("shop_item_id", shopItemId));

        private async Task<T> ScalarAsync<T>(string sql, params NpgsqlParameter[] parameters)
        {
            await using var connection = new NpgsqlConnection(ConnectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(sql, connection);
            command.Parameters.AddRange(parameters);
            return (T)(await command.ExecuteScalarAsync()
                ?? throw new InvalidOperationException("Expected scalar result."));
        }

        public async ValueTask DisposeAsync() =>
            await DropSchemaAsync(schemaConnectionString, schemaName);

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

    internal sealed class PlayerAssetLockLease(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction) : IAsyncDisposable
    {
        public int ProcessId => connection.ProcessID;

        public async ValueTask DisposeAsync()
        {
            try
            {
                await transaction.RollbackAsync();
            }
            finally
            {
                try
                {
                    await transaction.DisposeAsync();
                }
                finally
                {
                    await connection.DisposeAsync();
                }
            }
        }
    }

    private sealed class PostgresNormalShopEndpointFactory(string connectionString) :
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
