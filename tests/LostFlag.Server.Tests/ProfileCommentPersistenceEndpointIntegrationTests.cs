using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class ProfileCommentPersistenceEndpointIntegrationTests(
    ProfileCommentPersistenceFactory factory) :
    IClassFixture<ProfileCommentPersistenceFactory>
{
    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task CommentWriteReturnsUpdateAndSurvivesRelogin(string prefix)
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);
        var comment = "P5B_Comment_20260809";

        var response = await protocol.PostEncryptedAsync(
            $"{prefix}/user/comment",
            session.CryptoKey,
            new JsonObject { ["update_comment"] = comment },
            session.UserId,
            session.AccessToken,
            session.SessionId);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = protocol.DecryptResponseBody(response, session.CryptoKey);
        Assert.Equal(["update_comment"], body.Select(property => property.Key));
        Assert.Equal(comment, body["update_comment"]!.GetValue<string>());

        var profile = await PostProfileAsync(protocol, prefix, session);
        Assert.Equal(HttpStatusCode.OK, profile.StatusCode);
        var profileBody = protocol.DecryptResponseBody(profile, session.CryptoKey);
        Assert.Equal(
            comment,
            profileBody["profile_user_status"]!.AsObject()["user_comment"]!
                .GetValue<string>());

        var reloginResponse = await protocol.PostEncryptedAsync(
            $"{prefix}/user/login",
            session.CryptoKey,
            new JsonObject { ["uuid"] = session.DeviceUuid },
            session.UserId,
            session.AccessToken);
        Assert.Equal(HttpStatusCode.OK, reloginResponse.StatusCode);
        var reloginBody = protocol.DecryptResponseBody(
            reloginResponse,
            session.CryptoKey);
        var relogin = session with
        {
            AccessToken = RequiredString(
                reloginResponse.Envelope["header"]!.AsObject(),
                "access_token"),
            SessionId = RequiredString(
                reloginBody["user_login"]!.AsObject(),
                "session_id")
        };

        var resumedProfile = await PostProfileAsync(protocol, prefix, relogin);
        Assert.Equal(HttpStatusCode.OK, resumedProfile.StatusCode);
        var resumedBody = protocol.DecryptResponseBody(
            resumedProfile,
            session.CryptoKey);
        Assert.Equal(
            comment,
            resumedBody["profile_user_status"]!.AsObject()["user_comment"]!
                .GetValue<string>());

        var store = factory.Services.GetRequiredService<IPlayerStore>();
        var saved = await store.GetByUserIdAsync(
            long.Parse(session.UserId, CultureInfo.InvariantCulture),
            CancellationToken.None);
        Assert.Equal(comment, saved!.UserComment);
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task CommentWriteRejectsUnsupportedShapeAndControlText(string prefix)
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);

        var malformed = await protocol.PostEncryptedAsync(
            $"{prefix}/user/comment",
            session.CryptoKey,
            new JsonObject { ["comment"] = "wrong-key" },
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.BadRequest, malformed.StatusCode);
        Assert.Equal(
            "invalid_comment_body",
            malformed.Envelope["error"]!.AsObject()["code"]!.GetValue<string>());

        var control = await protocol.PostEncryptedAsync(
            $"{prefix}/user/comment",
            session.CryptoKey,
            new JsonObject { ["update_comment"] = "bad\ncomment" },
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.BadRequest, control.StatusCode);
        Assert.Equal(
            "invalid_comment",
            control.Envelope["error"]!.AsObject()["code"]!.GetValue<string>());
    }

    [Fact]
    public async Task CommentWriteRejectsMissingAndStaleSessions()
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api");
        var body = new JsonObject { ["update_comment"] = "must-not-save" };

        var missing = await protocol.PostEncryptedAsync(
            "/api/user/comment",
            session.CryptoKey,
            body,
            session.UserId,
            session.AccessToken);
        AssertUnauthorized(missing);

        var rotated = await protocol.PostEncryptedAsync(
            "/api/user/login",
            session.CryptoKey,
            new JsonObject { ["uuid"] = session.DeviceUuid },
            session.UserId,
            session.AccessToken);
        Assert.Equal(HttpStatusCode.OK, rotated.StatusCode);

        var stale = await protocol.PostEncryptedAsync(
            "/api/user/comment",
            session.CryptoKey,
            body,
            session.UserId,
            session.AccessToken,
            session.SessionId);
        AssertUnauthorized(stale);
    }

    private static Task<ProtocolHttpResponse> PostProfileAsync(
        ProtocolTestClient protocol,
        string prefix,
        SessionCredentials session) =>
        protocol.PostEncryptedAsync(
            $"{prefix}/user/profile",
            session.CryptoKey,
            new JsonObject
            {
                ["request_user_id"] = long.Parse(
                    session.UserId,
                    CultureInfo.InvariantCulture)
            },
            session.UserId,
            session.AccessToken,
            session.SessionId);

    private static async Task<SessionCredentials> EstablishSessionAsync(
        ProtocolTestClient protocol,
        string prefix)
    {
        var deviceUuid = $"profile-comment-{Guid.NewGuid():N}";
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

    private static void AssertUnauthorized(ProtocolHttpResponse response)
    {
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(
            "unauthorized",
            response.Envelope["error"]!.AsObject()["code"]!.GetValue<string>());
    }

    private static string RequiredString(JsonObject value, string propertyName) =>
        value[propertyName]?.GetValue<string>()
        ?? throw new InvalidOperationException($"Expected '{propertyName}' to be a string.");

    private sealed record SessionCredentials(
        string UserId,
        string CryptoKey,
        string AccessToken,
        string SessionId,
        string DeviceUuid);
}

public sealed class ProfileCommentPersistenceFactory : WebApplicationFactory<Program>
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        TestMessageCipher.Register(builder);
        builder.UseEnvironment("Development");
        builder.UseSetting("Runtime:Tier", "ReleaseCandidate");
        builder.UseSetting("LostFlag:AllowPlaintext", "true");
        builder.UseSetting("LostFlag:RequireSessionId", "true");

        builder.UseSetting("Profile:EnableCommentPersistence", "true");
        builder.UseSetting("Profile:MaxCommentTextElements", "32");
    }
}
