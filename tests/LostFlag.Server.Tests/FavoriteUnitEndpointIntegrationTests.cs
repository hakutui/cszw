using System.Net;
using System.Text.Json.Nodes;
using LostFlag.Server.Protocol;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class FavoriteUnitEndpointIntegrationTests(LostFlagFactory factory) :
    IClassFixture<LostFlagFactory>
{
    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task FavoriteUnitCanSelectAnUnownedPublicAlphaUnitWithoutGrantingIt(
        string prefix)
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var account = await EstablishAccountAsync(protocol, prefix);
        var session = await LoginAsync(protocol, prefix, account);

        var response = await protocol.PostEncryptedAsync(
            $"{prefix}/user/favorite_unit",
            session.CryptoKey,
            new JsonObject { ["unit_id"] = 301 },
            session.UserId,
            session.AccessToken,
            session.SessionId);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = protocol.DecryptResponseBody(response, session.CryptoKey);
        Assert.Equal("301", body["favorite_unit_id"]!.GetValue<string>());

        var home = await ReadHomeAsync(protocol, prefix, session);
        Assert.Equal(
            "301",
            home["user_status"]!.AsObject()["favorite_unit_id"]!.GetValue<string>());
        Assert.DoesNotContain(
            home["user_units"]!.AsArray(),
            unit => unit!["unit_id"]!.GetValue<string>() == "301");

        var secondLogin = await LoginAsync(protocol, prefix, account, session.AccessToken);
        var reloadedHome = await ReadHomeAsync(protocol, prefix, secondLogin);
        Assert.Equal(
            "301",
            reloadedHome["user_status"]!.AsObject()["favorite_unit_id"]!.GetValue<string>());
    }

    [Fact]
    public async Task FavoriteUnitRejectsANonCatalogUnitWithoutChangingTheHomeProjection()
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var account = await EstablishAccountAsync(protocol, "/api");
        var session = await LoginAsync(protocol, "/api", account);
        var before = await ReadHomeAsync(protocol, "/api", session);

        var response = await protocol.PostEncryptedAsync(
            "/api/user/favorite_unit",
            session.CryptoKey,
            new JsonObject { ["unit_id"] = 999999 },
            session.UserId,
            session.AccessToken,
            session.SessionId);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(
            "favorite_unit_not_playable",
            response.Envelope["error"]!.AsObject()["code"]!.GetValue<string>());

        var after = await ReadHomeAsync(protocol, "/api", session);
        ProtocolSnapshotComparison.AssertUnchanged(before, after);
    }

    [Fact]
    public async Task FavoriteUnitRejectsForgedSessionWhenGlobalSessionCheckIsRelaxed()
    {
        using var looseFactory = new FavoriteUnitLooseSessionFactory();
        using var client = looseFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var account = await EstablishAccountAsync(protocol, "/api");
        var session = await LoginAsync(protocol, "/api", account);

        var response = await protocol.PostEncryptedAsync(
            "/api/user/favorite_unit",
            session.CryptoKey,
            new JsonObject { ["unit_id"] = 101 },
            session.UserId,
            session.AccessToken,
            $"{session.SessionId}-forged");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(
            "unauthorized",
            response.Envelope["error"]!.AsObject()["code"]!.GetValue<string>());
    }

    private static async Task<JsonObject> ReadHomeAsync(
        ProtocolTestClient protocol,
        string prefix,
        SessionCredentials session)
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

    private static async Task<SessionCredentials> LoginAsync(
        ProtocolTestClient protocol,
        string prefix,
        AccountCredentials account,
        string? accessToken = null)
    {
        var login = await protocol.PostEncryptedAsync(
            $"{prefix}/user/login",
            account.CryptoKey,
            new JsonObject { ["uuid"] = account.DeviceUuid },
            account.UserId,
            accessToken ?? account.AccessToken);
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        var body = protocol.DecryptResponseBody(login, account.CryptoKey);

        return new SessionCredentials(
            account.UserId,
            account.CryptoKey,
            login.Envelope["header"]!.AsObject()["access_token"]!.GetValue<string>(),
            body["user_login"]!.AsObject()["session_id"]!.GetValue<string>());
    }

    private static async Task<AccountCredentials> EstablishAccountAsync(
        ProtocolTestClient protocol,
        string prefix)
    {
        var uuid = $"favorite-unit-{Guid.NewGuid():N}";
        var auth = await protocol.PostEncryptedAsync(
            $"{prefix}/user/auth",
            ProtocolCrypto.FixedKey,
            new JsonObject { ["uuid"] = uuid });
        Assert.Equal(HttpStatusCode.OK, auth.StatusCode);
        var authBody = protocol.DecryptResponseBody(auth, ProtocolCrypto.FixedKey);
        var account = new AccountCredentials(
            authBody["user_id"]!.GetValue<string>(),
            authBody["crypto_key"]!.GetValue<string>(),
            auth.Envelope["header"]!.AsObject()["access_token"]!.GetValue<string>(),
            uuid);

        var create = await protocol.PostEncryptedAsync(
            $"{prefix}/user/create",
            ProtocolCrypto.FixedKey,
            new JsonObject { ["uuid"] = uuid },
            account.UserId,
            account.AccessToken);
        Assert.Equal(HttpStatusCode.OK, create.StatusCode);
        return account;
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

public sealed class FavoriteUnitLooseSessionFactory : WebApplicationFactory<Program>
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        TestMessageCipher.Register(builder);
        builder.UseSetting("LostFlag:RequireSessionId", "false");

    }
}
