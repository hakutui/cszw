using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class ProfileEndpointsIntegrationTests(LostFlagFactory factory) :
    IClassFixture<LostFlagFactory>
{
    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task OwnProfileReturnsTheNativeReadShapeWithoutMutation(string prefix)
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);
        var store = factory.Services.GetRequiredService<IPlayerStore>();
        var userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);
        var before = JsonSerializer.SerializeToNode(
            await store.GetByUserIdAsync(userId, CancellationToken.None));

        var response = await PostProfileAsync(protocol, prefix, session, userId);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = protocol.DecryptResponseBody(response, session.CryptoKey);
        Assert.Equal(
            new[]
            {
                "profile_user_status",
                "is_view_promotion",
                "friend_code",
                "unit_num",
                "mercenaries",
                "profile",
                "is_deleted",
                "opened_event_ids"
            },
            body.Select(property => property.Key));

        var status = body["profile_user_status"]!.AsObject();
        Assert.Equal(
            new[]
            {
                "user_id",
                "rank",
                "user_name",
                "user_comment",
                "favorite_unit_id",
                "is_favorite_unit_promotion",
                "total_medal_num",
                "conquest_playable_condition_id"
            },
            status.Select(property => property.Key));
        Assert.Equal(session.UserId, RequiredString(status, "user_id"));
        Assert.Equal("1", RequiredString(status, "rank"));
        Assert.Equal("Local Player", RequiredString(status, "user_name"));
        Assert.Equal(string.Empty, RequiredString(status, "user_comment"));
        Assert.Equal("201", RequiredString(status, "favorite_unit_id"));
        Assert.Equal("0", RequiredString(status, "is_favorite_unit_promotion"));
        Assert.Equal("0", RequiredString(status, "total_medal_num"));
        Assert.Equal("0", RequiredString(status, "conquest_playable_condition_id"));
        Assert.Equal("0", RequiredString(body, "is_view_promotion"));
        Assert.Equal($"L{userId:D13}", RequiredString(body, "friend_code"));
        Assert.Equal("2", RequiredString(body, "unit_num"));
        Assert.Empty(body["mercenaries"]!.AsArray());
        Assert.Null(body["profile"]);
        Assert.Equal("0", RequiredString(body, "is_deleted"));

        var after = JsonSerializer.SerializeToNode(
            await store.GetByUserIdAsync(userId, CancellationToken.None));
        Assert.True(
            JsonNode.DeepEquals(before, after),
            "The read-only profile route changed the player snapshot.");
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task OwnProfileProjectsThePersistedComment(string prefix)
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);
        var userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);
        var store = factory.Services.GetRequiredService<IPlayerStore>();

        var saved = await store.SetUserCommentAsync(
            userId,
            session.AccessToken,
            session.SessionId,
            "Local comment",
            CancellationToken.None);
        Assert.NotNull(saved);

        var response = await PostProfileAsync(protocol, prefix, session, userId);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = protocol.DecryptResponseBody(response, session.CryptoKey);
        Assert.Equal(
                "Local comment",
                RequiredString(body["profile_user_status"]!.AsObject(), "user_comment"));
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task OwnProfileAcceptsDecimalTargetAndCommonIdentity(string prefix)
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);

        var response = await protocol.PostEncryptedAsync(
            $"{prefix}/user/profile",
            session.CryptoKey,
            new JsonObject
            {
                ["request_user_id"] = session.UserId,
                ["uuid"] = session.DeviceUuid,
                ["user_id"] = session.UserId
            },
            session.UserId,
            session.AccessToken,
            session.SessionId);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(
            session.UserId,
            RequiredString(
                protocol.DecryptResponseBody(response, session.CryptoKey)["profile_user_status"]!
                    .AsObject(),
                "user_id"));
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task ProfileRejectsMissingForgedAndStaleSessionsWhenGlobalValidationIsRelaxed(
        string prefix)
    {
        using var looseFactory = new ProfileLooseSessionFactory();
        using var client = looseFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);
        var requestBody = new JsonObject
        {
            ["request_user_id"] = long.Parse(
                session.UserId,
                CultureInfo.InvariantCulture)
        };

        var missing = await protocol.PostEncryptedAsync(
            $"{prefix}/user/profile",
            session.CryptoKey,
            requestBody,
            session.UserId,
            session.AccessToken);
        AssertUnauthorized(missing);

        var forged = await protocol.PostEncryptedAsync(
            $"{prefix}/user/profile",
            session.CryptoKey,
            requestBody,
            session.UserId,
            session.AccessToken,
            $"{session.SessionId}-forged");
        AssertUnauthorized(forged);

        var forgedOtherTarget = await protocol.PostEncryptedAsync(
            $"{prefix}/user/profile",
            session.CryptoKey,
            new JsonObject
            {
                ["request_user_id"] = long.Parse(
                    session.UserId,
                    CultureInfo.InvariantCulture) + 1
            },
            session.UserId,
            session.AccessToken,
            $"{session.SessionId}-forged");
        AssertUnauthorized(forgedOtherTarget);

        var rotated = await protocol.PostEncryptedAsync(
            $"{prefix}/user/login",
            session.CryptoKey,
            new JsonObject { ["uuid"] = session.DeviceUuid },
            session.UserId,
            session.AccessToken);
        Assert.Equal(HttpStatusCode.OK, rotated.StatusCode);

        var stale = await protocol.PostEncryptedAsync(
            $"{prefix}/user/profile",
            session.CryptoKey,
            requestBody,
            session.UserId,
            session.AccessToken,
            session.SessionId);
        AssertUnauthorized(stale);
    }

    [Fact]
    public void ProfileViewPromotionUsesTheFavoriteUnitFlag()
    {
        var player = new PlayerRecord(
            UserId: 1,
            DeviceUuid: "device",
            AliasId: "alias",
            UserName: "player",
            CryptoKey: "crypto",
            AccessToken: "access",
            SessionId: "session",
            IsCreated: true,
            TotalLoginCount: 1,
            LastLoginAt: null,
            IntroductionCheckpoint: 20,
            TutorialGachaPlayed: true,
            CheckedFunctionIds: [])
        {
            FavoriteUnitId = 201,
            IsFavoriteUnitPromotion = false,
            Units =
            [
                new PlayerUnitRecord(
                    UnitId: 201,
                    GotAt: DateTimeOffset.UnixEpoch,
                    Level: 1,
                    Exp: 0,
                    PromotionLevel: 1,
                    UnitRank: 1,
                    SkillMaxStep: 0,
                    IsViewPromotion: true,
                    SynonymMaxHp: 0,
                    SynonymAttack: 0)
            ]
        };

        Assert.True(ProfileFlowService.ResolveFavoriteUnitViewPromotion(player));
        Assert.False(
            ProfileFlowService.ResolveFavoriteUnitViewPromotion(
                player with { FavoriteUnitId = 101 }));
    }

    [Fact]
    public void InvalidOrEmptyProfileLayersAreProjectedAsNoProfile()
    {
        var profile = new PlayerProfileSettingRecord(
            WordSpeaker: "speaker",
            WordComment: "comment",
            BalloonType: 2,
            BackgroundId: 0,
            BgmId: 0,
            Characters: []);

        Assert.Null(ProfileSettingProtocolProjection.Build(CreateProjectionPlayer(profile)));
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task ProfileRejectsMalformedAndUnavailableOtherPlayerTargets(string prefix)
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);
        var userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);
        var invalidBodies = new (JsonObject Body, string Code)[]
        {
            (new JsonObject(), "invalid_profile_body"),
            (new JsonObject { ["request_user_id"] = true },
                "invalid_profile_body"),
            (new JsonObject { ["request_user_id"] = 0 },
                "invalid_profile_body"),
            (new JsonObject
                {
                    ["request_user_id"] = userId,
                    ["user_id"] = userId
                },
                "invalid_profile_body"),
            (new JsonObject
                {
                    ["request_user_id"] = userId,
                    ["unexpected"] = "value"
                },
                "invalid_profile_body"),
            (new JsonObject { ["request_user_id"] = userId + 1 },
                "profile_unavailable")
        };

        foreach (var (body, code) in invalidBodies)
        {
            var response = await protocol.PostEncryptedAsync(
                $"{prefix}/user/profile",
                session.CryptoKey,
                body,
                session.UserId,
                session.AccessToken,
                session.SessionId);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Equal(
                code,
                RequiredString(response.Envelope["error"]!.AsObject(), "code"));
        }
    }

    private static Task<ProtocolHttpResponse> PostProfileAsync(
        ProtocolTestClient protocol,
        string prefix,
        SessionCredentials session,
        long requestedUserId) =>
        protocol.PostEncryptedAsync(
            $"{prefix}/user/profile",
            session.CryptoKey,
            new JsonObject { ["request_user_id"] = requestedUserId },
            session.UserId,
            session.AccessToken,
            session.SessionId);

    private static void AssertUnauthorized(ProtocolHttpResponse response)
    {
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(
            "unauthorized",
            RequiredString(response.Envelope["error"]!.AsObject(), "code"));
    }

    private static async Task<SessionCredentials> EstablishSessionAsync(
        ProtocolTestClient protocol,
        string prefix)
    {
        var deviceUuid = $"profile-{Guid.NewGuid():N}";
        var auth = await protocol.PostEncryptedAsync(
            $"{prefix}/user/auth",
            ProtocolCrypto.FixedKey,
            new JsonObject { ["uuid"] = deviceUuid });
        Assert.Equal(HttpStatusCode.OK, auth.StatusCode);
        var authBody = protocol.DecryptResponseBody(auth, ProtocolCrypto.FixedKey);
        var userId = RequiredString(authBody, "user_id");
        var cryptoKey = RequiredString(authBody, "crypto_key");
        var accessToken = RequiredString(
            auth.Envelope["header"]!.AsObject(),
            "access_token");

        var create = await protocol.PostEncryptedAsync(
            $"{prefix}/user/create",
            ProtocolCrypto.FixedKey,
            new JsonObject { ["uuid"] = deviceUuid },
            userId,
            accessToken);
        Assert.Equal(HttpStatusCode.OK, create.StatusCode);

        var login = await protocol.PostEncryptedAsync(
            $"{prefix}/user/login",
            cryptoKey,
            new JsonObject { ["uuid"] = deviceUuid },
            userId,
            accessToken);
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        var loginBody = protocol.DecryptResponseBody(login, cryptoKey);

        return new SessionCredentials(
            userId,
            cryptoKey,
            RequiredString(login.Envelope["header"]!.AsObject(), "access_token"),
            RequiredString(loginBody["user_login"]!.AsObject(), "session_id"),
            deviceUuid);
    }

    private static string RequiredString(JsonObject value, string propertyName) =>
        value[propertyName]?.GetValue<string>()
        ?? throw new InvalidOperationException($"Expected '{propertyName}' to be a string.");

    private static PlayerRecord CreateProjectionPlayer(PlayerProfileSettingRecord? profile) =>
        new(
            UserId: 1,
            DeviceUuid: "device",
            AliasId: "L1",
            UserName: "player",
            CryptoKey: "crypto",
            AccessToken: "access",
            SessionId: "session",
            IsCreated: true,
            TotalLoginCount: 1,
            LastLoginAt: null,
            IntroductionCheckpoint: 0,
            TutorialGachaPlayed: false,
            CheckedFunctionIds: [])
        {
            ProfileSetting = profile
        };

    private sealed record SessionCredentials(
        string UserId,
        string CryptoKey,
        string AccessToken,
        string SessionId,
        string DeviceUuid);
}

public sealed class ProfileLooseSessionFactory : WebApplicationFactory<Program>
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        TestMessageCipher.Register(builder);
        builder.UseSetting("Runtime:Tier", "Diagnostic");
        builder.UseSetting("LostFlag:RequireSessionId", "false");

    }
}
