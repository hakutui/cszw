using System.Net;
using System.Text.Json.Nodes;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class MercenaryEndpointsIntegrationTests(LostFlagFactory factory) :
    IClassFixture<LostFlagFactory>
{
    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task SupportSaveWithoutPersistenceReturnsExplicitUnavailableNotFakeSuccess(string prefix)
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);
        var response = await protocol.PostEncryptedAsync($"{prefix}/mercenary/start", session.CryptoKey,
            new JsonObject { ["user_mercenaries"] = new JsonArray() }, session.UserId, session.AccessToken, session.SessionId);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("mercenary_unavailable", response.Envelope["error"]!["code"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task MercenaryListReturnsTheNativeEmptyListForAuthenticatedSessions(
        string prefix)
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);

        var response = await protocol.PostEncryptedAsync(
            $"{prefix}/mercenary/list",
            session.CryptoKey,
            new JsonObject(),
            session.UserId,
            session.AccessToken,
            session.SessionId);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = protocol.DecryptResponseBody(response, session.CryptoKey);
        AssertNativeCommonResponse(body);
        Assert.Empty(body["user_mercenaries"]!.AsArray());
    }

    [Fact]
    public async Task MercenaryListRejectsRequestsWithoutALoginSession()
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var account = await EstablishAccountAsync(protocol, "/api0000");

        var response = await protocol.PostEncryptedAsync(
            "/api0000/mercenary/list",
            account.CryptoKey,
            new JsonObject(),
            account.UserId,
            account.AccessToken);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(
            "unauthorized",
            response.Envelope["error"]!.AsObject()["code"]!.GetValue<string>());
    }

    [Fact]
    public async Task EnabledFixedNpcIsReturnedWithTheNativeShape()
    {
        using var fixedNpcFactory = new MercenaryFixedNpcFactory();
        using var client = fixedNpcFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api0000");

        var response = await protocol.PostEncryptedAsync(
            "/api0000/mercenary/list",
            session.CryptoKey,
            new JsonObject(),
            session.UserId,
            session.AccessToken,
            session.SessionId);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = protocol.DecryptResponseBody(response, session.CryptoKey);
        var npc = Assert.Single(body["user_mercenaries"]!.AsArray())!.AsObject();
        Assert.Equal("900000001", npc["user_id"]!.GetValue<string>());
        Assert.Equal("900000001", npc["mercenary_id"]!.GetValue<string>());
        Assert.Equal("101", npc["unit_id"]!.GetValue<string>());
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(5)]
    public async Task FixedNpcActivityGateReturnsNpcForTheCurrentPublishedActivity(
        int eventGroupId)
    {
        using var activityFactory = new MercenaryPublishedActivityFactory();
        using var client = activityFactory.CreateClient();
        var releases = activityFactory.Services.GetRequiredService<IEventReleaseStore>();
        var revision = await releases.CreateProtocolVerifiedRevisionAsync(
            eventGroupId,
            DateTimeOffset.UtcNow,
            CancellationToken.None);
        await releases.PublishAsync(
            revision.RevisionId,
            DateTimeOffset.UtcNow.AddMinutes(-1),
            DateTimeOffset.UtcNow.AddMinutes(1),
            DateTimeOffset.UtcNow,
            CancellationToken.None);

        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api0000");
        var response = await protocol.PostEncryptedAsync(
            "/api0000/mercenary/list",
            session.CryptoKey,
            new JsonObject(),
            session.UserId,
            session.AccessToken,
            session.SessionId);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = protocol.DecryptResponseBody(response, session.CryptoKey);
        var npc = Assert.Single(body["user_mercenaries"]!.AsArray())!.AsObject();
        Assert.Equal("900000001", npc["user_id"]!.GetValue<string>());
        Assert.Equal("101", npc["unit_id"]!.GetValue<string>());
    }

    [Fact]
    public async Task FixedNpcActivityGateReturnsEmptyListWithoutACurrentPublishedActivity()
    {
        using var activityFactory = new MercenaryPublishedActivityFactory();
        using var client = activityFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api0000");

        var response = await protocol.PostEncryptedAsync(
            "/api0000/mercenary/list",
            session.CryptoKey,
            new JsonObject(),
            session.UserId,
            session.AccessToken,
            session.SessionId);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = protocol.DecryptResponseBody(response, session.CryptoKey);
        Assert.Empty(body["user_mercenaries"]!.AsArray());
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task MercenaryListRevalidatesForgedSessionWhenGlobalSessionCheckIsRelaxed(
        string prefix)
    {
        using var looseFactory = new MercenaryLooseSessionFactory();
        using var client = looseFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);

        var forged = await protocol.PostEncryptedAsync(
            $"{prefix}/mercenary/list",
            session.CryptoKey,
            new JsonObject(),
            session.UserId,
            session.AccessToken,
            $"{session.SessionId}-forged");

        Assert.Equal(HttpStatusCode.BadRequest, forged.StatusCode);
        Assert.Equal(
            "unauthorized",
            forged.Envelope["error"]!.AsObject()["code"]!.GetValue<string>());

        var valid = await protocol.PostEncryptedAsync(
            $"{prefix}/mercenary/list",
            session.CryptoKey,
            new JsonObject(),
            session.UserId,
            session.AccessToken,
            session.SessionId);

        Assert.Equal(HttpStatusCode.OK, valid.StatusCode);
        var body = protocol.DecryptResponseBody(valid, session.CryptoKey);
        AssertNativeCommonResponse(body);
        Assert.Empty(body["user_mercenaries"]!.AsArray());
    }

    private static void AssertNativeCommonResponse(JsonObject body)
    {
        Assert.Equal(2, body.Count);
        Assert.Empty(body["opened_event_ids"]!.AsArray());
    }

    private static async Task<SessionCredentials> EstablishSessionAsync(
        ProtocolTestClient protocol,
        string prefix)
    {
        var account = await EstablishAccountAsync(protocol, prefix);

        var create = await protocol.PostEncryptedAsync(
            $"{prefix}/user/create",
            ProtocolCrypto.FixedKey,
            new JsonObject { ["uuid"] = account.DeviceUuid },
            account.UserId,
            account.AccessToken);
        Assert.Equal(HttpStatusCode.OK, create.StatusCode);

        var login = await protocol.PostEncryptedAsync(
            $"{prefix}/user/login",
            account.CryptoKey,
            new JsonObject { ["uuid"] = account.DeviceUuid },
            account.UserId,
            account.AccessToken);
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        var loginBody = protocol.DecryptResponseBody(login, account.CryptoKey);

        return new SessionCredentials(
            account.UserId,
            account.CryptoKey,
            login.Envelope["header"]!.AsObject()["access_token"]!.GetValue<string>(),
            loginBody["user_login"]!.AsObject()["session_id"]!.GetValue<string>());
    }

    private static async Task<AccountCredentials> EstablishAccountAsync(
        ProtocolTestClient protocol,
        string prefix)
    {
        var uuid = $"mercenary-{Guid.NewGuid():N}";
        var auth = await protocol.PostEncryptedAsync(
            $"{prefix}/user/auth",
            ProtocolCrypto.FixedKey,
            new JsonObject { ["uuid"] = uuid });
        Assert.Equal(HttpStatusCode.OK, auth.StatusCode);
        var authBody = protocol.DecryptResponseBody(auth, ProtocolCrypto.FixedKey);

        return new AccountCredentials(
            authBody["user_id"]!.GetValue<string>(),
            authBody["crypto_key"]!.GetValue<string>(),
            auth.Envelope["header"]!.AsObject()["access_token"]!.GetValue<string>(),
            uuid);
    }

    private sealed record AccountCredentials(
        string UserId,
        string CryptoKey,
        string AccessToken,
        string DeviceUuid);

    private sealed record SessionCredentials(
        string UserId,
        string CryptoKey,
        string AccessToken,
        string SessionId);
}

