using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class UnitCaptureEndpointIntegrationTests(
    LostFlagFactory factory,
    UnitCaptureArtifactFactory artifactFactory) :
    IClassFixture<LostFlagFactory>,
    IClassFixture<UnitCaptureArtifactFactory>
{
    [Fact]
    public async Task FormalRuntimeLeavesUnitCaptureDisabled()
    {
        using var formalFactory = factory.WithWebHostBuilder(
            builder =>
            {
                builder.UseEnvironment("Development");
                builder.UseSetting("Runtime:Tier", "Formal");
            });
        using var client = formalFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api");

        var response = await protocol.PostEncryptedAsync(
            "/api/unit/skill_level_up",
            session.CryptoKey,
            BuildRequestBody(),
            session.UserId,
            session.AccessToken,
            session.SessionId);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(
            "unit_capture_disabled",
            response.Envelope["error"]!.AsObject()["code"]!.GetValue<string>());
    }

    [Fact]
    public async Task OptedInUnitCaptureRejectsPlaintextWithoutWritingAnArtifact()
    {
        artifactFactory.ClearCaptureDirectory();
        using var client = artifactFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api");
        var payload = new JsonObject
        {
            ["header"] = new JsonObject
            {
                ["app_version"] = "7.4.0",
                ["res_version"] = "7.4.0-local",
                ["user_id"] = session.UserId,
                ["access_token"] = session.AccessToken,
                ["device_type"] = "1",
                ["session_id"] = session.SessionId,
                ["crypto_key"] = session.CryptoKey
            },
            ["body"] = BuildRequestBody()
        };

        using var httpResponse = await client.PostAsJsonAsync(
            "/api/unit/skill_level_up",
            payload);
        var responseEnvelope = JsonNode.Parse(
            await httpResponse.Content.ReadAsStringAsync())!.AsObject();

        Assert.Equal(HttpStatusCode.BadRequest, httpResponse.StatusCode);
        Assert.Equal(
            "unit_capture_requires_encryption",
            responseEnvelope["error"]!.AsObject()["code"]!.GetValue<string>());
        Assert.Empty(Directory.GetFiles(
            artifactFactory.CaptureDirectory,
            "*",
            SearchOption.TopDirectoryOnly));
    }

    [Fact]
    public async Task OptedInUnitCaptureWritesOnlyTheDecryptedArtifactWithoutMutation()
    {
        artifactFactory.ClearCaptureDirectory();
        using var client = artifactFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api0000");
        var before = await ReadHomeAsync(protocol, "/api0000", session);
        const string plaintext = """
            {
              "unit_id": 201,
              "unit_skills": [
                {
                  "learning_type": 0,
                  "skill_slot": 1,
                  "use_skill_pt": 240,
                  "before_level": 1,
                  "after_level": 2
                }
              ]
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
            "/api0000/unit/skill_level_up",
            envelope);
        var responseEnvelope = JsonNode.Parse(
            await httpResponse.Content.ReadAsStringAsync())!.AsObject();

        Assert.Equal(HttpStatusCode.BadRequest, httpResponse.StatusCode);
        Assert.Equal(
            "unit_capture_pending",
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
        Assert.Equal(
            "/api0000/unit/skill_level_up",
            artifact["path"]!.GetValue<string>());
        Assert.Equal("skill_level_up", artifact["operation"]!.GetValue<string>());
        Assert.Equal(long.Parse(session.UserId), artifact["authorized_user_id"]!.GetValue<long>());
        Assert.Equal(
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(plaintext))).ToLowerInvariant(),
            artifact["plaintext_sha256"]!.GetValue<string>());
        Assert.Equal(plaintext, artifact["decrypted_body"]!.GetValue<string>());
        Assert.Equal(
            240,
            JsonNode.Parse(artifact["decrypted_body"]!.GetValue<string>())!["unit_skills"]!
                .AsArray()[0]!["use_skill_pt"]!.GetValue<int>());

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
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task OptedInExpItemCaptureWritesOnlyTheDecryptedArtifactWithoutMutation(
        string prefix)
    {
        artifactFactory.ClearCaptureDirectory();
        using var client = artifactFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);
        var before = await ReadHomeAsync(protocol, prefix, session);
        const string plaintext = """
            {
              "unit_id": 201,
              "items": [
                {
                  "item_id": 3000001,
                  "item_num": 1
                }
              ]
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
            $"{prefix}/unit/use_exp_items",
            envelope);
        var responseEnvelope = JsonNode.Parse(
            await httpResponse.Content.ReadAsStringAsync())!.AsObject();

        Assert.Equal(HttpStatusCode.BadRequest, httpResponse.StatusCode);
        Assert.Equal(
            "unit_capture_pending",
            responseEnvelope["error"]!.AsObject()["code"]!.GetValue<string>());

        var after = await ReadHomeAsync(protocol, prefix, session);
        ProtocolSnapshotComparison.AssertUnchanged(before, after);

        var artifactPath = Assert.Single(Directory.GetFiles(
            artifactFactory.CaptureDirectory,
            "*.json",
            SearchOption.TopDirectoryOnly));
        var artifactText = await File.ReadAllTextAsync(artifactPath);
        var artifact = JsonNode.Parse(artifactText)!.AsObject();
        Assert.Equal(
            $"{prefix}/unit/use_exp_items",
            artifact["path"]!.GetValue<string>());
        Assert.Equal("use_exp_items", artifact["operation"]!.GetValue<string>());
        Assert.Equal(plaintext, artifact["decrypted_body"]!.GetValue<string>());
        Assert.DoesNotContain("access_token", artifactText);
        Assert.DoesNotContain("session_id", artifactText);
        Assert.DoesNotContain("crypto_key", artifactText);
        Assert.Empty(Directory.GetFiles(
            artifactFactory.CaptureDirectory,
            "*.tmp",
            SearchOption.TopDirectoryOnly));
    }

    [Fact]
    public async Task RankTwoExpCaptureProjectsTheClientCapButDoesNotMutateState()
    {
        artifactFactory.ClearCaptureDirectory();
        using var rankTwoFactory = artifactFactory.WithWebHostBuilder(
            builder =>
            {
                builder.UseEnvironment("Development");
                builder.UseSetting("Runtime:Tier", "ReleaseCandidate");
                builder.UseSetting("LostFlag:CompatibilityPlayerRank", "2");
                builder.UseSetting("Unit:EnableDecryptedRequestCapture", "true");
                builder.UseSetting("Unit:EnableSkillLevelUp", "false");
            });
        using var client = rankTwoFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api0000");
        var playerStore = rankTwoFactory.Services.GetRequiredService<IPlayerStore>();
        var assetsReader = rankTwoFactory.Services.GetRequiredService<IPlayerAssetReader>();
        var beforePlayer = await playerStore.GetByUserIdAsync(
            long.Parse(session.UserId),
            CancellationToken.None);
        var beforeAssets = await assetsReader.GetAssetsAsync(
            long.Parse(session.UserId),
            CancellationToken.None);
        Assert.NotNull(beforePlayer);

        const string plaintext = """
            {
              "unit_id": 201,
              "items": [
                {
                  "item_id": 3000001,
                  "item_num": 1
                }
              ]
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
            "/api0000/unit/use_exp_items",
            envelope);
        var responseEnvelope = JsonNode.Parse(
            await httpResponse.Content.ReadAsStringAsync())!.AsObject();

        Assert.Equal(HttpStatusCode.BadRequest, httpResponse.StatusCode);
        Assert.Equal(
            "unit_capture_pending",
            responseEnvelope["error"]!.AsObject()["code"]!.GetValue<string>());

        var home = await ReadHomeAsync(protocol, "/api0000", session);
        Assert.Equal("2", home["user_status"]!["rank"]!.GetValue<string>());

        var afterPlayer = await playerStore.GetByUserIdAsync(
            long.Parse(session.UserId),
            CancellationToken.None);
        var afterAssets = await assetsReader.GetAssetsAsync(
            long.Parse(session.UserId),
            CancellationToken.None);
        Assert.NotNull(afterPlayer);
        Assert.Equal(beforePlayer!.Units, afterPlayer!.Units);
        Assert.Equal(beforePlayer.IntroductionCheckpoint, afterPlayer.IntroductionCheckpoint);
        Assert.Equal(beforePlayer.FavoriteUnitId, afterPlayer.FavoriteUnitId);
        Assert.Equal(beforeAssets, afterAssets);
        Assert.Single(Directory.GetFiles(
            artifactFactory.CaptureDirectory,
            "*.json",
            SearchOption.TopDirectoryOnly));
    }

    [Fact]
    public async Task UnitCaptureRequiresAnAuthenticatedGameSessionBeforeWritingAnArtifact()
    {
        artifactFactory.ClearCaptureDirectory();
        using var client = artifactFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var account = await EstablishAccountAsync(protocol, "/api");

        var response = await protocol.PostEncryptedAsync(
            "/api/unit/skill_level_up",
            account.CryptoKey,
            BuildRequestBody(),
            account.UserId,
            account.AccessToken);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(
            "unauthorized",
            response.Envelope["error"]!.AsObject()["code"]!.GetValue<string>());
        Assert.Empty(Directory.GetFiles(
            artifactFactory.CaptureDirectory,
            "*",
            SearchOption.TopDirectoryOnly));
    }

    private static JsonObject BuildRequestBody() =>
        new()
        {
            ["unit_id"] = 201,
            ["unit_skills"] = new JsonArray
            {
                new JsonObject
                {
                    ["learning_type"] = 0,
                    ["skill_slot"] = 1,
                    ["use_skill_pt"] = 240,
                    ["before_level"] = 1,
                    ["after_level"] = 2
                }
            }
        };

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
        var uuid = $"unit-capture-{Guid.NewGuid():N}";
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

public sealed class UnitCaptureArtifactFactory : WebApplicationFactory<Program>
{
    public string CaptureDirectory { get; } = Path.Combine(
        Path.GetTempPath(),
        "lost-flag-unit-capture-tests",
        Guid.NewGuid().ToString("N"));

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        TestMessageCipher.Register(builder);
        builder.UseSetting("Runtime:Tier", "Diagnostic");
        builder.UseSetting("LostFlag:RequireSessionId", "true");

        builder.UseSetting("Unit:EnableDecryptedRequestCapture", "true");
        builder.UseSetting("Unit:DecryptedRequestCaptureDirectory", CaptureDirectory);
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
