using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class UserCooperationStatusEndpointsIntegrationTests(LostFlagFactory factory) :
    IClassFixture<LostFlagFactory>
{
    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task CooperationStatusReturnsUnavailableWithoutMutatingThePlayer(string prefix)
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);
        var store = factory.Services.GetRequiredService<IPlayerStore>();
        var before = JsonSerializer.SerializeToNode(
            await store.GetByUserIdAsync(long.Parse(session.UserId), CancellationToken.None));

        var response = await protocol.PostEncryptedAsync(
            $"{prefix}/user/get_cooperation_status",
            session.CryptoKey,
            new JsonObject(),
            session.UserId,
            session.AccessToken,
            session.SessionId);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(
            "user_cooperation_status_unavailable",
            response.Envelope["error"]!.AsObject()["code"]!.GetValue<string>());
        Assert.Equal(
            "功能无法使用",
            response.Envelope["error"]!.AsObject()["mes"]!.GetValue<string>());

        var after = JsonSerializer.SerializeToNode(
            await store.GetByUserIdAsync(long.Parse(session.UserId), CancellationToken.None));
        Assert.True(
            JsonNode.DeepEquals(before, after),
            "The cooperation status read changed the persisted player snapshot.");

        var home = await protocol.PostEncryptedAsync(
            $"{prefix}/user/home",
            session.CryptoKey,
            new JsonObject(),
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.OK, home.StatusCode);
        _ = protocol.DecryptResponseBody(home, session.CryptoKey);
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task CooperationStatusRejectsAccountLinkContextWithoutMutatingThePlayer(
        string prefix)
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);
        var store = factory.Services.GetRequiredService<IPlayerStore>();
        var before = JsonSerializer.SerializeToNode(
            await store.GetByUserIdAsync(long.Parse(session.UserId), CancellationToken.None));

        var response = await protocol.PostEncryptedAsync(
            $"{prefix}/user/get_cooperation_status",
            session.CryptoKey,
            new JsonObject
            {
                ["request"] = new JsonObject
                {
                    ["source"] = "account_link_menu"
                }
            },
            session.UserId,
            session.AccessToken,
            session.SessionId);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(
            "user_cooperation_status_unavailable",
            response.Envelope["error"]!.AsObject()["code"]!.GetValue<string>());
        Assert.Equal(
            "功能无法使用",
            response.Envelope["error"]!.AsObject()["mes"]!.GetValue<string>());

        var after = JsonSerializer.SerializeToNode(
            await store.GetByUserIdAsync(long.Parse(session.UserId), CancellationToken.None));
        Assert.True(
            JsonNode.DeepEquals(before, after),
            "The cooperation status read changed the persisted player snapshot.");
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task MalformedProtocolBodyReturnsBadRequestInsteadOfServerError(string prefix)
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);
        var envelope = protocol.BuildEncryptedEnvelope(
            session.CryptoKey,
            new JsonObject(),
            session.UserId,
            session.AccessToken,
            session.SessionId);
        envelope["body"] = new JsonObject();

        using var response = await client.PostAsync(
            $"{prefix}/user/get_cooperation_status",
            new StringContent(
                envelope.ToJsonString(),
                System.Text.Encoding.UTF8,
                "application/json"));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task CooperationStatusRejectsMissingAndForgedSessions(string prefix)
    {
        using var looseFactory = new MissionLooseSessionFactory();
        using var client = looseFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);

        foreach (var sessionId in new[] { string.Empty, $"{session.SessionId}-forged" })
        {
            var response = await protocol.PostEncryptedAsync(
                $"{prefix}/user/get_cooperation_status",
                session.CryptoKey,
                new JsonObject(),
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
        var uuid = $"cooperation-status-{Guid.NewGuid():N}";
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
            loginBody["user_login"]!.AsObject()["session_id"]!.GetValue<string>());
    }

    private sealed record SessionCredentials(
        string UserId,
        string CryptoKey,
        string AccessToken,
        string SessionId);
}
