using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class ConquestEndpointsIntegrationTests(LostFlagFactory factory) :
    IClassFixture<LostFlagFactory>
{
    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task ListReturnsTheEmptyNativeProjectionWithoutMutatingThePlayer(
        string prefix)
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);
        var store = factory.Services.GetRequiredService<IPlayerStore>();
        var before = JsonSerializer.SerializeToNode(
            await store.GetByUserIdAsync(long.Parse(session.UserId), CancellationToken.None));

        var response = await protocol.PostEncryptedAsync(
            $"{prefix}/conquest/conquest_request_list",
            session.CryptoKey,
            new JsonObject(),
            session.UserId,
            session.AccessToken,
            session.SessionId);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = protocol.DecryptResponseBody(response, session.CryptoKey);
        Assert.Empty(body["conquests"]!["conquest_request_type_1"]!.AsArray());
        Assert.Empty(body["conquests"]!["conquest_request_type_2"]!.AsArray());
        Assert.Empty(body["conquests"]!["conquest_request_type_3"]!.AsArray());
        Assert.Empty(body["conquests"]!["conquest_request_type_4"]!.AsArray());
        Assert.Empty(body["delivery_info"]!.AsArray());
        Assert.Empty(body["friend_conquest_playable_condition_list"]!.AsArray());
        Assert.Empty(body["submitted_user_ids"]!.AsArray());
        Assert.Equal("0", body["attribute_addition_value"]!.GetValue<string>());
        Assert.Equal("0", body["dispatch_limit_num"]!.GetValue<string>());

        var after = JsonSerializer.SerializeToNode(
            await store.GetByUserIdAsync(long.Parse(session.UserId), CancellationToken.None));
        Assert.True(JsonNode.DeepEquals(before, after));
    }

    [Fact]
    public async Task ConquestRequestListAcceptsTheNativePercentEncodedEnvelope()
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api0000");
        var payload = protocol.BuildEncryptedEnvelope(
            session.CryptoKey,
            new JsonObject(),
            session.UserId,
            session.AccessToken,
            session.SessionId);
        using var content = new StringContent(
            Uri.EscapeDataString(payload.ToJsonString()),
            Encoding.UTF8,
            "application/x-www-form-urlencoded");

        var response = await client.PostAsync(
            "/api0000/conquest/conquest_request_list",
            content);
        var envelope = JsonNode.Parse(
            await response.Content.ReadAsStringAsync())!.AsObject();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Null(envelope["error"]);
        var body = protocol.DecryptResponseBody(
            new ProtocolHttpResponse(response.StatusCode, envelope),
            session.CryptoKey);
        Assert.Empty(body["conquests"]!["conquest_request_type_1"]!.AsArray());
        Assert.Empty(body["conquests"]!["conquest_request_type_2"]!.AsArray());
        Assert.Empty(body["conquests"]!["conquest_request_type_3"]!.AsArray());
        Assert.Empty(body["conquests"]!["conquest_request_type_4"]!.AsArray());
        Assert.Empty(body["delivery_info"]!.AsArray());
        Assert.Empty(body["friend_conquest_playable_condition_list"]!.AsArray());
        Assert.Empty(body["submitted_user_ids"]!.AsArray());
        Assert.Equal("0", body["attribute_addition_value"]!.GetValue<string>());
        Assert.Equal("0", body["dispatch_limit_num"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task ListRequiresTheCurrentSessionAndAnEmptyBody(string prefix)
    {
        using var looseFactory = new ConquestLooseSessionFactory();
        using var client = looseFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);

        var missingSession = await protocol.PostEncryptedAsync(
            $"{prefix}/conquest/conquest_request_list",
            session.CryptoKey,
            new JsonObject(),
            session.UserId,
            session.AccessToken);
        Assert.Equal(HttpStatusCode.BadRequest, missingSession.StatusCode);
        Assert.Equal(
            "unauthorized",
            missingSession.Envelope["error"]!.AsObject()["code"]!.GetValue<string>());

        var forgedSession = await protocol.PostEncryptedAsync(
            $"{prefix}/conquest/conquest_request_list",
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
            $"{prefix}/conquest/conquest_request_list",
            session.CryptoKey,
            new JsonObject { ["unsupported"] = true },
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.BadRequest, nonEmptyBody.StatusCode);
        Assert.Equal(
            "invalid_conquest_list_body",
            nonEmptyBody.Envelope["error"]!.AsObject()["code"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task MutatingRoutesFailClosedWhenConquestCatalogIsUnavailable(string prefix)
    {
        using var looseFactory = new ConquestLooseSessionFactory();
        using var client = looseFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);

        var response = await protocol.PostEncryptedAsync(
            $"{prefix}/conquest/temporary_order_request",
            session.CryptoKey,
            new JsonObject
            {
                ["target_user_id"] = 2,
                ["target_stage_id"] = 301,
                ["order_type"] = 1
            },
            session.UserId,
            session.AccessToken,
            session.SessionId);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(
            "gameplay_not_published",
            response.Envelope["error"]!.AsObject()["code"]!.GetValue<string>());
    }

    private static async Task<SessionCredentials> EstablishSessionAsync(
        ProtocolTestClient protocol,
        string prefix)
    {
        var uuid = $"conquest-list-{Guid.NewGuid():N}";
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

public sealed class ConquestLooseSessionFactory : WebApplicationFactory<Program>
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        TestMessageCipher.Register(builder);
        builder.UseSetting("Runtime:Tier", "Diagnostic");
        builder.UseSetting("LostFlag:RequireSessionId", "false");

    }
}
