using System.Globalization;
using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Endpoints;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LostFlag.Server.Tests;

/// <summary>
/// End-to-end coverage for the inventory sell window: <c>/item/sale</c> moves bag items
/// into ordinary coin at the Master price, while <c>/item/exchange</c> moves a
/// selected unit's exclusive awakening material into generic material.
/// </summary>
public sealed class ItemSaleEndpointsIntegrationTests(LostFlagFactory factory) :
    IClassFixture<LostFlagFactory>
{
    private const int GuideBookId = 3_000_001;       // 兵法指南书：初传, 200 coin
    private const long GuideBookPrice = 200;
    private const int ZeroPricedItemId = 2_011_701;  // 露娜的御魂, the only sellable 0-coin row
    private const int NotForSaleItemId = 2_000_001;  // an awakening shard: is_not_for_sale = 1
    private const int OrdinaryCoin = ItemSaleCatalog.OrdinaryCoinAssortmentType;
    private const int ItemWallet = ItemSaleCatalog.ItemAssortmentType;

    private int ExchangeSourceItemId => factory.Services
        .GetRequiredService<UnitRankUpCatalog>()
        .Units[0]
        .SegmentItemId;

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task SellingAPricedItemDebitsTheBagAndCreditsCoin(string prefix)
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);
        await GrantAsync(session.UserIdValue, new PlayerAssetMutation(ItemWallet, GuideBookId, 10));
        var before = await ReadAssetsAsync(session.UserIdValue);

        var response = await SellAsync(protocol, prefix, session, GuideBookId, 3);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = protocol.DecryptResponseBody(response, session.CryptoKey);
        var sale = Assert.Single(body["sales"]!.AsArray())!.AsObject();
        Assert.Equal(OrdinaryCoin.ToString(CultureInfo.InvariantCulture), sale["any_type"]!.GetValue<string>());
        Assert.Equal("0", sale["any_id"]!.GetValue<string>());
        Assert.Equal("600", sale["any_num"]!.GetValue<string>());
        var sold = Assert.Single(body["sold_items"]!.AsArray())!.AsObject();
        var inventory = Assert.Single(body["user_items"]!.AsArray(), item =>
            item!["item_id"]!.GetValue<string>() == GuideBookId.ToString(CultureInfo.InvariantCulture))!;
        Assert.Equal("7", inventory["item_num"]!.GetValue<string>());
        Assert.Equal(GuideBookId.ToString(CultureInfo.InvariantCulture), sold["item_id"]!.GetValue<string>());
        Assert.Equal("3", sold["num"]!.GetValue<string>());

        var after = await ReadAssetsAsync(session.UserIdValue);
        Assert.Equal(ItemAmount(before, GuideBookId) - 3, ItemAmount(after, GuideBookId));
        Assert.Equal(before.OrdinaryCoin + 3 * GuideBookPrice, after.OrdinaryCoin);
    }

    /// <summary>
    /// WebApiHelper posts both ids as strings in some call sites and as numbers in
    /// others, so the flow accepts either shape rather than rejecting a real device.
    /// </summary>
    [Fact]
    public async Task SellingAcceptsNumericStringsForItemIdAndQuantity()
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api");
        await GrantAsync(session.UserIdValue, new PlayerAssetMutation(ItemWallet, GuideBookId, 4));
        var before = await ReadAssetsAsync(session.UserIdValue);

        var response = await protocol.PostEncryptedAsync(
            "/api/item/sale",
            session.CryptoKey,
            new JsonObject
            {
                ["user_id"] = session.UserId,
                ["item_id"] = GuideBookId.ToString(CultureInfo.InvariantCulture),
                ["num"] = "2"
            },
            session.UserId,
            session.AccessToken,
            session.SessionId);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var after = await ReadAssetsAsync(session.UserIdValue);
        Assert.Equal(ItemAmount(before, GuideBookId) - 2, ItemAmount(after, GuideBookId));
        Assert.Equal(before.OrdinaryCoin + 2 * GuideBookPrice, after.OrdinaryCoin);
    }

    /// <summary>
    /// Master ships exactly one sellable item priced at 0. A zero coin credit would be
    /// rejected by PlayerAssetPolicy.ValidateTransaction and surface as a 500, so the
    /// flow has to emit the debit alone.
    /// </summary>
    [Fact]
    public async Task SellingTheZeroPricedItemDebitsTheBagWithoutCreditingCoin()
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api");
        await GrantAsync(session.UserIdValue, new PlayerAssetMutation(ItemWallet, ZeroPricedItemId, 2));
        var before = await ReadAssetsAsync(session.UserIdValue);

        var response = await SellAsync(protocol, "/api", session, ZeroPricedItemId, 1);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var sale = Assert.Single(
            protocol.DecryptResponseBody(response, session.CryptoKey)["sales"]!.AsArray())!.AsObject();
        Assert.Equal("0", sale["any_num"]!.GetValue<string>());

        var after = await ReadAssetsAsync(session.UserIdValue);
        Assert.Equal(ItemAmount(before, ZeroPricedItemId) - 1, ItemAmount(after, ZeroPricedItemId));
        Assert.Equal(before.OrdinaryCoin, after.OrdinaryCoin);
    }

    /// <summary>
    /// Membership in the ledger is the authorisation rule, so an item Master flags
    /// is_not_for_sale and an id that does not exist are the same refusal.
    /// </summary>
    [Theory]
    [InlineData(NotForSaleItemId)]
    [InlineData(999_999_999)]
    public async Task ItemsOutsideTheSaleLedgerAreRefusedWithoutTouchingAssets(int itemId)
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api");
        await GrantAsync(
            session.UserIdValue,
            new PlayerAssetMutation(ItemWallet, itemId, 5),
            new PlayerAssetMutation(OrdinaryCoin, 0, 1000));
        var before = await ReadAssetsAsync(session.UserIdValue);

        var response = await SellAsync(protocol, "/api", session, itemId, 1);

        AssertRefused(response, "item_sale_not_for_sale");
        AssertSameAssets(before, await ReadAssetsAsync(session.UserIdValue));
    }

    public static IEnumerable<object[]> MalformedBodies() =>
    [
        [new JsonObject { ["item_id"] = GuideBookId }],                                   // no num
        [new JsonObject { ["num"] = 1 }],                                                 // no item_id
        [new JsonObject { ["item_id"] = GuideBookId, ["num"] = 1, ["extra"] = 1 }],       // unexpected key
        [new JsonObject { ["item_id"] = GuideBookId, ["num"] = 0 }],                      // zero quantity
        [new JsonObject { ["item_id"] = GuideBookId, ["num"] = -1 }],                     // negative quantity
        [new JsonObject { ["item_id"] = GuideBookId, ["num"] = (long)int.MaxValue + 1 }],
        [new JsonObject { ["item_id"] = 0, ["num"] = 1 }],
        [new JsonObject { ["item_id"] = -GuideBookId, ["num"] = 1 }],
        [new JsonObject { ["item_id"] = "not-a-number", ["num"] = 1 }],
        [new JsonObject { ["item_id"] = GuideBookId, ["num"] = "1.5" }]
    ];

    [Theory]
    [MemberData(nameof(MalformedBodies))]
    public async Task MalformedSaleBodiesAreRefusedWithoutTouchingAssets(JsonObject body)
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api");
        await GrantAsync(session.UserIdValue, new PlayerAssetMutation(ItemWallet, GuideBookId, 10));
        var before = await ReadAssetsAsync(session.UserIdValue);

        var request = new JsonObject { ["user_id"] = session.UserId };
        foreach (var property in body)
        {
            request[property.Key] = property.Value?.DeepClone();
        }

        var response = await protocol.PostEncryptedAsync(
            "/api/item/sale",
            session.CryptoKey,
            request,
            session.UserId,
            session.AccessToken,
            session.SessionId);

        AssertRefused(response, "invalid_item_sale_body");
        AssertSameAssets(before, await ReadAssetsAsync(session.UserIdValue));
    }

    /// <summary>
    /// The request quantity is an Int32. Its positive upper bound remains legal
    /// when the bag covers it; compute the gross in Int64 before applying the cap.
    /// </summary>
    [Fact]
    public async Task TheMaximumQuantityIsItselfAcceptedWhenTheBagCoversIt()
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api");
        await GrantAsync(
            session.UserIdValue,
            new PlayerAssetMutation(ItemWallet, GuideBookId, ItemSaleCatalog.MaximumSaleQuantity));
        var before = await ReadAssetsAsync(session.UserIdValue);

        var response = await SellAsync(
            protocol, "/api", session, GuideBookId, ItemSaleCatalog.MaximumSaleQuantity);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var after = await ReadAssetsAsync(session.UserIdValue);
        Assert.Equal(0, ItemAmount(after, GuideBookId));
        Assert.Equal(999_999_999L, after.OrdinaryCoin);
        var body = protocol.DecryptResponseBody(response, session.CryptoKey);
        Assert.Equal((ItemSaleCatalog.MaximumSaleQuantity * GuideBookPrice - (999_999_999L - before.OrdinaryCoin))
            .ToString(CultureInfo.InvariantCulture), body["sales"]![0]!["discarded_num"]!.ToString());
    }

    [Theory]
    [InlineData("/api", 999_999_949L, 50)]
    [InlineData("/api0000", 999_999_999L, 0)]
    [InlineData("/api", 1_003_000_000L, 0)]
    public async Task OverflowStillSellsExactlyOnce(string prefix, long balance, int credited)
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);
        var user = session.UserIdValue;
        var before = await ReadAssetsAsync(user);
        await GrantAsync(user, new PlayerAssetMutation(ItemWallet, GuideBookId, 5),
            new PlayerAssetMutation(OrdinaryCoin, 0, balance - before.OrdinaryCoin));
        var op = Guid.NewGuid().ToString("N");
        for (int attempt = 0; attempt < 2; attempt++)
        {
            var response = await SellAsync(protocol, prefix, session, GuideBookId, 3, op);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var sale = protocol.DecryptResponseBody(response, session.CryptoKey)["sales"]![0]!;
            Assert.Equal(credited.ToString(), sale["any_num"]!.ToString());
            Assert.Equal((600 - credited).ToString(), sale["discarded_num"]!.ToString());
            var after = await ReadAssetsAsync(user);
            Assert.Equal(balance + credited, after.OrdinaryCoin);
            Assert.Equal(2, ItemAmount(after, GuideBookId));
        }
    }

    [Theory]
    [InlineData("/api", 3_000_001, 9999, 200)]
    [InlineData("/api0000", 3_000_001, 9999, 200)]
    [InlineData("/api", 3_000_001, 10000, 200)]
    [InlineData("/api0000", 3_000_001, 10000, 200)]
    [InlineData("/api", 3_000_001, 10001, 200)]
    [InlineData("/api0000", 3_000_001, 10001, 200)]
    [InlineData("/api", 3_000_001, 99999, 200)]
    [InlineData("/api0000", 3_000_001, 99999, 200)]
    [InlineData("/api", 3_000_002, 10001, 700)]
    [InlineData("/api0000", 3_000_002, 10001, 700)]
    [InlineData("/api", 3_000_003, 10001, 2000)]
    [InlineData("/api0000", 3_000_003, 10001, 2000)]
    [InlineData("/api", 3_000_004, 10001, 10000)]
    [InlineData("/api0000", 3_000_004, 10001, 10000)]
    public async Task LargeGuideBookSalesUseTheMasterPriceAndReplayWithoutDoubleDebit(
        string prefix, int itemId, int quantity, long unitPrice)
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);
        await GrantAsync(session.UserIdValue, new PlayerAssetMutation(ItemWallet, itemId, quantity + 3L));
        var before = await ReadAssetsAsync(session.UserIdValue);
        var operationId = $"large-book-sale-{Guid.NewGuid():N}";

        var first = await SellAsync(protocol, prefix, session, itemId, quantity, operationId);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        var body = protocol.DecryptResponseBody(first, session.CryptoKey);
        var sale = Assert.Single(body["sales"]!.AsArray())!;
        Assert.Equal((quantity * unitPrice).ToString(CultureInfo.InvariantCulture),
            sale["any_num"]!.GetValue<string>());
        AssertItem(body["user_items"]!.AsArray(), itemId, 3);
        Assert.Equal(quantity.ToString(CultureInfo.InvariantCulture),
            Assert.Single(body["sold_items"]!.AsArray())!["num"]!.GetValue<string>());
        var after = await ReadAssetsAsync(session.UserIdValue);
        Assert.Equal(ItemAmount(before, itemId) - quantity, ItemAmount(after, itemId));
        Assert.Equal(before.OrdinaryCoin + quantity * unitPrice, after.OrdinaryCoin);

        var replay = await SellAsync(protocol, prefix, session, itemId, quantity, operationId);
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        Assert.True(JsonNode.DeepEquals(body, protocol.DecryptResponseBody(replay, session.CryptoKey)));
        AssertSameAssets(after, await ReadAssetsAsync(session.UserIdValue));

        var conflict = await SellAsync(protocol, prefix, session, itemId, quantity - 1, operationId);
        AssertRefused(conflict, "item_sale_operation_conflict");
        AssertSameAssets(after, await ReadAssetsAsync(session.UserIdValue));
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task LargeGuideBookSaleStillRequiresTheFullInventory(string prefix)
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);
        await GrantAsync(session.UserIdValue, new PlayerAssetMutation(ItemWallet, GuideBookId, 10000));
        var before = await ReadAssetsAsync(session.UserIdValue);

        var response = await SellAsync(protocol, prefix, session, GuideBookId, 10001);

        AssertRefused(response, "item_sale_insufficient");
        AssertSameAssets(before, await ReadAssetsAsync(session.UserIdValue));
    }

    [Fact]
    public async Task SellingMoreThanTheBagHoldsIsRefusedAsInsufficientRatherThanFailing()
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api");
        await GrantAsync(session.UserIdValue, new PlayerAssetMutation(ItemWallet, GuideBookId, 2));
        var before = await ReadAssetsAsync(session.UserIdValue);

        var response = await SellAsync(protocol, "/api", session, GuideBookId, 3);

        AssertRefused(response, "item_sale_insufficient");
        AssertSameAssets(before, await ReadAssetsAsync(session.UserIdValue));
    }

    [Fact]
    public async Task SellingAnItemTheBagNeverHeldIsRefusedAsInsufficient()
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api");
        var before = await ReadAssetsAsync(session.UserIdValue);

        var response = await SellAsync(protocol, "/api", session, GuideBookId, 1);

        AssertRefused(response, "item_sale_insufficient");
        AssertSameAssets(before, await ReadAssetsAsync(session.UserIdValue));
    }

    [Fact]
    public async Task SellingOnBehalfOfAnotherPlayerIsRefused()
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api");
        await GrantAsync(session.UserIdValue, new PlayerAssetMutation(ItemWallet, GuideBookId, 5));
        var before = await ReadAssetsAsync(session.UserIdValue);

        var response = await protocol.PostEncryptedAsync(
            "/api/item/sale",
            session.CryptoKey,
            new JsonObject
            {
                ["user_id"] = (session.UserIdValue + 1).ToString(CultureInfo.InvariantCulture),
                ["item_id"] = GuideBookId,
                ["num"] = 1
            },
            session.UserId,
            session.AccessToken,
            session.SessionId);

        AssertRefused(response, "item_user_mismatch");
        AssertSameAssets(before, await ReadAssetsAsync(session.UserIdValue));
    }

    /// <summary>
    /// Both routes read the bag, so both have to stand on a real login. The loose host
    /// is what makes this observable: with RequireSessionId off the protocol layer
    /// authorises on the access token alone and hands the flow a player with no session,
    /// which is exactly the case ItemFlowService.RequireSession exists to catch.
    /// </summary>
    [Theory]
    [InlineData("/api/item/sale")]
    [InlineData("/api/item/exchange")]
    public async Task NeitherItemRouteRunsWithoutASessionId(string path)
    {
        using var looseFactory = new BoundaryLooseSessionFactory();
        using var client = looseFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api");

        var response = await protocol.PostEncryptedAsync(
            path,
            session.CryptoKey,
            new JsonObject { ["user_id"] = session.UserId, ["item_id"] = GuideBookId, ["num"] = 1 },
            session.UserId,
            session.AccessToken);

        AssertRefused(response, "unauthorized");
    }

    /// <summary>
    /// On the shipped host the session id is checked against the stored one, so a
    /// tampered id is rejected before either flow runs.
    /// </summary>
    [Theory]
    [InlineData("/api/item/sale")]
    [InlineData("/api/item/exchange")]
    public async Task NeitherItemRouteAcceptsAForgedSessionId(string path)
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api");
        await GrantAsync(session.UserIdValue, new PlayerAssetMutation(ItemWallet, GuideBookId, 5));
        var before = await ReadAssetsAsync(session.UserIdValue);

        var response = await protocol.PostEncryptedAsync(
            path,
            session.CryptoKey,
            new JsonObject { ["user_id"] = session.UserId, ["item_id"] = GuideBookId, ["num"] = 1 },
            session.UserId,
            session.AccessToken,
            $"{session.SessionId}-forged");

        AssertRefused(response, "unauthorized");
        AssertSameAssets(before, await ReadAssetsAsync(session.UserIdValue));
    }

    /// <summary>
    /// Probes and tests opt into replay protection by sending X-LF-Operation-Id; the
    /// second send must return the stored receipt rather than debiting the bag twice.
    /// </summary>
    [Fact]
    public async Task ResendingASaleUnderTheSameOperationIdReplaysTheStoredReceipt()
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api");
        await GrantAsync(session.UserIdValue, new PlayerAssetMutation(ItemWallet, GuideBookId, 3));
        var before = await ReadAssetsAsync(session.UserIdValue);
        var operationId = $"item-sale-replay-{Guid.NewGuid():N}";

        var first = await SellAsync(protocol, "/api", session, GuideBookId, 3, operationId);
        var afterFirst = await ReadAssetsAsync(session.UserIdValue);
        var second = await SellAsync(protocol, "/api", session, GuideBookId, 3, operationId);

        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        var exhausted = Assert.Single(protocol.DecryptResponseBody(first, session.CryptoKey)["user_items"]!.AsArray(),
            item => item!["item_id"]!.GetValue<string>() == GuideBookId.ToString(CultureInfo.InvariantCulture))!;
        Assert.Equal("0", exhausted["item_num"]!.GetValue<string>());
        Assert.True(JsonNode.DeepEquals(
            protocol.DecryptResponseBody(first, session.CryptoKey),
            protocol.DecryptResponseBody(second, session.CryptoKey)));
        Assert.Equal(ItemAmount(before, GuideBookId) - 3, ItemAmount(afterFirst, GuideBookId));
        AssertSameAssets(afterFirst, await ReadAssetsAsync(session.UserIdValue));
    }

    [Fact]
    public async Task ReusingAnOperationIdForADifferentSaleConflicts()
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api");
        await GrantAsync(session.UserIdValue, new PlayerAssetMutation(ItemWallet, GuideBookId, 10));
        var operationId = $"item-sale-conflict-{Guid.NewGuid():N}";

        var first = await SellAsync(protocol, "/api", session, GuideBookId, 3, operationId);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        var afterFirst = await ReadAssetsAsync(session.UserIdValue);

        var second = await SellAsync(protocol, "/api", session, GuideBookId, 4, operationId);

        AssertRefused(second, "item_sale_operation_conflict");
        AssertSameAssets(afterFirst, await ReadAssetsAsync(session.UserIdValue));
    }

    /// <summary>
    /// The native client never sends the header, and selling the same item twice in a
    /// row is a legal player action — collapsing the second sale into the first would
    /// silently swallow it.
    /// </summary>
    [Fact]
    public async Task RepeatedIdenticalSalesWithoutAnOperationIdAreBothApplied()
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api");
        await GrantAsync(session.UserIdValue, new PlayerAssetMutation(ItemWallet, GuideBookId, 10));
        var before = await ReadAssetsAsync(session.UserIdValue);

        Assert.Equal(HttpStatusCode.OK, (await SellAsync(protocol, "/api", session, GuideBookId, 3)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await SellAsync(protocol, "/api", session, GuideBookId, 3)).StatusCode);

        var after = await ReadAssetsAsync(session.UserIdValue);
        Assert.Equal(ItemAmount(before, GuideBookId) - 6, ItemAmount(after, GuideBookId));
        Assert.Equal(before.OrdinaryCoin + 6 * GuideBookPrice, after.OrdinaryCoin);
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task ExchangeMovesSelectedUnitMaterialIntoGenericMaterial(string prefix)
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);
        await GrantAsync(
            session.UserIdValue,
            new PlayerAssetMutation(ItemWallet, ExchangeSourceItemId, 5));
        await GrantAsync(
            session.UserIdValue,
            new PlayerAssetMutation(ItemWallet, UnitRankUpCatalog.CommonMaterialItemId, 1));
        var before = await ReadAssetsAsync(session.UserIdValue);

        var response = await ExchangeAsync(protocol, prefix, session, ExchangeSourceItemId, 2);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = protocol.DecryptResponseBody(response, session.CryptoKey);
        AssertItem(body["before_user_items"]!.AsArray(), UnitRankUpCatalog.CommonMaterialItemId, 1);
        AssertItem(body["before_user_items"]!.AsArray(), ExchangeSourceItemId, 5);
        AssertItem(body["user_items"]!.AsArray(), UnitRankUpCatalog.CommonMaterialItemId, 3);
        AssertItem(body["user_items"]!.AsArray(), ExchangeSourceItemId, 3);
        Assert.Equal(ExchangeSourceItemId.ToString(CultureInfo.InvariantCulture),
            body["exchanged_from"]!["item_id"]!.GetValue<string>());
        Assert.Equal(UnitRankUpCatalog.CommonMaterialItemId.ToString(CultureInfo.InvariantCulture),
            body["exchanged_to"]!["item_id"]!.GetValue<string>());
        Assert.Equal("2", body["exchanged_from"]!["num"]!.GetValue<string>());
        Assert.Equal("2", body["exchanged_to"]!["num"]!.GetValue<string>());

        var after = await ReadAssetsAsync(session.UserIdValue);
        Assert.Equal(ItemAmount(before, UnitRankUpCatalog.CommonMaterialItemId) + 2,
            ItemAmount(after, UnitRankUpCatalog.CommonMaterialItemId));
        Assert.Equal(ItemAmount(before, ExchangeSourceItemId) - 2,
            ItemAmount(after, ExchangeSourceItemId));
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task ExchangeWithNativeNumericBodyAndUuidSucceedsWithoutGenericMaterial(string prefix)
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);
        await GrantAsync(session.UserIdValue,
            new PlayerAssetMutation(ItemWallet, ExchangeSourceItemId, 2));

        var response = await protocol.PostEncryptedAsync(
            $"{prefix}/item/exchange",
            session.CryptoKey,
            new JsonObject
            {
                ["user_id"] = session.UserIdValue,
                ["uuid"] = "native-item-exchange",
                ["item_id"] = ExchangeSourceItemId,
                ["num"] = 2
            },
            session.UserId,
            session.AccessToken,
            session.SessionId);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = protocol.DecryptResponseBody(response, session.CryptoKey);
        AssertItem(body["before_user_items"]!.AsArray(), UnitRankUpCatalog.CommonMaterialItemId, 0);
        AssertItem(body["before_user_items"]!.AsArray(), ExchangeSourceItemId, 2);
        AssertItem(body["user_items"]!.AsArray(), UnitRankUpCatalog.CommonMaterialItemId, 2);
        AssertItem(body["user_items"]!.AsArray(), ExchangeSourceItemId, 0);
        var after = await ReadAssetsAsync(session.UserIdValue);
        Assert.Equal(0, ItemAmount(after, ExchangeSourceItemId));
        Assert.Equal(2, ItemAmount(after, UnitRankUpCatalog.CommonMaterialItemId));
    }

    [Theory]
    [InlineData("/api", 999)]
    [InlineData("/api0000", 999)]
    [InlineData("/api", 1000)]
    [InlineData("/api0000", 1000)]
    [InlineData("/api", 1001)]
    [InlineData("/api0000", 1001)]
    [InlineData("/api", 1128)]
    [InlineData("/api0000", 1128)]
    [InlineData("/api", 9999)]
    [InlineData("/api0000", 9999)]
    [InlineData("/api", int.MaxValue)]
    [InlineData("/api0000", int.MaxValue)]
    public async Task ExchangeWithinOwnedBalanceIsNotLimitedByRankUpPurchaseCount(string prefix, int quantity)
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);
        var commonBefore = quantity == int.MaxValue ? 0 : 2302;
        await GrantAsync(session.UserIdValue,
            new PlayerAssetMutation(ItemWallet, ExchangeSourceItemId, quantity));
        if (commonBefore > 0)
        {
            await GrantAsync(session.UserIdValue,
                new PlayerAssetMutation(ItemWallet, UnitRankUpCatalog.CommonMaterialItemId, commonBefore));
        }
        var operationId = $"bulk-item-exchange-{Guid.NewGuid():N}";

        var first = await ExchangeAsync(protocol, prefix, session, ExchangeSourceItemId, quantity, operationId);
        var replay = await ExchangeAsync(protocol, prefix, session, ExchangeSourceItemId, quantity, operationId);

        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        var body = protocol.DecryptResponseBody(first, session.CryptoKey);
        Assert.True(JsonNode.DeepEquals(body, protocol.DecryptResponseBody(replay, session.CryptoKey)));
        AssertItem(body["before_user_items"]!.AsArray(), ExchangeSourceItemId, quantity);
        AssertItem(body["before_user_items"]!.AsArray(), UnitRankUpCatalog.CommonMaterialItemId, commonBefore);
        AssertItem(body["user_items"]!.AsArray(), ExchangeSourceItemId, 0);
        AssertItem(body["user_items"]!.AsArray(), UnitRankUpCatalog.CommonMaterialItemId, (long)commonBefore + quantity);
        var after = await ReadAssetsAsync(session.UserIdValue);
        Assert.Equal(0, ItemAmount(after, ExchangeSourceItemId));
        Assert.Equal((long)commonBefore + quantity, ItemAmount(after, UnitRankUpCatalog.CommonMaterialItemId));
    }

    [Fact]
    public async Task ExchangeAcceptsNumericStrings()
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api");
        await GrantAsync(session.UserIdValue,
            new PlayerAssetMutation(ItemWallet, ExchangeSourceItemId, 2));

        var response = await protocol.PostEncryptedAsync(
            "/api/item/exchange",
            session.CryptoKey,
            new JsonObject
            {
                ["user_id"] = session.UserId,
                ["item_id"] = ExchangeSourceItemId.ToString(CultureInfo.InvariantCulture),
                ["num"] = "2",
                ["uuid"] = "numeric-string-compat"
            },
            session.UserId,
            session.AccessToken,
            session.SessionId);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(2, ItemAmount(await ReadAssetsAsync(session.UserIdValue), UnitRankUpCatalog.CommonMaterialItemId));
    }

    [Theory]
    [InlineData("/api", 2)]
    [InlineData("/api0000", 2)]
    [InlineData("/api", 1128)]
    [InlineData("/api0000", 1128)]
    public async Task ExchangeWithoutEnoughSelectedUnitMaterialIsRefusedWithoutChangingAssets(string prefix, int quantity)
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);
        await GrantAsync(session.UserIdValue,
            new PlayerAssetMutation(ItemWallet, ExchangeSourceItemId, quantity - 1));
        await GrantAsync(session.UserIdValue,
            new PlayerAssetMutation(ItemWallet, UnitRankUpCatalog.CommonMaterialItemId, 100));
        var before = await ReadAssetsAsync(session.UserIdValue);

        var response = await ExchangeAsync(protocol, prefix, session, ExchangeSourceItemId, quantity);

        AssertRefused(response, "item_exchange_insufficient");
        AssertSameAssets(before, await ReadAssetsAsync(session.UserIdValue));
    }

    [Theory]
    [InlineData(NotForSaleItemId, "item_exchange_invalid_target")]
    [InlineData(999_999_999, "item_exchange_invalid_target")]
    public async Task ExchangeRejectsItemsOutsideTheUnitMaterialCatalog(int itemId, string errorCode)
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api");
        await GrantAsync(session.UserIdValue,
            new PlayerAssetMutation(ItemWallet, ExchangeSourceItemId, 2));
        var before = await ReadAssetsAsync(session.UserIdValue);

        var response = await ExchangeAsync(protocol, "/api", session, itemId, 1);

        AssertRefused(response, errorCode);
        AssertSameAssets(before, await ReadAssetsAsync(session.UserIdValue));
    }

    [Theory]
    [MemberData(nameof(ExchangeMalformedBodies))]
    public async Task MalformedExchangeBodiesAreRefusedWithoutChangingAssets(JsonObject body)
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api");
        await GrantAsync(session.UserIdValue,
            new PlayerAssetMutation(ItemWallet, ExchangeSourceItemId, 2));
        var before = await ReadAssetsAsync(session.UserIdValue);
        var request = new JsonObject { ["user_id"] = session.UserId };
        foreach (var property in body)
        {
            request[property.Key] = property.Value?.DeepClone();
        }

        var response = await protocol.PostEncryptedAsync(
            "/api/item/exchange",
            session.CryptoKey,
            request,
            session.UserId,
            session.AccessToken,
            session.SessionId);

        AssertRefused(response, "invalid_item_exchange_body");
        AssertSameAssets(before, await ReadAssetsAsync(session.UserIdValue));
    }

    public static IEnumerable<object[]> ExchangeMalformedBodies() =>
    [
        [new JsonObject()],
        [new JsonObject { ["item_id"] = 1 }],
        [new JsonObject { ["num"] = 1 }],
        [new JsonObject { ["item_id"] = 1, ["num"] = 1, ["unexpected"] = 1 }],
        [new JsonObject { ["item_id"] = 1, ["num"] = 0 }],
        [new JsonObject { ["item_id"] = 1, ["num"] = -1 }],
        [new JsonObject { ["item_id"] = 1, ["num"] = (long)int.MaxValue + 1 }],
        [new JsonObject { ["item_id"] = 1, ["num"] = "not-a-number" }]
    ];

    [Fact]
    public async Task ResendingExchangeUnderTheSameOperationIdReplaysTheStoredReceipt()
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api");
        await GrantAsync(session.UserIdValue,
            new PlayerAssetMutation(ItemWallet, ExchangeSourceItemId, 3));
        var operationId = $"item-exchange-replay-{Guid.NewGuid():N}";

        var first = await ExchangeAsync(protocol, "/api", session, ExchangeSourceItemId, 2, operationId);
        var second = await ExchangeAsync(protocol, "/api", session, ExchangeSourceItemId, 2, operationId);

        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        Assert.True(JsonNode.DeepEquals(
            protocol.DecryptResponseBody(first, session.CryptoKey),
            protocol.DecryptResponseBody(second, session.CryptoKey)));
        Assert.Equal(2, ItemAmount(await ReadAssetsAsync(session.UserIdValue),
            UnitRankUpCatalog.CommonMaterialItemId));
        Assert.Equal(1, ItemAmount(await ReadAssetsAsync(session.UserIdValue), ExchangeSourceItemId));
    }

    [Fact]
    public async Task ReusingExchangeOperationIdWithDifferentQuantityIsRefusedWithoutChangingAssets()
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api");
        await GrantAsync(session.UserIdValue,
            new PlayerAssetMutation(ItemWallet, ExchangeSourceItemId, 4));
        var operationId = $"item-exchange-conflict-{Guid.NewGuid():N}";

        var first = await ExchangeAsync(protocol, "/api", session, ExchangeSourceItemId, 2, operationId);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        var before = await ReadAssetsAsync(session.UserIdValue);

        var second = await ExchangeAsync(protocol, "/api", session, ExchangeSourceItemId, 1, operationId);

        AssertRefused(second, "item_exchange_operation_conflict");
        AssertSameAssets(before, await ReadAssetsAsync(session.UserIdValue));
    }

    [Fact]
    public async Task ExchangeDoesNotReplayAReceiptFromThePreviousOppositeConversion()
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api");
        await GrantAsync(session.UserIdValue,
            new PlayerAssetMutation(ItemWallet, UnitRankUpCatalog.CommonMaterialItemId, 3));
        var operationId = $"item-exchange-old-receipt-{Guid.NewGuid():N}";
        static string Hash(string value) => Convert.ToHexString(
            SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

        // Simulate an already persisted v1 receipt from before the direction fix.
        var oldResult = await factory.Services.GetRequiredService<IPlayerAssetTransactionStore>()
            .TransactAsync(
                new PlayerAssetTransactionCommand(
                    session.UserIdValue,
                    $"item_exchange:op:{Hash(operationId)[..32]}",
                    $"lostflag-item-exchange-unit-material/v1:{Hash(string.Create(CultureInfo.InvariantCulture, $"{ExchangeSourceItemId}:2"))}",
                    "item_exchange_unit_material_v1",
                    ExchangeSourceItemId,
                    [
                        new PlayerAssetMutation(ItemWallet, UnitRankUpCatalog.CommonMaterialItemId, -2),
                        new PlayerAssetMutation(ItemWallet, ExchangeSourceItemId, 2)
                    ],
                    "{}",
                    DateTimeOffset.UtcNow),
                CancellationToken.None);
        Assert.Equal(PlayerAssetTransactionStatus.Completed, oldResult.Status);
        var before = await ReadAssetsAsync(session.UserIdValue);

        var response = await ExchangeAsync(protocol, "/api", session, ExchangeSourceItemId, 2, operationId);

        AssertRefused(response, "item_exchange_operation_conflict");
        AssertSameAssets(before, await ReadAssetsAsync(session.UserIdValue));
    }

    /// <summary>
    /// Both item routes are now implemented, so the compatibility wall must not also
    /// claim them — ASP.NET Core reports a doubly-mapped path as an ambiguous match at
    /// request time rather than at startup.
    /// </summary>
    [Fact]
    public void TheCompatibilityWallDoesNotAlsoClaimTheItemRoutes()
    {
        var declared = (Array)typeof(CompatibilityBoundaryEndpoints)
            .GetField("Boundaries", BindingFlags.NonPublic | BindingFlags.Static)!
            .GetValue(null)!;
        var paths = declared
            .Cast<object>()
            .Select(boundary => (string)boundary.GetType().GetProperty("Path")!.GetValue(boundary)!)
            .ToArray();

        Assert.DoesNotContain("/item/sale", paths);
        Assert.DoesNotContain("/item/exchange", paths);
    }

    private static Task<ProtocolHttpResponse> SellAsync(
        ProtocolTestClient protocol,
        string prefix,
        SessionCredentials session,
        int itemId,
        int quantity,
        string? operationId = null) =>
        protocol.PostEncryptedAsync(
            $"{prefix}/item/sale",
            session.CryptoKey,
            new JsonObject
            {
                ["user_id"] = session.UserId,
                ["item_id"] = itemId,
                ["num"] = quantity
            },
            session.UserId,
            session.AccessToken,
            session.SessionId,
            operationId: operationId);

    private static Task<ProtocolHttpResponse> ExchangeAsync(
        ProtocolTestClient protocol,
        string prefix,
        SessionCredentials session,
        int itemId,
        int quantity,
        string? operationId = null) =>
        protocol.PostEncryptedAsync(
            $"{prefix}/item/exchange",
            session.CryptoKey,
            new JsonObject
            {
                ["user_id"] = session.UserId,
                ["item_id"] = itemId,
                ["num"] = quantity
            },
            session.UserId,
            session.AccessToken,
            session.SessionId,
            operationId: operationId);

    private static void AssertItem(JsonArray items, int itemId, long amount)
    {
        var item = Assert.Single(items,
            node => node!["item_id"]!.GetValue<string>() == itemId.ToString(CultureInfo.InvariantCulture));
        Assert.Equal(amount.ToString(CultureInfo.InvariantCulture), item!["item_num"]!.GetValue<string>());
    }

    private static void AssertRefused(ProtocolHttpResponse response, string expectedCode)
    {
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(expectedCode, response.Envelope["error"]!["code"]!.GetValue<string>());
    }

    /// <summary>
    /// PlayerAssetBalances is a record holding arrays, so its generated Equals compares
    /// the array references and reports two identical snapshots as different. "Nothing
    /// moved" has to be asserted wallet by wallet.
    /// </summary>
    private static void AssertSameAssets(PlayerAssetBalances expected, PlayerAssetBalances actual)
    {
        Assert.Equal(expected.SkillPoints, actual.SkillPoints);
        Assert.Equal(expected.OrdinaryCoin, actual.OrdinaryCoin);
        Assert.Equal(expected.FreeCoin, actual.FreeCoin);
        Assert.Equal(expected.MinigamePoint, actual.MinigamePoint);
        Assert.Equal(expected.ConquestPoint, actual.ConquestPoint);
        Assert.Equal(ItemLedger(expected), ItemLedger(actual));
    }

    private static (long ItemId, long Amount)[] ItemLedger(PlayerAssetBalances assets) =>
        assets.Items
            .Select(item => (item.ItemId, item.Amount))
            .OrderBy(item => item.ItemId)
            .ToArray();

    private static long ItemAmount(PlayerAssetBalances assets, long itemId) =>
        assets.Items.Where(item => item.ItemId == itemId).Sum(item => item.Amount);

    private Task<PlayerAssetBalances> ReadAssetsAsync(long userId) =>
        factory.Services.GetRequiredService<IPlayerAssetReader>()
            .GetAssetsAsync(userId, CancellationToken.None);

    private async Task GrantAsync(long userId, params PlayerAssetMutation[] mutations)
    {
        var result = await factory.Services.GetRequiredService<IPlayerAssetTransactionStore>()
            .TransactAsync(
                new PlayerAssetTransactionCommand(
                    userId,
                    $"item_sale_test_grant:{Guid.NewGuid():N}",
                    $"item_sale_test_grant:{Guid.NewGuid():N}",
                    "item_sale_test_grant",
                    0,
                    mutations,
                    "{}",
                    DateTimeOffset.UtcNow),
                CancellationToken.None);
        Assert.Equal(PlayerAssetTransactionStatus.Completed, result.Status);
    }

    private static async Task<SessionCredentials> EstablishSessionAsync(
        ProtocolTestClient protocol,
        string prefix)
    {
        var uuid = $"item-sale-{Guid.NewGuid():N}";
        var auth = await protocol.PostEncryptedAsync(
            $"{prefix}/user/auth",
            ProtocolCrypto.FixedKey,
            new JsonObject { ["uuid"] = uuid });
        var authBody = protocol.DecryptResponseBody(auth, ProtocolCrypto.FixedKey);
        var userId = authBody["user_id"]!.GetValue<string>();
        var cryptoKey = authBody["crypto_key"]!.GetValue<string>();
        var accessToken = auth.Envelope["header"]!["access_token"]!.GetValue<string>();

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
        var loginBody = protocol.DecryptResponseBody(login, cryptoKey);
        return new SessionCredentials(
            userId,
            cryptoKey,
            login.Envelope["header"]!["access_token"]!.GetValue<string>(),
            loginBody["user_login"]!["session_id"]!.GetValue<string>());
    }

    private sealed record SessionCredentials(
        string UserId,
        string CryptoKey,
        string AccessToken,
        string SessionId)
    {
        public long UserIdValue => long.Parse(UserId, CultureInfo.InvariantCulture);
    }
}
