using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using LostFlag.Server.Protocol;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class QuestCaptureEndpointIntegrationTests(
    LostFlagFactory factory,
    QuestCaptureLooseSessionFactory looseSessionFactory,
    QuestCaptureArtifactFactory artifactFactory) :
    IClassFixture<LostFlagFactory>,
    IClassFixture<QuestCaptureLooseSessionFactory>,
    IClassFixture<QuestCaptureArtifactFactory>
{
    [Theory]
    [InlineData("/api", "/quest/battle_start")]
    [InlineData("/api", "/quest/battle_skip")]
    [InlineData("/api", "/quest/battle_finish")]
    [InlineData("/api0000", "/quest/battle_start")]
    [InlineData("/api0000", "/quest/battle_finish")]
    [InlineData("/api0000", "/quest/battle_skip")]
    public async Task AuthenticatedQuestRequestsAreCapturedWithoutSettlement(
        string prefix,
        string route)
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);
        var before = await ReadHomeAsync(protocol, prefix, session);

        var response = await protocol.PostEncryptedAsync(
            $"{prefix}{route}",
            session.CryptoKey,
            new JsonObject
            {
                ["stage_id"] = 110110101,
                ["deck_id"] = 1,
                ["skip_num"] = 1,
                ["battle_result_type"] = 1,
                ["deck"] = new JsonObject
                {
                    ["positions"] = new JsonArray
                    {
                        new JsonObject { ["pos"] = 1, ["unit_id"] = 101 }
                    }
                }
            },
            session.UserId,
            session.AccessToken,
            session.SessionId);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(
            "battle_capture_pending",
            response.Envelope["error"]!.AsObject()["code"]!.GetValue<string>());

        Assert.Empty(before["user_stages"]!.AsArray());

        var after = await ReadHomeAsync(protocol, prefix, session);
        ProtocolSnapshotComparison.AssertUnchanged(before, after);
    }

    [Fact]
    public async Task QuestCaptureRequiresAnAuthenticatedGameSession()
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var account = await EstablishAccountAsync(protocol, "/api");

        var response = await protocol.PostEncryptedAsync(
            "/api/quest/battle_start",
            account.CryptoKey,
            new JsonObject { ["stage_id"] = 110110101 },
            account.UserId,
            account.AccessToken);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(
            "unauthorized",
            response.Envelope["error"]!.AsObject()["code"]!.GetValue<string>());
    }

    [Fact]
    public async Task QuestCaptureRejectsForgedSessionWhenGlobalSessionCheckIsRelaxed()
    {
        using var client = looseSessionFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api");

        var response = await protocol.PostEncryptedAsync(
            "/api/quest/battle_start",
            session.CryptoKey,
            new JsonObject { ["stage_id"] = 110110101 },
            session.UserId,
            session.AccessToken,
            $"{session.SessionId}-forged");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(
            "unauthorized",
            response.Envelope["error"]!.AsObject()["code"]!.GetValue<string>());
    }

    [Fact]
    public async Task OptedInQuestCaptureWritesOnlyTheDecryptedArtifactWithoutSettlement()
    {
        artifactFactory.ClearCaptureDirectory();
        using var client = artifactFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api0000");
        var before = await ReadHomeAsync(protocol, "/api0000", session);
        const string plaintext = """
            {
              "stage_id": 110110101,
              "battle": {
                "participants": [
                  {
                    "unit_id": 101,
                    "status": { "hp": 999, "effects": ["guard", "regen"] }
                  }
                ]
              }
            }
            """;
        var crypto = new ProtocolCrypto(TestMessageCipher.Instance);
        var ciphertext = crypto.Encrypt(plaintext, session.CryptoKey);
        var envelope = new JsonObject
        {
            ["header"] = new JsonObject
            {
                ["app_version"] = "7.4.0",
                ["res_version"] = "7.4.0-local",
                ["user_id"] = session.UserId,
                ["access_token"] = session.AccessToken,
                ["device_type"] = "1",
                ["session_id"] = session.SessionId,
                ["crypto_key"] = session.CryptoKey,
                ["hash"] = crypto.ComputeHash(ciphertext)
            },
            ["body"] = ciphertext
        };

        using var httpResponse = await client.PostAsJsonAsync(
            "/api0000/quest/battle_finish",
            envelope);
        var responseEnvelope = JsonNode.Parse(
            await httpResponse.Content.ReadAsStringAsync())!.AsObject();

        Assert.Equal(HttpStatusCode.BadRequest, httpResponse.StatusCode);
        Assert.Equal(
            "battle_capture_pending",
            responseEnvelope["error"]!.AsObject()["code"]!.GetValue<string>());

        var after = await ReadHomeAsync(protocol, "/api0000", session);
        ProtocolSnapshotComparison.AssertUnchanged(before, after);

        var artifactPaths = Directory.GetFiles(
            artifactFactory.CaptureDirectory,
            "*.json",
            SearchOption.TopDirectoryOnly);
        var artifactPath = Assert.Single(artifactPaths);
        var artifactText = await File.ReadAllTextAsync(artifactPath);
        var artifact = JsonNode.Parse(artifactText)!.AsObject();

        Assert.Equal(
            new[]
            {
                "schema_version",
                "captured_at_utc",
                "path",
                "operation",
                "authorized_user_id",
                "plaintext_sha256",
                "decrypted_body"
            }.Order(),
            artifact.Select(property => property.Key).Order());
        Assert.Equal(1, artifact["schema_version"]!.GetValue<int>());
        Assert.Equal("/api0000/quest/battle_finish", artifact["path"]!.GetValue<string>());
        Assert.Equal("battle_finish", artifact["operation"]!.GetValue<string>());
        Assert.Equal(long.Parse(session.UserId), artifact["authorized_user_id"]!.GetValue<long>());
        Assert.Equal(
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(plaintext))).ToLowerInvariant(),
            artifact["plaintext_sha256"]!.GetValue<string>());
        Assert.Equal(plaintext, artifact["decrypted_body"]!.GetValue<string>());
        Assert.Equal(
            "regen",
            JsonNode.Parse(artifact["decrypted_body"]!.GetValue<string>())!["battle"]!
                .AsObject()["participants"]!.AsArray()[0]!["status"]!.AsObject()["effects"]!
                .AsArray()[1]!.GetValue<string>());

        Assert.Null(artifact["header"]);
        Assert.Null(artifact["envelope"]);
        Assert.DoesNotContain("access_token", artifactText);
        Assert.DoesNotContain("session_id", artifactText);
        Assert.DoesNotContain("crypto_key", artifactText);
        Assert.DoesNotContain(session.AccessToken, artifactText);
        Assert.DoesNotContain(session.SessionId, artifactText);
        Assert.DoesNotContain(session.CryptoKey, artifactText);
        Assert.Empty(Directory.GetFiles(
            artifactFactory.CaptureDirectory,
            "*.tmp",
            SearchOption.TopDirectoryOnly));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OptedInQuestCaptureWritesNothingBeforeStrictSessionAuthorization(
        bool forgeSession)
    {
        artifactFactory.ClearCaptureDirectory();
        using var client = artifactFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api");

        var response = await protocol.PostEncryptedAsync(
            "/api/quest/battle_start",
            session.CryptoKey,
            new JsonObject { ["stage_id"] = 110110101 },
            session.UserId,
            session.AccessToken,
            forgeSession ? $"{session.SessionId}-forged" : string.Empty);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(
            "unauthorized",
            response.Envelope["error"]!.AsObject()["code"]!.GetValue<string>());
        Assert.Empty(Directory.GetFiles(
            artifactFactory.CaptureDirectory,
            "*",
            SearchOption.TopDirectoryOnly));
    }

    private static async Task<JsonObject> ReadHomeAsync(
        ProtocolTestClient protocol,
        string prefix,
        SessionCredentials session)
    {
        var home = await protocol.PostEncryptedAsync(
            $"{prefix}/user/home",
            session.CryptoKey,
            new JsonObject(),
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.OK, home.StatusCode);
        return protocol.DecryptResponseBody(home, session.CryptoKey);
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
        var uuid = $"quest-capture-{Guid.NewGuid():N}";
        var auth = await protocol.PostEncryptedAsync(
            $"{prefix}/user/auth",
            ProtocolCrypto.FixedKey,
            new JsonObject { ["uuid"] = uuid });
        Assert.Equal(HttpStatusCode.OK, auth.StatusCode);
        var body = protocol.DecryptResponseBody(auth, ProtocolCrypto.FixedKey);

        return new AccountCredentials(
            body["user_id"]!.GetValue<string>(),
            body["crypto_key"]!.GetValue<string>(),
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

public sealed class QuestCaptureLooseSessionFactory : WebApplicationFactory<Program>
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        TestMessageCipher.Register(builder);
        builder.UseSetting("LostFlag:RequireSessionId", "false");

    }
}

public sealed class QuestCaptureArtifactFactory : WebApplicationFactory<Program>
{
    public string CaptureDirectory { get; } = Path.Combine(
        Path.GetTempPath(),
        "lost-flag-quest-capture-tests",
        Guid.NewGuid().ToString("N"));

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        TestMessageCipher.Register(builder);
        builder.UseSetting("Runtime:Tier", "Diagnostic");
        builder.UseSetting("LostFlag:RequireSessionId", "true");

        builder.UseSetting("Quest:EnableDecryptedRequestCapture", "true");
        builder.UseSetting("Quest:DecryptedRequestCaptureDirectory", CaptureDirectory);
    }

    public void ClearCaptureDirectory()
    {
        if (Directory.Exists(CaptureDirectory))
        {
            Directory.Delete(CaptureDirectory, recursive: true);
        }

        Directory.CreateDirectory(CaptureDirectory);
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (disposing && Directory.Exists(CaptureDirectory))
        {
            Directory.Delete(CaptureDirectory, recursive: true);
        }
    }
}
