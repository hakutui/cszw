using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class FriendEndpointsIntegrationTests(LostFlagFactory factory) :
    IClassFixture<LostFlagFactory>
{
    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task NiceHistoryReturnsAnEmptyNativeShapeForAuthenticatedSessions(
        string prefix)
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var store = factory.Services.GetRequiredService<IPlayerStore>();
        var session = await EstablishSessionAsync(protocol, prefix, store);

        var response = await protocol.PostEncryptedAsync(
            $"{prefix}/friend/nice_history_list",
            session.CryptoKey,
            new JsonObject(),
            session.UserId,
            session.AccessToken,
            session.SessionId);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = protocol.DecryptResponseBody(response, session.CryptoKey);
        Assert.Equal(3, body.Count);
        Assert.Equal("0", body["nice_num"]!.GetValue<string>());
        Assert.Empty(body["user_nice_history_list"]!.AsArray());
        var friendInfo = body["user_friend_info"]!.AsObject();
        Assert.Equal(2, friendInfo.Count);
        Assert.Equal("0", friendInfo["friend_num"]!.GetValue<string>());
        Assert.Equal("0", friendInfo["friend_request_num"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task NiceHistoryRejectsMissingOrForgedSessions(string prefix)
    {
        using var looseFactory = new FriendLooseSessionFactory();
        using var client = looseFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var store = looseFactory.Services.GetRequiredService<IPlayerStore>();
        var session = await EstablishSessionAsync(protocol, prefix, store);

        var missing = await protocol.PostEncryptedAsync(
            $"{prefix}/friend/nice_history_list",
            session.CryptoKey,
            new JsonObject(),
            session.UserId,
            session.AccessToken);
        Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);

        var forged = await protocol.PostEncryptedAsync(
            $"{prefix}/friend/nice_history_list",
            session.CryptoKey,
            new JsonObject(),
            session.UserId,
            session.AccessToken,
            $"{session.SessionId}-forged");
        Assert.Equal(HttpStatusCode.BadRequest, forged.StatusCode);
        Assert.Equal(
            "unauthorized",
            forged.Envelope["error"]!.AsObject()["code"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task FriendListRecommendationsAndMercenaryListReturnEmptyNativeShapesWithoutWriting(
        string prefix)
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var store = factory.Services.GetRequiredService<IPlayerStore>();
        var session = await EstablishSessionAsync(protocol, prefix, store);
        var before = JsonSerializer.SerializeToNode(
            await store.GetByUserIdAsync(long.Parse(session.UserId), CancellationToken.None));

        var friendList = await protocol.PostEncryptedAsync(
            $"{prefix}/friend/friend_list",
            session.CryptoKey,
            new JsonObject(),
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.OK, friendList.StatusCode);
        var friendListBody = protocol.DecryptResponseBody(friendList, session.CryptoKey);
        Assert.Equal(5, friendListBody.Count);
        Assert.Empty(friendListBody["opened_event_ids"]!.AsArray());
        Assert.Empty(friendListBody["friend"]!.AsArray());
        Assert.Empty(friendListBody["request"]!.AsArray());
        Assert.Empty(friendListBody["requested"]!.AsArray());
        Assert.Empty(friendListBody["blacklist"]!.AsArray());

        var recommendedList = await protocol.PostEncryptedAsync(
            $"{prefix}/friend/friend_recommended_list",
            session.CryptoKey,
            new JsonObject(),
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.OK, recommendedList.StatusCode);
        var recommendedListBody = protocol.DecryptResponseBody(recommendedList, session.CryptoKey);
        Assert.Equal(2, recommendedListBody.Count);
        Assert.Empty(recommendedListBody["opened_event_ids"]!.AsArray());
        Assert.Empty(recommendedListBody["friend_recommended_list"]!.AsArray());

        var mercenaryList = await protocol.PostEncryptedAsync(
            $"{prefix}/friend/mercenary_list",
            session.CryptoKey,
            new JsonObject(),
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.OK, mercenaryList.StatusCode);
        var mercenaryListBody = protocol.DecryptResponseBody(mercenaryList, session.CryptoKey);
        Assert.Equal(4, mercenaryListBody.Count);
        Assert.Empty(mercenaryListBody["opened_event_ids"]!.AsArray());
        Assert.Empty(mercenaryListBody["friend_datas"]!.AsArray());
        Assert.Empty(mercenaryListBody["user_mercenary_use_infos"]!.AsArray());
        Assert.Empty(mercenaryListBody["expedition_use_mercenaries"]!.AsArray());

        var after = JsonSerializer.SerializeToNode(
            await store.GetByUserIdAsync(long.Parse(session.UserId), CancellationToken.None));
        Assert.True(JsonNode.DeepEquals(before, after));
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task FriendListRecommendationsAndMercenaryListRequireStrictSessionsAndEmptyBodies(
        string prefix)
    {
        using var looseFactory = new FriendLooseSessionFactory();
        using var client = looseFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var store = looseFactory.Services.GetRequiredService<IPlayerStore>();
        var session = await EstablishSessionAsync(protocol, prefix, store);

        foreach (var (route, invalidBodyCode) in new[]
                 {
                     ("/friend/friend_list", "invalid_friend_list_body"),
                     ("/friend/friend_recommended_list", "invalid_friend_recommended_list_body"),
                     ("/friend/mercenary_list", "invalid_friend_mercenary_list_body")
                 })
        {
            var missing = await protocol.PostEncryptedAsync(
                $"{prefix}{route}",
                session.CryptoKey,
                new JsonObject(),
                session.UserId,
                session.AccessToken);
            Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);
            Assert.Equal(
                "unauthorized",
                missing.Envelope["error"]!.AsObject()["code"]!.GetValue<string>());

            var forged = await protocol.PostEncryptedAsync(
                $"{prefix}{route}",
                session.CryptoKey,
                new JsonObject(),
                session.UserId,
                session.AccessToken,
                $"{session.SessionId}-forged");
            Assert.Equal(HttpStatusCode.BadRequest, forged.StatusCode);
            Assert.Equal(
                "unauthorized",
                forged.Envelope["error"]!.AsObject()["code"]!.GetValue<string>());

            var nonEmpty = await protocol.PostEncryptedAsync(
                $"{prefix}{route}",
                session.CryptoKey,
                new JsonObject { ["unsupported"] = true },
                session.UserId,
                session.AccessToken,
                session.SessionId);
            Assert.Equal(HttpStatusCode.BadRequest, nonEmpty.StatusCode);
            Assert.Equal(
                invalidBodyCode,
                nonEmpty.Envelope["error"]!.AsObject()["code"]!.GetValue<string>());
        }
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task FriendEndpointsAcceptNativeIdentityBodiesAndRejectInvalidIdentity(
        string prefix)
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var store = factory.Services.GetRequiredService<IPlayerStore>();
        var session = await EstablishSessionAsync(protocol, prefix, store);
        var numericUserId = int.Parse(
            session.UserId,
            System.Globalization.CultureInfo.InvariantCulture);

        foreach (var route in FriendRoutes)
        {
            var uuidOnly = CreateRequestBody(route);
            uuidOnly["uuid"] = session.DeviceUuid;
            await AssertBodyAcceptedAsync(protocol, prefix, session, route, uuidOnly);

            foreach (var identity in new JsonNode[]
                     { JsonValue.Create(numericUserId)!, JsonValue.Create(session.UserId)! })
            {
                var matchingPair = CreateRequestBody(route);
                matchingPair["uuid"] = session.DeviceUuid;
                matchingPair["user_id"] = identity;
                await AssertBodyAcceptedAsync(protocol, prefix, session, route, matchingPair);
            }

            var forgedIdentity = CreateRequestBody(route);
            forgedIdentity["uuid"] = $"{session.DeviceUuid}-forged";
            await AssertBodyRejectedAsync(protocol, prefix, session, route, forgedIdentity);

            foreach (var invalidId in new[]
                     { "true", "null", "-1", "0", "1.5", "2147483648", "\"2147483648\"",
                         "\"invalid\"", (numericUserId + 1).ToString(System.Globalization.CultureInfo.InvariantCulture) })
            {
                var malformedIdentity = CreateRequestBody(route);
                malformedIdentity["uuid"] = session.DeviceUuid;
                malformedIdentity["user_id"] = JsonNode.Parse(invalidId);
                await AssertBodyRejectedAsync(protocol, prefix, session, route, malformedIdentity);
            }

            foreach (var invalidUuid in new[] { "null", "true", "123", "\"\"", "\" \"" })
            {
                var malformedIdentity = CreateRequestBody(route);
                malformedIdentity["uuid"] = JsonNode.Parse(invalidUuid);
                await AssertBodyRejectedAsync(protocol, prefix, session, route, malformedIdentity);
            }

            var userIdOnly = CreateRequestBody(route);
            userIdOnly["user_id"] = numericUserId;
            await AssertBodyRejectedAsync(protocol, prefix, session, route, userIdOnly);

            var unsupportedField = CreateRequestBody(route);
            unsupportedField["unsupported"] = true;
            await AssertBodyRejectedAsync(protocol, prefix, session, route, unsupportedField);
        }
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task FriendSearchReturnsNativeNullResultWithoutLeakingProfilesOrWritingState(
        string prefix)
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var store = factory.Services.GetRequiredService<IPlayerStore>();
        var session = await EstablishSessionAsync(protocol, prefix, store);
        var before = JsonSerializer.SerializeToNode(
            await store.GetByUserIdAsync(long.Parse(session.UserId), CancellationToken.None));

        var response = await protocol.PostEncryptedAsync(
            $"{prefix}/friend/friend_search",
            session.CryptoKey,
            new JsonObject { ["friend_code"] = "not-published" },
            session.UserId,
            session.AccessToken,
            session.SessionId);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = protocol.DecryptResponseBody(response, session.CryptoKey);
        Assert.Single(body);
        Assert.Null(body["friend_data"]);

        var after = JsonSerializer.SerializeToNode(
            await store.GetByUserIdAsync(long.Parse(session.UserId), CancellationToken.None));
        Assert.True(JsonNode.DeepEquals(before, after));

        var malformed = await protocol.PostEncryptedAsync(
            $"{prefix}/friend/friend_search",
            session.CryptoKey,
            new JsonObject { ["friend_code"] = 123 },
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.BadRequest, malformed.StatusCode);
        Assert.Equal(
            "invalid_friend_search_body",
            malformed.Envelope["error"]!.AsObject()["code"]!.GetValue<string>());

        var missingSession = await protocol.PostEncryptedAsync(
            $"{prefix}/friend/friend_search",
            session.CryptoKey,
            new JsonObject { ["friend_code"] = "not-published" },
            session.UserId,
            session.AccessToken);
        Assert.Equal(HttpStatusCode.BadRequest, missingSession.StatusCode);
        Assert.Equal(
            "unauthorized",
            missingSession.Envelope["error"]!.AsObject()["code"]!.GetValue<string>());
    }

    private static async Task<SessionCredentials> EstablishSessionAsync(
        ProtocolTestClient protocol,
        string prefix,
        IPlayerStore store)
    {
        var uuid = $"friend-history-{Guid.NewGuid():N}";
        var auth = await protocol.PostEncryptedAsync(
            $"{prefix}/user/auth",
            ProtocolCrypto.FixedKey,
            new JsonObject { ["uuid"] = uuid });
        Assert.Equal(HttpStatusCode.OK, auth.StatusCode);
        var authBody = protocol.DecryptResponseBody(auth, ProtocolCrypto.FixedKey);
        var userId = authBody["user_id"]!.GetValue<string>();
        var cryptoKey = authBody["crypto_key"]!.GetValue<string>();
        var accessToken = auth.Envelope["header"]!.AsObject()["access_token"]!
            .GetValue<string>();

        var login = await protocol.PostEncryptedAsync(
            $"{prefix}/user/login",
            cryptoKey,
            new JsonObject { ["uuid"] = uuid },
            userId,
            accessToken);
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        var loginBody = protocol.DecryptResponseBody(login, cryptoKey);
        var player = await store.GetByUserIdAsync(
                long.Parse(userId, System.Globalization.CultureInfo.InvariantCulture),
                CancellationToken.None) ??
            throw new InvalidOperationException("The authenticated friend test player was not stored.");

        return new SessionCredentials(
            userId,
            cryptoKey,
            login.Envelope["header"]!.AsObject()["access_token"]!.GetValue<string>(),
            loginBody["user_login"]!.AsObject()["session_id"]!.GetValue<string>(),
            player.DeviceUuid);
    }

    private static JsonObject CreateRequestBody(FriendRouteCase route) =>
        route.RequiresFriendCode
            ? new JsonObject { ["friend_code"] = "not-published" }
            : new JsonObject();

    private static async Task AssertBodyAcceptedAsync(
        ProtocolTestClient protocol,
        string prefix,
        SessionCredentials session,
        FriendRouteCase route,
        JsonObject body)
    {
        var response = await protocol.PostEncryptedAsync(
            $"{prefix}{route.Path}",
            session.CryptoKey,
            body,
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    private static async Task AssertBodyRejectedAsync(
        ProtocolTestClient protocol,
        string prefix,
        SessionCredentials session,
        FriendRouteCase route,
        JsonObject body)
    {
        var response = await protocol.PostEncryptedAsync(
            $"{prefix}{route.Path}",
            session.CryptoKey,
            body,
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(
            route.InvalidBodyCode,
            response.Envelope["error"]!.AsObject()["code"]!.GetValue<string>());
    }

    private static readonly FriendRouteCase[] FriendRoutes =
    [
        new("/friend/friend_list", "invalid_friend_list_body", false),
        new("/friend/friend_recommended_list", "invalid_friend_recommended_list_body", false),
        new("/friend/friend_search", "invalid_friend_search_body", true),
        new("/friend/mercenary_list", "invalid_friend_mercenary_list_body", false)
    ];

    private sealed record SessionCredentials(
        string UserId,
        string CryptoKey,
        string AccessToken,
        string SessionId,
        string DeviceUuid);

    private sealed record FriendRouteCase(
        string Path,
        string InvalidBodyCode,
        bool RequiresFriendCode);
}

public sealed class FriendLooseSessionFactory : WebApplicationFactory<Program>
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        TestMessageCipher.Register(builder);
        builder.UseSetting("Runtime:Tier", "Diagnostic");
        builder.UseSetting("LostFlag:RequireSessionId", "false");

    }
}
