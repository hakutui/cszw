using System.Net;
using System.Text.Json.Nodes;
using LostFlag.Server.Configuration;
using Microsoft.AspNetCore.Hosting;
using LostFlag.Server.Protocol;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class InformationEndpointsIntegrationTests(LostFlagFactory factory) :
    IClassFixture<LostFlagFactory>
{
    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task InformationListReturnsTheLocalMaintenanceSummaryForAuthenticatedSessions(
        string prefix)
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);

        var response = await protocol.PostEncryptedAsync(
            $"{prefix}/information/list",
            session.CryptoKey,
            new JsonObject
            {
                ["read_ids"] = new JsonArray("already-read")
            },
            session.UserId,
            session.AccessToken,
            session.SessionId);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(
            session.UserId,
            RequiredString(response.Envelope["header"]!.AsObject(), "user_id"));
        Assert.Equal(
            session.AccessToken,
            RequiredString(response.Envelope["header"]!.AsObject(), "access_token"));

        var body = protocol.DecryptResponseBody(response, session.CryptoKey);
        var information = RequiredObject(body["informations"]!.AsArray().Single(item => item?["id"]?.GetValue<string>() == "990000001"));
        Assert.Equal("990000001", RequiredString(information, "id"));
        Assert.Equal("2", RequiredString(information, "information_category"));
        Assert.Contains("非官方本地恢复版", RequiredString(information, "headline"));
        Assert.Equal("2099-12-31 23:59:59", RequiredString(information, "period_end_time"));
        Assert.Equal(string.Empty, RequiredString(information, "image_path"));
        Assert.Equal("0", RequiredString(information, "transition"));
        Assert.Equal("0", RequiredString(information, "transition_id"));
        Assert.Equal(string.Empty, RequiredString(information, "message"));
        Assert.Empty(body["information_bodies"]!.AsArray());
        Assert.Empty(body["un_started_information_ids"]!.AsArray());
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task InformationDetailsReturnsTheLocalMaintenanceDetailWhenRequested(
        string prefix)
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);

        var response = await protocol.PostEncryptedAsync(
            $"{prefix}/information/details",
            session.CryptoKey,
            new JsonObject { ["ids"] = new JsonArray("990000001") },
            session.UserId,
            session.AccessToken,
            session.SessionId);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = protocol.DecryptResponseBody(response, session.CryptoKey);
        Assert.Empty(body["informations"]!.AsArray());
        var information = RequiredObject(Assert.Single(body["information_bodies"]!.AsArray()));
        Assert.Equal("990000001", RequiredString(information, "id"));
        Assert.Contains("非官方本地恢复版", RequiredString(information, "headline"));
        Assert.Contains("非官方本地恢复版", RequiredString(information, "message"));
        Assert.Equal("2099-12-31 23:59:59", RequiredString(information, "period_end_time"));
        Assert.Empty(body["un_started_information_ids"]!.AsArray());
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task InformationDetailsLeavesUnknownIdsEmpty(string prefix)
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);

        var response = await protocol.PostEncryptedAsync(
            $"{prefix}/information/details",
            session.CryptoKey,
            new JsonObject { ["ids"] = new JsonArray("990000003") },
            session.UserId,
            session.AccessToken,
            session.SessionId);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = protocol.DecryptResponseBody(response, session.CryptoKey);
        Assert.Empty(body["informations"]!.AsArray());
        Assert.Empty(body["information_bodies"]!.AsArray());
        Assert.Empty(body["un_started_information_ids"]!.AsArray());
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task InformationListRejectsAuthenticatedAccountsWithoutALoginSession(
        string prefix)
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var account = await EstablishAccountAsync(protocol, prefix);

        var response = await protocol.PostEncryptedAsync(
            $"{prefix}/information/list",
            account.CryptoKey,
            new JsonObject { ["read_ids"] = new JsonArray() },
            account.UserId,
            account.AccessToken);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(
            "unauthorized",
            RequiredString(response.Envelope["error"]!.AsObject(), "code"));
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
            RequiredString(login.Envelope["header"]!.AsObject(), "access_token"),
            RequiredString(loginBody["user_login"]!.AsObject(), "session_id"));
    }

    private static async Task<AccountCredentials> EstablishAccountAsync(
        ProtocolTestClient protocol,
        string prefix)
    {
        var uuid = $"information-{Guid.NewGuid():N}";
        var auth = await protocol.PostEncryptedAsync(
            $"{prefix}/user/auth",
            ProtocolCrypto.FixedKey,
            new JsonObject { ["uuid"] = uuid });
        Assert.Equal(HttpStatusCode.OK, auth.StatusCode);
        var body = protocol.DecryptResponseBody(auth, ProtocolCrypto.FixedKey);

        return new AccountCredentials(
            RequiredString(body, "user_id"),
            RequiredString(body, "crypto_key"),
            RequiredString(auth.Envelope["header"]!.AsObject(), "access_token"),
            uuid);
    }

    private static string RequiredString(JsonObject objectNode, string propertyName) =>
        objectNode[propertyName]?.GetValue<string>()
        ?? throw new InvalidOperationException($"Expected '{propertyName}' to be a string.");

    private static JsonObject RequiredObject(JsonNode? node) =>
        node as JsonObject
        ?? throw new InvalidOperationException("Expected an information object.");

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
