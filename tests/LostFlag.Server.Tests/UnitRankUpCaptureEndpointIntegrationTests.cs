using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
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

public sealed class UnitRankUpCaptureEndpointIntegrationTests(
    LostFlagFactory defaultFactory,
    UnitRankUpCaptureArtifactFactory captureFactory) :
    IClassFixture<LostFlagFactory>,
    IClassFixture<UnitRankUpCaptureArtifactFactory>
{
    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task ReleaseCandidateEncryptedRankUpCapturesOneCredentialFreeArtifactWithoutMutation(
        string prefix)
    {
        captureFactory.ClearCaptureDirectory();
        using var client = captureFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);
        var before = await CaptureStateAsync(captureFactory, protocol, prefix, session);
        var body = BuildRankUpRequest();

        var response = await protocol.PostEncryptedAsync(
            $"{prefix}/unit/rank_up",
            session.CryptoKey,
            body,
            session.UserId,
            session.AccessToken,
            session.SessionId);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(
            "unit_capture_pending",
            response.Envelope["error"]!.AsObject()["code"]!.GetValue<string>());

        var after = await CaptureStateAsync(captureFactory, protocol, prefix, session);
        Assert.Equal(before, after);

        var artifactPath = Assert.Single(Directory.GetFiles(
            captureFactory.CaptureDirectory,
            "*.json",
            SearchOption.TopDirectoryOnly));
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
        Assert.Equal($"{prefix}/unit/rank_up", artifact["path"]!.GetValue<string>());
        Assert.Equal("rank_up", artifact["operation"]!.GetValue<string>());
        Assert.Equal(long.Parse(session.UserId), artifact["authorized_user_id"]!.GetValue<long>());
        Assert.Equal(
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(body.ToJsonString())))
                .ToLowerInvariant(),
            artifact["plaintext_sha256"]!.GetValue<string>());
        Assert.Equal(body.ToJsonString(), artifact["decrypted_body"]!.GetValue<string>());

        var lowerArtifactText = artifactText.ToLowerInvariant();
        Assert.DoesNotContain("header", lowerArtifactText);
        Assert.DoesNotContain("token", lowerArtifactText);
        Assert.DoesNotContain("session", lowerArtifactText);
        Assert.DoesNotContain("key", lowerArtifactText);
        Assert.DoesNotContain(session.AccessToken, artifactText);
        Assert.DoesNotContain(session.SessionId, artifactText);
        Assert.DoesNotContain(session.CryptoKey, artifactText);
        Assert.Empty(Directory.GetFiles(
            captureFactory.CaptureDirectory,
            "*.tmp",
            SearchOption.TopDirectoryOnly));
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task ReleaseCandidateEncryptedPromotionCapturesWithoutMutation(string prefix)
    {
        captureFactory.ClearCaptureDirectory();
        using var promotionFactory = captureFactory.WithWebHostBuilder(
            builder =>
            {
                builder.UseSetting("Unit:EnableRankUpCapture", "false");
                builder.UseSetting("Unit:EnablePromotionCapture", "true");
            });
        using var client = promotionFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);
        var before = await CaptureStateAsync(promotionFactory, protocol, prefix, session);
        var body = BuildPromotionRequest();

        var response = await protocol.PostEncryptedAsync(
            $"{prefix}/unit/promotion",
            session.CryptoKey,
            body,
            session.UserId,
            session.AccessToken,
            session.SessionId);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(
            "unit_capture_pending",
            response.Envelope["error"]!.AsObject()["code"]!.GetValue<string>());

        var after = await CaptureStateAsync(promotionFactory, protocol, prefix, session);
        Assert.Equal(before, after);

        var artifactPath = Assert.Single(Directory.GetFiles(
            captureFactory.CaptureDirectory,
            "*.json",
            SearchOption.TopDirectoryOnly));
        var artifactText = await File.ReadAllTextAsync(artifactPath);
        var artifact = JsonNode.Parse(artifactText)!.AsObject();
        Assert.Equal($"{prefix}/unit/promotion", artifact["path"]!.GetValue<string>());
        Assert.Equal("promotion", artifact["operation"]!.GetValue<string>());
        Assert.Equal(body.ToJsonString(), artifact["decrypted_body"]!.GetValue<string>());
        Assert.DoesNotContain(session.AccessToken, artifactText);
        Assert.DoesNotContain(session.SessionId, artifactText);
        Assert.DoesNotContain(session.CryptoKey, artifactText);
    }

    [Fact]
    public async Task ReleaseCandidateRankUpCaptureRejectsPlaintextWithoutWritingAnArtifact()
    {
        captureFactory.ClearCaptureDirectory();
        using var client = captureFactory.CreateClient();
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
            ["body"] = BuildRankUpRequest()
        };

        using var httpResponse = await client.PostAsJsonAsync("/api/unit/rank_up", payload);
        var envelope = JsonNode.Parse(await httpResponse.Content.ReadAsStringAsync())!.AsObject();

        Assert.Equal(HttpStatusCode.BadRequest, httpResponse.StatusCode);
        Assert.Equal(
            "unit_capture_requires_encryption",
            envelope["error"]!.AsObject()["code"]!.GetValue<string>());
        AssertNoArtifacts(captureFactory);
    }

    [Fact]
    public async Task ReleaseCandidateRankUpCaptureRequiresAGameSessionBeforeWritingAnArtifact()
    {
        captureFactory.ClearCaptureDirectory();
        using var client = captureFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var account = await EstablishAccountAsync(protocol, "/api0000");

        var response = await protocol.PostEncryptedAsync(
            "/api0000/unit/rank_up",
            account.CryptoKey,
            BuildRankUpRequest(),
            account.UserId,
            account.AccessToken);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(
            "unauthorized",
            response.Envelope["error"]!.AsObject()["code"]!.GetValue<string>());
        AssertNoArtifacts(captureFactory);
    }

    [Fact]
    public async Task DefaultRankUpRouteRemainsCaptureDisabled()
    {
        using var client = defaultFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api");

        var response = await protocol.PostEncryptedAsync(
            "/api/unit/rank_up",
            session.CryptoKey,
            BuildRankUpRequest(),
            session.UserId,
            session.AccessToken,
            session.SessionId);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(
            "unit_capture_disabled",
            response.Envelope["error"]!.AsObject()["code"]!.GetValue<string>());
    }

    [Fact]
    public async Task DefaultPromotionRouteRemainsCaptureDisabled()
    {
        using var client = defaultFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api");

        var response = await protocol.PostEncryptedAsync(
            "/api/unit/promotion",
            session.CryptoKey,
            BuildPromotionRequest(),
            session.UserId,
            session.AccessToken,
            session.SessionId);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(
            "unit_capture_disabled",
            response.Envelope["error"]!.AsObject()["code"]!.GetValue<string>());
    }

    [Fact]
    public async Task ExplicitRankUpUiProjectionAddsOnlyTheTwoDiagnosticGameSettings()
    {
        using var projectionFactory = captureFactory.WithWebHostBuilder(
            builder =>
                builder.UseSetting("Unit:EnableRankUpCaptureUiProjection", "true"));
        using var client = projectionFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api0000");

        var preload = await protocol.PostEncryptedAsync(
            "/api0000/user/preload",
            session.CryptoKey,
            new JsonObject(),
            session.UserId,
            session.AccessToken,
            session.SessionId);

        Assert.Equal(HttpStatusCode.OK, preload.StatusCode);
        var settings = protocol
            .DecryptResponseBody(preload, session.CryptoKey)["game_settings"]!
            .AsArray();
        var rankSettings = settings
            .Where(setting =>
                setting!["key_category"]!.GetValue<string>() is
                    "unit_segment_item_id" or "unit_rankup_item_num")
            .ToArray();
        Assert.Equal(2, rankSettings.Length);
        Assert.Equal(
            """
            {"id":"1","key_category":"unit_segment_item_id","key_id":"0","value":"2000001"}
            """,
            rankSettings[0]!.ToJsonString());
        Assert.Equal(
            """
            {"id":"2","key_category":"unit_rankup_item_num","key_id":"1","value":"50"}
            """,
            rankSettings[1]!.ToJsonString());
    }

    [Fact]
    public async Task PromotionCaptureProjectsOnlyTheLocalE01UnlockSetting()
    {
        using var promotionFactory = captureFactory.WithWebHostBuilder(
            builder =>
            {
                builder.UseSetting("Unit:EnableRankUpCapture", "false");
                builder.UseSetting("Unit:EnablePromotionCapture", "true");
            });
        using var client = promotionFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api0000");

        var preload = await protocol.PostEncryptedAsync(
            "/api0000/user/preload",
            session.CryptoKey,
            new JsonObject(),
            session.UserId,
            session.AccessToken,
            session.SessionId);

        Assert.Equal(HttpStatusCode.OK, preload.StatusCode);
        var settings = protocol
            .DecryptResponseBody(preload, session.CryptoKey)["game_settings"]!
            .AsArray();
        var setting = Assert.Single(
            settings,
            setting => setting!["key_category"]!.GetValue<string>() ==
                       "promotion_unlock_episode_id");
        Assert.Equal(
            """
            {"id":"1","key_category":"promotion_unlock_episode_id","key_id":"0","value":"10010001"}
            """,
            setting!.ToJsonString());
    }

    private static async Task<RankUpStateSnapshot> CaptureStateAsync(
        WebApplicationFactory<Program> factory,
        ProtocolTestClient protocol,
        string prefix,
        SessionCredentials session)
    {
        var userId = long.Parse(session.UserId);
        var playerStore = factory.Services.GetRequiredService<IPlayerStore>();
        var assetReader = factory.Services.GetRequiredService<IPlayerAssetReader>();
        var skillReader = factory.Services.GetRequiredService<IPlayerUnitSkillReader>();
        var player = await playerStore.GetByUserIdAsync(userId, CancellationToken.None);
        Assert.NotNull(player);

        var home = await ReadHomeAsync(protocol, prefix, session);
        var assets = await assetReader.GetAssetsAsync(userId, CancellationToken.None);
        var skills = await skillReader.GetUnitSkillsAsync(userId, CancellationToken.None);

        return new RankUpStateSnapshot(
            JsonSerializer.Serialize(player),
            home.ToJsonString(),
            JsonSerializer.Serialize(assets),
            JsonSerializer.Serialize(skills));
    }

    private static void AssertNoArtifacts(UnitRankUpCaptureArtifactFactory factory) =>
        Assert.Empty(Directory.GetFiles(
            factory.CaptureDirectory,
            "*",
            SearchOption.TopDirectoryOnly));

    private static JsonObject BuildRankUpRequest() =>
        new()
        {
            ["unit_id"] = 201,
            ["rank"] = 2
        };

    private static JsonObject BuildPromotionRequest() =>
        new()
        {
            ["unit_id"] = 201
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
        var uuid = $"rank-up-capture-{Guid.NewGuid():N}";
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

    private sealed record RankUpStateSnapshot(
        string Player,
        string Home,
        string Assets,
        string Skills);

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

public sealed class UnitRankUpCaptureArtifactFactory : WebApplicationFactory<Program>
{
    public string CaptureDirectory { get; } = Path.Combine(
        Path.GetTempPath(),
        "lost-flag-rank-up-capture-tests",
        Guid.NewGuid().ToString("N"));

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        TestMessageCipher.Register(builder);
        builder.UseSetting("Runtime:Tier", "ReleaseCandidate");
        builder.UseSetting("LostFlag:RequireSessionId", "true");

        builder.UseSetting("Unit:EnableDecryptedRequestCapture", "false");
        builder.UseSetting("Unit:EnableSkillLevelUp", "false");
        builder.UseSetting("Unit:EnableExpItemUse", "false");
        builder.UseSetting("Unit:EnableRankUpCapture", "true");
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