public sealed class MercenaryLooseSessionFactory : WebApplicationFactory<Program>
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        TestMessageCipher.Register(builder);
        builder.UseSetting("Runtime:Tier", "Diagnostic");
        builder.UseSetting("LostFlag:RequireSessionId", "false");

    }
}

public sealed class MercenaryFixedNpcFactory : WebApplicationFactory<Program>
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        TestMessageCipher.Register(builder);
        builder.UseSetting("Runtime:Tier", "ReleaseCandidate");
        builder.ConfigureAppConfiguration((_, configuration) =>
            configuration.AddInMemoryCollection(
                new Dictionary<string, string?>
                {
                    ["Mercenary:EnableFixedNpc"] = "true",
                    ["Mercenary:FixedNpcUserId"] = "900000001",
                    ["Mercenary:FixedNpcId"] = "900000001",
                    ["Mercenary:FixedNpcAuthId"] = "900000001",
                    ["Mercenary:FixedNpcUnitId"] = "101",
                    ["Mercenary:FixedNpcEquipmentAuthIds:0"] = "0",
                    ["Mercenary:FixedNpcEquipmentAuthIds:1"] = "0",
                    ["Mercenary:FixedNpcEquipmentAuthIds:2"] = "0",
                    ["Mercenary:FixedNpcEquipmentAuthIds:3"] = "0"
                }));

    }
}

public sealed class MercenaryPublishedActivityFactory : WebApplicationFactory<Program>
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        TestMessageCipher.Register(builder);
        builder.UseSetting("Runtime:Tier", "PublicBeta");
        builder.UseSetting("Storage:Provider", "InMemory");
        builder.UseSetting("PublicBeta:RequirePublishedContentRelease", "false");
        builder.UseSetting("Gacha:EnablePublishedNormalGacha", "false");
        builder.UseSetting("Events:EnablePublishedEvents", "true");
        builder.UseSetting("Mercenary:EnableFixedNpc", "true");
        builder.UseSetting("Mercenary:RequireActivePublishedEvent", "true");

    }
}
