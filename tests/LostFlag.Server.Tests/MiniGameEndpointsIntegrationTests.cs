using System.Net;
using System.Text.Json.Nodes;
using LostFlag.Server.Protocol;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class MiniGameEndpointsIntegrationTests(LostFlagFactory factory) :
    IClassFixture<LostFlagFactory>
{
    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task KoiKoiTopAndMiniGameShopListReturnNativeReadOnlyShapes(
        string prefix)
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);

        var top = await protocol.PostEncryptedAsync(
            $"{prefix}/minigamekoikoi/top",
            session.CryptoKey,
            new JsonObject { ["client_context"] = "native" },
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.OK, top.StatusCode);
        AssertOnlyOpenedEvents(protocol.DecryptResponseBody(top, session.CryptoKey));

        var setting = await protocol.PostEncryptedAsync(
            $"{prefix}/minigamekoikoi/setting",
            session.CryptoKey,
            new JsonObject
            {
                ["item_ids"] = new JsonArray(),
                ["is_bgm_change"] = false
            },
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.OK, setting.StatusCode);
        AssertOnlyOpenedEvents(protocol.DecryptResponseBody(setting, session.CryptoKey));

        var retire = await protocol.PostEncryptedAsync(
            $"{prefix}/minigamekoikoi/retire",
            session.CryptoKey,
            new JsonObject(),
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.OK, retire.StatusCode);
        AssertOnlyOpenedEvents(protocol.DecryptResponseBody(retire, session.CryptoKey));

        var shop = await protocol.PostEncryptedAsync(
            $"{prefix}/minigame/shop_list",
            session.CryptoKey,
            new JsonObject { ["minigame_type"] = 1 },
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.OK, shop.StatusCode);
        var body = protocol.DecryptResponseBody(shop, session.CryptoKey);
        AssertEmptySection(body, "shop");
        AssertEmptySection(body, "daily_shop");
        AssertEmptySection(body, "event_shop");
    }

    [Fact]
    public async Task MiniGameEndpointsRejectMalformedBodiesAndInvalidSessions()
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api");

        foreach (var (route, code) in new[]
                 {
                     ("/minigame/shop_list", "invalid_minigame_shop_list_body"),
                     ("/minigamekoikoi/setting", "invalid_minigame_koikoi_setting_body"),
                     ("/minigamekoikoi/retire", "invalid_minigame_koikoi_retire_body")
                 })
        {
            var malformed = await protocol.PostEncryptedAsync(
                $"/api{route}",
                session.CryptoKey,
                new JsonObject { ["unexpected"] = true },
                session.UserId,
                session.AccessToken,
                session.SessionId);
            Assert.Equal(HttpStatusCode.BadRequest, malformed.StatusCode);
            Assert.Equal(
                code,
                RequiredString(malformed.Envelope["error"]!.AsObject(), "code"));
        }

        var forged = await protocol.PostEncryptedAsync(
            "/api/minigamekoikoi/top",
            session.CryptoKey,
            new JsonObject(),
            session.UserId,
            session.AccessToken,
            $"invalid-{Guid.NewGuid():N}");
        Assert.Equal(HttpStatusCode.BadRequest, forged.StatusCode);
        Assert.Equal(
            "unauthorized",
            RequiredString(forged.Envelope["error"]!.AsObject(), "code"));
    }

    [Theory]
    [InlineData("0")]
    [InlineData("2")]
    [InlineData("1.5")]
    [InlineData("\"2\"")]
    [InlineData("null")]
    [InlineData("true")]
    [InlineData("\"invalid\"")]
    [InlineData("[]")]
    public async Task MiniGameShopRoutesRejectUnsupportedTypes(string typeJson)
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api");

        foreach (var route in new[] { "shop_list", "shop_buy_item" })
        {
            var body = new JsonObject { ["minigame_type"] = JsonNode.Parse(typeJson) };
            if (route == "shop_buy_item")
            {
                body["item_id"] = 16000002;
                body["item_num"] = 1;
            }

            var response = await protocol.PostEncryptedAsync(
                $"/api/minigame/{route}",
                session.CryptoKey,
                body,
                session.UserId,
                session.AccessToken,
                session.SessionId);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Equal(
                route == "shop_list" ? "invalid_minigame_shop_list_body" : "invalid_koikoi_request",
                RequiredString(response.Envelope["error"]!.AsObject(), "code"));
        }
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task KoiKoiMatchRoutesAreRoutedAndRefuseWithoutDurableStorage(string prefix)
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);

        // These four were absent from the server entirely: the client called
        // them and got a 404 the moment a hand was dealt. They must resolve.
        foreach (var (route, body) in new (string, JsonObject)[]
                 {
                     ("start", new JsonObject
                     {
                         ["minigame_koikoi_unit_id"] = 101,
                         ["difficulty"] = 1,
                         ["is_skip"] = 0
                     }),
                     ("finish", new JsonObject
                     {
                         ["result"] = new JsonObject { ["point_user"] = 7, ["point_rival"] = 0 },
                         ["round_logs"] = new JsonArray()
                     }),
                     ("fixed_win_skip", new JsonObject
                     {
                         ["minigame_koikoi_unit_id"] = 101,
                         ["skip_num"] = 3
                     }),
                     ("checkpoint", new JsonObject
                     {
                         ["tutorial_type"] = 0,
                         ["checkpoint"] = 1000
                     })
                 })
        {
            var response = await protocol.PostEncryptedAsync(
                $"{prefix}/minigamekoikoi/{route}",
                session.CryptoKey,
                body,
                session.UserId,
                session.AccessToken,
                session.SessionId);

            Assert.NotEqual(HttpStatusCode.NotFound, response.StatusCode);
            // This host has no Postgres, so the mini-game declines rather than
            // dealing a hand it could never settle.
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Equal(
                "koikoi_unavailable",
                RequiredString(response.Envelope["error"]!.AsObject(), "code"));
        }
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task MiniGameShopBuyItemIsRoutedAndRefusesWithoutDurableStorage(string prefix)
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);

        var response = await protocol.PostEncryptedAsync(
            $"{prefix}/minigame/shop_buy_item",
            session.CryptoKey,
            new JsonObject { ["item_id"] = 16000002, ["item_num"] = 1, ["minigame_type"] = 1 },
            session.UserId,
            session.AccessToken,
            session.SessionId);

        // The client called this the moment a player tapped a 木札 offer and got
        // a 404. It must resolve; without Postgres it declines rather than
        // charging for an item it could never record.
        Assert.NotEqual(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(
            "koikoi_unavailable",
            RequiredString(response.Envelope["error"]!.AsObject(), "code"));
    }

    [Fact]
    public async Task MiniGameShopBuyItemStillRequiresAValidSession()
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api");

        var response = await protocol.PostEncryptedAsync(
            "/api/minigame/shop_buy_item",
            session.CryptoKey,
            new JsonObject { ["item_id"] = 16000002, ["item_num"] = 1 },
            session.UserId,
            session.AccessToken,
            $"invalid-{Guid.NewGuid():N}");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(
            "unauthorized",
            RequiredString(response.Envelope["error"]!.AsObject(), "code"));
    }

    [Fact]
    public async Task KoiKoiMatchRoutesStillRequireAValidSession()
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api");

        var response = await protocol.PostEncryptedAsync(
            "/api/minigamekoikoi/start",
            session.CryptoKey,
            new JsonObject
            {
                ["minigame_koikoi_unit_id"] = 101,
                ["difficulty"] = 1,
                ["is_skip"] = 0
            },
            session.UserId,
            session.AccessToken,
            $"invalid-{Guid.NewGuid():N}");

        // Authorization runs before the storage check, so a forged session can
        // never learn whether the mini-game is available.
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(
            "unauthorized",
            RequiredString(response.Envelope["error"]!.AsObject(), "code"));
    }

    [Fact]
    public async Task KoiKoiRetireRejectsMissingSession()
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api0000");

        var response = await protocol.PostEncryptedAsync(
            "/api0000/minigamekoikoi/retire",
            session.CryptoKey,
            new JsonObject(),
            session.UserId,
            session.AccessToken);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(
            "unauthorized",
            RequiredString(response.Envelope["error"]!.AsObject(), "code"));
    }

    private static void AssertOnlyOpenedEvents(JsonObject body)
    {
        Assert.Single(body);
        Assert.IsType<JsonArray>(body["opened_event_ids"]);
    }

    private static void AssertEmptySection(JsonObject body, string propertyName)
    {
        var section = body[propertyName]?.AsObject()
            ?? throw new InvalidOperationException($"Expected '{propertyName}' section.");
        Assert.Empty(section["items"]!.AsArray());
        Assert.Empty(section["user_limit_items"]!.AsArray());
        Assert.Empty(section["enable_item_ids"]!.AsArray());
    }

    private static async Task<SessionCredentials> EstablishSessionAsync(
        ProtocolTestClient protocol,
        string prefix)
    {
        var uuid = $"minigame-{Guid.NewGuid():N}";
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
