using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class PresentboxEndpointsIntegrationTests(LostFlagFactory baseFactory) :
    IClassFixture<LostFlagFactory>, IDisposable
{
    // This fixture tests delivery and receipt, not registration gifts. Avoid
    // the diagnostic identity -> presentbox -> identity registration cycle.
    private readonly WebApplicationFactory<Program> factory = baseFactory.WithWebHostBuilder(
        builder => builder.ConfigureServices(services =>
        {

        }));

    public void Dispose() => factory.Dispose();

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task CharacterGiftListsNativeAvatarAndImmediatelySynchronizesOwnership(string prefix)
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);
        var user = long.Parse(session.UserId);
        var now = PresentboxPolicy.TruncateToProtocolSecond(DateTimeOffset.UtcNow);
        var store = factory.Services.GetRequiredService<IPresentboxStore>();
        var item = (await store.DeliverAsync(PresentboxCharacterTests.Gift(user, "native-character", 14801, now), default)).Item!;
        var listed = await protocol.PostEncryptedAsync($"{prefix}/presentbox/get_inbox_list", session.CryptoKey,
            new JsonObject { ["offset"] = 0, ["is_asc"] = 0 }, session.UserId, session.AccessToken, session.SessionId);
        Assert.Equal(HttpStatusCode.OK, listed.StatusCode);
        var present = Assert.Single(protocol.DecryptResponseBody(listed, session.CryptoKey)["user_presents"]!.AsArray())!;
        Assert.Equal("2102", present["any_type"]!.GetValue<string>());
        Assert.Equal("14801", present["any_id"]!.GetValue<string>());
        var body = new JsonObject { ["slots"] = new JsonArray(item.SlotId),
            ["posted_time_latest"] = PresentboxPolicy.FormatProtocolTime(item.PostedAtUtc) };
        var received = await protocol.PostEncryptedAsync($"{prefix}/presentbox/receive", session.CryptoKey, body,
            session.UserId, session.AccessToken, session.SessionId);
        Assert.Equal(HttpStatusCode.OK, received.StatusCode);
        var response = protocol.DecryptResponseBody(received, session.CryptoKey);
        var role = Assert.Single(response["user_units"]!.AsArray(), unit => unit!["unit_id"]!.GetValue<string>() == "14801")!;
        Assert.Equal("3", role["unit_rank"]!.GetValue<string>());
        Assert.Equal(3, role["skills"]!.AsArray().Count);
        Assert.Single((await factory.Services.GetRequiredService<IPlayerStore>().GetByUserIdAsync(user, default))!.Units, unit => unit.UnitId == 14801);
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task DeliveryListsAndReceivesExactlyOnceThroughBothPrefixes(string prefix)
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);
        var userId = long.Parse(session.UserId, System.Globalization.CultureInfo.InvariantCulture);
        var presentbox = factory.Services.GetRequiredService<IPresentboxStore>();
        var assets = factory.Services.GetRequiredService<IPlayerAssetReader>();
        var delivery = await presentbox.DeliverAsync(
            Delivery(userId, $"integration-{Guid.NewGuid():N}", 1002, 0, 50),
            CancellationToken.None);
        Assert.Equal(PresentboxDeliveryStatus.Created, delivery.Status);
        var item = Assert.IsType<PresentboxItem>(delivery.Item);

        var listResponse = await protocol.PostEncryptedAsync(
            $"{prefix}/presentbox/get_inbox_list",
            session.CryptoKey,
            new JsonObject
            {
                ["offset"] = 0,
                ["is_asc"] = 0
            },
            session.UserId,
            session.AccessToken,
            session.SessionId);

        Assert.Equal(HttpStatusCode.OK, listResponse.StatusCode);
        var list = protocol.DecryptResponseBody(listResponse, session.CryptoKey);
        var listed = Assert.Single(list["user_presents"]!.AsArray())!.AsObject();
        Assert.Equal(item.SlotId.ToString(), listed["slot_id"]!.GetValue<string>());
        Assert.Equal("1002", listed["any_type"]!.GetValue<string>());
        Assert.Equal("0", listed["any_id"]!.GetValue<string>());
        Assert.Equal("50", listed["any_num"]!.GetValue<string>());
        Assert.Equal("运营补偿", listed["message"]!.GetValue<string>());
        Assert.Equal(
            PresentboxPolicy.FormatProtocolTime(item.PostedAtUtc),
            listed["posted_time"]!.GetValue<string>());
        Assert.True(PresentboxPolicy.TryParseProtocolTime(
            listResponse.Envelope["header"]!["server_time"]!.GetValue<string>(), out var protocolNow));
        Assert.True(PresentboxPolicy.TryParseProtocolTime(
            listed["expire_time"]!.GetValue<string>(), out var displayedExpiry));
        Assert.InRange(displayedExpiry - protocolNow,
            item.ExpiresAtUtc - DateTimeOffset.UtcNow - TimeSpan.FromSeconds(1),
            PresentboxPolicy.DefaultLifetime);
        Assert.Equal(string.Empty, listed["received_time"]!.GetValue<string>());
        Assert.Equal("0", listed["is_activated_now"]!.GetValue<string>());
        Assert.Equal("0", listed["is_level_max"]!.GetValue<string>());
        Assert.Equal("1", list["user_presents_num"]!.GetValue<string>());
        Assert.Equal("20", list["notifications"]![0]!["type"]!.GetValue<string>());
        Assert.Equal("1", list["notifications"]![0]!["data"]![0]!["count"]!.GetValue<string>());

        var receiveBody = new JsonObject
        {
            ["slots"] = new JsonArray(item.SlotId),
            ["posted_time_latest"] = PresentboxPolicy.FormatProtocolTime(
                item.PostedAtUtc)
        };
        var received = await protocol.PostEncryptedAsync(
            $"{prefix}/presentbox/receive",
            session.CryptoKey,
            receiveBody,
            session.UserId,
            session.AccessToken,
            session.SessionId);

        Assert.Equal(HttpStatusCode.OK, received.StatusCode);
        var body = protocol.DecryptResponseBody(received, session.CryptoKey);
        Assert.Equal("0", body["notifications"]![0]!["data"]![0]!["count"]!.GetValue<string>());
        Assert.Equal(
            [item.SlotId.ToString()],
            body["received_slots"]!.AsArray().Select(node => node!.GetValue<string>()));
        Assert.Empty(body["ignored_slots"]!.AsArray());
        Assert.Empty(body["expired_slots"]!.AsArray());
        Assert.Empty(body["converted_presents"]!.AsArray());
        Assert.True(body.ContainsKey("raid_piece_auto_sold_info"));
        Assert.Null(body["raid_piece_auto_sold_info"]);
        Assert.True(body.ContainsKey("totalwar_piece_auto_sold_info"));
        Assert.Null(body["totalwar_piece_auto_sold_info"]);
        var receivedAndPosted = Assert.Single(
            body["received_and_posted_slots"]!.AsArray())!.AsObject();
        Assert.Equal(
            item.SlotId.ToString(System.Globalization.CultureInfo.InvariantCulture),
            receivedAndPosted["slot_id"]!.GetValue<string>());
        Assert.Equal("50", receivedAndPosted["received_num"]!.GetValue<string>());
        Assert.Equal("0", receivedAndPosted["posted_num"]!.GetValue<string>());
        AssertDeposit(body, 50);
        Assert.Equal(50, (await assets.GetAssetsAsync(userId, CancellationToken.None)).FreeCoin);

        var replay = await protocol.PostEncryptedAsync(
            $"{prefix}/presentbox/receive",
            session.CryptoKey,
            receiveBody,
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        Assert.True(JsonNode.DeepEquals(
            body,
            protocol.DecryptResponseBody(replay, session.CryptoKey)));
        Assert.Equal(50, (await assets.GetAssetsAsync(userId, CancellationToken.None)).FreeCoin);

        var empty = await protocol.PostEncryptedAsync(
            $"{prefix}/presentbox/get_inbox_list",
            session.CryptoKey,
            new JsonObject
            {
                ["offset"] = 0,
                ["is_asc"] = 0
            },
            session.UserId,
            session.AccessToken,
            session.SessionId);
        var emptyBody = protocol.DecryptResponseBody(empty, session.CryptoKey);
        Assert.Empty(emptyBody["user_presents"]!.AsArray());
        Assert.Equal("0", emptyBody["user_presents_num"]!.GetValue<string>());

        await presentbox.DeliverAsync(
            Delivery(userId, $"after-receive-{Guid.NewGuid():N}", 1002, 0, 70), CancellationToken.None);
        var replayAfterDelivery = await protocol.PostEncryptedAsync(
            $"{prefix}/presentbox/receive", session.CryptoKey, receiveBody,
            session.UserId, session.AccessToken, session.SessionId);
        var replayBody = protocol.DecryptResponseBody(replayAfterDelivery, session.CryptoKey);
        Assert.Equal("1", replayBody["notifications"]![0]!["data"]![0]!["count"]!.GetValue<string>());
        Assert.Equal(50, (await assets.GetAssetsAsync(userId, CancellationToken.None)).FreeCoin);
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task BatchReceivePublishesCombinedJewelBalance(string prefix)
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);
        var userId = long.Parse(session.UserId, System.Globalization.CultureInfo.InvariantCulture);
        var presentbox = factory.Services.GetRequiredService<IPresentboxStore>();
        var first = (await presentbox.DeliverAsync(
            Delivery(userId, $"batch-first-{Guid.NewGuid():N}", 1002, 0, 20),
            CancellationToken.None)).Item!;
        var second = (await presentbox.DeliverAsync(
            Delivery(userId, $"batch-second-{Guid.NewGuid():N}", 1002, 0, 30),
            CancellationToken.None)).Item!;

        var received = await protocol.PostEncryptedAsync(
            $"{prefix}/presentbox/receive",
            session.CryptoKey,
            new JsonObject
            {
                ["slots"] = new JsonArray(first.SlotId, second.SlotId),
                ["posted_time_latest"] = PresentboxPolicy.FormatProtocolTime(
                    new[] { first.PostedAtUtc, second.PostedAtUtc }.Max())
            },
            session.UserId,
            session.AccessToken,
            session.SessionId,
            operationId: $"batch-receive-{Guid.NewGuid():N}");

        Assert.Equal(HttpStatusCode.OK, received.StatusCode);
        var body = protocol.DecryptResponseBody(received, session.CryptoKey);
        Assert.Equal(2, body["received_slots"]!.AsArray().Count);
        AssertDeposit(body, 50);
    }

    [Fact]
    public async Task ExplicitOperationIdCannotBeReusedForDifferentSlots()
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api");
        var userId = long.Parse(session.UserId, System.Globalization.CultureInfo.InvariantCulture);
        var presentbox = factory.Services.GetRequiredService<IPresentboxStore>();
        var assets = factory.Services.GetRequiredService<IPlayerAssetReader>();
        var first = (await presentbox.DeliverAsync(
            Delivery(userId, $"operation-first-{Guid.NewGuid():N}", 1002, 0, 10),
            CancellationToken.None)).Item!;
        var second = (await presentbox.DeliverAsync(
            Delivery(userId, $"operation-second-{Guid.NewGuid():N}", 1002, 0, 20),
            CancellationToken.None)).Item!;
        var operationId = $"presentbox-test-{Guid.NewGuid():N}";

        var completed = await protocol.PostEncryptedAsync(
            "/api/presentbox/receive",
            session.CryptoKey,
            new JsonObject
            {
                ["slots"] = new JsonArray(first.SlotId),
                ["posted_time_latest"] = PresentboxPolicy.FormatProtocolTime(first.PostedAtUtc)
            },
            session.UserId,
            session.AccessToken,
            session.SessionId,
            operationId: operationId);
        Assert.Equal(HttpStatusCode.OK, completed.StatusCode);

        var conflict = await protocol.PostEncryptedAsync(
            "/api/presentbox/receive",
            session.CryptoKey,
            new JsonObject
            {
                ["slots"] = new JsonArray(second.SlotId),
                ["posted_time_latest"] = PresentboxPolicy.FormatProtocolTime(second.PostedAtUtc)
            },
            session.UserId,
            session.AccessToken,
            session.SessionId,
            operationId: operationId);
        Assert.Equal(HttpStatusCode.BadRequest, conflict.StatusCode);
        Assert.Equal(
            "presentbox_operation_conflict",
            conflict.Envelope["error"]!["code"]!.GetValue<string>());
        Assert.Equal(10, (await assets.GetAssetsAsync(userId, CancellationToken.None)).FreeCoin);

        var page = await presentbox.ListAsync(
            userId,
            0,
            ascending: false,
            "explicit-operation-page",
            DateTimeOffset.UtcNow,
            CancellationToken.None);
        Assert.Contains(page.Items, item => item.SlotId == second.SlotId);
    }

    [Fact]
    public async Task ReceiveRejectsInvalidSlotSelections()
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api");
        foreach (var slots in new[]
                 {
                     new JsonArray(),
                     new JsonArray(0),
                     new JsonArray(1, 1)
                 })
        {
            var response = await protocol.PostEncryptedAsync(
                "/api/presentbox/receive",
                session.CryptoKey,
                new JsonObject
                {
                    ["slots"] = slots,
                    ["posted_time_latest"] = "2026-08-27 12:00:00"
                },
                session.UserId,
                session.AccessToken,
                session.SessionId);

            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Equal(
                "invalid_presentbox_receive_body",
                response.Envelope["error"]!["code"]!.GetValue<string>());
        }
    }

    private static PresentboxDeliveryCommand Delivery(
        long userId,
        string key,
        int assortmentType,
        long assetId,
        long amount) =>
        new(
            userId,
            key,
            "integration_test",
            1,
            assortmentType,
            assetId,
            amount,
            "运营补偿",
            DateTimeOffset.UtcNow,
            null,
            null);

    private static void AssertDeposit(JsonObject body, long freeCoin)
    {
        var deposit = body["user_deposit_amount"]!.AsObject();
        Assert.Equal("0", deposit["charge_coin"]!.GetValue<string>());
        Assert.Equal(
            freeCoin.ToString(System.Globalization.CultureInfo.InvariantCulture),
            deposit["free_coin"]!.GetValue<string>());
        Assert.Equal("0", deposit["month_charged"]!.GetValue<string>());
        Assert.Equal("0", deposit["last_charged_month"]!.GetValue<string>());
    }

    private static async Task<SessionCredentials> EstablishSessionAsync(
        ProtocolTestClient protocol,
        string prefix)
    {
        var uuid = $"presentbox-{Guid.NewGuid():N}";
        var auth = await protocol.PostEncryptedAsync(
            $"{prefix}/user/auth",
            ProtocolCrypto.FixedKey,
            new JsonObject { ["uuid"] = uuid });
        Assert.Equal(HttpStatusCode.OK, auth.StatusCode);
        var authBody = protocol.DecryptResponseBody(auth, ProtocolCrypto.FixedKey);
        var userId = authBody["user_id"]!.GetValue<string>();
        var cryptoKey = authBody["crypto_key"]!.GetValue<string>();
        var accessToken = auth.Envelope["header"]!["access_token"]!
            .GetValue<string>();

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
            login.Envelope["header"]!["access_token"]!.GetValue<string>(),
            loginBody["user_login"]!["session_id"]!.GetValue<string>());
    }

    private sealed record SessionCredentials(
        string UserId,
        string CryptoKey,
        string AccessToken,
        string SessionId);
}
