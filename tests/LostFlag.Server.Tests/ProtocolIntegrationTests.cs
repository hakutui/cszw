using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using LostFlag.Server.Configuration;
using LostFlag.Server.Protocol;
using LostFlag.Server.Resources;
using LostFlag.Server.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class ProtocolIntegrationTests(
    LostFlagFactory factory,
    ResourceCatalogFactory resourceFactory) :
    IClassFixture<LostFlagFactory>,
    IClassFixture<ResourceCatalogFactory>
{
    [Theory]
    [InlineData(214, "/api/general/startup", false)]
    [InlineData(215, "/api0000/general/startup", false)]
    [InlineData(216, "/api/general/startup", true)]
    [InlineData(216, "/api0000/general/startup", true)]
    public async Task Apk193ResourceOriginIsAuthenticatedAndLegacyVersionsRemainUnchanged(
        int clientVersion, string route, bool bundled)
    {
        using var configured = factory.WithWebHostBuilder(builder => builder.ConfigureAppConfiguration((_, config) =>
            config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["LostFlag:ResourceServer"] = "https://resource-fixture.invalid/resources/"
            })));
        using var client = configured.CreateClient();
        var protocol = new ProtocolTestClient(client, clientVersion: clientVersion);
        var response = await protocol.PostEncryptedAsync(route, ProtocolCrypto.FixedKey, new JsonObject());
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = protocol.DecryptResponseBody(response, ProtocolCrypto.FixedKey);
        Assert.Equal(bundled ? "http://127.0.0.1:8080/resources/" : "https://resource-fixture.invalid/resources/",
            RequiredString(body["versioned_setting"]!.AsObject(), "resource_server"));
        if (bundled)
            Assert.Equal("https://resource-fixture.invalid/resources/", RequiredString(response.Envelope, "lostflag_resource_origin"));
        else
            Assert.False(response.Envelope.ContainsKey("lostflag_resource_origin"));
    }

    [Fact]
    public void TestProtocolRoundTripsWithIsolatedMaterial()
    {
        var crypto = new ProtocolCrypto(TestMessageCipher.Instance);
        var ciphertext = crypto.Encrypt("test-payload", ProtocolCrypto.FixedKey);
        Assert.Equal("test-payload", crypto.Decrypt(ciphertext, ProtocolCrypto.FixedKey));
    }

    [Theory]
    [InlineData(215, "/api/general/resource_packages")]
    [InlineData(216, "/api/general/resource_packages")]
    [InlineData(216, "/api0000/general/resource_packages")]
    public async Task Apk193ResourceSelectionMirrorsOnlyAuthenticatedNativeDescriptors(int version, string route)
    {
        using var configured = resourceFactory.WithWebHostBuilder(builder => builder.ConfigureAppConfiguration((_, config) =>
            config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["LostFlag:ResourceServer"] = "https://resource-fixture.invalid/resources/"
            })));
        using var client = configured.CreateClient();
        var protocol = new ProtocolTestClient(client, clientVersion: version);
        var session = await EstablishSessionAsync(protocol, route.StartsWith("/api0000/", StringComparison.Ordinal) ? "/api0000" : "/api");
        var response = await protocol.PostEncryptedAsync(route, ProtocolCrypto.FixedKey, ResourcePackageRequest(),
            session.UserId, session.AccessToken, session.SessionId);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = protocol.DecryptResponseBody(response, ProtocolCrypto.FixedKey);
        if (version >= 216)
        {
            Assert.True(JsonNode.DeepEquals(body["packages"], response.Envelope["lostflag_resource_packages"]));
            Assert.Equal("https://resource-fixture.invalid/resources/", RequiredString(response.Envelope, "lostflag_resource_origin"));
        }
        else
        {
            Assert.False(response.Envelope.ContainsKey("lostflag_resource_packages"));
            Assert.False(response.Envelope.ContainsKey("lostflag_resource_origin"));
        }
    }

    [Fact]
    public async Task HealthReportsInMemoryServiceStatus()
    {
        using var client = factory.CreateClient();

        var response = await client.GetAsync("/health");
        var body = JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsObject();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("ok", RequiredString(body, "status"));
        Assert.Equal("lost-flag-compat", RequiredString(body, "service"));
        Assert.Equal("Diagnostic", RequiredString(body, "runtime_tier"));
        Assert.Equal("InMemory", RequiredString(body, "storage"));
        var story = body["story"]!.AsObject();
        Assert.False(story["publication_enabled"]!.GetValue<bool>());
        Assert.Empty(story["published_episode_ids"]!.AsArray());
        var quest = body["quest"]!.AsObject();
        Assert.False(quest["publication_enabled"]!.GetValue<bool>());
        Assert.False(quest["battle_start_bridge_enabled"]!.GetValue<bool>());
        Assert.False(quest["battle_finish_bridge_enabled"]!.GetValue<bool>());
        Assert.False(quest["battle_settlement_enabled"]!.GetValue<bool>());
        Assert.False(quest["same_session_battle_repeat_enabled"]!.GetValue<bool>());
        Assert.False(
            quest["starter_skill_compatibility_projection_enabled"]!.GetValue<bool>());
        Assert.False(quest["decrypted_request_capture_enabled"]!.GetValue<bool>());
        Assert.Empty(quest["published_stage_ids"]!.AsArray());
    }

    [Fact]
    public async Task EncryptedStartupAuthCreateAndAccountKeyLoginFlowWorks()
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var uuid = $"test-fixed-{Guid.NewGuid():N}";

        var startup = await protocol.PostEncryptedAsync(
            "/api/general/startup",
            ProtocolCrypto.FixedKey,
            new JsonObject());
        Assert.Equal(HttpStatusCode.OK, startup.StatusCode);
        var startupBody = protocol.DecryptResponseBody(startup, ProtocolCrypto.FixedKey);
        Assert.Equal(
            "http://127.0.0.1:8080/api0000",
            RequiredString(startupBody["versioned_setting"]!.AsObject(), "api_server"));
        Assert.Equal(
            "http://127.0.0.1:8080/resources/",
            RequiredString(startupBody["versioned_setting"]!.AsObject(), "resource_server"));

        var auth = await protocol.PostEncryptedAsync(
            "/api/user/auth",
            ProtocolCrypto.FixedKey,
            new JsonObject { ["uuid"] = uuid });
        Assert.Equal(HttpStatusCode.OK, auth.StatusCode);
        var authBody = protocol.DecryptResponseBody(auth, ProtocolCrypto.FixedKey);
        var userId = RequiredString(authBody, "user_id");
        var accessToken = RequiredString(auth.Envelope["header"]!.AsObject(), "access_token");
        var cryptoKey = RequiredString(authBody, "crypto_key");
        Assert.Equal("1", RequiredString(authBody, "code"));
        Assert.Equal(
            "0",
            RequiredString(authBody["user_tutorial"]!.AsObject(), "introduction_checkpoint"));
        Assert.False(string.IsNullOrWhiteSpace(cryptoKey));

        var legalRead = await protocol.PostEncryptedAsync(
            "/api/user/legal_read",
            cryptoKey,
            new JsonObject
            {
                ["termVersion"] = 0,
                ["privacyPolicyVersion"] = 0
            },
            userId: userId,
            accessToken: accessToken);
        Assert.Equal(HttpStatusCode.OK, legalRead.StatusCode);
        AssertProtocolTime(legalRead.Envelope["header"]!.AsObject(), "server_time");
        var legalReadBody = protocol.DecryptResponseBody(legalRead, cryptoKey);
        Assert.Equal(
            "0",
            RequiredString(legalReadBody["user_status"]!.AsObject(), "game_phase"));
        Assert.Equal(
            "1",
            RequiredString(legalReadBody["user_status"]!.AsObject(), "rank"));

        var create = await protocol.PostEncryptedAsync(
            "/api/user/create",
            ProtocolCrypto.FixedKey,
            new JsonObject { ["uuid"] = uuid },
            userId: userId,
            accessToken: accessToken);
        Assert.Equal(HttpStatusCode.OK, create.StatusCode);
        var createBody = protocol.DecryptResponseBody(create, ProtocolCrypto.FixedKey);
        Assert.Equal(userId, RequiredString(createBody, "user_id"));
        var userStatus = createBody["user_status"]!.AsObject();
        Assert.Equal("0", RequiredString(userStatus, "game_phase"));
        var compatibilityServerTime = new DateTimeOffset(
            2026,
            4,
            23,
            13,
            59,
            59,
            TimeSpan.FromHours(9));
        var compatibilityUnixTime = compatibilityServerTime.ToUnixTimeSeconds().ToString();

        // A brand new player starts with a full bar, so both refill stamps sit
        // exactly on "now" — and the "now" the client measures them against is
        // the server_time this very response carried in its header. Pinning
        // them to the configured origin instead held them still while the
        // header advanced, so the difference the refill countdown renders grew
        // one day more negative for every day the deployment stayed up, and
        // the native widget clamped the overflow to 99:59:59.
        var createServerTime = RequiredString(
            create.Envelope["header"]!.AsObject(),
            "server_time");
        Assert.Equal(
            createServerTime,
            RequiredString(userStatus, "stamina_last_recovery_time"));
        Assert.Equal(
            createServerTime,
            RequiredString(userStatus, "stamina_full_recovery_time"));

        var login = await protocol.PostEncryptedAsync(
            "/api/user/login",
            cryptoKey,
            new JsonObject { ["uuid"] = uuid },
            userId: userId,
            accessToken: accessToken);
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        var loginBody = protocol.DecryptResponseBody(login, cryptoKey);
        Assert.Equal(
            compatibilityUnixTime,
            RequiredString(loginBody["user_login"]!.AsObject(), "last_login_time"));
        Assert.False(string.IsNullOrWhiteSpace(
            RequiredString(loginBody["user_login"]!.AsObject(), "session_id")));
        Assert.False(string.IsNullOrWhiteSpace(
            RequiredString(login.Envelope["header"]!.AsObject(), "access_token")));
        Assert.Equal(
            "0",
            RequiredString(loginBody["user_status"]!.AsObject(), "game_phase"));
    }

    [Fact]
    public async Task DefaultRestorationAcceptsTheObservedStorySkipBoundary()
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var account = await EstablishAccountAsync(protocol, "/api0000");

        foreach (var checkpoint in new[] { 2, 3, 4, 5, 6, 7 })
        {
            var advance = await protocol.PostEncryptedAsync(
                "/api0000/tutorial/introduction_checkpoint",
                account.CryptoKey,
                new JsonObject { ["checkpoint"] = checkpoint },
                account.UserId,
                account.AccessToken);
            Assert.Equal(HttpStatusCode.OK, advance.StatusCode);
        }

        var skippedStoryBoundary = await protocol.PostEncryptedAsync(
            "/api0000/tutorial/introduction_checkpoint",
            account.CryptoKey,
            new JsonObject { ["checkpoint"] = 9 },
            account.UserId,
            account.AccessToken);

        Assert.Equal(HttpStatusCode.OK, skippedStoryBoundary.StatusCode);
        var store = factory.Services.GetRequiredService<IPlayerStore>();
        var persisted = await store.GetByUserIdAsync(
            int.Parse(account.UserId, CultureInfo.InvariantCulture),
            CancellationToken.None);
        Assert.NotNull(persisted);
        Assert.Equal(9, persisted!.IntroductionCheckpoint);
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task GeneralTermReturnsLocalCompatibilityNotice(string prefix)
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);

        var response = await protocol.PostEncryptedAsync(
            $"{prefix}/general/term",
            ProtocolCrypto.FixedKey,
            new JsonObject());

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = protocol.DecryptResponseBody(response, ProtocolCrypto.FixedKey);
        Assert.Equal("0", RequiredString(body, "version"));
        Assert.Contains("本地兼容服务", RequiredString(body, "term"));
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task GeneralPrivacyPolicyReturnsLocalCompatibilityNotice(string prefix)
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);

        var response = await protocol.PostEncryptedAsync(
            $"{prefix}/general/privacy_policy",
            ProtocolCrypto.FixedKey,
            new JsonObject());

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = protocol.DecryptResponseBody(response, ProtocolCrypto.FixedKey);
        Assert.Equal("0", RequiredString(body, "version"));
        Assert.Contains("本地兼容服务", RequiredString(body, "privacy_policy"));
    }

    [Fact]
    public async Task DefaultRestorationModeReturnsNewAccountBranchAtCheckpointZero()
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var auth = await protocol.PostEncryptedAsync(
            "/api/user/auth",
            ProtocolCrypto.FixedKey,
            new JsonObject { ["uuid"] = $"restoration-{Guid.NewGuid():N}" });

        Assert.Equal(HttpStatusCode.OK, auth.StatusCode);
        var body = protocol.DecryptResponseBody(auth, ProtocolCrypto.FixedKey);
        Assert.Equal("1", RequiredString(body, "code"));
        Assert.False(body.ContainsKey("user_status"));
        Assert.Equal(
            "0",
            RequiredString(
                body["user_tutorial"]!.AsObject(),
                "introduction_checkpoint"));
    }

    [Fact]
    public async Task RestorationCompletedCheckpointUsesExistingAuthBranchAndEmptyLegalRead()
    {
        using var statusFactory = CreateTutorialStatusFactory();
        using var completedFactory = statusFactory.WithWebHostBuilder(
            builder => builder.UseSetting("LostFlag:TutorialMode", "Restoration"));
        using var client = completedFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var store = completedFactory.Services.GetRequiredService<IPlayerStore>();
        var uuid = $"restoration-completed-{Guid.NewGuid():N}";

        var pending = await store.GetOrCreatePendingAsync(uuid, CancellationToken.None);
        Assert.False(pending.IsCreated);
        var completed = await store.AdvanceIntroductionCheckpointAsync(
            pending.UserId,
            pending.AccessToken,
            20,
            CancellationToken.None);
        Assert.NotNull(completed);
        Assert.False(completed.IsCreated);
        Assert.Equal(20, completed.IntroductionCheckpoint);

        var auth = await protocol.PostEncryptedAsync(
            "/api/user/auth",
            ProtocolCrypto.FixedKey,
            new JsonObject { ["uuid"] = uuid });
        Assert.Equal(HttpStatusCode.OK, auth.StatusCode);
        var authBody = protocol.DecryptResponseBody(auth, ProtocolCrypto.FixedKey);
        Assert.Equal("0", RequiredString(authBody, "code"));
        Assert.False(authBody.ContainsKey("user_status"));
        Assert.Equal(
            "20",
            RequiredString(
                authBody["user_tutorial"]!.AsObject(),
                "introduction_checkpoint"));

        var legalRead = await protocol.PostEncryptedAsync(
            "/api/user/legal_read",
            RequiredString(authBody, "crypto_key"),
            new JsonObject(),
            RequiredString(authBody, "user_id"),
            RequiredString(auth.Envelope["header"]!.AsObject(), "access_token"));
        Assert.Equal(HttpStatusCode.OK, legalRead.StatusCode);
        AssertProtocolTime(legalRead.Envelope["header"]!.AsObject(), "server_time");
        Assert.Empty(
            protocol.DecryptResponseBody(
                legalRead,
                RequiredString(authBody, "crypto_key")));
    }

    [Fact]
    public async Task CompletedTutorialHydrationChainReturnsOnlyParseableClientTimes()
    {
        using var completedFactory = factory.WithWebHostBuilder(
            builder => builder.UseSetting("LostFlag:TutorialMode", "Restoration"));
        using var client = completedFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var store = completedFactory.Services.GetRequiredService<IPlayerStore>();
        var uuid = $"restoration-hydration-{Guid.NewGuid():N}";

        var pending = await store.GetOrCreatePendingAsync(uuid, CancellationToken.None);
        var created = await store.MarkCreatedAsync(
            pending.UserId,
            pending.AccessToken,
            CancellationToken.None);
        Assert.NotNull(created);
        var completed = await store.AdvanceIntroductionCheckpointAsync(
            pending.UserId,
            pending.AccessToken,
            20,
            CancellationToken.None);
        Assert.NotNull(completed);

        var auth = await protocol.PostEncryptedAsync(
            "/api0000/user/auth",
            ProtocolCrypto.FixedKey,
            new JsonObject { ["uuid"] = uuid });
        Assert.Equal(HttpStatusCode.OK, auth.StatusCode);
        AssertProtocolTime(auth.Envelope["header"]!.AsObject(), "server_time");
        var authBody = protocol.DecryptResponseBody(auth, ProtocolCrypto.FixedKey);
        var userId = RequiredString(authBody, "user_id");
        var cryptoKey = RequiredString(authBody, "crypto_key");
        var accessToken = RequiredString(auth.Envelope["header"]!.AsObject(), "access_token");

        var login = await protocol.PostEncryptedAsync(
            "/api0000/user/login",
            cryptoKey,
            new JsonObject { ["uuid"] = uuid },
            userId,
            accessToken);
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        AssertProtocolTime(login.Envelope["header"]!.AsObject(), "server_time");
        var loginBody = protocol.DecryptResponseBody(login, cryptoKey);
        AssertUserStatusTimes(loginBody["user_status"]!.AsObject());
        accessToken = RequiredString(login.Envelope["header"]!.AsObject(), "access_token");
        var sessionId = RequiredString(loginBody["user_login"]!.AsObject(), "session_id");

        var preload = await protocol.PostEncryptedAsync(
            "/api0000/user/preload",
            cryptoKey,
            new JsonObject(),
            userId,
            accessToken,
            sessionId);
        Assert.Equal(HttpStatusCode.OK, preload.StatusCode);
        AssertProtocolTime(preload.Envelope["header"]!.AsObject(), "server_time");
        var preloadBody = protocol.DecryptResponseBody(preload, cryptoKey);
        AssertUserStatusTimes(preloadBody["user_status"]!.AsObject());
        AssertProtocolTime(preloadBody, "latest_purchase_item_period_start_time");
        AssertUnitTimes(preloadBody["user_units"]!.AsArray());
        AssertNotificationSnapshot(preloadBody);

        var purchaseList = await protocol.PostEncryptedAsync(
            "/api0000/purchase/list",
            cryptoKey,
            new JsonObject(),
            userId,
            accessToken,
            sessionId);
        Assert.Equal(HttpStatusCode.OK, purchaseList.StatusCode);
        AssertProtocolTime(purchaseList.Envelope["header"]!.AsObject(), "server_time");
        protocol.DecryptResponseBody(purchaseList, cryptoKey);

        var home = await protocol.PostEncryptedAsync(
            "/api0000/user/home",
            cryptoKey,
            new JsonObject(),
            userId,
            accessToken,
            sessionId);
        Assert.Equal(HttpStatusCode.OK, home.StatusCode);
        AssertProtocolTime(home.Envelope["header"]!.AsObject(), "server_time");
        var homeBody = protocol.DecryptResponseBody(home, cryptoKey);
        AssertUserStatusTimes(homeBody["user_status"]!.AsObject());
        AssertUnitTimes(homeBody["user_units"]!.AsArray());
        AssertNotificationSnapshot(homeBody);
    }

    [Fact]
    public async Task RestorationCreatedCheckpointZeroSaveUsesExistingLoginBranch()
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var account = await EstablishAccountAsync(protocol, "/api0000");

        var create = await protocol.PostEncryptedAsync(
            "/api0000/user/create",
            ProtocolCrypto.FixedKey,
            new JsonObject { ["uuid"] = account.DeviceUuid },
            account.UserId,
            account.AccessToken);
        Assert.Equal(HttpStatusCode.OK, create.StatusCode);

        var reauth = await protocol.PostEncryptedAsync(
            "/api0000/user/auth",
            ProtocolCrypto.FixedKey,
            new JsonObject { ["uuid"] = account.DeviceUuid });
        Assert.Equal(HttpStatusCode.OK, reauth.StatusCode);
        var reauthBody = protocol.DecryptResponseBody(reauth, ProtocolCrypto.FixedKey);
        Assert.Equal("0", RequiredString(reauthBody, "code"));
        Assert.Equal(
            "0",
            RequiredString(
                reauthBody["user_tutorial"]!.AsObject(),
                "introduction_checkpoint"));

        var login = await protocol.PostEncryptedAsync(
            "/api0000/user/login",
            account.CryptoKey,
            new JsonObject { ["uuid"] = account.DeviceUuid },
            account.UserId,
            RequiredString(reauth.Envelope["header"]!.AsObject(), "access_token"));
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        var loginBody = protocol.DecryptResponseBody(login, account.CryptoKey);
        Assert.Equal(
            "0",
            RequiredString(loginBody["user_status"]!.AsObject(), "game_phase"));
    }

    private WebApplicationFactory<Program> CreateTutorialStatusFactory() =>
        factory.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            // These tests exercise tutorial hydration, not registration gifts.

        }));

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task RestorationResumesFormationFromAuthWithoutLegalReadOrLogin(string prefix)
    {
        using var resumeFactory = CreateTutorialStatusFactory();
        using var client = resumeFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var store = resumeFactory.Services.GetRequiredService<IPlayerStore>();
        var uuid = $"formation-resume-{Guid.NewGuid():N}";
        var pending = await store.GetOrCreatePendingAsync(uuid, CancellationToken.None);
        await store.MarkCreatedAsync(pending.UserId, pending.AccessToken, CancellationToken.None);
        var before = await store.AdvanceIntroductionCheckpointAsync(
            pending.UserId, pending.AccessToken, 5, CancellationToken.None);
        Assert.NotNull(before);

        // The native checkpoint-5 auth callback opens the tutorial directly.
        // A fresh client has no rank until this response's common pass supplies it.
        var auth = await protocol.PostEncryptedAsync(
            $"{prefix}/user/auth", ProtocolCrypto.FixedKey,
            new JsonObject { ["uuid"] = uuid });
        Assert.Equal(HttpStatusCode.OK, auth.StatusCode);
        var body = protocol.DecryptResponseBody(auth, ProtocolCrypto.FixedKey);
        Assert.Equal("0", RequiredString(body, "code"));
        Assert.Equal("5", RequiredString(body["user_tutorial"]!.AsObject(), "introduction_checkpoint"));
        var status = Assert.IsType<JsonObject>(body["user_status"]);
        Assert.Equal("1", RequiredString(status, "rank"));
        Assert.Equal("0", RequiredString(status, "exp"));
        Assert.Equal("0", RequiredString(status, "skill_point"));
        Assert.Equal("10", RequiredString(status, "game_phase"));
        AssertUserStatusTimes(status);

        var afterAuth = await store.GetByUserIdAsync(pending.UserId, CancellationToken.None);
        Assert.True(JsonNode.DeepEquals(
            System.Text.Json.JsonSerializer.SerializeToNode(before),
            System.Text.Json.JsonSerializer.SerializeToNode(afterAuth)));

        // Continue with only the auth token: neither legal_read nor login ran.
        var advance = await protocol.PostEncryptedAsync(
            $"{prefix}/tutorial/introduction_checkpoint", RequiredString(body, "crypto_key"),
            new JsonObject { ["checkpoint"] = 6 },
            RequiredString(body, "user_id"),
            RequiredString(auth.Envelope["header"]!.AsObject(), "access_token"));
        Assert.Equal(HttpStatusCode.OK, advance.StatusCode);
        var resumed = await store.GetByUserIdAsync(pending.UserId, CancellationToken.None);
        Assert.NotNull(resumed);
        Assert.Equal(6, resumed.IntroductionCheckpoint);
        Assert.Equal(0, resumed.TotalLoginCount);
        Assert.Null(resumed.LastLoginAt);
        Assert.False(resumed.TutorialGachaPlayed);
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task RestorationResumesCreatedTutorialWithOrWithoutLogin(string prefix)
    {
        using var resumeFactory = CreateTutorialStatusFactory();
        using var client = resumeFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var account = await EstablishAccountAsync(protocol, prefix);

        var create = await protocol.PostEncryptedAsync(
            $"{prefix}/user/create",
            ProtocolCrypto.FixedKey,
            new JsonObject { ["uuid"] = account.DeviceUuid },
            account.UserId,
            account.AccessToken);
        Assert.Equal(HttpStatusCode.OK, create.StatusCode);

        foreach (var checkpoint in new[] { 2, 3, 4, 5 })
        {
            var advance = await protocol.PostEncryptedAsync(
                $"{prefix}/tutorial/introduction_checkpoint",
                account.CryptoKey,
                new JsonObject { ["checkpoint"] = checkpoint },
                account.UserId,
                account.AccessToken);
            Assert.Equal(HttpStatusCode.OK, advance.StatusCode);
        }

        var reauth = await protocol.PostEncryptedAsync(
            $"{prefix}/user/auth",
            ProtocolCrypto.FixedKey,
            new JsonObject { ["uuid"] = account.DeviceUuid });
        Assert.Equal(HttpStatusCode.OK, reauth.StatusCode);
        var reauthBody = protocol.DecryptResponseBody(reauth, ProtocolCrypto.FixedKey);
        Assert.Equal("0", RequiredString(reauthBody, "code"));
        Assert.Equal(
            "5",
            RequiredString(
                reauthBody["user_tutorial"]!.AsObject(),
                "introduction_checkpoint"));

        var resumedAccessToken = RequiredString(
            reauth.Envelope["header"]!.AsObject(),
            "access_token");
        var legalRead = await protocol.PostEncryptedAsync(
            $"{prefix}/user/legal_read",
            account.CryptoKey,
            new JsonObject(),
            account.UserId,
            resumedAccessToken);
        Assert.Equal(HttpStatusCode.OK, legalRead.StatusCode);
        AssertProtocolTime(legalRead.Envelope["header"]!.AsObject(), "server_time");
        var legalReadBody = protocol.DecryptResponseBody(legalRead, account.CryptoKey);
        var tutorialStatus = legalReadBody["user_status"]!.AsObject();
        Assert.Equal("1", RequiredString(tutorialStatus, "rank"));
        Assert.Equal("10", RequiredString(tutorialStatus, "game_phase"));
        Assert.Equal("0", RequiredString(tutorialStatus, "exp"));

        var login = await protocol.PostEncryptedAsync(
            $"{prefix}/user/login",
            account.CryptoKey,
            new JsonObject { ["uuid"] = account.DeviceUuid },
            account.UserId,
            resumedAccessToken);
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        var loginBody = protocol.DecryptResponseBody(login, account.CryptoKey);
        var userStatus = loginBody["user_status"]!.AsObject();
        Assert.Equal("1", RequiredString(userStatus, "rank"));
        Assert.Equal("0", RequiredString(userStatus, "exp"));
        Assert.Equal("0", RequiredString(userStatus, "skill_point"));
        Assert.Equal("10", RequiredString(userStatus, "game_phase"));
        Assert.False(string.IsNullOrWhiteSpace(
            RequiredString(loginBody["user_login"]!.AsObject(), "session_id")));

        var secondReauth = await protocol.PostEncryptedAsync(
            $"{prefix}/user/auth",
            ProtocolCrypto.FixedKey,
            new JsonObject { ["uuid"] = account.DeviceUuid });
        Assert.Equal(HttpStatusCode.OK, secondReauth.StatusCode);
        var secondReauthBody = protocol.DecryptResponseBody(
            secondReauth,
            ProtocolCrypto.FixedKey);
        Assert.Equal("0", RequiredString(secondReauthBody, "code"));
        Assert.Equal(
            "5",
            RequiredString(
                secondReauthBody["user_tutorial"]!.AsObject(),
                "introduction_checkpoint"));
    }

    [Fact]
    public async Task ExplicitCompatibilityModeRetainsTheExistingAccountBranch()
    {
        using var statusFactory = CreateTutorialStatusFactory();
        using var compatibilityFactory = statusFactory.WithWebHostBuilder(
            builder => builder.UseSetting("LostFlag:TutorialMode", "CompatibilitySkip"));
        using var client = compatibilityFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var auth = await protocol.PostEncryptedAsync(
            "/api/user/auth",
            ProtocolCrypto.FixedKey,
            new JsonObject { ["uuid"] = $"compatibility-{Guid.NewGuid():N}" });

        Assert.Equal(HttpStatusCode.OK, auth.StatusCode);
        var body = protocol.DecryptResponseBody(auth, ProtocolCrypto.FixedKey);
        Assert.Equal("0", RequiredString(body, "code"));
        Assert.False(body.ContainsKey("user_status"));
        Assert.Equal(
            "20",
            RequiredString(
                body["user_tutorial"]!.AsObject(),
                "introduction_checkpoint"));

        var legalRead = await protocol.PostEncryptedAsync(
            "/api/user/legal_read",
            RequiredString(body, "crypto_key"),
            new JsonObject(),
            RequiredString(body, "user_id"),
            RequiredString(auth.Envelope["header"]!.AsObject(), "access_token"));
        Assert.Equal(HttpStatusCode.OK, legalRead.StatusCode);
        AssertProtocolTime(legalRead.Envelope["header"]!.AsObject(), "server_time");
        Assert.Empty(
            protocol.DecryptResponseBody(
                legalRead,
                RequiredString(body, "crypto_key")));
    }

    [Fact]
    public async Task DefaultRestorationRejectsUnprovenTutorialCheckpointSkips()
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var account = await EstablishAccountAsync(protocol, "/api0000");

        var unobservedIntermediate = await protocol.PostEncryptedAsync(
            "/api0000/tutorial/introduction_checkpoint",
            account.CryptoKey,
            new JsonObject { ["checkpoint"] = 1 },
            account.UserId,
            account.AccessToken);
        Assert.Equal(HttpStatusCode.BadRequest, unobservedIntermediate.StatusCode);
        Assert.Equal(
            "unsupported_tutorial_transition",
            RequiredString(unobservedIntermediate.Envelope["error"]!.AsObject(), "code"));

        var directCompletion = await protocol.PostEncryptedAsync(
            "/api0000/tutorial/introduction_finish",
            account.CryptoKey,
            new JsonObject { ["checkpoint"] = 20 },
            account.UserId,
            account.AccessToken);
        Assert.Equal(HttpStatusCode.BadRequest, directCompletion.StatusCode);
        Assert.Equal(
            "unsupported_tutorial_transition",
            RequiredString(directCompletion.Envelope["error"]!.AsObject(), "code"));

        foreach (var checkpoint in new[] { 2, 2, 3, 4, 5, 6, 7 })
        {
            var advance = await protocol.PostEncryptedAsync(
                "/api0000/tutorial/introduction_checkpoint",
                account.CryptoKey,
                new JsonObject { ["checkpoint"] = checkpoint },
                account.UserId,
                account.AccessToken);
            Assert.Equal(HttpStatusCode.OK, advance.StatusCode);
        }

        var observedDownloadBoundary = await protocol.PostEncryptedAsync(
            "/api0000/tutorial/introduction_checkpoint",
            account.CryptoKey,
            new JsonObject { ["checkpoint"] = 8 },
            account.UserId,
            account.AccessToken);
        Assert.Equal(HttpStatusCode.OK, observedDownloadBoundary.StatusCode);

        var observedPostDownloadBoundary = await protocol.PostEncryptedAsync(
            "/api0000/tutorial/introduction_checkpoint",
            account.CryptoKey,
            new JsonObject { ["checkpoint"] = 9 },
            account.UserId,
            account.AccessToken);
        Assert.Equal(HttpStatusCode.OK, observedPostDownloadBoundary.StatusCode);

        var unmappedFinishAtCheckpoint10 = await protocol.PostEncryptedAsync(
            "/api0000/tutorial/introduction_finish",
            account.CryptoKey,
            new JsonObject { ["checkpoint"] = 10 },
            account.UserId,
            account.AccessToken);
        Assert.Equal(HttpStatusCode.BadRequest, unmappedFinishAtCheckpoint10.StatusCode);
        Assert.Equal(
            "unsupported_tutorial_transition",
            RequiredString(
                unmappedFinishAtCheckpoint10.Envelope["error"]!.AsObject(),
                "code"));

        var store = factory.Services.GetRequiredService<IPlayerStore>();
        var persistedAfterUnmappedFinish = await store.GetByUserIdAsync(
            int.Parse(account.UserId, CultureInfo.InvariantCulture),
            CancellationToken.None);
        Assert.NotNull(persistedAfterUnmappedFinish);
        Assert.Equal(9, persistedAfterUnmappedFinish!.IntroductionCheckpoint);

        var staleUnmappedFinish = await protocol.PostEncryptedAsync(
            "/api0000/tutorial/introduction_finish",
            account.CryptoKey,
            new JsonObject { ["checkpoint"] = 9 },
            account.UserId,
            account.AccessToken);
        Assert.Equal(HttpStatusCode.BadRequest, staleUnmappedFinish.StatusCode);
        Assert.Equal(
            "unsupported_tutorial_transition",
            RequiredString(staleUnmappedFinish.Envelope["error"]!.AsObject(), "code"));

        var observedCheckpoint10 = await protocol.PostEncryptedAsync(
            "/api0000/tutorial/introduction_checkpoint",
            account.CryptoKey,
            new JsonObject { ["checkpoint"] = 10 },
            account.UserId,
            account.AccessToken);
        Assert.Equal(HttpStatusCode.OK, observedCheckpoint10.StatusCode);

        var observedCheckpoint11 = await protocol.PostEncryptedAsync(
            "/api0000/tutorial/introduction_checkpoint",
            account.CryptoKey,
            new JsonObject { ["checkpoint"] = 11 },
            account.UserId,
            account.AccessToken);
        Assert.Equal(HttpStatusCode.OK, observedCheckpoint11.StatusCode);

        var replayCheckpoint11 = await protocol.PostEncryptedAsync(
            "/api0000/tutorial/introduction_checkpoint",
            account.CryptoKey,
            new JsonObject { ["checkpoint"] = 11 },
            account.UserId,
            account.AccessToken);
        Assert.Equal(HttpStatusCode.OK, replayCheckpoint11.StatusCode);

        var observedCheckpoint12 = await protocol.PostEncryptedAsync(
            "/api0000/tutorial/introduction_checkpoint",
            account.CryptoKey,
            new JsonObject { ["checkpoint"] = 12 },
            account.UserId,
            account.AccessToken);
        Assert.Equal(HttpStatusCode.OK, observedCheckpoint12.StatusCode);

        var replayCheckpoint12 = await protocol.PostEncryptedAsync(
            "/api0000/tutorial/introduction_checkpoint",
            account.CryptoKey,
            new JsonObject { ["checkpoint"] = 12 },
            account.UserId,
            account.AccessToken);
        Assert.Equal(HttpStatusCode.OK, replayCheckpoint12.StatusCode);

        var observedCheckpoint13 = await protocol.PostEncryptedAsync(
            "/api0000/tutorial/introduction_checkpoint",
            account.CryptoKey,
            new JsonObject { ["checkpoint"] = 13 },
            account.UserId,
            account.AccessToken);
        Assert.Equal(HttpStatusCode.OK, observedCheckpoint13.StatusCode);

        var replayCheckpoint13 = await protocol.PostEncryptedAsync(
            "/api0000/tutorial/introduction_checkpoint",
            account.CryptoKey,
            new JsonObject { ["checkpoint"] = 13 },
            account.UserId,
            account.AccessToken);
        Assert.Equal(HttpStatusCode.OK, replayCheckpoint13.StatusCode);

        var observedCheckpoint14 = await protocol.PostEncryptedAsync(
            "/api0000/tutorial/introduction_checkpoint",
            account.CryptoKey,
            new JsonObject { ["checkpoint"] = 14 },
            account.UserId,
            account.AccessToken);
        Assert.Equal(HttpStatusCode.OK, observedCheckpoint14.StatusCode);

        var replayCheckpoint14 = await protocol.PostEncryptedAsync(
            "/api0000/tutorial/introduction_checkpoint",
            account.CryptoKey,
            new JsonObject { ["checkpoint"] = 14 },
            account.UserId,
            account.AccessToken);
        Assert.Equal(HttpStatusCode.OK, replayCheckpoint14.StatusCode);

        var observedCheckpoint15 = await protocol.PostEncryptedAsync(
            "/api0000/tutorial/introduction_checkpoint",
            account.CryptoKey,
            new JsonObject { ["checkpoint"] = 15 },
            account.UserId,
            account.AccessToken);
        Assert.Equal(HttpStatusCode.OK, observedCheckpoint15.StatusCode);

        var replayCheckpoint15 = await protocol.PostEncryptedAsync(
            "/api0000/tutorial/introduction_checkpoint",
            account.CryptoKey,
            new JsonObject { ["checkpoint"] = 15 },
            account.UserId,
            account.AccessToken);
        Assert.Equal(HttpStatusCode.OK, replayCheckpoint15.StatusCode);

        var observedCheckpoint16 = await protocol.PostEncryptedAsync(
            "/api0000/tutorial/introduction_checkpoint",
            account.CryptoKey,
            new JsonObject { ["checkpoint"] = 16 },
            account.UserId,
            account.AccessToken);
        Assert.Equal(HttpStatusCode.OK, observedCheckpoint16.StatusCode);

        var replayCheckpoint16 = await protocol.PostEncryptedAsync(
            "/api0000/tutorial/introduction_checkpoint",
            account.CryptoKey,
            new JsonObject { ["checkpoint"] = 16 },
            account.UserId,
            account.AccessToken);
        Assert.Equal(HttpStatusCode.OK, replayCheckpoint16.StatusCode);

        var observedCheckpoint17 = await protocol.PostEncryptedAsync(
            "/api0000/tutorial/introduction_checkpoint",
            account.CryptoKey,
            new JsonObject { ["checkpoint"] = 17 },
            account.UserId,
            account.AccessToken);
        Assert.Equal(HttpStatusCode.OK, observedCheckpoint17.StatusCode);

        var replayCheckpoint17 = await protocol.PostEncryptedAsync(
            "/api0000/tutorial/introduction_checkpoint",
            account.CryptoKey,
            new JsonObject { ["checkpoint"] = 17 },
            account.UserId,
            account.AccessToken);
        Assert.Equal(HttpStatusCode.OK, replayCheckpoint17.StatusCode);

        var observedCheckpoint18 = await protocol.PostEncryptedAsync(
            "/api0000/tutorial/introduction_checkpoint",
            account.CryptoKey,
            new JsonObject { ["checkpoint"] = 18 },
            account.UserId,
            account.AccessToken);
        Assert.Equal(HttpStatusCode.OK, observedCheckpoint18.StatusCode);

        var replayCheckpoint18 = await protocol.PostEncryptedAsync(
            "/api0000/tutorial/introduction_checkpoint",
            account.CryptoKey,
            new JsonObject { ["checkpoint"] = 18 },
            account.UserId,
            account.AccessToken);
        Assert.Equal(HttpStatusCode.OK, replayCheckpoint18.StatusCode);

        var prematureFinishFrom18 = await protocol.PostEncryptedAsync(
            "/api0000/tutorial/introduction_finish",
            account.CryptoKey,
            new JsonObject { ["checkpoint"] = 20 },
            account.UserId,
            account.AccessToken);
        Assert.Equal(HttpStatusCode.BadRequest, prematureFinishFrom18.StatusCode);
        Assert.Equal(
            "unsupported_tutorial_transition",
            RequiredString(
                prematureFinishFrom18.Envelope["error"]!.AsObject(),
                "code"));

        var observedCheckpoint19 = await protocol.PostEncryptedAsync(
            "/api0000/tutorial/introduction_checkpoint",
            account.CryptoKey,
            new JsonObject { ["checkpoint"] = 19 },
            account.UserId,
            account.AccessToken);
        Assert.Equal(HttpStatusCode.OK, observedCheckpoint19.StatusCode);

        var replayCheckpoint19 = await protocol.PostEncryptedAsync(
            "/api0000/tutorial/introduction_checkpoint",
            account.CryptoKey,
            new JsonObject { ["checkpoint"] = 19 },
            account.UserId,
            account.AccessToken);
        Assert.Equal(HttpStatusCode.OK, replayCheckpoint19.StatusCode);

        var unsupportedFinishTo21 = await protocol.PostEncryptedAsync(
            "/api0000/tutorial/introduction_finish",
            account.CryptoKey,
            new JsonObject { ["checkpoint"] = 21 },
            account.UserId,
            account.AccessToken);
        Assert.Equal(HttpStatusCode.BadRequest, unsupportedFinishTo21.StatusCode);
        Assert.Equal(
            "unsupported_tutorial_transition",
            RequiredString(
                unsupportedFinishTo21.Envelope["error"]!.AsObject(),
                "code"));

        var observedFinish = await protocol.PostEncryptedAsync(
            "/api0000/tutorial/introduction_finish",
            account.CryptoKey,
            new JsonObject { ["checkpoint"] = 20 },
            account.UserId,
            account.AccessToken);
        Assert.Equal(HttpStatusCode.OK, observedFinish.StatusCode);
        var observedFinishBody = protocol.DecryptResponseBody(
            observedFinish,
            account.CryptoKey);
        Assert.Equal(
            "30",
            RequiredString(observedFinishBody["user_status"]!.AsObject(), "game_phase"));

        var observedCheckpoint20 = await protocol.PostEncryptedAsync(
            "/api0000/tutorial/introduction_checkpoint",
            account.CryptoKey,
            new JsonObject { ["checkpoint"] = 20 },
            account.UserId,
            account.AccessToken);
        Assert.Equal(HttpStatusCode.OK, observedCheckpoint20.StatusCode);

        var replayCheckpoint20 = await protocol.PostEncryptedAsync(
            "/api0000/tutorial/introduction_checkpoint",
            account.CryptoKey,
            new JsonObject { ["checkpoint"] = 20 },
            account.UserId,
            account.AccessToken);
        Assert.Equal(HttpStatusCode.OK, replayCheckpoint20.StatusCode);

        var reauth = await protocol.PostEncryptedAsync(
            "/api0000/user/auth",
            ProtocolCrypto.FixedKey,
            new JsonObject { ["uuid"] = account.DeviceUuid });
        Assert.Equal(HttpStatusCode.OK, reauth.StatusCode);
        Assert.Equal(
            "20",
            RequiredString(
                protocol.DecryptResponseBody(reauth, ProtocolCrypto.FixedKey)
                    ["user_tutorial"]!
                    .AsObject(),
                "introduction_checkpoint"));
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task ObservedTutorialFinishNineteenToTwentyUsesBothPrefixes(string prefix)
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var account = await EstablishAccountAsync(protocol, prefix);

        foreach (var checkpoint in new[] { 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16, 17, 18, 19 })
        {
            var advance = await protocol.PostEncryptedAsync(
                $"{prefix}/tutorial/introduction_checkpoint",
                account.CryptoKey,
                new JsonObject { ["checkpoint"] = checkpoint },
                account.UserId,
                account.AccessToken);
            Assert.Equal(HttpStatusCode.OK, advance.StatusCode);
        }

        var observedFinish = await protocol.PostEncryptedAsync(
            $"{prefix}/tutorial/introduction_finish",
            account.CryptoKey,
            new JsonObject { ["checkpoint"] = 20 },
            account.UserId,
            account.AccessToken);
        Assert.Equal(HttpStatusCode.OK, observedFinish.StatusCode);
        var observedFinishBody = protocol.DecryptResponseBody(
            observedFinish,
            account.CryptoKey);
        Assert.Equal(
            "30",
            RequiredString(observedFinishBody["user_status"]!.AsObject(), "game_phase"));

        var replay = await protocol.PostEncryptedAsync(
            $"{prefix}/tutorial/introduction_finish",
            account.CryptoKey,
            new JsonObject { ["checkpoint"] = 20 },
            account.UserId,
            account.AccessToken);
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);

        var reauth = await protocol.PostEncryptedAsync(
            $"{prefix}/user/auth",
            ProtocolCrypto.FixedKey,
            new JsonObject { ["uuid"] = account.DeviceUuid });
        Assert.Equal(HttpStatusCode.OK, reauth.StatusCode);
        Assert.Equal(
            "20",
            RequiredString(
                protocol.DecryptResponseBody(reauth, ProtocolCrypto.FixedKey)
                    ["user_tutorial"]!
                    .AsObject(),
                "introduction_checkpoint"));
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task TutorialCheckpointUsesAccountKeyBeforeLogin(string prefix)
    {
        using var compatibilityFactory = factory.WithWebHostBuilder(
            builder => builder.UseSetting("LostFlag:TutorialMode", "CompatibilitySkip"));
        using var client = compatibilityFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var account = await EstablishAccountAsync(protocol, prefix);

        var response = await protocol.PostEncryptedAsync(
            $"{prefix}/tutorial/introduction_checkpoint",
            account.CryptoKey,
            new JsonObject { ["checkpoint"] = 21 },
            account.UserId,
            account.AccessToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Empty(protocol.DecryptResponseBody(response, account.CryptoKey));
        Assert.Equal(
            account.UserId,
            RequiredString(response.Envelope["header"]!.AsObject(), "user_id"));

        var reauth = await protocol.PostEncryptedAsync(
            $"{prefix}/user/auth",
            ProtocolCrypto.FixedKey,
            new JsonObject { ["uuid"] = account.DeviceUuid });
        Assert.Equal(HttpStatusCode.OK, reauth.StatusCode);
        var reauthBody = protocol.DecryptResponseBody(reauth, ProtocolCrypto.FixedKey);
        Assert.Equal(
            "21",
            RequiredString(
                reauthBody["user_tutorial"]!.AsObject(),
                "introduction_checkpoint"));

        var staleCheckpoint = await protocol.PostEncryptedAsync(
            $"{prefix}/tutorial/introduction_checkpoint",
            account.CryptoKey,
            new JsonObject { ["checkpoint"] = 20 },
            account.UserId,
            account.AccessToken);
        Assert.Equal(HttpStatusCode.OK, staleCheckpoint.StatusCode);

        var secondReauth = await protocol.PostEncryptedAsync(
            $"{prefix}/user/auth",
            ProtocolCrypto.FixedKey,
            new JsonObject { ["uuid"] = account.DeviceUuid });
        Assert.Equal(HttpStatusCode.OK, secondReauth.StatusCode);
        var secondReauthBody = protocol.DecryptResponseBody(
            secondReauth,
            ProtocolCrypto.FixedKey);
        Assert.Equal(
            "21",
            RequiredString(
                secondReauthBody["user_tutorial"]!.AsObject(),
                "introduction_checkpoint"));

        var wrongWireName = await protocol.PostEncryptedAsync(
            $"{prefix}/tutorial/introduction_checkpoint",
            account.CryptoKey,
            new JsonObject { ["checkPoint"] = 20 },
            account.UserId,
            account.AccessToken);
        Assert.Equal(HttpStatusCode.BadRequest, wrongWireName.StatusCode);
        Assert.Equal(
            "invalid_tutorial_checkpoint",
            RequiredString(wrongWireName.Envelope["error"]!.AsObject(), "code"));

        var fixedKey = await protocol.PostEncryptedAsync(
            $"{prefix}/tutorial/introduction_checkpoint",
            ProtocolCrypto.FixedKey,
            new JsonObject { ["checkpoint"] = 20 },
            account.UserId,
            account.AccessToken);
        Assert.Equal(HttpStatusCode.BadRequest, fixedKey.StatusCode);
        Assert.Equal(
            "invalid_crypto_key",
            RequiredString(fixedKey.Envelope["error"]!.AsObject(), "code"));

        var preloadWithoutLogin = await protocol.PostEncryptedAsync(
            $"{prefix}/user/preload",
            account.CryptoKey,
            new JsonObject(),
            account.UserId,
            account.AccessToken);
        Assert.Equal(HttpStatusCode.BadRequest, preloadWithoutLogin.StatusCode);
        Assert.Equal(
            "unauthorized",
            RequiredString(preloadWithoutLogin.Envelope["error"]!.AsObject(), "code"));
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task TutorialFinishUsesAccountKeyAndPersistsMonotonically(string prefix)
    {
        using var compatibilityFactory = factory.WithWebHostBuilder(
            builder => builder.UseSetting("LostFlag:TutorialMode", "CompatibilitySkip"));
        using var client = compatibilityFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var account = await EstablishAccountAsync(protocol, prefix);

        var response = await protocol.PostEncryptedAsync(
            $"{prefix}/tutorial/introduction_finish",
            account.CryptoKey,
            new JsonObject { ["checkpoint"] = 20 },
            account.UserId,
            account.AccessToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var responseBody = protocol.DecryptResponseBody(response, account.CryptoKey);
        Assert.NotNull(responseBody["user_status"]);

        var staleFinish = await protocol.PostEncryptedAsync(
            $"{prefix}/tutorial/introduction_finish",
            account.CryptoKey,
            new JsonObject { ["checkpoint"] = 7 },
            account.UserId,
            account.AccessToken);
        Assert.Equal(HttpStatusCode.OK, staleFinish.StatusCode);

        var reauth = await protocol.PostEncryptedAsync(
            $"{prefix}/user/auth",
            ProtocolCrypto.FixedKey,
            new JsonObject { ["uuid"] = account.DeviceUuid });
        Assert.Equal(HttpStatusCode.OK, reauth.StatusCode);
        var reauthBody = protocol.DecryptResponseBody(reauth, ProtocolCrypto.FixedKey);
        Assert.Equal(
            "20",
            RequiredString(
                reauthBody["user_tutorial"]!.AsObject(),
                "introduction_checkpoint"));

        var fixedKey = await protocol.PostEncryptedAsync(
            $"{prefix}/tutorial/introduction_finish",
            ProtocolCrypto.FixedKey,
            new JsonObject { ["checkpoint"] = 20 },
            account.UserId,
            account.AccessToken);
        Assert.Equal(HttpStatusCode.BadRequest, fixedKey.StatusCode);
        Assert.Equal(
            "invalid_crypto_key",
            RequiredString(fixedKey.Envelope["error"]!.AsObject(), "code"));
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task FunctionCheckedPersistsNormalizedTutorialState(string prefix)
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);

        var response = await protocol.PostEncryptedAsync(
            $"{prefix}/tutorial/function_checked",
            session.CryptoKey,
            new JsonObject
            {
                ["function_ids"] = new JsonArray(60, 10, 60)
            },
            session.UserId,
            session.AccessToken,
            session.SessionId);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var responseBody = protocol.DecryptResponseBody(response, session.CryptoKey);
        var tutorial = responseBody["user_tutorial"]!.AsObject();
        Assert.Equal("0", RequiredString(tutorial, "introduction_checkpoint"));
        Assert.Equal(
            new[] { "10", "60" },
            tutorial["checked_function_ids"]!.AsArray()
                .Select(value => value!.GetValue<string>()));

        var reauth = await protocol.PostEncryptedAsync(
            $"{prefix}/user/auth",
            ProtocolCrypto.FixedKey,
            new JsonObject { ["uuid"] = session.DeviceUuid });
        Assert.Equal(HttpStatusCode.OK, reauth.StatusCode);
        var reauthBody = protocol.DecryptResponseBody(reauth, ProtocolCrypto.FixedKey);
        Assert.Equal(
            new[] { "10", "60" },
            reauthBody["user_tutorial"]!["checked_function_ids"]!.AsArray()
                .Select(value => value!.GetValue<string>()));

        var wrongWireName = await protocol.PostEncryptedAsync(
            $"{prefix}/tutorial/function_checked",
            session.CryptoKey,
            new JsonObject { ["functionIds"] = new JsonArray(10) },
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.BadRequest, wrongWireName.StatusCode);
        Assert.Equal(
            "invalid_function_ids",
            RequiredString(wrongWireName.Envelope["error"]!.AsObject(), "code"));

        var withoutSession = await protocol.PostEncryptedAsync(
            $"{prefix}/tutorial/function_checked",
            session.CryptoKey,
            new JsonObject { ["function_ids"] = new JsonArray(10) },
            session.UserId,
            session.AccessToken);
        Assert.Equal(HttpStatusCode.BadRequest, withoutSession.StatusCode);
        Assert.Equal(
            "unauthorized",
            RequiredString(withoutSession.Envelope["error"]!.AsObject(), "code"));
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task GachaTopReturnsFinalMasterTutorialBridgeForAuthenticatedSession(string prefix)
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);

        var response = await protocol.PostEncryptedAsync(
            $"{prefix}/gacha/top",
            session.CryptoKey,
            new JsonObject(),
            session.UserId,
            session.AccessToken,
            session.SessionId);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = protocol.DecryptResponseBody(response, session.CryptoKey);
        var expected = FinalMasterTutorialGachaTopResponse();
        Assert.True(
            JsonNode.DeepEquals(expected, body),
            $"Expected {expected.ToJsonString()} but received {body.ToJsonString()}.");
        Assert.Equal(
            session.UserId,
            RequiredString(response.Envelope["header"]!.AsObject(), "user_id"));

        var withoutSession = await protocol.PostEncryptedAsync(
            $"{prefix}/gacha/top",
            session.CryptoKey,
            new JsonObject(),
            session.UserId,
            session.AccessToken);
        Assert.Equal(HttpStatusCode.BadRequest, withoutSession.StatusCode);
        Assert.Equal(
            "unauthorized",
            RequiredString(withoutSession.Envelope["error"]!.AsObject(), "code"));

        var fixedKey = await protocol.PostEncryptedAsync(
            $"{prefix}/gacha/top",
            ProtocolCrypto.FixedKey,
            new JsonObject(),
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.BadRequest, fixedKey.StatusCode);
        Assert.Equal(
            "invalid_crypto_key",
            RequiredString(fixedKey.Envelope["error"]!.AsObject(), "code"));
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task GachaPlayReturnsTerminalProjectionAndDoesNotReplayTheDraw(string prefix)
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);
        var requestBody = new JsonObject { ["gacha_button_id"] = 4000101 };

        var first = await protocol.PostEncryptedAsync(
            $"{prefix}/gacha/play",
            session.CryptoKey,
            requestBody,
            session.UserId,
            session.AccessToken,
            session.SessionId);

        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        var firstBody = protocol.DecryptResponseBody(first, session.CryptoKey);
        Assert.True(
            JsonNode.DeepEquals(
                FinalMasterTutorialGachaPlayResponse()["prizes"],
                firstBody["prizes"]));
        Assert.Empty(firstBody["gachas"]!.AsArray());
        Assert.Empty(firstBody["user_have_prices"]!.AsArray());
        AssertUserStatusTimes(firstBody["user_status"]!.AsObject());
        Assert.Equal(
            "30",
            RequiredString(firstBody["user_status"]!.AsObject(), "game_phase"));
        Assert.Equal(
            "21",
            RequiredString(firstBody["user_tutorial"]!.AsObject(), "introduction_checkpoint"));

        var replay = await protocol.PostEncryptedAsync(
            $"{prefix}/gacha/play",
            session.CryptoKey,
            new JsonObject { ["gacha_button_id"] = 4000101 },
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        var replayBody = protocol.DecryptResponseBody(replay, session.CryptoKey);
        Assert.Empty(replayBody["prizes"]!.AsArray());
        Assert.Empty(replayBody["gachas"]!.AsArray());
        Assert.Empty(replayBody["user_have_prices"]!.AsArray());
        Assert.Equal(
            "30",
            RequiredString(replayBody["user_status"]!.AsObject(), "game_phase"));
        Assert.Equal(
            "21",
            RequiredString(replayBody["user_tutorial"]!.AsObject(), "introduction_checkpoint"));

        var player = await factory.Services
            .GetRequiredService<IPlayerStore>()
            .GetByUserIdAsync(
                long.Parse(session.UserId, CultureInfo.InvariantCulture),
                CancellationToken.None);
        Assert.NotNull(player);
        Assert.Equal(
            TutorialProgress.CompatibilityPostGachaCheckpoint,
            player!.IntroductionCheckpoint);
        var assets = await factory.Services
            .GetRequiredService<IPlayerAssetReader>()
            .GetAssetsAsync(player.UserId, CancellationToken.None);
        Assert.Equal(6000, assets.FreeCoin);

        var recoveryTop = await protocol.PostEncryptedAsync(
            $"{prefix}/gacha/top",
            session.CryptoKey,
            new JsonObject(),
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.OK, recoveryTop.StatusCode);
        Assert.True(
            JsonNode.DeepEquals(
                FinalMasterTutorialGachaTopResponse(played: true),
                protocol.DecryptResponseBody(recoveryTop, session.CryptoKey)));

        var functionChecked = await protocol.PostEncryptedAsync(
            $"{prefix}/tutorial/function_checked",
            session.CryptoKey,
            new JsonObject { ["function_ids"] = new JsonArray(10) },
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.OK, functionChecked.StatusCode);

        // Function id 10 is TutorialFunctionId.Home in the 7.4.0 client. It
        // must not reopen an already-recovered tutorial gacha.
        var homeCheckedTop = await protocol.PostEncryptedAsync(
            $"{prefix}/gacha/top",
            session.CryptoKey,
            new JsonObject(),
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.OK, homeCheckedTop.StatusCode);
        Assert.True(
            JsonNode.DeepEquals(
                FinalMasterTutorialGachaTopResponse(
                    played: true,
                    exposeExhaustedCatalogue: true),
                protocol.DecryptResponseBody(homeCheckedTop, session.CryptoKey)));
        var exhaustedCatalogue = protocol.DecryptResponseBody(
            homeCheckedTop,
            session.CryptoKey)["gachas"]!.AsArray();
        Assert.Single(exhaustedCatalogue);
        var exhaustedButton = exhaustedCatalogue[0]!["buttons"]!.AsArray()[0]!.AsObject();
        Assert.Equal("0", RequiredString(exhaustedButton, "is_playable"));
        Assert.Equal("1", RequiredString(exhaustedButton, "is_reached_limit"));

        var reauth = await protocol.PostEncryptedAsync(
            $"{prefix}/user/auth",
            ProtocolCrypto.FixedKey,
            new JsonObject { ["uuid"] = session.DeviceUuid });
        Assert.Equal(HttpStatusCode.OK, reauth.StatusCode);
        var repeatedLogin = await protocol.PostEncryptedAsync(
            $"{prefix}/user/login",
            session.CryptoKey,
            new JsonObject(),
            session.UserId,
            RequiredString(reauth.Envelope["header"]!.AsObject(), "access_token"));
        Assert.Equal(HttpStatusCode.OK, repeatedLogin.StatusCode);
        Assert.Equal(
            "30",
            RequiredString(
                protocol.DecryptResponseBody(repeatedLogin, session.CryptoKey)
                    ["user_status"]!
                    .AsObject(),
                "game_phase"));
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task CacheWarmTutorialFinishNineToTwentyUsesBothPrefixes(string prefix)
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var account = await EstablishAccountAsync(protocol, prefix);

        foreach (var checkpoint in new[] { 2, 3, 4, 5, 6, 7, 9 })
        {
            var advance = await protocol.PostEncryptedAsync(
                $"{prefix}/tutorial/introduction_checkpoint",
                account.CryptoKey,
                new JsonObject { ["checkpoint"] = checkpoint },
                account.UserId,
                account.AccessToken);
            Assert.Equal(HttpStatusCode.OK, advance.StatusCode);
        }

        var finish = await protocol.PostEncryptedAsync(
            $"{prefix}/tutorial/introduction_finish",
            account.CryptoKey,
            new JsonObject { ["checkpoint"] = 20 },
            account.UserId,
            account.AccessToken);

        Assert.Equal(HttpStatusCode.OK, finish.StatusCode);
        Assert.Equal(
            "30",
            RequiredString(
                protocol.DecryptResponseBody(finish, account.CryptoKey)
                    ["user_status"]!
                    .AsObject(),
                "game_phase"));
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task GachaTopDoesNotRepublishTutorialGachaAfterReauthentication(string prefix)
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);

        var play = await protocol.PostEncryptedAsync(
            $"{prefix}/gacha/play",
            session.CryptoKey,
            new JsonObject { ["gacha_button_id"] = 4000101 },
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.OK, play.StatusCode);

        var reauth = await protocol.PostEncryptedAsync(
            $"{prefix}/user/auth",
            ProtocolCrypto.FixedKey,
            new JsonObject { ["uuid"] = session.DeviceUuid });
        Assert.Equal(HttpStatusCode.OK, reauth.StatusCode);
        var reauthAccessToken = RequiredString(
            reauth.Envelope["header"]!.AsObject(),
            "access_token");

        var login = await protocol.PostEncryptedAsync(
            $"{prefix}/user/login",
            session.CryptoKey,
            new JsonObject { ["uuid"] = session.DeviceUuid },
            session.UserId,
            reauthAccessToken);
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        var loginBody = protocol.DecryptResponseBody(login, session.CryptoKey);
        var sessionId = RequiredString(loginBody["user_login"]!.AsObject(), "session_id");
        var accessToken = RequiredString(login.Envelope["header"]!.AsObject(), "access_token");

        var top = await protocol.PostEncryptedAsync(
            $"{prefix}/gacha/top",
            session.CryptoKey,
            new JsonObject(),
            session.UserId,
            accessToken,
            sessionId);
        Assert.Equal(HttpStatusCode.OK, top.StatusCode);
        Assert.True(
            JsonNode.DeepEquals(
                FinalMasterTutorialGachaTopResponse(played: true),
                protocol.DecryptResponseBody(top, session.CryptoKey)));
        var topBody = protocol.DecryptResponseBody(top, session.CryptoKey);
        Assert.Empty(topBody["gachas"]!.AsArray());
        Assert.Empty(topBody["user_have_prices"]!.AsArray());
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task RestorationCheckpointSixteenGachaReplayClosesTutorialState(
        string prefix)
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);

        foreach (var checkpoint in new[] { 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16 })
        {
            var advance = await protocol.PostEncryptedAsync(
                $"{prefix}/tutorial/introduction_checkpoint",
                session.CryptoKey,
                new JsonObject { ["checkpoint"] = checkpoint },
                session.UserId,
                session.AccessToken,
                session.SessionId);
            Assert.Equal(HttpStatusCode.OK, advance.StatusCode);
        }

        var firstPlay = await protocol.PostEncryptedAsync(
            $"{prefix}/gacha/play",
            session.CryptoKey,
            new JsonObject { ["gacha_button_id"] = 4000101 },
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.OK, firstPlay.StatusCode);

        var functionChecked = await protocol.PostEncryptedAsync(
            $"{prefix}/tutorial/function_checked",
            session.CryptoKey,
            new JsonObject { ["function_ids"] = new JsonArray(10) },
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.OK, functionChecked.StatusCode);

        var replay = await protocol.PostEncryptedAsync(
            $"{prefix}/gacha/play",
            session.CryptoKey,
            new JsonObject { ["gacha_button_id"] = 4000101 },
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        Assert.Equal(
            10,
            protocol.DecryptResponseBody(firstPlay, session.CryptoKey)["prizes"]!.AsArray().Count);
        Assert.Empty(
            protocol.DecryptResponseBody(replay, session.CryptoKey)["prizes"]!.AsArray());

        var player = await factory.Services
            .GetRequiredService<IPlayerStore>()
            .GetByUserIdAsync(
                long.Parse(session.UserId, CultureInfo.InvariantCulture),
                CancellationToken.None);
        Assert.NotNull(player);
        Assert.Equal(
            TutorialProgress.CompatibilityPostGachaCheckpoint,
            player!.IntroductionCheckpoint);
        Assert.True(player.TutorialGachaPlayed);
        Assert.Contains(10, player.CheckedFunctionIds);
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task RestorationCheckpointTwentyClosesCachedTutorialGacha(
        string prefix)
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);

        foreach (var checkpoint in new[] { 2, 3, 4, 5, 6, 7, 9 })
        {
            var advance = await protocol.PostEncryptedAsync(
                $"{prefix}/tutorial/introduction_checkpoint",
                session.CryptoKey,
                new JsonObject { ["checkpoint"] = checkpoint },
                session.UserId,
                session.AccessToken,
                session.SessionId);
            Assert.Equal(HttpStatusCode.OK, advance.StatusCode);
        }

        var finish = await protocol.PostEncryptedAsync(
            $"{prefix}/tutorial/introduction_finish",
            session.CryptoKey,
            new JsonObject { ["checkpoint"] = 20 },
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.OK, finish.StatusCode);

        var top = await protocol.PostEncryptedAsync(
            $"{prefix}/gacha/top",
            session.CryptoKey,
            new JsonObject(),
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.OK, top.StatusCode);
        Assert.True(
            JsonNode.DeepEquals(
                FinalMasterTutorialGachaTopResponse(played: true),
                protocol.DecryptResponseBody(top, session.CryptoKey)));

        var cachedReplay = await protocol.PostEncryptedAsync(
            $"{prefix}/gacha/play",
            session.CryptoKey,
            new JsonObject { ["gacha_button_id"] = 4000101 },
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.OK, cachedReplay.StatusCode);
        Assert.Empty(
            protocol.DecryptResponseBody(cachedReplay, session.CryptoKey)
                ["prizes"]!
                .AsArray());

        var player = await factory.Services
            .GetRequiredService<IPlayerStore>()
            .GetByUserIdAsync(
                long.Parse(session.UserId, CultureInfo.InvariantCulture),
                CancellationToken.None);
        Assert.NotNull(player);
        Assert.True(player!.TutorialGachaPlayed);
        Assert.Equal(
            TutorialProgress.CompatibilityPostGachaCheckpoint,
            player.IntroductionCheckpoint);
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task UnplayedCheckpointTwentyKeepsTutorialGachaAvailable(string prefix)
    {
        using var compatibilityFactory = factory.WithWebHostBuilder(
            builder => builder.UseSetting("LostFlag:TutorialMode", "CompatibilitySkip"));
        using var client = compatibilityFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);

        var store = compatibilityFactory.Services.GetRequiredService<IPlayerStore>();
        var before = await store.GetByUserIdAsync(
            long.Parse(session.UserId, CultureInfo.InvariantCulture),
            CancellationToken.None);
        Assert.NotNull(before);
        Assert.False(before!.TutorialGachaPlayed);
        Assert.Equal(TutorialProgression.CompatibilityInitialCheckpoint, before.IntroductionCheckpoint);

        var top = await protocol.PostEncryptedAsync(
            $"{prefix}/gacha/top",
            session.CryptoKey,
            new JsonObject(),
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.OK, top.StatusCode);
        Assert.True(
            JsonNode.DeepEquals(
                FinalMasterTutorialGachaTopResponse(),
                protocol.DecryptResponseBody(top, session.CryptoKey)));
        var after = await store.GetByUserIdAsync(
            long.Parse(session.UserId, CultureInfo.InvariantCulture),
            CancellationToken.None);
        Assert.NotNull(after);
        Assert.False(after!.TutorialGachaPlayed);
        Assert.Equal(before.IntroductionCheckpoint, after.IntroductionCheckpoint);
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task GachaPlayRejectsInvalidButtonAndMissingSession(string prefix)
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);

        var missingButton = await protocol.PostEncryptedAsync(
            $"{prefix}/gacha/play",
            session.CryptoKey,
            new JsonObject(),
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.BadRequest, missingButton.StatusCode);
        Assert.Equal(
            "invalid_gacha_button_id",
            RequiredString(missingButton.Envelope["error"]!.AsObject(), "code"));

        var unsupportedButton = await protocol.PostEncryptedAsync(
            $"{prefix}/gacha/play",
            session.CryptoKey,
            new JsonObject { ["gacha_button_id"] = 90001001 },
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.BadRequest, unsupportedButton.StatusCode);
        Assert.Equal(
            "unsupported_gacha_button",
            RequiredString(unsupportedButton.Envelope["error"]!.AsObject(), "code"));

        var withoutSession = await protocol.PostEncryptedAsync(
            $"{prefix}/gacha/play",
            session.CryptoKey,
            new JsonObject { ["gacha_button_id"] = 4000101 },
            session.UserId,
            session.AccessToken);
        Assert.Equal(HttpStatusCode.BadRequest, withoutSession.StatusCode);
        Assert.Equal(
            "unauthorized",
            RequiredString(withoutSession.Envelope["error"]!.AsObject(), "code"));
    }

    [Fact]
    public async Task GachaPlayRejectsRotatedSessionWithoutReturningRotatedAccessToken()
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api");

        var login = await protocol.PostEncryptedAsync(
            "/api/user/login",
            session.CryptoKey,
            new JsonObject(),
            session.UserId,
            session.AccessToken);
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        var rotatedAccessToken = RequiredString(login.Envelope["header"]!.AsObject(), "access_token");

        var response = await protocol.PostEncryptedAsync(
            "/api/gacha/play",
            session.CryptoKey,
            new JsonObject { ["gacha_button_id"] = 4000101 },
            session.UserId,
            session.AccessToken,
            session.SessionId);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(
            "unauthorized",
            RequiredString(response.Envelope["error"]!.AsObject(), "code"));
        var header = response.Envelope["header"]!.AsObject();
        Assert.Equal(
            session.AccessToken,
            RequiredString(header, "access_token"));
        Assert.DoesNotContain(rotatedAccessToken, response.Envelope.ToJsonString());
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task GachaPrizeListReturnsEmptyTutorialProjectionWithoutMutatingPlayer(
        string prefix)
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);
        var store = factory.Services.GetRequiredService<IPlayerStore>();
        var before = await store.GetByUserIdAsync(
            long.Parse(session.UserId, CultureInfo.InvariantCulture),
            CancellationToken.None);

        var response = await protocol.PostEncryptedAsync(
            $"{prefix}/gacha/prize_list",
            session.CryptoKey,
            new JsonObject
            {
                ["user_id"] = int.Parse(session.UserId, CultureInfo.InvariantCulture),
                ["gacha_id"] = 40001
            },
            session.UserId,
            session.AccessToken,
            session.SessionId);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = protocol.DecryptResponseBody(response, session.CryptoKey);
        Assert.Empty(body["box_groups"]!.AsArray());

        var after = await store.GetByUserIdAsync(
            long.Parse(session.UserId, CultureInfo.InvariantCulture),
            CancellationToken.None);
        Assert.NotNull(before);
        Assert.NotNull(after);
        Assert.Equal(before!.IntroductionCheckpoint, after!.IntroductionCheckpoint);
        Assert.Equal(before.TutorialGachaPlayed, after.TutorialGachaPlayed);
    }

    [Fact]
    public async Task GachaPrizeListRejectsMismatchedIdentityAndUnsupportedPool()
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api");

        var mismatchedIdentity = await protocol.PostEncryptedAsync(
            "/api/gacha/prize_list",
            session.CryptoKey,
            new JsonObject
            {
                ["user_id"] = int.Parse(session.UserId, CultureInfo.InvariantCulture) + 1,
                ["gacha_id"] = 40001
            },
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.BadRequest, mismatchedIdentity.StatusCode);
        Assert.Equal(
            "invalid_gacha_prize_list_body",
            RequiredString(mismatchedIdentity.Envelope["error"]!.AsObject(), "code"));

        var unsupportedPool = await protocol.PostEncryptedAsync(
            "/api/gacha/prize_list",
            session.CryptoKey,
            new JsonObject
            {
                ["user_id"] = int.Parse(session.UserId, CultureInfo.InvariantCulture),
                ["gacha_id"] = 40002
            },
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.BadRequest, unsupportedPool.StatusCode);
        Assert.Equal(
            "unsupported_gacha_prize_list",
            RequiredString(unsupportedPool.Envelope["error"]!.AsObject(), "code"));
    }

    [Fact]
    public async Task FixedKeyEncryptsResourcePackagesAndAccountKeyEncryptsPreloadAndHome()
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api0000");

        var resourcePackages = await protocol.PostEncryptedAsync(
            "/api0000/general/resource_packages",
            ProtocolCrypto.FixedKey,
            ResourcePackageRequest(),
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.OK, resourcePackages.StatusCode);
        var resourcePackagesBody = protocol.DecryptResponseBody(resourcePackages, ProtocolCrypto.FixedKey);
        Assert.Equal(
            int.MaxValue.ToString(),
            RequiredString(resourcePackagesBody, "resource_download_url_encrypt_version"));
        Assert.Empty(resourcePackagesBody["packages"]!.AsArray());

        var preload = await protocol.PostEncryptedAsync(
            "/api0000/user/preload",
            session.CryptoKey,
            new JsonObject(),
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.OK, preload.StatusCode);
        var preloadBody = protocol.DecryptResponseBody(preload, session.CryptoKey);
        var preloadStatus = preloadBody["user_status"]!.AsObject();
        Assert.Equal("40", RequiredString(preloadStatus, "stamina"));
        Assert.Equal(
            CompatibilityPlayerDefaults.FavoriteUnitId.ToString(),
            RequiredString(preloadStatus, "favorite_unit_id"));
        Assert.Equal("0", RequiredString(preloadStatus, "is_favorite_unit_promotion"));
        var preloadUnits = preloadBody["user_units"]!.AsArray();
        AssertStarterUnits(preloadUnits);
        Assert.Empty(preloadBody["user_equipments"]!.AsArray());
        Assert.Equal(
            ["101001", "101002", "101003", "201001", "201002", "201003"],
            preloadBody["unlocked_unit_message_ids"]!.AsArray()
                .Select(messageId => messageId!.GetValue<string>()).ToArray());
        Assert.Null(preloadBody["profile"]);
        var latestPurchasePeriod = RequiredString(
            preloadBody,
            "latest_purchase_item_period_start_time");
        Assert.True(
            DateTime.TryParseExact(
                latestPurchasePeriod,
                ProtocolCodec.ServerTimeFormat,
                CultureInfo.InvariantCulture,
                DateTimeStyles.None,
                out _),
            $"preload latest_purchase_item_period_start_time was not parseable: {latestPurchasePeriod}");
        Assert.Equal(session.UserId, RequiredString(preload.Envelope["header"]!.AsObject(), "user_id"));

        var home = await protocol.PostEncryptedAsync(
            "/api0000/user/home",
            session.CryptoKey,
            new JsonObject(),
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.OK, home.StatusCode);
        var homeBody = protocol.DecryptResponseBody(home, session.CryptoKey);
        var homeStatus = homeBody["user_status"]!.AsObject();
        Assert.Equal("1", RequiredString(homeStatus, "rank"));
        Assert.Equal(
            CompatibilityPlayerDefaults.FavoriteUnitId.ToString(),
            RequiredString(homeStatus, "favorite_unit_id"));
        var homeUnits = homeBody["user_units"]!.AsArray();
        AssertStarterUnits(homeUnits);
        Assert.Equal(preloadUnits.ToJsonString(), homeUnits.ToJsonString());
        Assert.Empty(homeBody["user_equipments"]!.AsArray());
        var unlockedUnitMessageIds = homeBody["unlocked_unit_message_ids"]!
            .AsArray()
            .Select(messageId => messageId!.GetValue<string>())
            .ToArray();
        Assert.Equal(
            ["101001", "101002", "101003", "201001", "201002", "201003"],
            unlockedUnitMessageIds);
        Assert.DoesNotContain("101004", unlockedUnitMessageIds);
        Assert.DoesNotContain("201004", unlockedUnitMessageIds);
        var homeSetting = homeBody["user_home_setting"]!.AsObject();
        Assert.Equal(
            HomeCustomizationOptions.VerifiedCompatibilityBackgroundItemId.ToString(),
            RequiredString(homeSetting, "background_id"));
        Assert.Equal(
            HomeCustomizationOptions.VerifiedCompatibilityBgmItemId.ToString(),
            RequiredString(homeSetting, "bgm_id"));

        var reloginAuth = await protocol.PostEncryptedAsync(
            "/api0000/user/auth",
            ProtocolCrypto.FixedKey,
            new JsonObject { ["uuid"] = session.DeviceUuid });
        Assert.Equal(HttpStatusCode.OK, reloginAuth.StatusCode);
        var reloginAuthBody = protocol.DecryptResponseBody(
            reloginAuth,
            ProtocolCrypto.FixedKey);
        Assert.Equal(session.UserId, RequiredString(reloginAuthBody, "user_id"));
        Assert.Equal(session.CryptoKey, RequiredString(reloginAuthBody, "crypto_key"));
        var reloginAccessToken = RequiredString(
            reloginAuth.Envelope["header"]!.AsObject(),
            "access_token");

        var relogin = await protocol.PostEncryptedAsync(
            "/api0000/user/login",
            session.CryptoKey,
            new JsonObject { ["uuid"] = session.DeviceUuid },
            session.UserId,
            reloginAccessToken);
        Assert.Equal(HttpStatusCode.OK, relogin.StatusCode);
        var reloginBody = protocol.DecryptResponseBody(relogin, session.CryptoKey);
        var rotatedAccessToken = RequiredString(
            relogin.Envelope["header"]!.AsObject(),
            "access_token");
        var rotatedSessionId = RequiredString(
            reloginBody["user_login"]!.AsObject(),
            "session_id");

        var reloadedHome = await protocol.PostEncryptedAsync(
            "/api0000/user/home",
            session.CryptoKey,
            new JsonObject(),
            session.UserId,
            rotatedAccessToken,
            rotatedSessionId);
        Assert.Equal(HttpStatusCode.OK, reloadedHome.StatusCode);
        var reloadedHomeBody = protocol.DecryptResponseBody(reloadedHome, session.CryptoKey);
        Assert.Equal(
            homeUnits.ToJsonString(),
            reloadedHomeBody["user_units"]!.ToJsonString());
        Assert.Empty(reloadedHomeBody["user_equipments"]!.AsArray());
        Assert.Equal(
            CompatibilityPlayerDefaults.FavoriteUnitId.ToString(),
            RequiredString(
                reloadedHomeBody["user_status"]!.AsObject(),
                "favorite_unit_id"));
        Assert.Equal(
            homeSetting.ToJsonString(),
            reloadedHomeBody["user_home_setting"]!.ToJsonString());
    }

    [Fact]
    public async Task ApiPreloadPublishesNativeDisplayCapsWithoutChangingStamina()
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api");

        var preload = await protocol.PostEncryptedAsync(
            "/api/user/preload",
            session.CryptoKey,
            new JsonObject(),
            session.UserId,
            session.AccessToken,
            session.SessionId);

        Assert.Equal(HttpStatusCode.OK, preload.StatusCode);
        var preloadBody = protocol.DecryptResponseBody(preload, session.CryptoKey);
        AssertNativeDisplayCaps(preloadBody["game_settings"]!.AsArray());
        Assert.Equal("40", RequiredString(preloadBody["user_status"]!.AsObject(), "stamina"));
    }

    [Fact]
    public async Task Api0000PreloadAppendsNativeDisplayCapsToEnabledExpeditionSetting()
    {
        using var configuredFactory = factory.WithWebHostBuilder(
            builder => builder.UseSetting(
                "Expedition:EnablePermanentBeforeExpeditionProjection",
                "true"));
        using var client = configuredFactory.CreateClient();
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
        var preloadBody = protocol.DecryptResponseBody(preload, session.CryptoKey);
        var gameSettings = preloadBody["game_settings"]!.AsArray();
        AssertNativeDisplayCaps(gameSettings);
        var expeditionSlot = Assert.IsType<JsonObject>(Assert.Single(
            gameSettings,
            setting =>
                RequiredString(Assert.IsType<JsonObject>(setting), "key_category") ==
                "max_num_expedition_request"));
        Assert.Equal("3001", RequiredString(expeditionSlot, "id"));
        Assert.Equal("0", RequiredString(expeditionSlot, "key_id"));
        Assert.Equal(
            ExpeditionOptions.PermanentRequestSlotCount.ToString(CultureInfo.InvariantCulture),
            RequiredString(expeditionSlot, "value"));
        Assert.Equal("40", RequiredString(preloadBody["user_status"]!.AsObject(), "stamina"));
    }

    [Fact]
    public async Task InMemoryGrowthEquipmentGrantProjectsThroughPreloadAndHome()
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api");
        var userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);
        var assets = factory.Services.GetRequiredService<IPlayerAssetTransactionStore>();
        var growthReader = factory.Services.GetRequiredService<IPlayerGrowthEquipmentReader>();
        Assert.Same(assets, growthReader);

        var result = await assets.TransactAsync(
            new PlayerAssetTransactionCommand(
                userId,
                $"growth-projection:{userId}",
                $"growth-projection-request:{userId}",
                "growth_equipment_projection_test",
                33_001,
                [new PlayerAssetMutation(
                    PlayerAssetPolicy.GrowthEquipmentAssortmentType,
                    33_001,
                    2)],
                "{\"result\":\"stored\"}",
                DateTimeOffset.UtcNow),
            CancellationToken.None);
        Assert.Equal(PlayerAssetTransactionStatus.Completed, result.Status);

        foreach (var route in new[] { "/api/user/preload", "/api/user/home" })
        {
            var response = await protocol.PostEncryptedAsync(
                route,
                session.CryptoKey,
                new JsonObject(),
                session.UserId,
                session.AccessToken,
                session.SessionId);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var equipment = Assert.Single(
                protocol.DecryptResponseBody(response, session.CryptoKey)
                    ["user_growth_equipments"]!.AsArray())!.AsObject();
            Assert.Equal("33001", RequiredString(equipment, "equipment_id"));
            Assert.Equal("2", RequiredString(equipment, "num"));
        }

        var consumed = await assets.TransactAsync(
            new PlayerAssetTransactionCommand(
                userId,
                $"growth-projection-consume:{userId}",
                $"growth-projection-consume-request:{userId}",
                "growth_equipment_projection_test",
                33_001,
                [new PlayerAssetMutation(
                    PlayerAssetPolicy.GrowthEquipmentAssortmentType,
                    33_001,
                    -2)],
                "{\"result\":\"stored\"}",
                DateTimeOffset.UtcNow),
            CancellationToken.None);
        Assert.Equal(PlayerAssetTransactionStatus.Completed, consumed.Status);

        foreach (var route in new[] { "/api/user/preload", "/api/user/home" })
        {
            var response = await protocol.PostEncryptedAsync(
                route,
                session.CryptoKey,
                new JsonObject(),
                session.UserId,
                session.AccessToken,
                session.SessionId);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var equipment = Assert.Single(
                protocol.DecryptResponseBody(response, session.CryptoKey)
                    ["user_growth_equipments"]!.AsArray())!.AsObject();
            Assert.Equal("33001", RequiredString(equipment, "equipment_id"));
            Assert.Equal("0", RequiredString(equipment, "num"));
        }
    }

    [Fact]
    public async Task ResourcePackagesUseFixedKeyReturnDiffAndServeVersionedPack()
    {
        using var client = resourceFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api");

        var unauthenticated = await protocol.PostEncryptedAsync(
            "/api/general/resource_packages",
            ProtocolCrypto.FixedKey,
            ResourcePackageRequest());
        Assert.Equal(HttpStatusCode.BadRequest, unauthenticated.StatusCode);
        Assert.Equal(
            "invalid_user",
            RequiredString(unauthenticated.Envelope["error"]!.AsObject(), "code"));

        var initial = await protocol.PostEncryptedAsync(
            "/api/general/resource_packages",
            ProtocolCrypto.FixedKey,
            ResourcePackageRequest(),
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.OK, initial.StatusCode);
        var initialBody = protocol.DecryptResponseBody(initial, ProtocolCrypto.FixedKey);
        Assert.Equal("1.0.0", RequiredString(initialBody, "product_version"));
        Assert.Equal("7.4.0", RequiredString(initialBody, "client_version"));
        Assert.Equal("1", RequiredString(initialBody, "resource_version"));
        Assert.Equal(
            "lf-p9e-zh-Hans-v1",
            RequiredString(initialBody, "translation_revision"));
        var packages = initialBody["packages"]!.AsArray();
        var package = Assert.Single(packages)!.AsObject();
        Assert.Equal(ResourceCatalogFactory.PackageFileName, RequiredString(package, "file_name"));
        Assert.Equal(ResourceCatalogFactory.PackageVersion, RequiredString(package, "package_version"));
        Assert.Equal(resourceFactory.PackageHash, RequiredString(package, "file_hash"));
        Assert.Equal(resourceFactory.PackageBytes.Length.ToString(), RequiredString(package, "file_size"));
        Assert.Equal(
            int.MaxValue.ToString(),
            RequiredString(initialBody, "resource_download_url_encrypt_version"));

        var downloaded = await client.GetAsync(ResourceCatalogFactory.PackageRoute);
        Assert.Equal(HttpStatusCode.OK, downloaded.StatusCode);
        Assert.Equal(resourceFactory.PackageBytes.Length, downloaded.Content.Headers.ContentLength);
        Assert.Equal(resourceFactory.PackageBytes, await downloaded.Content.ReadAsByteArrayAsync());

        var installed = await protocol.PostEncryptedAsync(
            "/api/general/resource_packages",
            ProtocolCrypto.FixedKey,
            ResourcePackageRequest(new JsonObject
            {
                [ResourceCatalogFactory.PackageFileName] =
                    ResourceCatalogFactory.PackageVersion
            }),
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.OK, installed.StatusCode);
        Assert.Empty(
            protocol.DecryptResponseBody(installed, ProtocolCrypto.FixedKey)["packages"]!.AsArray());

        var legacyInstalled = await protocol.PostEncryptedAsync(
            "/api/general/resource_packages",
            ProtocolCrypto.FixedKey,
            ResourcePackageRequest(new JsonObject
            {
                [ResourceCatalogFactory.PackageFileName] = new JsonObject
                {
                    ["package_version"] = ResourceCatalogFactory.PackageVersion,
                    ["file_hash"] = resourceFactory.PackageHash
                }
            }),
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.OK, legacyInstalled.StatusCode);
        Assert.Empty(
            protocol.DecryptResponseBody(
                legacyInstalled,
                ProtocolCrypto.FixedKey)["packages"]!.AsArray());

        var staleLegacyInstalled = await protocol.PostEncryptedAsync(
            "/api/general/resource_packages",
            ProtocolCrypto.FixedKey,
            ResourcePackageRequest(new JsonObject
            {
                [ResourceCatalogFactory.PackageFileName] = new JsonObject
                {
                    ["package_version"] = ResourceCatalogFactory.PackageVersion,
                    ["file_hash"] = new string('0', resourceFactory.PackageHash.Length)
                }
            }),
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.OK, staleLegacyInstalled.StatusCode);
        Assert.Single(
            protocol.DecryptResponseBody(
                staleLegacyInstalled,
                ProtocolCrypto.FixedKey)["packages"]!.AsArray());

        var sessionKeyRequest = await protocol.PostEncryptedAsync(
            "/api/general/resource_packages",
            session.CryptoKey,
            ResourcePackageRequest(),
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.BadRequest, sessionKeyRequest.StatusCode);
        Assert.Equal(
            "invalid_crypto_key",
            RequiredString(sessionKeyRequest.Envelope["error"]!.AsObject(), "code"));
    }

    [Fact]
    public async Task ResourcePackagesAcceptVerifiedClientRuntimeRequestShape()
    {
        using var client = resourceFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var account = await EstablishAccountAsync(protocol, "/api0000");
        var requestBody = new JsonObject
        {
            ["user_id"] = long.Parse(account.UserId),
            ["uuid"] = $"runtime-resource-{Guid.NewGuid():N}",
            ["package_type_ids"] = new JsonArray
            {
                new JsonObject { ["type"] = 1 }
            },
            ["package_versions"] = new JsonObject()
        };

        var response = await protocol.PostEncryptedAsync(
            "/api0000/general/resource_packages",
            ProtocolCrypto.FixedKey,
            requestBody,
            account.UserId,
            account.AccessToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var responseBody = protocol.DecryptResponseBody(response, ProtocolCrypto.FixedKey);
        var package = Assert.Single(responseBody["packages"]!.AsArray())!.AsObject();
        Assert.Equal(ResourceCatalogFactory.PackageFileName, RequiredString(package, "file_name"));

        requestBody["package_versions"] = new JsonObject
        {
            [ResourceCatalogFactory.PackageFileName] = ResourceCatalogFactory.PackageVersion
        };
        var installedResponse = await protocol.PostEncryptedAsync(
            "/api0000/general/resource_packages",
            ProtocolCrypto.FixedKey,
            requestBody,
            account.UserId,
            account.AccessToken);

        Assert.Equal(HttpStatusCode.OK, installedResponse.StatusCode);
        Assert.Empty(
            protocol.DecryptResponseBody(
                installedResponse,
                ProtocolCrypto.FixedKey)["packages"]!.AsArray());
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task ResourcePackagesAcceptNativeGroupedPackageIds(
        string prefix)
    {
        using var client = resourceFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);

        var available = await protocol.PostEncryptedAsync(
            $"{prefix}/general/resource_packages",
            ProtocolCrypto.FixedKey,
            new JsonObject
            {
                ["package_type_ids"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["package_type"] = 1,
                        ["package_type_ids"] = new JsonArray(0)
                    }
                },
                ["package_versions"] = new JsonObject()
            },
            session.UserId,
            session.AccessToken,
            session.SessionId);

        Assert.Equal(HttpStatusCode.OK, available.StatusCode);
        Assert.Single(
            protocol.DecryptResponseBody(
                available,
                ProtocolCrypto.FixedKey)["packages"]!.AsArray());

        var unavailableStoryVoice = await protocol.PostEncryptedAsync(
            $"{prefix}/general/resource_packages",
            ProtocolCrypto.FixedKey,
            new JsonObject
            {
                ["package_type_ids"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["package_type"] = 2,
                        ["package_type_ids"] = new JsonArray(10000011)
                    }
                },
                ["package_versions"] = new JsonObject()
            },
            session.UserId,
            session.AccessToken,
            session.SessionId);

        Assert.Equal(HttpStatusCode.OK, unavailableStoryVoice.StatusCode);
        Assert.Empty(
            protocol.DecryptResponseBody(
                unavailableStoryVoice,
                ProtocolCrypto.FixedKey)["packages"]!.AsArray());
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task ResourcePackagesHonorNativeChapterVoiceIds(string prefix)
    {
        using var client = resourceFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);
        foreach (var episodeId in new[] { 10010001, 10010017, 10020036 })
        {
            var response = await protocol.PostEncryptedAsync(
                $"{prefix}/general/resource_packages",
                ProtocolCrypto.FixedKey,
                new JsonObject
                {
                    ["package_type_ids"] = new JsonArray(
                        new JsonObject { ["type"] = 2, ["ids"] = new JsonArray(episodeId) }),
                    ["package_versions"] = new JsonObject()
                },
                session.UserId, session.AccessToken, session.SessionId);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Empty(protocol.DecryptResponseBody(response, ProtocolCrypto.FixedKey)
                ["packages"]!.AsArray());
        }
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task ResourcePackagesRejectMalformedFilterShapes(
        string prefix)
    {
        using var client = resourceFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);

        var malformedBodies = new[]
        {
            new JsonObject
            {
                ["resourceRequest"] = 2,
                ["package_versions"] = new JsonObject()
            },
            new JsonObject
            {
                ["resourceRequest"] = new JsonObject
                {
                    ["package_type"] = new JsonObject(),
                    ["package_type_ids"] = new JsonArray()
                },
                ["package_versions"] = new JsonObject()
            },
            new JsonObject
            {
                ["package_type_ids"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["package_type"] = new JsonObject(),
                        ["package_type_ids"] = new JsonArray()
                    }
                },
                ["package_versions"] = new JsonObject()
            },
            new JsonObject
            {
                ["package_type_ids"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["package_type"] = 2,
                        ["package_type_ids"] = 10000011
                    }
                },
                ["package_versions"] = new JsonObject()
            },
            new JsonObject
            {
                ["package_type_ids"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["package_type"] = 2,
                        ["package_type_ids"] = new JsonArray(new JsonObject())
                    }
                },
                ["package_versions"] = new JsonObject()
            }
        };

        foreach (var malformedBody in malformedBodies)
        {
            var response = await protocol.PostEncryptedAsync(
                $"{prefix}/general/resource_packages",
                ProtocolCrypto.FixedKey,
                malformedBody,
                session.UserId,
                session.AccessToken,
                session.SessionId);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Equal(
                "invalid_resource_request",
                RequiredString(response.Envelope["error"]!.AsObject(), "code"));
        }
    }

    [Fact]
    public async Task ResourcePackagesAcceptEncryptedEnvelopeOverDefaultLimit()
    {
        using var client = resourceFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api");
        var requestBody = ResourcePackageRequest();
        requestBody["ignored_padding"] = new string(
            'x',
            ProtocolCodec.DefaultMaxRequestBodyBytes);

        var requestEnvelope = protocol.BuildEncryptedEnvelope(
            ProtocolCrypto.FixedKey,
            requestBody,
            session.UserId,
            session.AccessToken,
            session.SessionId);
        var serializedEnvelope = requestEnvelope.ToJsonString();
        var envelopeBytes = Encoding.UTF8.GetByteCount(serializedEnvelope);
        Assert.InRange(
            envelopeBytes,
            ProtocolCodec.DefaultMaxRequestBodyBytes + 1,
            ProtocolCodec.ResourcePackagesMaxRequestBodyBytes - 1);

        using var content = new StringContent(
            serializedEnvelope,
            Encoding.UTF8,
            "application/json");
        using var response = await client.PostAsync(
            "/api/general/resource_packages",
            content);
        var responseEnvelope = JsonNode.Parse(
            await response.Content.ReadAsStringAsync())!.AsObject();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var responseBody = protocol.DecryptResponseBody(
            new ProtocolHttpResponse(response.StatusCode, responseEnvelope),
            ProtocolCrypto.FixedKey);
        Assert.Single(responseBody["packages"]!.AsArray());
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task ResourcePackagesRejectEnvelopeOverResourceLimit(string prefix)
    {
        using var client = resourceFactory.CreateClient();
        using var content = new StringContent(
            new string('x', ProtocolCodec.ResourcePackagesMaxRequestBodyBytes + 1),
            Encoding.UTF8,
            "application/x-www-form-urlencoded");

        var response = await client.PostAsync(
            $"{prefix}/general/resource_packages",
            content);
        var envelope = JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsObject();

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("request_too_large", RequiredString(envelope["error"]!.AsObject(), "code"));
    }

    [Fact]
    public async Task ResourcePackagesRejectExcessiveCollectionSizes()
    {
        using var client = resourceFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api");
        var excessiveIds = new JsonArray();
        for (var index = 0; index <= ResourcePackageService.MaxPackageTypeIds; index++)
        {
            excessiveIds.Add(index);
        }

        var excessiveIdRequest = ResourcePackageRequest();
        excessiveIdRequest["resourceRequest"]!["package_type_ids"] = excessiveIds;
        var excessiveIdResponse = await protocol.PostEncryptedAsync(
            "/api/general/resource_packages",
            ProtocolCrypto.FixedKey,
            excessiveIdRequest,
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.BadRequest, excessiveIdResponse.StatusCode);
        Assert.Equal(
            "invalid_resource_request",
            RequiredString(excessiveIdResponse.Envelope["error"]!.AsObject(), "code"));

        var excessiveNativeIds = new JsonArray();
        for (var index = 0; index <= ResourcePackageService.MaxPackageTypeIds; index++)
        {
            excessiveNativeIds.Add(index);
        }

        var excessiveNativeResponse = await protocol.PostEncryptedAsync(
            "/api/general/resource_packages",
            ProtocolCrypto.FixedKey,
            new JsonObject
            {
                ["package_type_ids"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["package_type"] = 2,
                        ["package_type_ids"] = excessiveNativeIds
                    }
                },
                ["package_versions"] = new JsonObject()
            },
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.BadRequest, excessiveNativeResponse.StatusCode);
        Assert.Equal(
            "invalid_resource_request",
            RequiredString(excessiveNativeResponse.Envelope["error"]!.AsObject(), "code"));

        var excessiveVersions = new JsonObject();
        for (var index = 0; index <= ResourcePackageService.MaxInstalledPackages; index++)
        {
            excessiveVersions[$"unused-{index}"] = null;
        }

        var excessiveVersionResponse = await protocol.PostEncryptedAsync(
            "/api/general/resource_packages",
            ProtocolCrypto.FixedKey,
            ResourcePackageRequest(excessiveVersions),
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.BadRequest, excessiveVersionResponse.StatusCode);
        Assert.Equal(
            "invalid_resource_request",
            RequiredString(excessiveVersionResponse.Envelope["error"]!.AsObject(), "code"));
    }

    [Fact]
    public async Task ResourceCdnSupportsHeadRangesEtagsAndRejectsUnindexedPaths()
    {
        using var client = resourceFactory.CreateClient();

        using var headRequest = new HttpRequestMessage(
            HttpMethod.Head,
            ResourceCatalogFactory.PackageRoute);
        using var head = await client.SendAsync(headRequest);
        Assert.Equal(HttpStatusCode.OK, head.StatusCode);
        Assert.Equal(resourceFactory.PackageBytes.Length, head.Content.Headers.ContentLength);
        Assert.Empty(await head.Content.ReadAsByteArrayAsync());
        Assert.Equal(
            $"\"sha512-{resourceFactory.PackageHash}\"",
            head.Headers.ETag?.Tag);
        Assert.Equal("bytes", Assert.Single(head.Headers.AcceptRanges));

        using var rangeRequest = new HttpRequestMessage(
            HttpMethod.Get,
            ResourceCatalogFactory.PackageRoute);
        rangeRequest.Headers.Range = new RangeHeaderValue(0, 3);
        using var range = await client.SendAsync(rangeRequest);
        Assert.Equal(HttpStatusCode.PartialContent, range.StatusCode);
        Assert.Equal(
            resourceFactory.PackageBytes[..4],
            await range.Content.ReadAsByteArrayAsync());

        var opaque = await client.GetAsync(ResourceCatalogFactory.StoragePackageRoute);
        Assert.Equal(HttpStatusCode.OK, opaque.StatusCode);
        Assert.Equal(
            resourceFactory.PackageBytes,
            await opaque.Content.ReadAsByteArrayAsync());

        using var opaqueHeadRequest = new HttpRequestMessage(
            HttpMethod.Head,
            ResourceCatalogFactory.StoragePackageRoute);
        using var opaqueHead = await client.SendAsync(opaqueHeadRequest);
        Assert.Equal(HttpStatusCode.OK, opaqueHead.StatusCode);
        Assert.Equal(resourceFactory.PackageBytes.Length, opaqueHead.Content.Headers.ContentLength);
        Assert.Empty(await opaqueHead.Content.ReadAsByteArrayAsync());

        using var opaqueRangeRequest = new HttpRequestMessage(
            HttpMethod.Get,
            ResourceCatalogFactory.StoragePackageRoute);
        opaqueRangeRequest.Headers.Range = new RangeHeaderValue(1, 4);
        using var opaqueRange = await client.SendAsync(opaqueRangeRequest);
        Assert.Equal(HttpStatusCode.PartialContent, opaqueRange.StatusCode);
        Assert.Equal(
            resourceFactory.PackageBytes[1..5],
            await opaqueRange.Content.ReadAsByteArrayAsync());

        using var invalidRangeRequest = new HttpRequestMessage(
            HttpMethod.Get,
            ResourceCatalogFactory.PackageRoute);
        invalidRangeRequest.Headers.Range =
            new RangeHeaderValue(resourceFactory.PackageBytes.Length + 10, null);
        using var invalidRange = await client.SendAsync(invalidRangeRequest);
        Assert.Equal(HttpStatusCode.RequestedRangeNotSatisfiable, invalidRange.StatusCode);

        using var conditionalRequest = new HttpRequestMessage(
            HttpMethod.Get,
            ResourceCatalogFactory.PackageRoute);
        conditionalRequest.Headers.IfNoneMatch.Add(
            new EntityTagHeaderValue($"\"sha512-{resourceFactory.PackageHash}\""));
        using var conditional = await client.SendAsync(conditionalRequest);
        Assert.Equal(HttpStatusCode.NotModified, conditional.StatusCode);

        Assert.Equal(
            HttpStatusCode.NotFound,
            (await client.GetAsync("/resources/opaque/unindexed.pack")).StatusCode);
        Assert.Equal(
            HttpStatusCode.NotFound,
            (await client.GetAsync("/resources/%2e%2e/opaque/unindexed.pack")).StatusCode);
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task BothApiPrefixesAcceptEncryptedStartupRequests(string prefix)
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);

        var response = await protocol.PostEncryptedAsync(
            $"{prefix}/general/startup",
            ProtocolCrypto.FixedKey,
            new JsonObject());

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.NotNull(protocol.DecryptResponseBody(response, ProtocolCrypto.FixedKey)["versioned_setting"]);
    }

    [Fact]
    public async Task InvalidEncryptedHashReturnsBadRequest()
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);

        var response = await protocol.PostEncryptedAsync(
            "/api0000/general/startup",
            ProtocolCrypto.FixedKey,
            new JsonObject(),
            suppliedHash: "not-the-ciphertext-hash");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("invalid_hash", RequiredString(response.Envelope["error"]!.AsObject(), "code"));
    }

    [Fact]
    public async Task MalformedBase64ReturnsProtocolError()
    {
        using var client = factory.CreateClient();
        var crypto = new ProtocolCrypto(TestMessageCipher.Instance);
        const string malformedCiphertext = "%%%";
        var payload = new JsonObject
        {
            ["header"] = new JsonObject
            {
                ["app_version"] = "7.4.0",
                ["res_version"] = "7.4.0-local",
                ["device_type"] = "1",
                ["crypto_key"] = ProtocolCrypto.FixedKey,
                ["hash"] = crypto.ComputeHash(malformedCiphertext)
            },
            ["body"] = malformedCiphertext
        };

        var response = await client.PostAsJsonAsync("/api/general/startup", payload);
        var envelope = JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsObject();

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("invalid_ciphertext", RequiredString(envelope["error"]!.AsObject(), "code"));
    }

    [Fact]
    public async Task LoginRejectsAnotherAccountsAccessToken()
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var first = await protocol.PostEncryptedAsync(
            "/api/user/auth",
            ProtocolCrypto.FixedKey,
            new JsonObject { ["uuid"] = $"first-{Guid.NewGuid():N}" });
        var second = await protocol.PostEncryptedAsync(
            "/api/user/auth",
            ProtocolCrypto.FixedKey,
            new JsonObject { ["uuid"] = $"second-{Guid.NewGuid():N}" });
        var firstBody = protocol.DecryptResponseBody(first, ProtocolCrypto.FixedKey);

        var response = await protocol.PostEncryptedAsync(
            "/api/user/login",
            ProtocolCrypto.FixedKey,
            new JsonObject(),
            RequiredString(firstBody, "user_id"),
            RequiredString(second.Envelope["header"]!.AsObject(), "access_token"));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("unauthorized", RequiredString(response.Envelope["error"]!.AsObject(), "code"));
    }

    [Fact]
    public async Task LoginRejectsFixedKeyWithValidAccountCredentials()
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var account = await EstablishAccountAsync(protocol, "/api");

        var response = await protocol.PostEncryptedAsync(
            "/api/user/login",
            ProtocolCrypto.FixedKey,
            new JsonObject(),
            account.UserId,
            account.AccessToken);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(
            "invalid_crypto_key",
            RequiredString(response.Envelope["error"]!.AsObject(), "code"));
    }

    [Fact]
    public async Task NumericHeaderScalarsAreNormalizedForEncryptedRequests()
    {
        using var client = factory.CreateClient();
        var crypto = new ProtocolCrypto(TestMessageCipher.Instance);
        var ciphertext = crypto.Encrypt(new JsonObject().ToJsonString(), ProtocolCrypto.FixedKey);
        var payload = new JsonObject
        {
            ["header"] = new JsonObject
            {
                ["app_version"] = 740,
                ["res_version"] = 0,
                ["device_type"] = 2,
                ["crypto_key"] = ProtocolCrypto.FixedKey,
                ["hash"] = crypto.ComputeHash(ciphertext)
            },
            ["body"] = ciphertext
        };

        var response = await client.PostAsJsonAsync("/api/general/startup", payload);
        var envelope = JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsObject();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("0", RequiredString(envelope["header"]!.AsObject(), "res_version"));
    }

    [Fact]
    public async Task UninitializedResourceVersionReceivesConfiguredVersion()
    {
        using var client = factory.CreateClient();
        var crypto = new ProtocolCrypto(TestMessageCipher.Instance);
        var ciphertext = crypto.Encrypt(new JsonObject().ToJsonString(), ProtocolCrypto.FixedKey);
        var payload = new JsonObject
        {
            ["header"] = new JsonObject
            {
                ["app_version"] = "7.4.0",
                ["res_version"] = "-1",
                ["device_type"] = 2,
                ["crypto_key"] = ProtocolCrypto.FixedKey,
                ["hash"] = crypto.ComputeHash(ciphertext)
            },
            ["body"] = ciphertext
        };

        var response = await client.PostAsJsonAsync("/api/general/startup", payload);
        var envelope = JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsObject();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(
            "7.4.0-local",
            RequiredString(envelope["header"]!.AsObject(), "res_version"));
    }

    [Fact]
    public async Task StaleNumericResourceVersionMigratesToConfiguredVersion()
    {
        using var configuredFactory = factory.WithWebHostBuilder(
            builder => builder.UseSetting("LostFlag:ResourceVersion", "1"));
        using var client = configuredFactory.CreateClient();
        var crypto = new ProtocolCrypto(TestMessageCipher.Instance);
        var ciphertext = crypto.Encrypt(new JsonObject().ToJsonString(), ProtocolCrypto.FixedKey);
        var payload = new JsonObject
        {
            ["header"] = new JsonObject
            {
                ["app_version"] = "7.4.0",
                ["res_version"] = "9005",
                ["device_type"] = 2,
                ["crypto_key"] = ProtocolCrypto.FixedKey,
                ["hash"] = crypto.ComputeHash(ciphertext)
            },
            ["body"] = ciphertext
        };

        var response = await client.PostAsJsonAsync("/api/general/startup", payload);
        var envelope = JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsObject();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(
            "1",
            RequiredString(envelope["header"]!.AsObject(), "res_version"));
    }

    [Fact]
    public async Task PendingProjectResourceVersionReceivesConfiguredVersion()
    {
        using var configuredFactory = factory.WithWebHostBuilder(
            builder => builder.UseSetting("LostFlag:ResourceVersion", "1"));
        using var client = configuredFactory.CreateClient();
        var crypto = new ProtocolCrypto(TestMessageCipher.Instance);
        var ciphertext = crypto.Encrypt(new JsonObject().ToJsonString(), ProtocolCrypto.FixedKey);
        var payload = new JsonObject
        {
            ["header"] = new JsonObject
            {
                ["app_version"] = "7.4.0",
                ["res_version"] = "0",
                ["device_type"] = 2,
                ["crypto_key"] = ProtocolCrypto.FixedKey,
                ["hash"] = crypto.ComputeHash(ciphertext)
            },
            ["body"] = ciphertext
        };

        var response = await client.PostAsJsonAsync("/api/general/startup", payload);
        var envelope = JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsObject();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(
            "1",
            RequiredString(envelope["header"]!.AsObject(), "res_version"));
    }

    [Fact]
    public async Task ConfiguredCompatibilityClockIsUsedForSuccessAndErrorHeaders()
    {
        using var configuredFactory = factory.WithWebHostBuilder(
            builder =>
            {
                builder.UseSetting(
                    "LostFlag:CompatibilityServerTime",
                    "2026-04-22T12:34:56+09:00");
                builder.UseSetting("LostFlag:ServerTimeType", "2");
            });
        using var client = configuredFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);

        var success = await protocol.PostEncryptedAsync(
            "/api0000/general/startup",
            ProtocolCrypto.FixedKey,
            new JsonObject());
        var error = await protocol.PostEncryptedAsync(
            "/api0000/general/startup",
            ProtocolCrypto.FixedKey,
            new JsonObject(),
            suppliedHash: "not-the-ciphertext-hash");

        Assert.Equal(HttpStatusCode.OK, success.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, error.StatusCode);
        Assert.Equal(
            "invalid_hash",
            RequiredString(error.Envelope["error"]!.AsObject(), "code"));

        foreach (var envelope in new[] { success.Envelope, error.Envelope })
        {
            var header = envelope["header"]!.AsObject();
            Assert.Equal(
                "2026-04-22 12:34:56",
                RequiredString(header, "server_time"));
            Assert.Equal("2", RequiredString(header, "server_time_type"));
        }
    }

    [Fact]
    public async Task StructuredHeaderValueReturnsProtocolError()
    {
        using var client = factory.CreateClient();
        var payload = new JsonObject
        {
            ["header"] = new JsonObject
            {
                ["app_version"] = new JsonArray(7, 4, 0),
                ["device_type"] = 1
            },
            ["body"] = new JsonObject()
        };

        var response = await client.PostAsJsonAsync("/api/general/startup", payload);
        var envelope = JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsObject();

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("invalid_header", RequiredString(envelope["error"]!.AsObject(), "code"));
    }

    [Fact]
    public async Task PlaintextProbeAcceptsPostWwwFormContentTypeInDevelopment()
    {
        using var client = factory.CreateClient();
        var payload = new JsonObject
        {
            ["header"] = new JsonObject
            {
                ["app_version"] = "7.4.0",
                ["res_version"] = "archive-current",
                ["device_type"] = "1"
            },
            ["body"] = new JsonObject()
        };
        using var content = new StringContent(
            payload.ToJsonString(),
            Encoding.UTF8,
            "application/x-www-form-urlencoded");

        var response = await client.PostAsync("/api/general/startup", content);
        var envelope = JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsObject();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.NotNull(envelope["body"]!["versioned_setting"]);
        Assert.Equal(
            "archive-current",
            RequiredString(envelope["header"]!.AsObject(), "res_version"));
    }

    [Fact]
    public async Task OversizedRequestReturnsProtocolError()
    {
        using var client = factory.CreateClient();
        using var content = new StringContent(
            new string('x', 1024 * 1024 + 1),
            Encoding.UTF8,
            "application/x-www-form-urlencoded");

        var response = await client.PostAsync("/api/general/startup", content);
        var envelope = JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsObject();

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("request_too_large", RequiredString(envelope["error"]!.AsObject(), "code"));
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
            userId: account.UserId,
            accessToken: account.AccessToken);
        Assert.Equal(HttpStatusCode.OK, create.StatusCode);

        var login = await protocol.PostEncryptedAsync(
            $"{prefix}/user/login",
            account.CryptoKey,
            new JsonObject { ["uuid"] = account.DeviceUuid },
            userId: account.UserId,
            accessToken: account.AccessToken);
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        var loginBody = protocol.DecryptResponseBody(login, account.CryptoKey);

        return new SessionCredentials(
            account.UserId,
            account.CryptoKey,
            RequiredString(login.Envelope["header"]!.AsObject(), "access_token"),
            RequiredString(loginBody["user_login"]!.AsObject(), "session_id"),
            account.DeviceUuid);
    }

    private static async Task<AccountCredentials> EstablishAccountAsync(
        ProtocolTestClient protocol,
        string prefix)
    {
        var uuid = $"test-account-{Guid.NewGuid():N}";
        var auth = await protocol.PostEncryptedAsync(
            $"{prefix}/user/auth",
            ProtocolCrypto.FixedKey,
            new JsonObject { ["uuid"] = uuid });
        Assert.Equal(HttpStatusCode.OK, auth.StatusCode);
        var authBody = protocol.DecryptResponseBody(auth, ProtocolCrypto.FixedKey);
        var userId = RequiredString(authBody, "user_id");
        var cryptoKey = RequiredString(authBody, "crypto_key");
        var accessToken = RequiredString(auth.Envelope["header"]!.AsObject(), "access_token");

        return new AccountCredentials(
            userId,
            cryptoKey,
            accessToken,
            uuid);
    }

    private static JsonObject ResourcePackageRequest(JsonObject? versions = null)
    {
        return new JsonObject
        {
            ["resourceRequest"] = new JsonObject
            {
                ["package_type"] = 1,
                ["package_type_ids"] = new JsonArray()
            },
            ["package_versions"] = versions ?? new JsonObject()
        };
    }

    private static JsonObject FinalMasterTutorialGachaTopResponse(
        bool played = false,
        bool exposeExhaustedCatalogue = false)
    {
        var prices = new JsonArray();
        if (!played)
        {
            prices.Add(
                new JsonObject
                {
                    ["any_type"] = "2201",
                    ["any_id"] = "5000003",
                    ["any_num"] = "1"
                });
        }

        var gachas = new JsonArray();
        if (!played || exposeExhaustedCatalogue)
        {
            gachas.Add(
                new JsonObject
                {
                    ["gacha_id"] = "40001",
                    ["buttons"] = new JsonArray
                    {
                        new JsonObject
                        {
                            ["slot"] = "1",
                            ["id"] = "4000101",
                            ["is_playable"] = played ? "0" : "1",
                            ["is_reached_limit"] = played ? "1" : "0",
                            ["is_overflow_alert"] = "0"
                        }
                    },
                    ["override_period_end_time"] = null
                });
        }

        return new JsonObject
        {
            ["gachas"] = gachas,
            ["user_have_prices"] = prices,
            ["user_gacha_stamp_cards"] = new JsonArray()
        };
    }

    private static JsonObject FinalMasterTutorialGachaPlayResponse()
    {
        var exhaustedTop = FinalMasterTutorialGachaTopResponse(played: true);
        return new JsonObject
        {
            ["prizes"] = new JsonArray
            {
                TutorialPrize("40001018", "2501", "21001", 1),
                TutorialPrize("40001019", "2501", "21002", 2),
                TutorialPrize("40001025", "2501", "11010", 3),
                TutorialPrize("40001026", "2501", "11001", 4),
                TutorialPrize("40001027", "2501", "11002", 5),
                TutorialPrize("40001028", "2501", "11003", 6),
                TutorialPrize("40001029", "2501", "11004", 7),
                TutorialPrize("40001030", "2501", "11005", 8),
                TutorialPrize("40001036", "2102", "2101", 9),
                TutorialPrize("40001035", "2102", "2201", 10)
            },
            ["gachas"] = exhaustedTop["gachas"]!.DeepClone(),
            ["user_have_prices"] = new JsonArray(),
            ["user_gacha_stamp_card"] = null
        };
    }

    private static JsonObject TutorialPrize(
        string gachaPrizeId,
        string anyType,
        string anyId,
        int sortNo)
    {
        var number = sortNo.ToString();
        return new JsonObject
        {
            ["is_exchanged_to_item"] = "0",
            ["is_exchanged_from_unit"] = "0",
            ["any_type"] = anyType,
            ["any_id"] = anyId,
            ["any_num"] = "1",
            ["added_num"] = "1",
            ["posted_num"] = "0",
            ["discarded_num"] = "0",
            ["is_skipped"] = "0",
            ["is_first_time"] = "1",
            ["uq"] = number,
            ["original_uq"] = string.Empty,
            ["is_activated_now"] = "0",
            ["is_level_max"] = "0",
            ["is_hidden"] = "0",
            ["treasure_element_id"] = "0",
            ["assortment_group_id"] = "0",
            ["assortment_id"] = "0",
            ["gacha_prize_id"] = gachaPrizeId,
            ["sort_no"] = number,
            ["is_stamp_card"] = "0"
        };
    }

    private static void AssertStarterUnits(JsonArray units)
    {
        var starterUnits = units
            .Select(unit => Assert.IsType<JsonObject>(unit))
            .OrderBy(unit => int.Parse(RequiredString(unit, "unit_id"), CultureInfo.InvariantCulture))
            .ToArray();
        Assert.Equal(
            CompatibilityPlayerDefaults.StarterUnitIds,
            starterUnits.Select(unit => int.Parse(RequiredString(unit, "unit_id"), CultureInfo.InvariantCulture)));
        Assert.All(starterUnits, AssertStarterUnit);
    }

    private static void AssertStarterUnit(JsonObject unit)
    {
        Assert.Equal("0", RequiredString(unit, "entry_status"));
        Assert.Equal("1", RequiredString(unit, "level"));
        Assert.Equal("0", RequiredString(unit, "exp"));
        Assert.Equal("0", RequiredString(unit, "promotion_level"));
        Assert.Equal("1", RequiredString(unit, "unit_rank"));
        Assert.Empty(unit["skills"]!.AsArray());
        Assert.Equal(
            CompatibilityPlayerDefaults.StarterSkillMaxStep.ToString(CultureInfo.InvariantCulture),
            RequiredString(unit, "skill_max_step"));
        Assert.Equal("0", RequiredString(unit, "is_view_promotion"));
        Assert.Empty(unit["synonyms"]!.AsArray());
        Assert.Equal("0", RequiredString(unit, "synonym_max_hp"));
        Assert.Equal("0", RequiredString(unit, "synonym_attack"));
        Assert.True(
            DateTime.TryParseExact(
                RequiredString(unit, "got_date"),
                ProtocolCodec.ServerTimeFormat,
                CultureInfo.InvariantCulture,
                DateTimeStyles.None,
                out _));
    }

    private static void AssertUserStatusTimes(JsonObject userStatus)
    {
        AssertProtocolTime(userStatus, "stamina_last_recovery_time");
        AssertProtocolTime(userStatus, "stamina_full_recovery_time");
        AssertProtocolTime(userStatus, "birthday");
    }

    private static void AssertUnitTimes(JsonArray units)
    {
        Assert.NotEmpty(units);
        Assert.All(
            units,
            unit => AssertProtocolTime(Assert.IsType<JsonObject>(unit), "got_date"));
    }

    private static void AssertNotificationSnapshot(JsonObject body)
    {
        var notifications = body["notifications"]!.AsArray();
        Assert.Equal(5, notifications.Count);
        Assert.Equal("12", notifications[0]!["type"]!.GetValue<string>());
        Assert.Empty(notifications[0]!["data"]!.AsArray());
        Assert.Equal("30", notifications[1]!["type"]!.GetValue<string>());
        Assert.Equal("0", notifications[1]!["data"]![0]!["count"]!.GetValue<string>());
        Assert.Equal("10", notifications[2]!["type"]!.GetValue<string>());
        Assert.Equal("11", notifications[3]!["type"]!.GetValue<string>());
        Assert.Equal("20", notifications[4]!["type"]!.GetValue<string>());
        Assert.Equal(body["user_presents_num"]!.GetValue<string>(),
            notifications[4]!["data"]![0]!["count"]!.GetValue<string>());
    }

    private static void AssertProtocolTime(JsonObject value, string propertyName)
    {
        var text = RequiredString(value, propertyName);
        Assert.False(string.IsNullOrWhiteSpace(text));
        Assert.True(
            DateTime.TryParseExact(
                text,
                ProtocolCodec.ServerTimeFormat,
                CultureInfo.InvariantCulture,
                DateTimeStyles.None,
                out _),
            $"{propertyName} was not parseable as {ProtocolCodec.ServerTimeFormat}: {text}");
    }

    private static string RequiredString(JsonObject objectNode, string propertyName)
    {
        return objectNode[propertyName]?.GetValue<string>()
            ?? throw new InvalidOperationException($"Expected '{propertyName}' to be a string.");
    }

    private static void AssertNativeDisplayCaps(JsonArray settings)
    {
        var expected = new (string Id, string Key, int CoveredValue)[]
        {
            ("9001", "max_view_num_amount", 6020),
            ("9002", "max_view_num_ordinary_coin", 300),
            ("9003", "max_view_num_stamina", 40),
            ("9004", "max_view_num_skill_point", int.MaxValue),
            ("9005", "max_view_num_strength", int.MaxValue)
        };
        var displaySettings = settings
            .Select(setting => Assert.IsType<JsonObject>(setting))
            .Where(setting => expected.Any(expectedSetting =>
                RequiredString(setting, "key_category") == expectedSetting.Key))
            .ToArray();

        Assert.Equal(expected.Length, displaySettings.Length);
        Assert.Equal(
            expected.Length,
            displaySettings.Select(setting => RequiredString(setting, "id")).Distinct().Count());
        foreach (var expectedSetting in expected)
        {
            var setting = Assert.Single(
                displaySettings,
                setting => RequiredString(setting, "key_category") == expectedSetting.Key);
            Assert.Equal(expectedSetting.Id, RequiredString(setting, "id"));
            Assert.Equal("0", RequiredString(setting, "key_id"));
            var cap = RequiredString(setting, "value");
            Assert.Equal(int.MaxValue.ToString(CultureInfo.InvariantCulture), cap);
            Assert.True(
                int.Parse(cap, CultureInfo.InvariantCulture) >= expectedSetting.CoveredValue,
                $"{expectedSetting.Key} did not cover {expectedSetting.CoveredValue}.");
        }
    }

    private sealed record SessionCredentials(
        string UserId,
        string CryptoKey,
        string AccessToken,
        string SessionId,
        string DeviceUuid);

    private sealed record AccountCredentials(
        string UserId,
        string CryptoKey,
        string AccessToken,
        string DeviceUuid);
}

