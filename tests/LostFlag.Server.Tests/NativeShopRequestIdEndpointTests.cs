using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Storage;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using static LostFlag.Server.Tests.PostgresNormalShopEndpointIntegrationTests;

namespace LostFlag.Server.Tests;

public sealed class NativeShopRequestIdEndpointTests
{
    public static IEnumerable<object[]> Cases => new[] { "/api", "/api0000" }
        .SelectMany(prefix => new[] { 1, 2, 3 }.Select(category => new object[] { prefix, category }));

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task PostgresNativeBodyIdDistinguishesNewPurchasesFromRetriesAcrossRebuild(string prefix, int category)
    {
        await using var scope = await PostgresNormalShopEndpointScope.CreateAsync();
        SessionCredentials session;
        NormalShopOffer offer;
        string firstJson;
        PlayerAssetBalances finalAssets;
        using (var factory = scope.CreateFactory())
        {
            using var client = factory.CreateClient();
            var protocol = new ProtocolTestClient(client);
            session = await EstablishSessionAsync(protocol, prefix);
            var user = long.Parse(session.UserId, CultureInfo.InvariantCulture);
            var assets = factory.Services.GetRequiredService<IPlayerAssetTransactionStore>();
            await GrantAsync(assets, user, 10000, 10000);
            var catalog = new NormalShopCatalog();
            offer = category switch
            {
                1 => catalog.FindNormalOffer(810001)!,
                3 => catalog.FindItemOffer(830001)!,
                _ => catalog.CreateDailyOfferSet(user, GameBusinessCalendar.GetBusinessDate(DateTimeOffset.UtcNow)).First()
            };
            var first = await Buy(protocol, session, prefix, offer, "native-shop-first");
            Assert.Equal(HttpStatusCode.OK, first.StatusCode);
            firstJson = protocol.DecryptResponseBody(first, session.CryptoKey).ToJsonString();
            var sameOrder = await Buy(protocol, session, prefix, offer, "native-shop-first");
            Assert.Equal(firstJson, protocol.DecryptResponseBody(sameOrder, session.CryptoKey).ToJsonString());
            var second = await Buy(protocol, session, prefix, offer, "native-shop-second");
            var bought = category == 2 ? 1 : 2;
            if (category == 2)
                Assert.Equal(NormalShopStore.PurchaseLimitErrorCode, second.Envelope["error"]!["code"]!.GetValue<string>());
            else
                Assert.True(second.StatusCode == HttpStatusCode.OK, second.Envelope.ToJsonString());
            finalAssets = await assets.GetAssetsAsync(user, CancellationToken.None);
            Assert.Equal(10000 - (category == 3 ? bought * offer.OrdinaryCoinPrice : 0), finalAssets.FreeCoin);
            Assert.Equal(10000 - (category != 3 ? bought * offer.OrdinaryCoinPrice : 0), finalAssets.OrdinaryCoin);
            Assert.Equal(bought * offer.RewardAmount, finalAssets.Items.Single(i => i.ItemId == offer.RewardItemId).Amount);
            var bad = await Buy(protocol, session, prefix, offer, "invalid/id");
            Assert.Equal("operation_id_invalid", bad.Envelope["error"]!["code"]!.GetValue<string>());
            var conflictingBody = Body(offer, "native-shop-first");
            conflictingBody["purchase_num"] = 2;
            var conflict = await Post(protocol, session, prefix, conflictingBody);
            Assert.Equal("normal_shop_operation_conflict", conflict.Envelope["error"]!["code"]!.GetValue<string>());
        }
        using var rebuilt = scope.CreateFactory();
        using var rebuiltClient = rebuilt.CreateClient();
        var rebuiltProtocol = new ProtocolTestClient(rebuiltClient);
        var replay = await Buy(rebuiltProtocol, session, prefix, offer, "native-shop-first");
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        Assert.Equal(firstJson, rebuiltProtocol.DecryptResponseBody(replay, session.CryptoKey).ToJsonString());
        var current = await scope.ReadAssetsAsync(long.Parse(session.UserId, CultureInfo.InvariantCulture));
        Assert.Equal(System.Text.Json.JsonSerializer.Serialize(finalAssets), System.Text.Json.JsonSerializer.Serialize(current));
    }

    private static JsonObject Body(NormalShopOffer offer, string id) => new()
    {
        ["shop_category"] = offer.ShopCategory, ["shop_item_id"] = offer.ShopItemId,
        ["purchase_num"] = 1, ["request_id"] = id
    };
    private static Task<ProtocolHttpResponse> Buy(ProtocolTestClient protocol, SessionCredentials session, string prefix,
        NormalShopOffer offer, string id) => Post(protocol, session, prefix, Body(offer, id));
    private static Task<ProtocolHttpResponse> Post(ProtocolTestClient protocol, SessionCredentials session, string prefix,
        JsonObject body) => protocol.PostEncryptedAsync(prefix + "/shop/buy_item", session.CryptoKey, body,
            session.UserId, session.AccessToken, session.SessionId);
}
