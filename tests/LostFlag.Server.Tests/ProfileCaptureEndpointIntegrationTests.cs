using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class ProfileCaptureEndpointIntegrationTests(
    LostFlagFactory defaultFactory,
    ProfileCaptureArtifactFactory captureFactory,
    ProfileLooseSessionCaptureFactory looseSessionFactory,
    ProfileCaptureContinuationFactory continuationFactory) :
    IClassFixture<LostFlagFactory>,
    IClassFixture<ProfileCaptureArtifactFactory>,
    IClassFixture<ProfileLooseSessionCaptureFactory>,
    IClassFixture<ProfileCaptureContinuationFactory>
{
    [Theory]
    [InlineData("/api", "/user/comment")]
    [InlineData("/api", "/user/profile_setting")]
    [InlineData("/api0000", "/user/comment")]
    [InlineData("/api0000", "/user/profile_setting")]
    public async Task DefaultProfileCaptureGateReturnsDisabled(
        string prefix,
        string route)
    {
        using var client = defaultFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);

        var response = await protocol.PostEncryptedAsync(
            $"{prefix}{route}",
            session.CryptoKey,
            new JsonObject { ["comment"] = "must-not-capture" },
            session.UserId,
            session.AccessToken,
            session.SessionId);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(
            "profile_capture_disabled",
            response.Envelope["error"]!.AsObject()["code"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("/api", "/user/comment", "comment")]
    [InlineData("/api", "/user/profile_setting", "profile_setting")]
    [InlineData("/api0000", "/user/comment", "comment")]
    [InlineData("/api0000", "/user/profile_setting", "profile_setting")]
    public async Task EncryptedRequestsOnBothPrefixesWritePendingArtifactsWithoutMutation(
        string prefix,
        string route,
        string operation)
    {
        captureFactory.ClearCaptureDirectory();
        using var client = captureFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);
        var store = captureFactory.Services.GetRequiredService<IPlayerStore>();
        var userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);
        var before = JsonSerializer.SerializeToNode(
            await store.GetByUserIdAsync(userId, CancellationToken.None));
        var body = new JsonObject
        {
            ["user_id"] = userId,
            ["uuid"] = session.DeviceUuid,
            ["device_uuid"] = "device-uuid-sentinel",
            ["user_session_id"] = "user-session-sentinel",
            ["token_id"] = "token-id-sentinel",
            ["authorization"] = "authorization-sentinel",
            ["client_secret"] = "secret-sentinel",
            ["comment"] = "profile-sentinel-value",
            ["profile"] = new JsonObject
            {
                ["display_name"] = "another-sentinel",
                ["uuid"] = "uuid-sentinel",
                ["token"] = "token-sentinel",
                ["session_id"] = "session-sentinel",
                ["crypto_key"] = "crypto-sentinel",
                ["password"] = "password-sentinel",
                ["key"] = "key-sentinel"
            },
            ["nested"] = new JsonArray
            {
                new JsonObject { ["bio"] = "bio-sentinel" },
                new JsonObject { ["enabled"] = true }
            }
        };

        var response = await protocol.PostEncryptedAsync(
            $"{prefix}{route}",
            session.CryptoKey,
            body,
            session.UserId,
            session.AccessToken,
            session.SessionId);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(
            "profile_capture_pending",
            response.Envelope["error"]!.AsObject()["code"]!.GetValue<string>());

        var after = JsonSerializer.SerializeToNode(
            await store.GetByUserIdAsync(userId, CancellationToken.None));
        Assert.True(JsonNode.DeepEquals(before, after));

        var artifactPath = Assert.Single(
            Directory.GetFiles(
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
                "request_hmac_sha256",
                "canonical_shape_sha256",
                "keys",
                "shape"
            }.Order(),
            artifact.Select(property => property.Key).Order());
        Assert.Equal(1, artifact["schema_version"]!.GetValue<int>());
        Assert.Equal($"{prefix}{route}", artifact["path"]!.GetValue<string>());
        Assert.Equal(operation, artifact["operation"]!.GetValue<string>());
        Assert.Equal(userId, artifact["authorized_user_id"]!.GetValue<long>());
        var requestHmac = artifact["request_hmac_sha256"]!.GetValue<string>();
        Assert.Matches("^[0-9a-f]{64}$", requestHmac);
        Assert.NotEqual(JsonSemanticFingerprint.Compute(body), requestHmac);
        Assert.Equal(
            JsonSemanticFingerprint.Compute(artifact["shape"]!),
            artifact["canonical_shape_sha256"]!.GetValue<string>());

        var keys = artifact["keys"]!.AsArray().Select(node => node!.GetValue<string>()).ToArray();
        Assert.Equal(keys.Order(StringComparer.Ordinal), keys);
        Assert.Contains("comment", keys);
        Assert.Contains("profile", keys);
        Assert.Contains("<redacted>", keys);
        Assert.DoesNotContain("uuid", keys, StringComparer.OrdinalIgnoreCase);

        var lowerArtifact = artifactText.ToLowerInvariant();
        Assert.DoesNotContain("profile-sentinel-value", lowerArtifact);
        Assert.DoesNotContain("another-sentinel", lowerArtifact);
        Assert.DoesNotContain("uuid-sentinel", lowerArtifact);
        Assert.DoesNotContain(session.DeviceUuid.ToLowerInvariant(), lowerArtifact);
        Assert.DoesNotContain("token-sentinel", lowerArtifact);
        Assert.DoesNotContain("session-sentinel", lowerArtifact);
        Assert.DoesNotContain("crypto-sentinel", lowerArtifact);
        Assert.DoesNotContain("password-sentinel", lowerArtifact);
        Assert.DoesNotContain("key-sentinel", lowerArtifact);
        Assert.DoesNotContain("device_uuid", lowerArtifact);
        Assert.DoesNotContain("user_session_id", lowerArtifact);
        Assert.DoesNotContain("token_id", lowerArtifact);
        Assert.DoesNotContain("authorization", lowerArtifact);
        Assert.DoesNotContain("client_secret", lowerArtifact);
        Assert.DoesNotContain("decrypted_body", lowerArtifact);
        Assert.DoesNotContain("sanitized_body", lowerArtifact);
        Assert.DoesNotContain("uuid", lowerArtifact);
        Assert.DoesNotContain("token", lowerArtifact);
        Assert.DoesNotContain("session", lowerArtifact);
        Assert.DoesNotContain("crypto_key", lowerArtifact);
        Assert.Empty(
            Directory.GetFiles(
                captureFactory.CaptureDirectory,
                "*.tmp",
                SearchOption.TopDirectoryOnly));
    }

    [Fact]
    public async Task PlaintextIsRejectedWithoutWritingAnArtifact()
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
            ["body"] = new JsonObject { ["comment"] = "plaintext-sentinel" }
        };

        using var httpResponse = await client.PostAsJsonAsync(
            "/api/user/comment",
            payload);
        var responseEnvelope = JsonNode.Parse(
            await httpResponse.Content.ReadAsStringAsync())!.AsObject();

        Assert.Equal(HttpStatusCode.BadRequest, httpResponse.StatusCode);
        Assert.Equal(
            "profile_capture_requires_encryption",
            responseEnvelope["error"]!.AsObject()["code"]!.GetValue<string>());
        Assert.Empty(
            Directory.GetFiles(
                captureFactory.CaptureDirectory,
                "*",
                SearchOption.TopDirectoryOnly));
    }

    [Fact]
    public async Task StrictSessionRevalidationRejectsForgedAndStaleSessionsWithoutArtifacts()
    {
        looseSessionFactory.ClearCaptureDirectory();
        using var client = looseSessionFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api");
        var body = new JsonObject { ["comment"] = "must-not-capture" };

        var missing = await protocol.PostEncryptedAsync(
            "/api/user/comment",
            session.CryptoKey,
            body,
            session.UserId,
            session.AccessToken);
        Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);
        Assert.Equal(
            "unauthorized",
            missing.Envelope["error"]!.AsObject()["code"]!.GetValue<string>());

        var forged = await protocol.PostEncryptedAsync(
            "/api/user/comment",
            session.CryptoKey,
            body,
            session.UserId,
            session.AccessToken,
            $"{session.SessionId}-forged");
        Assert.Equal(HttpStatusCode.BadRequest, forged.StatusCode);
        Assert.Equal(
            "unauthorized",
            forged.Envelope["error"]!.AsObject()["code"]!.GetValue<string>());

        var rotated = await protocol.PostEncryptedAsync(
            "/api/user/login",
            session.CryptoKey,
            new JsonObject { ["uuid"] = session.DeviceUuid },
            session.UserId,
            session.AccessToken);
        Assert.Equal(HttpStatusCode.OK, rotated.StatusCode);
        var rotatedAccessToken = rotated.Envelope["header"]!
            .AsObject()["access_token"]!
            .GetValue<string>();

        var stale = await protocol.PostEncryptedAsync(
            "/api/user/comment",
            session.CryptoKey,
            body,
            session.UserId,
            rotatedAccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.BadRequest, stale.StatusCode);
        Assert.Equal(
            "unauthorized",
            stale.Envelope["error"]!.AsObject()["code"]!.GetValue<string>());
        Assert.Empty(
            Directory.GetFiles(
                looseSessionFactory.CaptureDirectory,
                "*",
                SearchOption.TopDirectoryOnly));
    }

    [Fact]
    public async Task DisabledCaptureRevalidatesSessionBeforeReturningGateStatus()
    {
        using var factory = new ProfileLooseSessionFactory();
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api0000");

        var response = await protocol.PostEncryptedAsync(
            "/api0000/user/profile_setting",
            session.CryptoKey,
            new JsonObject { ["profile"] = "must-not-capture" },
            session.UserId,
            session.AccessToken,
            $"{session.SessionId}-forged");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(
            "unauthorized",
            response.Envelope["error"]!.AsObject()["code"]!.GetValue<string>());
    }

    [Fact]
    public async Task ProfileSettingCaptureCanContinueWithoutWritingProfileState()
    {
        continuationFactory.ClearCaptureDirectory();
        using var client = continuationFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api0000");

        var response = await protocol.PostEncryptedAsync(
            "/api0000/user/profile_setting",
            session.CryptoKey,
            new JsonObject { ["profile"] = "capture-only" },
            session.UserId,
            session.AccessToken,
            session.SessionId);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Empty(protocol.DecryptResponseBody(response, session.CryptoKey));
        Assert.Single(
            Directory.GetFiles(
                continuationFactory.CaptureDirectory,
                "*.json",
                SearchOption.TopDirectoryOnly));
    }

    [Theory]
    [InlineData("Formal")]
    [InlineData("Diagnostic")]
    public void CaptureConfigurationIsRejectedOutsideReleaseCandidate(string tier)
    {
        using var factory = new ProfileCaptureConfigurationFactory(tier);
        var exception = Assert.ThrowsAny<Exception>(factory.CreateClient);
        Assert.Contains(
            "Profile:EnableDecryptedRequestCapture is allowed only when Runtime:Tier=ReleaseCandidate",
            FlattenMessages(exception));
    }

    private static async Task<SessionCredentials> EstablishSessionAsync(
        ProtocolTestClient protocol,
        string prefix)
    {
        var uuid = $"profile-capture-{Guid.NewGuid():N}";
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
            loginBody["user_login"]!.AsObject()["session_id"]!.GetValue<string>(),
            uuid);
    }

    private static string FlattenMessages(Exception exception)
    {
        var messages = new List<string>();
        for (var current = exception; current is not null; current = current.InnerException)
        {
            messages.Add(current.Message);
        }

        return string.Join("\n", messages);
    }

    private sealed record SessionCredentials(
        string UserId,
        string CryptoKey,
        string AccessToken,
        string SessionId,
        string DeviceUuid);
}