public sealed class LostFlagFactory : WebApplicationFactory<Program>
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        TestMessageCipher.Register(builder);
        builder.UseSetting("Runtime:Tier", "Diagnostic");
        builder.UseSetting("Storage:Provider", "InMemory");
        builder.UseSetting("Gacha:EnablePublishedNormalGacha", "false");
        builder.UseSetting("LostFlag:RequireSessionId", "true");
        builder.UseSetting("LostFlag:ResourceServer", "http://127.0.0.1:8080/resources");

    }
}

public sealed class ResourceCatalogFactory : WebApplicationFactory<Program>
{
    public const string PackageFileName = "Background_010000102";
    public const string PackageVersion = "47200";
    public const string PackageRoute =
        "/resources/Android/Background/010000102/Background_010000102_47200.pack";
    public const string StoragePackageRoute =
        "/resources/opaque/recovered-cache-name.pack";

    private readonly string root = Path.Combine(
        Path.GetTempPath(),
        "lost-flag-resource-tests",
        Guid.NewGuid().ToString("N"));

    public byte[] PackageBytes { get; } = Encoding.UTF8.GetBytes("lost-flag-test-pack");

    public string PackageHash { get; }

    public ResourceCatalogFactory()
    {
        PackageHash = Convert.ToHexString(SHA512.HashData(PackageBytes)).ToLowerInvariant();
        var contentRoot = Path.Combine(root, "content");
        var packagePath = Path.Combine(
            contentRoot,
            "opaque",
            "recovered-cache-name.pack");
        Directory.CreateDirectory(Path.GetDirectoryName(packagePath)!);
        File.WriteAllBytes(packagePath, PackageBytes);
        File.WriteAllBytes(
            Path.Combine(contentRoot, "opaque", "unindexed.pack"),
            Encoding.UTF8.GetBytes("must-not-be-served"));

        Directory.CreateDirectory(root);
        File.WriteAllText(
            Path.Combine(root, "resource-snapshot.json"),
            new JsonObject
            {
                ["format_version"] = 1,
                ["archive_sha256"] = Convert
                    .ToHexString(SHA256.HashData(PackageBytes))
                    .ToLowerInvariant(),
                ["counts"] = new JsonObject
                {
                    ["manifest_entries"] = 1,
                    ["archive_pack_entries"] = 1,
                    ["verified_packages"] = 1,
                    ["missing_packages"] = 0,
                    ["unmatched_packages"] = 0
                },
                ["packages"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["file_name"] = PackageFileName,
                        ["package_version"] = PackageVersion,
                        ["file_path"] = "Android/Background/010000102",
                        ["file_hash"] = PackageHash,
                        ["file_size"] = PackageBytes.Length,
                        ["package_type"] = "1",
                        ["package_id"] = "0",
                        ["remote_path"] =
                            "Android/Background/010000102/Background_010000102_47200.pack",
                        ["storage_path"] = "opaque/recovered-cache-name.pack",
                        ["archive_member"] =
                            "jp.aquaplus.utawarelf/files/dl/opaque/recovered-cache-name.pack"
                    }
                }
            }.ToJsonString());
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        TestMessageCipher.Register(builder);
        builder.UseSetting("LostFlag:RequireSessionId", "true");

