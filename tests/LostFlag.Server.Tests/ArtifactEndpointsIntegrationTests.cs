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

public sealed class ArtifactEndpointsIntegrationTests(LostFlagFactory factory) :
    IClassFixture<LostFlagFactory>
{
    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task ModuleListReturnsTheEmptyNativeProjectionWithoutMutatingThePlayer(
        string prefix)
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);
        var store = factory.Services.GetRequiredService<IPlayerStore>();
        var before = JsonSerializer.SerializeToNode(
            await store.GetByUserIdAsync(long.Parse(session.UserId), CancellationToken.None));

        var response = await protocol.PostEncryptedAsync(
            $"{prefix}/artifact/module_list",
            session.CryptoKey,
            new JsonObject(),
            session.UserId,
            session.AccessToken,
            session.SessionId);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = protocol.DecryptResponseBody(response, session.CryptoKey);
        Assert.IsType<JsonArray>(body["opened_event_ids"]);
        body.Remove("opened_event_ids");
        Assert.Equal(
            "{\"auto_sold_info\":{\"sold_artifact_modules\":[],\"sold_amounts\":[]}," +
            "\"auto_upgrade_info\":[],\"user_expired_artifact_module_ids\":[]," +
            "\"user_artifact_modules\":[]}",
            body.ToJsonString());

        var after = JsonSerializer.SerializeToNode(
            await store.GetByUserIdAsync(long.Parse(session.UserId), CancellationToken.None));
        Assert.True(JsonNode.DeepEquals(before, after));
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task ModuleListRequiresTheCurrentSessionAndAnEmptyBody(string prefix)
    {
        using var looseFactory = new ArtifactLooseSessionFactory();
        using var client = looseFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);

        var missingSession = await protocol.PostEncryptedAsync(
            $"{prefix}/artifact/module_list",
            session.CryptoKey,
            new JsonObject(),
            session.UserId,
            session.AccessToken);
        Assert.Equal(HttpStatusCode.BadRequest, missingSession.StatusCode);
        Assert.Equal(
            "unauthorized",
            missingSession.Envelope["error"]!.AsObject()["code"]!.GetValue<string>());

        var forgedSession = await protocol.PostEncryptedAsync(
            $"{prefix}/artifact/module_list",
            session.CryptoKey,
            new JsonObject(),
            session.UserId,
            session.AccessToken,
            $"{session.SessionId}-forged");
        Assert.Equal(HttpStatusCode.BadRequest, forgedSession.StatusCode);
        Assert.Equal(
            "unauthorized",
            forgedSession.Envelope["error"]!.AsObject()["code"]!.GetValue<string>());

        var nonEmptyBody = await protocol.PostEncryptedAsync(
            $"{prefix}/artifact/module_list",
            session.CryptoKey,
            new JsonObject { ["unsupported"] = true },
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.BadRequest, nonEmptyBody.StatusCode);
        Assert.Equal(
            "invalid_artifact_module_list_body",
            nonEmptyBody.Envelope["error"]!.AsObject()["code"]!.GetValue<string>());
    }

    private static async Task<SessionCredentials> EstablishSessionAsync(
        ProtocolTestClient protocol,
        string prefix)
    {
        var uuid = $"artifact-module-list-{Guid.NewGuid():N}";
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

public sealed class ArtifactLooseSessionFactory : WebApplicationFactory<Program>
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        TestMessageCipher.Register(builder);
        builder.UseSetting("Runtime:Tier", "Diagnostic");
        builder.UseSetting("LostFlag:RequireSessionId", "false");

    }
}