public class ProfileCaptureArtifactFactory : WebApplicationFactory<Program>
{
    public string CaptureDirectory { get; } = Path.Combine(
        Path.GetTempPath(),
        "lost-flag-profile-capture-tests",
        Guid.NewGuid().ToString("N"));

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        TestMessageCipher.Register(builder);
        builder.UseEnvironment("Development");
        builder.UseSetting("Runtime:Tier", "ReleaseCandidate");
        builder.UseSetting("LostFlag:AllowPlaintext", "true");
        builder.UseSetting("LostFlag:RequireSessionId", "true");

        builder.UseSetting("Profile:EnableDecryptedRequestCapture", "true");
        builder.UseSetting("Profile:DecryptedRequestCaptureDirectory", CaptureDirectory);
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

public sealed class ProfileLooseSessionCaptureFactory : ProfileCaptureArtifactFactory
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        TestMessageCipher.Register(builder);
        base.ConfigureWebHost(builder);
        builder.UseSetting("LostFlag:RequireSessionId", "false");
    }
}

public sealed class ProfileCaptureContinuationFactory : ProfileCaptureArtifactFactory
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        TestMessageCipher.Register(builder);
        base.ConfigureWebHost(builder);
        builder.UseSetting(
            "Profile:ContinueAfterProfileSettingCapture",
            "true");
    }
}

public sealed class ProfileCaptureConfigurationFactory(string tier) : WebApplicationFactory<Program>
{
    private readonly string captureDirectory = Path.Combine(
        Path.GetTempPath(),
        "lost-flag-profile-config-tests",
        Guid.NewGuid().ToString("N"));

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        TestMessageCipher.Register(builder);
        builder.UseEnvironment("Development");
        builder.UseSetting("Runtime:Tier", tier);
        builder.UseSetting("LostFlag:AllowPlaintext", "true");

        builder.UseSetting("Profile:EnableDecryptedRequestCapture", "true");
        builder.UseSetting("Profile:DecryptedRequestCaptureDirectory", captureDirectory);
    }
}
