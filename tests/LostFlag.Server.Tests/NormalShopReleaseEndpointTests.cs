using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Configuration;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class NormalShopReleaseEndpointTests
{
    private const int NormalOfferId = 810013;
    private const int ItemOfferId = 830013;
    private const long SourceGoldPrice = 1200;
    private const long V1JewelsPrice = 120;
    private const long V2JewelsPrice = 600;
    private const long ExpectedRemainingFreeCoin = 17;

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task PublishedProductRevisionBindsItemPriceLimitsOrdersAndRetriesAcrossRebuild(
        string prefix)
    {
        await using var scope = await PostgresNormalShopEndpointIntegrationTests
            .PostgresNormalShopEndpointScope.CreateAsync();
        var releases = new InMemoryContentReleaseStore();
        var activityRevision = Guid.NewGuid();
        var releaseTime = DateTimeOffset.UtcNow;
        var v1ReleaseRevisionId = await PublishReleaseAsync(
            releases,
            activityRevision,
            NormalShopCatalog.ProductLedgerRevision,
            releaseTime);

        PostgresNormalShopEndpointIntegrationTests.SessionCredentials v1Session;
        PostgresNormalShopEndpointIntegrationTests.SessionCredentials v2Session;
        long v1UserId;
        long v2UserId;
        Guid v2ReleaseRevisionId;

        using (var factory = CreateReleaseAwareFactory(scope, releases))
        using (var client = factory.CreateClient())
        {
            var protocol = new ProtocolTestClient(client);
            v1Session = await PostgresNormalShopEndpointIntegrationTests.EstablishSessionAsync(
                protocol,
                prefix);
            v1UserId = long.Parse(v1Session.UserId, CultureInfo.InvariantCulture);
            await PostgresNormalShopEndpointIntegrationTests.GrantAsync(
                factory.Services.GetRequiredService<IPlayerAssetTransactionStore>(),
                v1UserId,
                ordinaryCoin: 0,
                freeCoin: V1JewelsPrice + ExpectedRemainingFreeCoin);

            var v1Listing = await ListShopAsync(protocol, prefix, v1Session);
            AssertReleasedOffer(
                FindListedOffer(v1Listing, NormalOfferId),
                NormalShopCatalog.NormalShopCategory,
                NormalShopCatalog.OrdinaryCoinAssortmentType,
                SourceGoldPrice);
            AssertReleasedOffer(
                FindListedOffer(v1Listing, ItemOfferId),
                NormalShopCatalog.ItemShopCategory,
                NormalShopCatalog.FreePreciousCoinAssortmentType,
                V1JewelsPrice);

            var v1Purchase = await PostgresNormalShopEndpointIntegrationTests.BuyAsync(
                protocol,
                prefix,
                v1Session,
                NormalShopCatalog.ItemShopCategory,
                ItemOfferId,
                1,
                "normal-shop-release-v1-operation");
            Assert.Equal(HttpStatusCode.OK, v1Purchase.StatusCode);
            var v1PurchaseBody = protocol.DecryptResponseBody(v1Purchase, v1Session.CryptoKey);
            Assert.Equal(
                NormalShopCatalog.ItemShopCategory.ToString(CultureInfo.InvariantCulture),
                PostgresNormalShopEndpointIntegrationTests.RequiredString(
                    v1PurchaseBody,
                    "shop_category"));
            AssertReleasedOffer(
                v1PurchaseBody["shop_item"]!.AsObject(),
                NormalShopCatalog.ItemShopCategory,
                NormalShopCatalog.FreePreciousCoinAssortmentType,
                V1JewelsPrice);
            Assert.Equal(
                ExpectedRemainingFreeCoin,
                (await factory.Services.GetRequiredService<IPlayerAssetTransactionStore>()
                    .GetAssetsAsync(v1UserId, CancellationToken.None)).FreeCoin);

            v2ReleaseRevisionId = await PublishReleaseAsync(
                releases,
                activityRevision,
                NormalShopCatalog.ProductLedgerRevisionV2,
                releaseTime.AddMinutes(1));

            var v2ListingForV1User = await ListShopAsync(protocol, prefix, v1Session);
            AssertReleasedOffer(
                FindListedOffer(v2ListingForV1User, NormalOfferId),
                NormalShopCatalog.NormalShopCategory,
                NormalShopCatalog.OrdinaryCoinAssortmentType,
                SourceGoldPrice);
            AssertReleasedOffer(
                FindListedOffer(v2ListingForV1User, ItemOfferId),
                NormalShopCatalog.ItemShopCategory,
                NormalShopCatalog.FreePreciousCoinAssortmentType,
                V2JewelsPrice);
            Assert.Equal(
                "1",
                PurchaseCount(v2ListingForV1User, ItemOfferId));

            var limitedV2Purchase = await PostgresNormalShopEndpointIntegrationTests.BuyAsync(
                protocol,
                prefix,
                v1Session,
                NormalShopCatalog.ItemShopCategory,
                ItemOfferId,
                1,
                "normal-shop-release-v2-limit");
            Assert.Equal(HttpStatusCode.BadRequest, limitedV2Purchase.StatusCode);
            Assert.Equal(
                NormalShopStore.PurchaseLimitErrorCode,
                PostgresNormalShopEndpointIntegrationTests.RequiredString(
                    limitedV2Purchase.Envelope["error"]!.AsObject(),
                    "code"));

            var crossReleaseRetry = await PostgresNormalShopEndpointIntegrationTests.BuyAsync(
                protocol,
                prefix,
                v1Session,
                NormalShopCatalog.ItemShopCategory,
                ItemOfferId,
                1,
                "normal-shop-release-v1-operation");
            Assert.Equal(HttpStatusCode.BadRequest, crossReleaseRetry.StatusCode);
            Assert.Equal(
                "normal_shop_operation_conflict",
                PostgresNormalShopEndpointIntegrationTests.RequiredString(
                    crossReleaseRetry.Envelope["error"]!.AsObject(),
                    "code"));

            v2Session = await PostgresNormalShopEndpointIntegrationTests.EstablishSessionAsync(
                protocol,
                prefix);
            v2UserId = long.Parse(v2Session.UserId, CultureInfo.InvariantCulture);
            await PostgresNormalShopEndpointIntegrationTests.GrantAsync(
                factory.Services.GetRequiredService<IPlayerAssetTransactionStore>(),
                v2UserId,
                ordinaryCoin: 0,
                freeCoin: V2JewelsPrice + ExpectedRemainingFreeCoin);

            var v2ListingForV2User = await ListShopAsync(protocol, prefix, v2Session);
            AssertReleasedOffer(
                FindListedOffer(v2ListingForV2User, ItemOfferId),
                NormalShopCatalog.ItemShopCategory,
                NormalShopCatalog.FreePreciousCoinAssortmentType,
                V2JewelsPrice);

            var v2Purchase = await PostgresNormalShopEndpointIntegrationTests.BuyAsync(
                protocol,
                prefix,
                v2Session,
                NormalShopCatalog.ItemShopCategory,
                ItemOfferId,
                1,
                "normal-shop-release-v2-operation");
            Assert.Equal(HttpStatusCode.OK, v2Purchase.StatusCode);
            var v2PurchaseBody = protocol.DecryptResponseBody(v2Purchase, v2Session.CryptoKey);
            AssertReleasedOffer(
                v2PurchaseBody["shop_item"]!.AsObject(),
                NormalShopCatalog.ItemShopCategory,
                NormalShopCatalog.FreePreciousCoinAssortmentType,
                V2JewelsPrice);
            Assert.Equal(
                ExpectedRemainingFreeCoin,
                (await factory.Services.GetRequiredService<IPlayerAssetTransactionStore>()
                    .GetAssetsAsync(v2UserId, CancellationToken.None)).FreeCoin);

            Assert.Equal(v1ReleaseRevisionId, await ReadReleaseBindingAsync(
                scope.ConnectionString,
                v1UserId,
                ItemOfferId));
            Assert.Equal(v2ReleaseRevisionId, await ReadReleaseBindingAsync(
                scope.ConnectionString,
                v2UserId,
                ItemOfferId));
        }

        using (var rebuiltFactory = CreateReleaseAwareFactory(scope, releases))
        using (var rebuiltClient = rebuiltFactory.CreateClient())
        {
            var rebuiltProtocol = new ProtocolTestClient(rebuiltClient);
            var reauthenticatedV1 = await PostgresNormalShopEndpointIntegrationTests
                .ReauthenticateAsync(rebuiltProtocol, prefix, v1Session.DeviceUuid);
            var reauthenticatedV2 = await PostgresNormalShopEndpointIntegrationTests
                .ReauthenticateAsync(rebuiltProtocol, prefix, v2Session.DeviceUuid);

            var v1Listing = await ListShopAsync(rebuiltProtocol, prefix, reauthenticatedV1);
            AssertReleasedOffer(
                FindListedOffer(v1Listing, ItemOfferId),
                NormalShopCatalog.ItemShopCategory,
                NormalShopCatalog.FreePreciousCoinAssortmentType,
                V2JewelsPrice);
            Assert.Equal("1", PurchaseCount(v1Listing, ItemOfferId));

            var v2Listing = await ListShopAsync(rebuiltProtocol, prefix, reauthenticatedV2);
            AssertReleasedOffer(
                FindListedOffer(v2Listing, ItemOfferId),
                NormalShopCatalog.ItemShopCategory,
                NormalShopCatalog.FreePreciousCoinAssortmentType,
                V2JewelsPrice);
            Assert.Equal("1", PurchaseCount(v2Listing, ItemOfferId));
        }

        Assert.Equal(ExpectedRemainingFreeCoin, (await scope.ReadAssetsAsync(v1UserId)).FreeCoin);
        Assert.Equal(ExpectedRemainingFreeCoin, (await scope.ReadAssetsAsync(v2UserId)).FreeCoin);
        Assert.Equal(v1ReleaseRevisionId, await ReadReleaseBindingAsync(
            scope.ConnectionString,
            v1UserId,
            ItemOfferId));
        Assert.Equal(v2ReleaseRevisionId, await ReadReleaseBindingAsync(
            scope.ConnectionString,
            v2UserId,
            ItemOfferId));
    }

    private static WebApplicationFactory<Program> CreateReleaseAwareFactory(
        PostgresNormalShopEndpointIntegrationTests.PostgresNormalShopEndpointScope scope,
        InMemoryContentReleaseStore releases) =>
        scope.CreateFactory().WithWebHostBuilder(builder =>
        {
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IContentReleaseStore>();
                services.AddSingleton<IContentReleaseStore>(releases);
            });
        });

    private static async Task<JsonObject> ListShopAsync(
        ProtocolTestClient protocol,
        string prefix,
        PostgresNormalShopEndpointIntegrationTests.SessionCredentials session)
    {
        var response = await protocol.PostEncryptedAsync(
            $"{prefix}/shop/list",
            session.CryptoKey,
            new JsonObject { ["shop_categories"] = new JsonArray(1, 3) },
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return protocol.DecryptResponseBody(response, session.CryptoKey)["shop"]?.AsObject()
            ?? throw new InvalidOperationException("Expected normal shop listing.");
    }

    private static JsonObject FindListedOffer(JsonObject shop, int itemId) =>
        shop["items"]?.AsArray().SingleOrDefault(item =>
            PostgresNormalShopEndpointIntegrationTests.RequiredString(
                item!.AsObject(),
                "shop_item_id") == itemId.ToString(CultureInfo.InvariantCulture))?.AsObject()
        ?? throw new InvalidOperationException($"Expected listed offer {itemId}.");

    private static string PurchaseCount(JsonObject shop, int itemId) =>
        PostgresNormalShopEndpointIntegrationTests.RequiredString(
            shop["user_limit_items"]!.AsArray().Single(item =>
                PostgresNormalShopEndpointIntegrationTests.RequiredString(
                    item!.AsObject(),
                    "shop_item_id") == itemId.ToString(CultureInfo.InvariantCulture))!.AsObject(),
            "count");

    private static void AssertReleasedOffer(
        JsonObject item,
        int category,
        int paymentAssortmentType,
        long expectedPrice)
    {
        Assert.Equal(
            category.ToString(CultureInfo.InvariantCulture),
            PostgresNormalShopEndpointIntegrationTests.RequiredString(item, "shop_category"));
        Assert.Equal(
            paymentAssortmentType.ToString(CultureInfo.InvariantCulture),
            PostgresNormalShopEndpointIntegrationTests.RequiredString(item, "use_item_type"));
        Assert.Equal(
            expectedPrice.ToString(CultureInfo.InvariantCulture),
            PostgresNormalShopEndpointIntegrationTests.RequiredString(item, "use_item_price"));
        Assert.Equal(
            paymentAssortmentType == NormalShopCatalog.OrdinaryCoinAssortmentType
                ? expectedPrice.ToString(CultureInfo.InvariantCulture)
                : "0",
            PostgresNormalShopEndpointIntegrationTests.RequiredString(item, "use_ordinary_coin"));
    }

    private static async Task<Guid> PublishReleaseAsync(
        IContentReleaseStore releases,
        Guid activityRevision,
        string productRevision,
        DateTimeOffset createdAtUtc)
    {
        var draft = await releases.CreateDraftAsync(
            new ContentReleaseSnapshot(
                $"normal-shop-release-{productRevision[^2..]}-{Guid.NewGuid():N}",
                "client-test",
                "master-test",
                "resource-test",
                "translation-test",
                MainlineReleaseCatalog.Revision,
                activityRevision.ToString("D"),
                GachaOptions.AlphaRevision,
                ShopReleaseRevisionBundle.Create(activityRevision, productRevision),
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
                "normal-shop-release/resources",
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
                "normal-shop-release/protocol",
                createdAtUtc.AddSeconds(3)),
            CancellationToken.None);
        await releases.PublishAsync(
            draft.RevisionId,
            "test-publisher",
            createdAtUtc.AddSeconds(4),
            CancellationToken.None);
        return draft.RevisionId;
    }

    private static async Task<Guid> ReadReleaseBindingAsync(
        string connectionString,
        long userId,
        int itemId)
    {
        const string sql =
            "SELECT request_fingerprint FROM normal_shop_orders WHERE user_id = @user_id AND shop_category = @shop_category AND shop_item_id = @shop_item_id ORDER BY created_at, order_id;";
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("user_id", userId);
        command.Parameters.AddWithValue("shop_category", NormalShopCatalog.ItemShopCategory);
        command.Parameters.AddWithValue("shop_item_id", itemId);
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync(), "Expected one persisted item-shop order.");
        var fingerprint = reader.GetString(0);
        Assert.False(await reader.ReadAsync(), "Expected exactly one persisted item-shop order.");
        const string prefix = "release:";
        Assert.StartsWith(prefix, fingerprint, StringComparison.Ordinal);
        var revisionText = fingerprint[prefix.Length..].Split(':', 2)[0];
        return Guid.ParseExact(revisionText, "D");
    }
}
