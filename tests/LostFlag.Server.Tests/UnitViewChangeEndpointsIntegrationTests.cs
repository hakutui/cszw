using System.Net;
using System.Text.Json.Nodes;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class UnitViewChangeEndpointsIntegrationTests(LostFlagFactory factory) :
    IClassFixture<LostFlagFactory>
{
    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task ViewChangePersistsBothFlagValuesIntoProjectionAndAcrossRelogin(string prefix)
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);
        var store = factory.Services.GetRequiredService<IPlayerStore>();

        foreach (var flag in new[] { 1, 0 })
        {
            var response = await protocol.PostEncryptedAsync(
                $"{prefix}/unit/view_change",
                session.CryptoKey,
                new JsonObject
                {
                    ["unit_id"] = 201,
                    ["is_view_promotion"] = flag
                },
                session.UserId,
                session.AccessToken,
                session.SessionId);

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var body = protocol.DecryptResponseBody(response, session.CryptoKey);
            Assert.IsType<JsonArray>(body["opened_event_ids"]);
            Assert.Single(body);

            var stored = await store.GetByUserIdAsync(
                long.Parse(session.UserId),
                CancellationToken.None);
            Assert.NotNull(stored);
            Assert.Equal(flag == 1, stored!.Units.Single(unit => unit.UnitId == 201).IsViewPromotion);
            Assert.Equal(201, stored.FavoriteUnitId);
            Assert.False(stored.IsFavoriteUnitPromotion);

            var preload = await ReadProjectionAsync(protocol, $"{prefix}/user/preload", session);
            AssertUnitViewPromotion(preload, flag);
            var home = await ReadProjectionAsync(protocol, $"{prefix}/user/home", session);
            AssertUnitViewPromotion(home, flag);

            session = await ReauthenticateAsync(protocol, prefix, session.DeviceUuid);
            var reloaded = await ReadProjectionAsync(protocol, $"{prefix}/user/preload", session);
            AssertUnitViewPromotion(reloaded, flag);
        }
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task ViewChangeRejectsMalformedAndUnavailableUnits(string prefix)
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);
        var malformedBodies = new JsonObject[]
        {
            new(),
            new() { ["unit_id"] = 201 },
            new() { ["unit_id"] = "201", ["is_view_promotion"] = 1 },
            new() { ["unit_id"] = 201, ["is_view_promotion"] = "1" },
            new() { ["unit_id"] = 201, ["is_view_promotion"] = true },
            new() { ["unit_id"] = 201, ["is_view_promotion"] = 2 },
            new() { ["unit_id"] = 201, ["is_view_promotion"] = -1 },
            new() { ["unit_id"] = 201, ["is_view_promotion"] = 1, ["extra"] = true }
        };

        foreach (var body in malformedBodies)
        {
            var response = await protocol.PostEncryptedAsync(
                $"{prefix}/unit/view_change",
                session.CryptoKey,
                body,
                session.UserId,
                session.AccessToken,
                session.SessionId);

            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Equal(
                "invalid_unit_view_change_body",
                response.Envelope["error"]!.AsObject()["code"]!.GetValue<string>());
        }

        var unavailable = await protocol.PostEncryptedAsync(
            $"{prefix}/unit/view_change",
            session.CryptoKey,
            new JsonObject
            {
                ["unit_id"] = 999,
                ["is_view_promotion"] = 1
            },
            session.UserId,
            session.AccessToken,
            session.SessionId);

        Assert.Equal(HttpStatusCode.BadRequest, unavailable.StatusCode);
        Assert.Equal(
            "unit_not_available",
            unavailable.Envelope["error"]!.AsObject()["code"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task ViewChangeRejectsMissingAndForgedSessions(string prefix)
    {
        using var looseFactory = new MissionLooseSessionFactory();
        using var client = looseFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);

        foreach (var sessionId in new[] { string.Empty, $"{session.SessionId}-forged" })
        {
            var response = await protocol.PostEncryptedAsync(
                $"{prefix}/unit/view_change",
                session.CryptoKey,
                new JsonObject
                {
                    ["unit_id"] = 201,
                    ["is_view_promotion"] = 1
                },
                session.UserId,
                session.AccessToken,
                sessionId);

            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Equal(
                "unauthorized",
                response.Envelope["error"]!.AsObject()["code"]!.GetValue<string>());
        }
    }

    private static async Task<SessionCredentials> EstablishSessionAsync(
        ProtocolTestClient protocol,
        string prefix)
    {
        var uuid = $"unit-view-change-{Guid.NewGuid():N}";
        var auth = await protocol.PostEncryptedAsync(
            $"{prefix}/user/auth",
            ProtocolCrypto.FixedKey,
            new JsonObject { ["uuid"] = uuid });
        Assert.Equal(HttpStatusCode.OK, auth.StatusCode);
        var authBody = protocol.DecryptResponseBody(auth, ProtocolCrypto.FixedKey);
        var userId = authBody["user_id"]!.GetValue<string>();
        var cryptoKey = authBody["crypto_key"]!.GetValue<string>();
        var accessToken = auth.Envelope["header"]!.AsObject()["access_token"]!.GetValue<string>();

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
            login.Envelope["header"]!.AsObject()["access_token"]!.GetValue<string>(),
            loginBody["user_login"]!.AsObject()["session_id"]!.GetValue<string>(),
            uuid);
    }

    private static async Task<SessionCredentials> ReauthenticateAsync(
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
        var userId = authBody["user_id"]!.GetValue<string>();
        var cryptoKey = authBody["crypto_key"]!.GetValue<string>();
        var accessToken = auth.Envelope["header"]!.AsObject()["access_token"]!.GetValue<string>();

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
            login.Envelope["header"]!.AsObject()["access_token"]!.GetValue<string>(),
            loginBody["user_login"]!.AsObject()["session_id"]!.GetValue<string>(),
            uuid);
    }

    private static void AssertUnitViewPromotion(JsonObject projection, int flag)
    {
        var unit = projection["user_units"]!.AsArray()
            .Single(value => value!["unit_id"]!.GetValue<string>() == "201")!
            .AsObject();
        Assert.Equal(flag.ToString(), unit["is_view_promotion"]!.GetValue<string>());
    }

    private static async Task<JsonObject> ReadProjectionAsync(
        ProtocolTestClient protocol,
        string path,
        SessionCredentials session)
    {
        var response = await protocol.PostEncryptedAsync(
            path,
            session.CryptoKey,
            new JsonObject(),
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return protocol.DecryptResponseBody(response, session.CryptoKey);
    }

    private sealed record SessionCredentials(
        string UserId,
        string CryptoKey,
        string AccessToken,
        string SessionId,
        string DeviceUuid);
}
