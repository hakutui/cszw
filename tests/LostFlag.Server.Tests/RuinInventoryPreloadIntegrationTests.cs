using System.Net;
using System.Text.Json.Nodes;
using LostFlag.Server.Protocol;
using Xunit;

namespace LostFlag.Server.Tests;

/// <summary>
/// The client reads user_synonyms, user_treasures and user_artifact_modules out of the flat
/// CommonResponseDataBase container, where an absent field means "leave what you have" rather than
/// "you have none". Preload and home are the two responses that seed a fresh client, so they must
/// carry all three even when the player owns nothing.
/// </summary>
/// <remarks>
/// These run on the in-memory storage provider, where PostgresRuinInventoryStore is never
/// registered and the projection falls back to <c>PlayerRuinInventoryState.Empty</c>. That is the
/// path most likely to throw on a null service, so exercising it here is deliberate.
/// </remarks>
public sealed class RuinInventoryPreloadIntegrationTests(LostFlagFactory factory) :
    IClassFixture<LostFlagFactory>
{
    private static readonly string[] InventoryFields =
        ["user_synonyms", "user_treasures", "user_artifact_modules"];

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task PreloadCarriesEveryRuinInventoryFieldForANewPlayer(string prefix)
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);

        var body = await PostAsync(protocol, session, $"{prefix}/user/preload");

        AssertEmptyInventories(body);
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task HomeCarriesEveryRuinInventoryFieldForANewPlayer(string prefix)
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);

        var body = await PostAsync(protocol, session, $"{prefix}/user/home");

        AssertEmptyInventories(body);
    }

    /// <summary>
    /// A field that is present but null reads the same as an absent one on the client, so assert
    /// the array itself rather than only the key.
    /// </summary>
    private static void AssertEmptyInventories(JsonObject body)
    {
        foreach (var field in InventoryFields)
        {
            Assert.True(body.ContainsKey(field), $"Response is missing '{field}'.");
            Assert.NotNull(body[field]);
            Assert.Empty(body[field]!.AsArray());
        }
    }

    private static async Task<JsonObject> PostAsync(
        ProtocolTestClient protocol,
        SessionCredentials session,
        string path)
    {
        var response = await protocol.PostEncryptedAsync(
            path,
            session.CryptoKey,
            new JsonObject(),
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return protocol.DecryptResponseBody(response, session.CryptoKey);
    }

    private static async Task<SessionCredentials> EstablishSessionAsync(
        ProtocolTestClient protocol,
        string prefix)
    {
        var uuid = $"ruin-inventory-preload-{Guid.NewGuid():N}";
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
