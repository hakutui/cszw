using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed partial class ExpeditionEndpointsIntegrationTests
{
    private const int AcceleratorItemId = 14_000_001;
    private const int AcceleratorShopItemId = 810_022;
    private const int AcceleratorSeconds = 60 * 60;
    private const string CompatibilityServerTime = "2030-05-06T12:00:00+09:00";

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task ExpeditionUseItemsConsumesThePurchasedAcceleratorAndReplaysAcrossPrefixes(
        string prefix)
    {
        var clock = new ManualTimeProvider(
            new DateTimeOffset(2030, 5, 6, 3, 0, 0, TimeSpan.Zero));
        using var lifecycleFactory = factory.WithWebHostBuilder(
            builder =>
            {
                builder.UseSetting("LostFlag:CompatibilityServerTime", CompatibilityServerTime);
                builder.UseSetting("Expedition:EnablePermanentBeforeExpeditionProjection", "true");
                builder.UseSetting("Expedition:EnablePermanentExpeditionLifecycle", "true");
                builder.ConfigureServices(services =>
                {
                    services.RemoveAll<TimeProvider>();
                    services.AddSingleton<TimeProvider>(clock);
                });
            });
        using var client = lifecycleFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);
        var userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);
        var assetTransactions = lifecycleFactory.Services
            .GetRequiredService<IPlayerAssetTransactionStore>();
        var assetReader = lifecycleFactory.Services.GetRequiredService<IPlayerAssetReader>();
        Assert.Same(assetTransactions, assetReader);

        await GrantOrdinaryCoinAsync(assetTransactions, userId, 600);
        var purchase = await BuyAcceleratorsAsync(protocol, prefix, session, 3);
        Assert.Equal(HttpStatusCode.OK, purchase.StatusCode);
        var purchasedAssets = await assetReader.GetAssetsAsync(userId, CancellationToken.None);
        Assert.Equal(0, purchasedAssets.OrdinaryCoin);
        Assert.Equal(3, ItemAmount(purchasedAssets, AcceleratorItemId));

        var offered = await ReadExpeditionRequestAsync(protocol, prefix, session);
        var authId = ReadString(offered, "auth_id");
        Assert.Equal(session.UserId, authId);
        Assert.Equal(session.UserId, ReadString(offered, "user_id"));
        Assert.Equal("0", ReadString(offered, "event_id"));
        Assert.Equal("20", ReadString(offered, "status"));

        var accepted = await protocol.PostEncryptedAsync(
            $"{prefix}/expedition/accept",
            session.CryptoKey,
            BuildAcceptBody(authId),
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
        var acceptedRequest = Assert.Single(
            protocol.DecryptResponseBody(accepted, session.CryptoKey)
                ["user_expedition_requests"]!
                .AsArray())!.AsObject();
        Assert.Equal("30", ReadString(acceptedRequest, "status"));
        var acceptedEndTime = ParseProtocolTime(ReadString(acceptedRequest, "end_time"));

        var operationId = $"expedition-accelerator-{Guid.NewGuid():N}";
        var firstUse = await UseAcceleratorAsync(
            protocol,
            prefix,
            session,
            authId,
            useLegacyStrings: false,
            operationId: operationId);
        Assert.Equal(HttpStatusCode.OK, firstUse.StatusCode);
        var firstUseBody = protocol.DecryptResponseBody(firstUse, session.CryptoKey);
        var firstUseRequest = AssertUseItemsResponse(firstUseBody);
        Assert.Equal(
            acceptedEndTime.AddSeconds(-AcceleratorSeconds),
            ParseProtocolTime(ReadString(firstUseRequest, "end_time")));
        Assert.Equal("3600", ReadString(firstUseRequest, "reduced_time"));
        Assert.Equal(
            2,
            ItemAmount(
                await assetReader.GetAssetsAsync(userId, CancellationToken.None),
                AcceleratorItemId));

        var alternatePrefix = prefix == "/api" ? "/api0000" : "/api";
        var relogin = await ReLoginAsync(protocol, alternatePrefix, session);
        var replay = await UseAcceleratorAsync(
            protocol,
            alternatePrefix,
            relogin,
            authId,
            useLegacyStrings: true,
            operationId: operationId);
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        Assert.True(
            JsonNode.DeepEquals(
                firstUseBody,
                protocol.DecryptResponseBody(replay, relogin.CryptoKey)));
        Assert.Equal(
            2,
            ItemAmount(
                await assetReader.GetAssetsAsync(userId, CancellationToken.None),
                AcceleratorItemId));

        var conflict = await protocol.PostEncryptedAsync(
            $"{alternatePrefix}/expedition/use_items",
            relogin.CryptoKey,
            BuildUseItemsBody(authId, AcceleratorItemId, 2, useLegacyStrings: false),
            relogin.UserId,
            relogin.AccessToken,
            relogin.SessionId,
            operationId: operationId);
        AssertChineseFailure(conflict);
        Assert.Equal(
            2,
            ItemAmount(
                await assetReader.GetAssetsAsync(userId, CancellationToken.None),
                AcceleratorItemId));

        var secondUse = await UseAcceleratorAsync(
            protocol,
            alternatePrefix,
            relogin,
            authId,
            useLegacyStrings: true);
        Assert.Equal(HttpStatusCode.OK, secondUse.StatusCode);
        var secondUseRequest = AssertUseItemsResponse(
            protocol.DecryptResponseBody(secondUse, relogin.CryptoKey));
        Assert.Equal(
            acceptedEndTime.AddSeconds(-2 * AcceleratorSeconds),
            ParseProtocolTime(ReadString(secondUseRequest, "end_time")));

        var legacyReplay = await UseAcceleratorAsync(protocol, alternatePrefix, relogin,
            authId, useLegacyStrings: false);
        Assert.True(JsonNode.DeepEquals(protocol.DecryptResponseBody(secondUse, relogin.CryptoKey),
            protocol.DecryptResponseBody(legacyReplay, relogin.CryptoKey)));

        var finalUse = await UseAcceleratorAsync(
            protocol,
            alternatePrefix,
            relogin,
            authId,
            useLegacyStrings: false,
            operationId: $"final-accelerator-{Guid.NewGuid():N}");
        Assert.Equal(HttpStatusCode.OK, finalUse.StatusCode);
        var finalUseBody = protocol.DecryptResponseBody(finalUse, relogin.CryptoKey);
        var finalUseRequest = AssertUseItemsResponse(finalUseBody);
        var exhausted = Assert.Single(finalUseBody["user_items"]!.AsArray(), item =>
            item!["item_id"]!.GetValue<string>() == AcceleratorItemId.ToString(CultureInfo.InvariantCulture))!;
        Assert.Equal("0", exhausted["item_num"]!.GetValue<string>());
        Assert.Equal(
            ParseProtocolTime(CompatibilityServerTime),
            ParseProtocolTime(ReadString(finalUseRequest, "end_time")));
        Assert.Equal(
            0,
            ItemAmount(
                await assetReader.GetAssetsAsync(userId, CancellationToken.None),
                AcceleratorItemId));

        var expired = await protocol.PostEncryptedAsync(
            $"{alternatePrefix}/expedition/check_expired",
            relogin.CryptoKey,
            new JsonObject(),
            relogin.UserId,
            relogin.AccessToken,
            relogin.SessionId);
        Assert.Equal(HttpStatusCode.OK, expired.StatusCode);
        Assert.Equal(
            "30",
            ReadString(
                Assert.Single(
                    protocol.DecryptResponseBody(expired, relogin.CryptoKey)
                        ["user_expedition_requests"]!
                        .AsArray())!.AsObject(),
                "status"));

        var finishBody = new JsonObject { ["auth_id"] = authId };
        var finished = await protocol.PostEncryptedAsync(
            $"{alternatePrefix}/expedition/finish",
            relogin.CryptoKey,
            finishBody,
            relogin.UserId,
            relogin.AccessToken,
            relogin.SessionId);
        Assert.Equal(HttpStatusCode.OK, finished.StatusCode);
        var finishedBody = protocol.DecryptResponseBody(finished, relogin.CryptoKey);
        Assert.NotEmpty(finishedBody["user_items"]!.AsArray());
        Assert.Equal("200", ReadString(finishedBody["reward"]!.AsObject(), "ordinary_coin"));

        var finishReplay = await protocol.PostEncryptedAsync(
            $"{alternatePrefix}/expedition/finish",
            relogin.CryptoKey,
            finishBody,
            relogin.UserId,
            relogin.AccessToken,
            relogin.SessionId);
        Assert.Equal(HttpStatusCode.OK, finishReplay.StatusCode);
        Assert.True(
            JsonNode.DeepEquals(
                finishedBody,
                protocol.DecryptResponseBody(finishReplay, relogin.CryptoKey)));
        Assert.Equal(
            200,
            (await assetReader.GetAssetsAsync(userId, CancellationToken.None)).OrdinaryCoin);
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task ExpeditionUseItemsRejectsInvalidSelectionsWithoutChangingTheRequestOrInventory(
        string prefix)
    {
        var clock = new ManualTimeProvider(
            new DateTimeOffset(2030, 5, 6, 3, 0, 0, TimeSpan.Zero));
        using var lifecycleFactory = factory.WithWebHostBuilder(
            builder =>
            {
                builder.UseSetting("LostFlag:CompatibilityServerTime", CompatibilityServerTime);
                builder.UseSetting("Expedition:EnablePermanentBeforeExpeditionProjection", "true");
                builder.UseSetting("Expedition:EnablePermanentExpeditionLifecycle", "true");
                builder.ConfigureServices(services =>
                {
                    services.RemoveAll<TimeProvider>();
                    services.AddSingleton<TimeProvider>(clock);
                });
            });
        using var client = lifecycleFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);
        var userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);
        var assetTransactions = lifecycleFactory.Services
            .GetRequiredService<IPlayerAssetTransactionStore>();
        var assetReader = lifecycleFactory.Services.GetRequiredService<IPlayerAssetReader>();
        Assert.Same(assetTransactions, assetReader);
        await GrantItemAsync(assetTransactions, userId, AcceleratorItemId, 1);

        var offered = await ReadExpeditionRequestAsync(protocol, prefix, session);
        var authId = ReadString(offered, "auth_id");
        Assert.Equal(session.UserId, authId);
        Assert.Equal("0", ReadString(offered, "event_id"));
        var offeredEndTime = ReadString(offered, "end_time");

        var notRunning = await UseAcceleratorAsync(
            protocol,
            prefix,
            session,
            authId,
            useLegacyStrings: false);
        AssertChineseFailure(notRunning);
        await AssertUnchangedAsync(
            protocol,
            prefix,
            session,
            assetReader,
            userId,
            authId,
            "20",
            offeredEndTime,
            expectedItemAmount: 1);

        var accepted = await protocol.PostEncryptedAsync(
            $"{prefix}/expedition/accept",
            session.CryptoKey,
            BuildAcceptBody(authId),
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
        var acceptedRequest = Assert.Single(
            protocol.DecryptResponseBody(accepted, session.CryptoKey)
                ["user_expedition_requests"]!
                .AsArray())!.AsObject();
        var runningEndTime = ReadString(acceptedRequest, "end_time");

        var malformed = await protocol.PostEncryptedAsync(
            $"{prefix}/expedition/use_items",
            session.CryptoKey,
            new JsonObject
            {
                ["item_infos"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["auth_id"] = int.Parse(authId, CultureInfo.InvariantCulture),
                        ["items"] = new JsonArray
                        {
                            new JsonObject
                            {
                                ["item_id"] = AcceleratorItemId,
                                ["item_num"] = 1
                            }
                        },
                        ["unexpected"] = true
                    }
                }
            },
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.BadRequest, malformed.StatusCode);
        Assert.Equal(
            "invalid_expedition_use_items",
            ReadString(malformed.Envelope["error"]!.AsObject(), "code"));
        AssertChineseFailure(malformed);
        await AssertUnchangedAsync(
            protocol,
            prefix,
            session,
            assetReader,
            userId,
            authId,
            "30",
            runningEndTime,
            expectedItemAmount: 1);

        var unauthorized = await protocol.PostEncryptedAsync(
            $"{prefix}/expedition/use_items",
            session.CryptoKey,
            BuildUseItemsBody(authId, AcceleratorItemId, 1, useLegacyStrings: false),
            session.UserId,
            session.AccessToken,
            $"forged-{Guid.NewGuid():N}");
        Assert.Equal(HttpStatusCode.BadRequest, unauthorized.StatusCode);
        await AssertUnchangedAsync(
            protocol,
            prefix,
            session,
            assetReader,
            userId,
            authId,
            "30",
            runningEndTime,
            expectedItemAmount: 1);

        var unsupportedItem = await protocol.PostEncryptedAsync(
            $"{prefix}/expedition/use_items",
            session.CryptoKey,
            BuildUseItemsBody(authId, 14_000_003, 1, useLegacyStrings: false),
            session.UserId,
            session.AccessToken,
            session.SessionId);
        AssertChineseFailure(unsupportedItem);
        Assert.Equal(
            "expedition_item_use_unsupported_item",
            ReadString(unsupportedItem.Envelope["error"]!.AsObject(), "code"));
        Assert.Contains(
            "暂不支持",
            ReadString(unsupportedItem.Envelope["error"]!.AsObject(), "mes"));
        await AssertUnchangedAsync(
            protocol,
            prefix,
            session,
            assetReader,
            userId,
            authId,
            "30",
            runningEndTime,
            expectedItemAmount: 1);

        var insufficient = await protocol.PostEncryptedAsync(
            $"{prefix}/expedition/use_items",
            session.CryptoKey,
            BuildUseItemsBody(authId, AcceleratorItemId, 2, useLegacyStrings: true),
            session.UserId,
            session.AccessToken,
            session.SessionId);
        AssertChineseFailure(insufficient);
        await AssertUnchangedAsync(
            protocol,
            prefix,
            session,
            assetReader,
            userId,
            authId,
            "30",
            runningEndTime,
            expectedItemAmount: 1);

        await GrantItemAsync(assetTransactions, userId, AcceleratorItemId, 3);
        var overuse = await protocol.PostEncryptedAsync(
            $"{prefix}/expedition/use_items",
            session.CryptoKey,
            BuildUseItemsBody(authId, AcceleratorItemId, 4, useLegacyStrings: false),
            session.UserId,
            session.AccessToken,
            session.SessionId);
        AssertChineseFailure(overuse);
        await AssertUnchangedAsync(
            protocol,
            prefix,
            session,
            assetReader,
            userId,
            authId,
            "30",
            runningEndTime,
            expectedItemAmount: 4);
    }

    private static Task<ProtocolHttpResponse> BuyAcceleratorsAsync(
        ProtocolTestClient protocol,
        string prefix,
        SessionCredentials session,
        int purchaseCount) =>
        protocol.PostEncryptedAsync(
            $"{prefix}/shop/buy_item",
            session.CryptoKey,
            new JsonObject
            {
                ["shop_category"] = 1,
                ["shop_item_id"] = AcceleratorShopItemId,
                ["purchase_num"] = purchaseCount
            },
            session.UserId,
            session.AccessToken,
            session.SessionId);

    private static Task<ProtocolHttpResponse> UseAcceleratorAsync(
        ProtocolTestClient protocol,
        string prefix,
        SessionCredentials session,
        string authId,
        bool useLegacyStrings,
        string? operationId = null) =>
        protocol.PostEncryptedAsync(
            $"{prefix}/expedition/use_items",
            session.CryptoKey,
            BuildUseItemsBody(authId, AcceleratorItemId, 1, useLegacyStrings),
            session.UserId,
            session.AccessToken,
            session.SessionId,
            operationId: operationId);

    private static JsonObject BuildUseItemsBody(
        string authId,
        int itemId,
        int itemAmount,
        bool useLegacyStrings)
    {
        var parsedAuthId = int.Parse(authId, CultureInfo.InvariantCulture);
        return new JsonObject
        {
            ["item_infos"] = new JsonArray
            {
                new JsonObject
                {
                    ["auth_id"] = useLegacyStrings
                        ? JsonValue.Create(parsedAuthId.ToString(CultureInfo.InvariantCulture))
                        : JsonValue.Create(parsedAuthId),
                    ["items"] = new JsonArray
                    {
                        new JsonObject
                        {
                            ["item_id"] = useLegacyStrings
                                ? JsonValue.Create(itemId.ToString(CultureInfo.InvariantCulture))
                                : JsonValue.Create(itemId),
                            ["item_num"] = useLegacyStrings
                                ? JsonValue.Create(itemAmount.ToString(CultureInfo.InvariantCulture))
                                : JsonValue.Create(itemAmount)
                        }
                    }
                }
            }
        };
    }

    private static async Task<JsonObject> ReadExpeditionRequestAsync(
        ProtocolTestClient protocol,
        string prefix,
        SessionCredentials session)
    {
        var response = await protocol.PostEncryptedAsync(
            $"{prefix}/expedition/list",
            session.CryptoKey,
            new JsonObject(),
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return Assert.Single(
            protocol.DecryptResponseBody(response, session.CryptoKey)
                ["user_expedition_requests"]!
                .AsArray())!.AsObject();
    }

    private static JsonObject AssertUseItemsResponse(JsonObject body)
    {
        Assert.NotNull(body["user_items"]);
        var request = Assert.Single(body["user_expedition_requests"]!.AsArray())!.AsObject();
        Assert.NotNull(request["received_time"]);
        Assert.NotNull(request["reduced_time"]);
        Assert.NotNull(request["end_time"]);
        _ = ReadString(request, "received_time");
        _ = ReadString(request, "reduced_time");
        _ = ReadString(request, "end_time");
        return request;
    }

    private static async Task AssertUnchangedAsync(
        ProtocolTestClient protocol,
        string prefix,
        SessionCredentials session,
        IPlayerAssetReader assets,
        long userId,
        string authId,
        string expectedStatus,
        string expectedEndTime,
        long expectedItemAmount)
    {
        var request = await ReadExpeditionRequestAsync(protocol, prefix, session);
        Assert.Equal(authId, ReadString(request, "auth_id"));
        Assert.Equal(expectedStatus, ReadString(request, "status"));
        Assert.Equal(expectedEndTime, ReadString(request, "end_time"));
        Assert.Equal(
            expectedItemAmount,
            ItemAmount(await assets.GetAssetsAsync(userId, CancellationToken.None), AcceleratorItemId));
    }

    private static async Task GrantOrdinaryCoinAsync(
        IPlayerAssetTransactionStore assets,
        long userId,
        long amount)
    {
        var key = $"expedition-accelerator-coin-seed:{Guid.NewGuid():N}";
        var result = await assets.TransactAsync(
            new PlayerAssetTransactionCommand(
                userId,
                key,
                key,
                "expedition_accelerator_test",
                AcceleratorShopItemId,
                [new PlayerAssetMutation(
                    NormalShopCatalog.OrdinaryCoinAssortmentType,
                    0,
                    amount)],
                "{}",
                DateTimeOffset.UtcNow),
            CancellationToken.None);
        Assert.Equal(PlayerAssetTransactionStatus.Completed, result.Status);
    }

    private static async Task GrantItemAsync(
        IPlayerAssetTransactionStore assets,
        long userId,
        int itemId,
        long amount)
    {
        var key = $"expedition-accelerator-item-seed:{Guid.NewGuid():N}";
        var result = await assets.TransactAsync(
            new PlayerAssetTransactionCommand(
                userId,
                key,
                key,
                "expedition_accelerator_test",
                itemId,
                [new PlayerAssetMutation(
                    ExpeditionItemUsePolicy.ItemAssortmentType,
                    itemId,
                    amount)],
                "{}",
                DateTimeOffset.UtcNow),
            CancellationToken.None);
        Assert.Equal(PlayerAssetTransactionStatus.Completed, result.Status);
    }

    private static long ItemAmount(PlayerAssetBalances assets, int itemId) =>
        assets.Items.SingleOrDefault(item => item.ItemId == itemId)?.Amount ?? 0;

    private static string ReadString(JsonObject body, string property) =>
        body[property]?.GetValue<string>()
        ?? throw new InvalidOperationException($"Expected string property '{property}'.");

    private static void AssertChineseFailure(ProtocolHttpResponse response)
    {
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var message = ReadString(response.Envelope["error"]!.AsObject(), "mes");
        Assert.Contains(message, character => character is >= '\u4e00' and <= '\u9fff');
    }
}