        builder.UseSetting("Resources:ContentRoot", Path.Combine(root, "content"));
        builder.UseSetting(
            "Resources:SnapshotPath",
            Path.Combine(root, "resource-snapshot.json"));
        builder.UseSetting("Resources:RequireSnapshot", "true");
        builder.UseSetting("Resources:RequireNativeCombatClosure", "false");
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (disposing && Directory.Exists(root))
        {
            Directory.Delete(root, recursive: true);
        }
    }
}

internal sealed class ProtocolTestClient(HttpClient client, string? resourceVersion = null, int? clientVersion = null,
    string nativeAppVersion = "7.4.0")
{
    private readonly ProtocolCrypto crypto = new(TestMessageCipher.Instance);
    private string? npcRescueVersion;
    public void SetNpcRescueVersion(string value) => npcRescueVersion = value;

    public async Task<ProtocolHttpResponse> PostEncryptedAsync(
        string path,
        string encryptionKey,
        JsonObject body,
        string userId = "",
        string accessToken = "",
        string sessionId = "",
        string? suppliedHash = null,
        string? operationId = null)
    {
        var payload = BuildEncryptedEnvelope(
            encryptionKey,
            body,
            userId,
            accessToken,
            sessionId,
            suppliedHash);
        if (resourceVersion is not null) payload["header"]!["res_version"] = resourceVersion;
        if (npcRescueVersion is not null) payload["header"]!["npc_rescue_version"] = npcRescueVersion;

        HttpResponseMessage response;
        if (operationId is null && clientVersion is null)
        {
            response = await client.PostAsJsonAsync(path, payload);
        }
        else
        {
            using var message = new HttpRequestMessage(HttpMethod.Post, path)
            {
                Content = JsonContent.Create(payload)
            };
            if (operationId is not null) message.Headers.Add("X-LF-Operation-Id", operationId);
            if (clientVersion is not null) message.Headers.Add("X-LostFlag-Version-Code", clientVersion.Value.ToString());
            response = await client.SendAsync(message);
        }

        var responseBody = await response.Content.ReadAsStringAsync();
        JsonObject envelope;
        try
        {
            envelope = JsonNode.Parse(responseBody)!.AsObject();
        }
        catch (System.Text.Json.JsonException exception)
        {
            throw new InvalidOperationException(
                $"Protocol response was not JSON (HTTP {(int)response.StatusCode}): {responseBody}",
                exception);
        }
        return new ProtocolHttpResponse(response.StatusCode, envelope);
    }

    public JsonObject BuildEncryptedEnvelope(
        string encryptionKey,
        JsonObject body,
        string userId = "",
        string accessToken = "",
        string sessionId = "",
        string? suppliedHash = null)
    {
        var ciphertext = crypto.Encrypt(body.ToJsonString(), encryptionKey);
        return new JsonObject
        {
            ["header"] = new JsonObject
            {
                ["app_version"] = nativeAppVersion,
                ["res_version"] = "7.4.0-local",
                ["user_id"] = userId,
                ["access_token"] = accessToken,
                ["device_type"] = "1",
                ["session_id"] = sessionId,
                ["crypto_key"] = encryptionKey,
                ["hash"] = suppliedHash ?? crypto.ComputeHash(ciphertext)
            },
            ["body"] = ciphertext
        };
    }

    public JsonObject DecryptResponseBody(ProtocolHttpResponse response, string encryptionKey)
    {
        var header = response.Envelope["header"]!.AsObject();
        var ciphertext = response.Envelope["body"]!.GetValue<string>();
        Assert.Equal(crypto.ComputeHash(ciphertext), header["hash"]!.GetValue<string>());
        return JsonNode.Parse(crypto.Decrypt(ciphertext, encryptionKey))!.AsObject();
    }
}

internal sealed record ProtocolHttpResponse(HttpStatusCode StatusCode, JsonObject Envelope);
