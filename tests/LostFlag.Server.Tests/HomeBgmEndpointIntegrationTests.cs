using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;
using LostFlag.Server.Configuration;
using LostFlag.Server.Protocol;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Xunit;

namespace LostFlag.Server.Tests;

/// <summary>
/// Wire-level coverage for the recovered Home background/BGM commit path. The
/// default compatibility profile grants the complete resource-closed Public
/// Alpha catalog, while the default selections remain deterministic.
/// </summary>
public sealed class HomeBgmEndpointIntegrationTests(LostFlagFactory factory) :
    IClassFixture<LostFlagFactory>
{
    private const int DefaultBackgroundItemId = 16000001;
    private const int DefaultBgmItemId = 17000003;
    private const int EntitledBackgroundItemId = 16000117;
    private const int EntitledBgmItemId = 17000120;
    private const int UnentitledBgmItemId = 17000002;

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task OptionalMusicAppearsOnFreshPreloadAndHomeAndPersistsForAnotherDevice(string prefix)
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client, clientVersion: 207);
        var session = await EstablishSessionAsync(protocol, prefix);
        foreach (var body in new[] { await ReadPreloadAsync(protocol, prefix, session), await ReadHomeAsync(protocol, prefix, session) })
        {
            Assert.False(body.ContainsKey("user_item_list"));
            var items = body["user_items"]!.AsArray().OfType<JsonObject>().ToArray();
            Assert.All(MusicPackCatalog.ItemIds, id => Assert.Single(items, x => x["item_id"]!.ToString() == id.ToString() && x["item_num"]!.ToString() == "1"));
        }
        var save = await protocol.PostEncryptedAsync($"{prefix}/user/home_setting", session.CryptoKey,
            NativeHomeSettingBody(session, 17900001), session.UserId, session.AccessToken, session.SessionId);
        Assert.Equal(HttpStatusCode.OK, save.StatusCode);
        var reauthenticated = await ReauthenticateAsync(protocol, prefix, session.DeviceUuid);
        Assert.Equal("17900001", (await ReadHomeAsync(protocol, prefix, reauthenticated))["user_home_setting"]!["bgm_id"]!.ToString());
        var older = new ProtocolTestClient(client, clientVersion: 206);
        var oldBody = await ReadHomeAsync(older, prefix, reauthenticated);
        Assert.Equal("17000003", oldBody["user_home_setting"]!["bgm_id"]!.ToString());
        Assert.DoesNotContain(oldBody["user_items"]!.AsArray().OfType<JsonObject>(), x => MusicPackCatalog.Contains(int.Parse(x["item_id"]!.ToString())));
        Assert.Equal("17900001", (await ReadHomeAsync(protocol, prefix, reauthenticated))["user_home_setting"]!["bgm_id"]!.ToString());
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task HomeSettingSaveUsesTheNativeIdentityBodyAndPersistsAcrossRelogin(
        string prefix)
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);

        var preload = await ReadPreloadAsync(protocol, prefix, session);
        AssertUserItems(
            preload["user_items"]!.AsArray(),
            EntitledBackgroundItemId,
            EntitledBgmItemId);

        var before = await ReadHomeAsync(protocol, prefix, session);
        Assert.Equal(
            DefaultBackgroundItemId.ToString(),
            RequiredString(before["user_home_setting"]!.AsObject(), "background_id"));
        Assert.Equal(
            DefaultBgmItemId.ToString(),
            RequiredString(before["user_home_setting"]!.AsObject(), "bgm_id"));
        AssertUserItems(
            before["user_items"]!.AsArray(),
            EntitledBackgroundItemId,
            EntitledBgmItemId);

        var backgroundSave = await protocol.PostEncryptedAsync(
            $"{prefix}/user/home_setting",
            session.CryptoKey,
            NativeHomeSettingBody(session, EntitledBackgroundItemId),
            session.UserId,
            session.AccessToken,
            session.SessionId);

        Assert.Equal(HttpStatusCode.OK, backgroundSave.StatusCode);
        var backgroundSaved = protocol.DecryptResponseBody(
            backgroundSave,
            session.CryptoKey);
        var backgroundSetting = backgroundSaved["user_home_setting"]!.AsObject();
        Assert.Equal(
            EntitledBackgroundItemId.ToString(),
            RequiredString(backgroundSetting, "background_id"));
        Assert.Equal(
            DefaultBgmItemId.ToString(),
            RequiredString(backgroundSetting, "bgm_id"));

        var save = await protocol.PostEncryptedAsync(
            $"{prefix}/user/home_setting",
            session.CryptoKey,
            NativeHomeSettingBody(session, EntitledBgmItemId),
            session.UserId,
            session.AccessToken,
            session.SessionId);

        Assert.Equal(HttpStatusCode.OK, save.StatusCode);
        var saved = protocol.DecryptResponseBody(save, session.CryptoKey);
        var setting = saved["user_home_setting"]!.AsObject();
        Assert.Equal(
            EntitledBackgroundItemId.ToString(),
            RequiredString(setting, "background_id"));
        Assert.Equal(EntitledBgmItemId.ToString(), RequiredString(setting, "bgm_id"));

        var persistedHome = await ReadHomeAsync(protocol, prefix, session);
        Assert.Equal(
            EntitledBackgroundItemId.ToString(),
            RequiredString(
                persistedHome["user_home_setting"]!.AsObject(),
                "background_id"));
        Assert.Equal(
            EntitledBgmItemId.ToString(),
            RequiredString(persistedHome["user_home_setting"]!.AsObject(), "bgm_id"));

        var reauthenticated = await ReauthenticateAsync(protocol, prefix, session.DeviceUuid);
        var reloadedHome = await ReadHomeAsync(protocol, prefix, reauthenticated);
        Assert.Equal(
            EntitledBackgroundItemId.ToString(),
            RequiredString(
                reloadedHome["user_home_setting"]!.AsObject(),
                "background_id"));
        Assert.Equal(
            EntitledBgmItemId.ToString(),
            RequiredString(reloadedHome["user_home_setting"]!.AsObject(), "bgm_id"));
        AssertUserItems(
            reloadedHome["user_items"]!.AsArray(),
            EntitledBackgroundItemId,
            EntitledBgmItemId);
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task HomeSettingSaveIsFailClosedForMalformedAndUnentitledItems(
        string prefix)
    {
        using (var defaultClient = factory.CreateClient())
        {
            var defaultProtocol = new ProtocolTestClient(defaultClient);
            var defaultSession = await EstablishSessionAsync(defaultProtocol, prefix);
            var noEntitlement = await defaultProtocol.PostEncryptedAsync(
                $"{prefix}/user/home_setting",
                defaultSession.CryptoKey,
                NativeHomeSettingBody(defaultSession, UnentitledBgmItemId),
                defaultSession.UserId,
                defaultSession.AccessToken,
                defaultSession.SessionId);

            Assert.Equal(HttpStatusCode.BadRequest, noEntitlement.StatusCode);
            Assert.Equal(
                "home_setting_item_not_entitled",
                RequiredString(noEntitlement.Envelope["error"]!.AsObject(), "code"));

            var home = await ReadHomeAsync(defaultProtocol, prefix, defaultSession);
            AssertUserItems(
                home["user_items"]!.AsArray(),
                EntitledBackgroundItemId,
                EntitledBgmItemId);
            Assert.Equal(
                DefaultBackgroundItemId.ToString(),
                RequiredString(home["user_home_setting"]!.AsObject(), "background_id"));
            Assert.Equal(
                DefaultBgmItemId.ToString(),
                RequiredString(home["user_home_setting"]!.AsObject(), "bgm_id"));
        }

        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);
        var extraFieldBody = NativeHomeSettingBody(session, EntitledBgmItemId);
        extraFieldBody["unexpected"] = "not-native";
        var invalidBodies = new (JsonObject Body, string ErrorCode)[]
        {
            (
                new JsonObject { ["item_ids"] = new JsonArray(EntitledBgmItemId) },
                "invalid_home_setting_body"),
            (
                new JsonObject
                {
                    ["user_id"] = long.Parse(session.UserId, CultureInfo.InvariantCulture),
                    ["item_ids"] = new JsonArray(EntitledBgmItemId)
                },
                "invalid_home_setting_body"),
            (
                new JsonObject
                {
                    ["uuid"] = session.DeviceUuid,
                    ["item_ids"] = new JsonArray(EntitledBgmItemId)
                },
                "invalid_home_setting_body"),
            (extraFieldBody, "invalid_home_setting_body"),
            (NativeHomeSettingBody(session, new JsonArray()), "invalid_home_setting_item_ids"),
            (
                NativeHomeSettingBody(
                    session,
                    new JsonArray(EntitledBgmItemId, EntitledBgmItemId)),
                "invalid_home_setting_item_ids"),
            (
                NativeHomeSettingBody(session, new JsonArray("17000003")),
                "invalid_home_setting_item_ids"),
            (NativeHomeSettingBody(session, new JsonArray(0)), "invalid_home_setting_item_ids")
        };

        foreach (var invalid in invalidBodies)
        {
            var response = await protocol.PostEncryptedAsync(
                $"{prefix}/user/home_setting",
                session.CryptoKey,
                invalid.Body,
                session.UserId,
                session.AccessToken,
                session.SessionId);

            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Equal(
                invalid.ErrorCode,
                RequiredString(response.Envelope["error"]!.AsObject(), "code"));
        }

        var unentitled = await protocol.PostEncryptedAsync(
            $"{prefix}/user/home_setting",
            session.CryptoKey,
            NativeHomeSettingBody(session, UnentitledBgmItemId),
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.BadRequest, unentitled.StatusCode);
        Assert.Equal(
            "home_setting_item_not_entitled",
            RequiredString(unentitled.Envelope["error"]!.AsObject(), "code"));

        foreach (var unsupportedItemId in new[] { 16000118, UnentitledBgmItemId })
        {
            var unsupportedResponse = await protocol.PostEncryptedAsync(
                $"{prefix}/user/home_setting",
                session.CryptoKey,
                NativeHomeSettingBody(session, unsupportedItemId),
                session.UserId,
                session.AccessToken,
                session.SessionId);

            Assert.Equal(HttpStatusCode.BadRequest, unsupportedResponse.StatusCode);
            Assert.Equal(
                "home_setting_item_not_entitled",
                RequiredString(unsupportedResponse.Envelope["error"]!.AsObject(), "code"));
        }

        var afterUnsupportedAttempts = await ReadHomeAsync(protocol, prefix, session);
        AssertUserItems(
            afterUnsupportedAttempts["user_items"]!.AsArray(),
            EntitledBackgroundItemId,
            EntitledBgmItemId);
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task HomeSettingSaveRejectsForgedBodyIdentity(string prefix)
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);

        var forgedUserId = NativeHomeSettingBody(session, EntitledBackgroundItemId);
        forgedUserId["user_id"] =
            long.Parse(session.UserId, CultureInfo.InvariantCulture) + 1;
        var forgedUuid = NativeHomeSettingBody(session, EntitledBackgroundItemId);
        forgedUuid["uuid"] = $"forged-{session.DeviceUuid}";

        foreach (var body in new[] { forgedUserId, forgedUuid })
        {
            var response = await protocol.PostEncryptedAsync(
                $"{prefix}/user/home_setting",
                session.CryptoKey,
                body,
                session.UserId,
                session.AccessToken,
                session.SessionId);

            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Equal(
                "invalid_home_setting_identity",
                RequiredString(response.Envelope["error"]!.AsObject(), "code"));
        }

        var home = await ReadHomeAsync(protocol, prefix, session);
        Assert.Equal(
            DefaultBackgroundItemId.ToString(),
            RequiredString(home["user_home_setting"]!.AsObject(), "background_id"));
        Assert.Equal(
            DefaultBgmItemId.ToString(),
            RequiredString(home["user_home_setting"]!.AsObject(), "bgm_id"));
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task HomeSettingSaveRechecksTheSessionEvenWhenGlobalSessionChecksAreRelaxed(
        string prefix)
    {
        using var relaxedFactory = factory.WithWebHostBuilder(
            builder =>
            {
                builder.UseSetting("LostFlag:RequireSessionId", "false");
            });
        using var client = relaxedFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);

        var response = await protocol.PostEncryptedAsync(
            $"{prefix}/user/home_setting",
            session.CryptoKey,
            NativeHomeSettingBody(session, EntitledBgmItemId),
            session.UserId,
            session.AccessToken,
            "forged-session");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(
            "unauthorized",
            RequiredString(response.Envelope["error"]!.AsObject(), "code"));
    }

    private static async Task<JsonObject> ReadHomeAsync(
        ProtocolTestClient protocol,
        string prefix,
        Session session)
    {
        var response = await protocol.PostEncryptedAsync(
            $"{prefix}/user/home",
            session.CryptoKey,
            new JsonObject(),
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return protocol.DecryptResponseBody(response, session.CryptoKey);
    }

    private static JsonObject NativeHomeSettingBody(Session session, int itemId) =>
        NativeHomeSettingBody(session, new JsonArray(itemId));

    private static JsonObject NativeHomeSettingBody(Session session, JsonArray itemIds) =>
        new()
        {
            ["user_id"] = long.Parse(session.UserId, CultureInfo.InvariantCulture),
            ["uuid"] = session.DeviceUuid,
            ["item_ids"] = itemIds
        };

    private static async Task<JsonObject> ReadPreloadAsync(
        ProtocolTestClient protocol,
        string prefix,
        Session session)
    {
        var response = await protocol.PostEncryptedAsync(
            $"{prefix}/user/preload",
            session.CryptoKey,
            new JsonObject(),
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return protocol.DecryptResponseBody(response, session.CryptoKey);
    }

    private static async Task<Session> EstablishSessionAsync(
        ProtocolTestClient protocol,
        string prefix)
    {
        var uuid = $"home-bgm-{Guid.NewGuid():N}";
        return await AuthenticateAndLoginAsync(protocol, prefix, uuid);
    }

    private static Task<Session> ReauthenticateAsync(
        ProtocolTestClient protocol,
        string prefix,
        string deviceUuid) =>
        AuthenticateAndLoginAsync(protocol, prefix, deviceUuid);

    private static async Task<Session> AuthenticateAndLoginAsync(
        ProtocolTestClient protocol,
        string prefix,
        string deviceUuid)
    {
        var auth = await protocol.PostEncryptedAsync(
            $"{prefix}/user/auth",
            ProtocolCrypto.FixedKey,
            new JsonObject { ["uuid"] = deviceUuid });
        Assert.Equal(HttpStatusCode.OK, auth.StatusCode);
        var authBody = protocol.DecryptResponseBody(auth, ProtocolCrypto.FixedKey);
        var userId = RequiredString(authBody, "user_id");
        var cryptoKey = RequiredString(authBody, "crypto_key");
        var accessToken = RequiredString(auth.Envelope["header"]!.AsObject(), "access_token");

        var login = await protocol.PostEncryptedAsync(
            $"{prefix}/user/login",
            cryptoKey,
            new JsonObject { ["uuid"] = deviceUuid },
            userId,
            accessToken);
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        var loginBody = protocol.DecryptResponseBody(login, cryptoKey);
        return new Session(
            userId,
            cryptoKey,
            RequiredString(login.Envelope["header"]!.AsObject(), "access_token"),
            RequiredString(loginBody["user_login"]!.AsObject(), "session_id"),
            deviceUuid);
    }

    private static void AssertUserItems(JsonArray items, params int[] itemIds)
    {
        var expectedItemIds = HomeCustomizationOptions.PublicAlphaBackgroundItemIds
            .Concat(HomeCustomizationOptions.PublicAlphaBgmItemIds)
            .Select(itemId => itemId.ToString())
            .ToArray();
        Assert.Equal(expectedItemIds.Length, items.Count);
        Assert.Equal(
            expectedItemIds,
            items.Select(item => RequiredString(item!.AsObject(), "item_id")).ToArray());
        Assert.All(
            itemIds,
            itemId => Assert.Contains(itemId.ToString(), expectedItemIds));
        Assert.All(
            items,
            item => Assert.Equal("1", RequiredString(item!.AsObject(), "item_num")));
    }

    private static string RequiredString(JsonObject body, string name) =>
        body[name]?.GetValue<string>()
        ?? throw new Xunit.Sdk.XunitException($"Missing required string '{name}'.");

    private sealed record Session(
        string UserId,
        string CryptoKey,
        string AccessToken,
        string SessionId,
        string DeviceUuid);
}
