using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Configuration;
using LostFlag.Server.Protocol;
using LostFlag.Server.Resources;
using LostFlag.Server.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class UnitVoiceListEndpointsIntegrationTests(LostFlagFactory factory) :
    IClassFixture<LostFlagFactory>
{
    private const string Unit101VoicePackage =
        "Android/Sound/Voice/0000101/Sound_Voice_0000101_55600.pack";
    private const string Unit201VoicePackage =
        "Android/Sound/Voice/0000201/Sound_Voice_0000201_47200.pack";
    private const string Unit101VoiceOverridePackage =
        "Android/Sound/Voice/0000101/Sound_Voice_0000101_55601.pack";

    [Theory]
    [InlineData("/api", "character_id")]
    [InlineData("/api0000", "character_id")]
    [InlineData("/api", "unit_id")]
    [InlineData("/api0000", "unit_id")]
    public async Task VoiceListReturnsOwnedMessagesAndFreeKoikoiPreviewWithoutWriting(
        string prefix,
        string idKey)
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);
        var store = factory.Services.GetRequiredService<IPlayerStore>();
        var assets = factory.Services.GetRequiredService<IPlayerAssetReader>();
        var balance = await assets.GetAssetsAsync(long.Parse(session.UserId), CancellationToken.None);
        Assert.DoesNotContain(balance.Items, item => item.ItemId is 18000101 or 18000201);
        var assetsBefore = JsonSerializer.Serialize(balance);
        var before = JsonSerializer.SerializeToNode(
            await store.GetByUserIdAsync(
                long.Parse(session.UserId),
                CancellationToken.None));

        foreach (var (characterId, expectedMessageIds) in new[]
                 {
                     (101, new[] { "101001", "101002", "101003" }),
                     (201, new[] { "201001", "201002", "201003" })
                 })
        {
            var response = await protocol.PostEncryptedAsync(
                $"{prefix}/unit/voice_list",
                session.CryptoKey,
                new JsonObject
                {
                    [idKey] = characterId,
                    ["user_id"] = long.Parse(session.UserId),
                    ["uuid"] = session.DeviceUuid
                },
                session.UserId,
                session.AccessToken,
                session.SessionId);

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var body = protocol.DecryptResponseBody(response, session.CryptoKey);
            Assert.Equal(
                expectedMessageIds,
                body["unlocked_unit_message_ids"]!.AsArray()
                    .Select(value => value!.GetValue<string>()));
            Assert.Equal("1", body["is_unlock_koikoi_voice"]!.GetValue<string>());
        }

        var after = JsonSerializer.SerializeToNode(
            await store.GetByUserIdAsync(
                long.Parse(session.UserId),
                CancellationToken.None));
        Assert.True(
            JsonNode.DeepEquals(before, after),
            "The read-only unit voice list changed the persisted player snapshot.");
        Assert.Equal(assetsBefore, JsonSerializer.Serialize(
            await assets.GetAssetsAsync(long.Parse(session.UserId), CancellationToken.None)));
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task EveryOwnedPublishedCharacterHasFreeKoikoiPreviewWithoutInventoryGrants(string prefix)
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);
        var user = long.Parse(session.UserId);
        var catalog = factory.Services.GetRequiredService<KoikoiMasterCatalog>();
        Assert.Equal(245, catalog.Units.Count);
        var mutationGate = factory.Services.GetRequiredService<IInMemoryPlayerMutationSessionGate>();
        Assert.True(await mutationGate.ExecuteAuthorizedPlayerMutationAsync(
            user, session.AccessToken, session.SessionId, session.DeviceUuid,
            current => new InMemoryAuthorizedPlayerMutation<bool>(current with
            {
                Units = catalog.Units.Select(unit => new PlayerUnitRecord(
                    unit.UnitId, DateTimeOffset.UnixEpoch, 1, 0, 0, 1, 0, false, 0, 0)).ToArray()
            }, true), () => false, CancellationToken.None));
        var players = factory.Services.GetRequiredService<IPlayerStore>();
        var assets = factory.Services.GetRequiredService<IPlayerAssetReader>();
        var before = JsonSerializer.Serialize(await players.GetByUserIdAsync(user, CancellationToken.None));
        var balance = await assets.GetAssetsAsync(user, CancellationToken.None);
        Assert.DoesNotContain(balance.Items, item => catalog.Voices.Contains(item.ItemId));
        var assetsBefore = JsonSerializer.Serialize(balance);

        foreach (var unit in catalog.Units)
        {
            var response = await protocol.PostEncryptedAsync(
                prefix + "/unit/voice_list", session.CryptoKey,
                new JsonObject { ["unit_id"] = unit.UnitId, ["user_id"] = user, ["uuid"] = session.DeviceUuid },
                session.UserId, session.AccessToken, session.SessionId);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var body = protocol.DecryptResponseBody(response, session.CryptoKey);
            Assert.Equal("1", body["is_unlock_koikoi_voice"]!.GetValue<string>());
            Assert.Equal(3, body["unlocked_unit_message_ids"]!.AsArray().Count);
        }

        Assert.Equal(before, JsonSerializer.Serialize(await players.GetByUserIdAsync(user, CancellationToken.None)));
        Assert.Equal(assetsBefore, JsonSerializer.Serialize(await assets.GetAssetsAsync(user, CancellationToken.None)));
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task VoiceListRejectsMalformedAndUnavailableCharacters(string prefix)
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);
        var cases = new[]
        {
            (new JsonObject(), "invalid_unit_voice_list_body"),
            (new JsonObject { ["character_id"] = "101" }, "invalid_unit_voice_list_body"),
            (new JsonObject { ["unit_id"] = "101" }, "invalid_unit_voice_list_body"),
            (new JsonObject { ["unit_id"] = null }, "invalid_unit_voice_list_body"),
            (new JsonObject { ["unit_id"] = true }, "invalid_unit_voice_list_body"),
            (new JsonObject { ["unit_id"] = 101.5 }, "invalid_unit_voice_list_body"),
            (new JsonObject { ["unit_id"] = 101, ["character_id"] = 101 }, "invalid_unit_voice_list_body"),
            (new JsonObject { ["unit_id"] = 101, ["character_id"] = 201 }, "invalid_unit_voice_list_body"),
            (new JsonObject { ["unit_id"] = 101, ["unexpected"] = 1 }, "invalid_unit_voice_list_body"),
            (new JsonObject { ["unit_id"] = 801 }, "unit_not_available"),
            (new JsonObject { ["unit_id"] = 999 }, "unit_not_available"),
            (new JsonObject { ["character_id"] = 801 }, "unit_not_available"),
            (new JsonObject { ["character_id"] = 999 }, "unit_not_available")
        };

        foreach (var (body, expectedCode) in cases)
        {
            var response = await protocol.PostEncryptedAsync(
                $"{prefix}/unit/voice_list",
                session.CryptoKey,
                body,
                session.UserId,
                session.AccessToken,
                session.SessionId);

            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Equal(
                expectedCode,
                response.Envelope["error"]!.AsObject()["code"]!.GetValue<string>());
        }
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task OwnedPublishedCharacterReturnsMessagesAndHomeUsesTheSamePublication(
        string prefix)
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);
        var mutationGate =
            factory.Services.GetRequiredService<IInMemoryPlayerMutationSessionGate>();
        var seeded = await mutationGate.ExecuteAuthorizedPlayerMutationAsync(
            long.Parse(session.UserId),
            session.AccessToken,
            session.SessionId,
            session.DeviceUuid,
            current => new InMemoryAuthorizedPlayerMutation<bool>(
                current with
                {
                    Units = current.Units
                        .Append(
                            new PlayerUnitRecord(
                                UnitId: 801,
                                GotAt: DateTimeOffset.UnixEpoch,
                                Level: 1,
                                Exp: 0,
                                PromotionLevel: 0,
                                UnitRank: 1,
                                SkillMaxStep: 0,
                                IsViewPromotion: false,
                                SynonymMaxHp: 0,
                                SynonymAttack: 0))
                        .ToArray()
                },
                true),
            () => false,
            CancellationToken.None);
        Assert.True(seeded);

        var store = factory.Services.GetRequiredService<IPlayerStore>();
        var before = JsonSerializer.SerializeToNode(
            await store.GetByUserIdAsync(
                long.Parse(session.UserId),
                CancellationToken.None));

        var response = await protocol.PostEncryptedAsync(
            $"{prefix}/unit/voice_list",
            session.CryptoKey,
            new JsonObject { ["character_id"] = 801 },
            session.UserId,
            session.AccessToken,
            session.SessionId);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = protocol.DecryptResponseBody(response, session.CryptoKey);
        Assert.Equal(
            new[] { "801001", "801002", "801003" },
            body["unlocked_unit_message_ids"]!.AsArray()
                .Select(value => value!.GetValue<string>()));
        Assert.Equal("1", body["is_unlock_koikoi_voice"]!.GetValue<string>());

        var home = await protocol.PostEncryptedAsync(
            $"{prefix}/user/home",
            session.CryptoKey,
            new JsonObject(),
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.OK, home.StatusCode);
        var homeBody = protocol.DecryptResponseBody(home, session.CryptoKey);
        Assert.Equal(
            new[]
            {
                "101001", "101002", "101003",
                "201001", "201002", "201003",
                "801001", "801002", "801003"
            },
            homeBody["unlocked_unit_message_ids"]!.AsArray()
                .Select(value => value!.GetValue<string>()));

        var after = JsonSerializer.SerializeToNode(
            await store.GetByUserIdAsync(
                long.Parse(session.UserId),
                CancellationToken.None));
        Assert.True(
            JsonNode.DeepEquals(before, after),
            "The published voice and home projections must remain read-only.");
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task VoiceListRejectsMissingAndForgedSessions(string prefix)
    {
        using var looseFactory = new MissionLooseSessionFactory();
        using var client = looseFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);

        foreach (var sessionId in new[] { string.Empty, $"{session.SessionId}-forged" })
        {
            var response = await protocol.PostEncryptedAsync(
                $"{prefix}/unit/voice_list",
                session.CryptoKey,
                new JsonObject { ["unit_id"] = 101 },
                session.UserId,
                session.AccessToken,
                sessionId);

            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Equal(
                "unauthorized",
                response.Envelope["error"]!.AsObject()["code"]!.GetValue<string>());
        }
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("invalid-message-row")]
    public async Task MissingOrInvalidVoiceCatalogKeepsStartupHomeAndOwnedVoiceListAvailable(
        string catalogScenario)
    {
        using var optionalVoiceFactory = new OptionalVoiceCatalogFactory(catalogScenario);
        using var client = optionalVoiceFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);

        foreach (var prefix in new[] { "/api", "/api0000" })
        {
            var startup = await protocol.PostEncryptedAsync(
                $"{prefix}/general/startup",
                ProtocolCrypto.FixedKey,
                new JsonObject());
            Assert.Equal(HttpStatusCode.OK, startup.StatusCode);

            var session = await EstablishSessionAsync(protocol, prefix);
            var home = await protocol.PostEncryptedAsync(
                $"{prefix}/user/home",
                session.CryptoKey,
                new JsonObject(),
                session.UserId,
                session.AccessToken,
                session.SessionId);
            Assert.Equal(HttpStatusCode.OK, home.StatusCode);
            var expectedHomeMessageIds = string.Equals(
                catalogScenario,
                "invalid-message-row",
                StringComparison.Ordinal)
                ? new[] { "201001", "201002", "201003" }
                : Array.Empty<string>();
            Assert.Equal(
                expectedHomeMessageIds,
                protocol.DecryptResponseBody(home, session.CryptoKey)["unlocked_unit_message_ids"]!
                    .AsArray()
                    .Select(value => value!.GetValue<string>()));

            var ownedVoiceList = await protocol.PostEncryptedAsync(
                $"{prefix}/unit/voice_list",
                session.CryptoKey,
                new JsonObject { ["character_id"] = 101 },
                session.UserId,
                session.AccessToken,
                session.SessionId);
            Assert.Equal(HttpStatusCode.OK, ownedVoiceList.StatusCode);
            var ownedVoiceBody = protocol.DecryptResponseBody(ownedVoiceList, session.CryptoKey);
            Assert.Empty(ownedVoiceBody["unlocked_unit_message_ids"]!.AsArray());
            Assert.Equal("1", ownedVoiceBody["is_unlock_koikoi_voice"]!.GetValue<string>());

            foreach (var unavailableCharacterId in new[] { 801, 999 })
            {
                var unavailableVoiceList = await protocol.PostEncryptedAsync(
                    $"{prefix}/unit/voice_list",
                    session.CryptoKey,
                    new JsonObject { ["character_id"] = unavailableCharacterId },
                    session.UserId,
                    session.AccessToken,
                    session.SessionId);

                Assert.Equal(HttpStatusCode.BadRequest, unavailableVoiceList.StatusCode);
                Assert.Equal(
                    "unit_not_available",
                    unavailableVoiceList.Envelope["error"]!.AsObject()["code"]!.GetValue<string>());
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SnapshotVoicePublicationDoesNotDependOnServerVoicePackages(bool restoreWithOverride)
    {
        using var snapshotVoiceFactory = new SnapshotVoiceCatalogFactory(restoreWithOverride);
        using var client = snapshotVoiceFactory.CreateClient();
        Assert.True(File.Exists(snapshotVoiceFactory.SnapshotPath));

        var snapshotPackages = JsonNode.Parse(
                File.ReadAllText(snapshotVoiceFactory.SnapshotPath))!["packages"]!
            .AsArray()
            .Select(node => node!.AsObject()["remote_path"]!.GetValue<string>())
            .ToArray();
        Assert.Contains(Unit101VoicePackage, snapshotPackages);
        Assert.Contains(Unit201VoicePackage, snapshotPackages);

        var resources = snapshotVoiceFactory.Services.GetRequiredService<ResourceCatalog>();
        Assert.True(resources.SnapshotLoaded);
        Assert.Equal(restoreWithOverride ? 0 : 1, resources.SkippedOptionalPackageCount);
        Assert.Equal(restoreWithOverride ? 2 : 1, resources.AvailablePackageCount);
        Assert.DoesNotContain(
            resources.GetAvailablePackages(),
            package => package.RemotePath == Unit101VoicePackage);
        Assert.Contains(
            resources.GetAvailablePackages(),
            package => package.RemotePath == Unit201VoicePackage);
        Assert.False(resources.TryGetStaticFile(Unit101VoicePackage, out _));
        Assert.True(resources.TryGetStaticFile(Unit201VoicePackage, out _));
        Assert.Equal(
            restoreWithOverride,
            resources.TryGetStaticFile(Unit101VoiceOverridePackage, out _));

        var voiceCatalog = snapshotVoiceFactory.Services
            .GetRequiredService<UnitVoicePublicationCatalog>();
        Assert.True(voiceCatalog.TryGetPublishedMessageIds(101, out var unit101MessageIds));
        Assert.Equal(new[] { 101001, 101002, 101003 }, unit101MessageIds);
        Assert.True(voiceCatalog.TryGetPublishedMessageIds(201, out var unit201MessageIds));
        Assert.Equal(new[] { 201001, 201002, 201003 }, unit201MessageIds);

        var protocol = new ProtocolTestClient(client);
        foreach (var prefix in new[] { "/api", "/api0000" })
        {
            var startup = await protocol.PostEncryptedAsync(
                $"{prefix}/general/startup",
                ProtocolCrypto.FixedKey,
                new JsonObject());
            Assert.Equal(HttpStatusCode.OK, startup.StatusCode);

            var session = await EstablishSessionAsync(protocol, prefix);
            var home = await protocol.PostEncryptedAsync(
                $"{prefix}/user/home",
                session.CryptoKey,
                new JsonObject(),
                session.UserId,
                session.AccessToken,
                session.SessionId);
            Assert.Equal(HttpStatusCode.OK, home.StatusCode);
            Assert.Equal(
                unit101MessageIds.Concat(unit201MessageIds).Select(value => value.ToString()),
                protocol.DecryptResponseBody(home, session.CryptoKey)["unlocked_unit_message_ids"]!
                    .AsArray()
                    .Select(value => value!.GetValue<string>()));

            var unit101VoiceList = await protocol.PostEncryptedAsync(
                $"{prefix}/unit/voice_list",
                session.CryptoKey,
                new JsonObject { ["character_id"] = 101 },
                session.UserId,
                session.AccessToken,
                session.SessionId);
            Assert.Equal(HttpStatusCode.OK, unit101VoiceList.StatusCode);
            var unit101VoiceBody = protocol.DecryptResponseBody(
                unit101VoiceList,
                session.CryptoKey);
            Assert.Equal(
                unit101MessageIds.Select(value => value.ToString()),
                unit101VoiceBody["unlocked_unit_message_ids"]!.AsArray()
                    .Select(value => value!.GetValue<string>()));
            Assert.Equal("1", unit101VoiceBody["is_unlock_koikoi_voice"]!.GetValue<string>());
        }
    }

    private static async Task<SessionCredentials> EstablishSessionAsync(
        ProtocolTestClient protocol,
        string prefix)
    {
        var uuid = $"voice-list-{Guid.NewGuid():N}";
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

    private sealed record SessionCredentials(
        string UserId,
        string CryptoKey,
        string AccessToken,
        string SessionId,
        string DeviceUuid);

    private sealed class SnapshotVoiceCatalogFactory(bool restoreWithOverride) :
        WebApplicationFactory<Program>
    {
        private static readonly byte[] Unit101VoicePackageBytes =
            Encoding.UTF8.GetBytes("missing-starter-unit-voice-package");
        private static readonly byte[] Unit201VoicePackageBytes =
            Encoding.UTF8.GetBytes("valid-starter-unit-voice-package");
        private readonly string root = Path.Combine(
            Path.GetTempPath(),
            "lost-flag-snapshot-unit-voice-tests",
            Guid.NewGuid().ToString("N"));
        private bool contentPrepared;

        public string SnapshotPath => Path.Combine(
            root,
            "resources",
            "resource-snapshot.json");

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            TestMessageCipher.Register(builder);
            PrepareContentRoot();
            builder.UseContentRoot(root);
            builder.UseSetting("Runtime:Tier", "Diagnostic");
            builder.UseSetting("Storage:Provider", "InMemory");
            builder.UseSetting("Gacha:EnablePublishedNormalGacha", "false");
            builder.UseSetting("LostFlag:RequireSessionId", "true");
            builder.UseSetting("LostFlag:ResourceServer", "http://127.0.0.1:8080/resources");

            builder.UseSetting("Resources:ContentRoot", "resources/content");
            builder.UseSetting("Resources:SnapshotPath", "resources/resource-snapshot.json");
            builder.UseSetting("Resources:RequireSnapshot", "true");
            builder.UseSetting("Resources:ExpectedAvailablePackages", "2");
            builder.UseSetting("Resources:VerifyContentHashes", "true");
            builder.UseSetting("Resources:RequireNativeCombatClosure", "false");
            if (restoreWithOverride)
            {
                // Exercise real override loading without weakening the production-only
                // override configuration gate for this isolated Diagnostic host.
                builder.ConfigureServices(services =>
                {
                    services.RemoveAll<ResourceCatalog>();
                    services.AddSingleton(provider => new ResourceCatalog(
                        provider.GetRequiredService<IHostEnvironment>(),
                        Options.Create(new ResourceCatalogOptions
                        {
                            ContentRoot = "resources/content",
                            SnapshotPath = "resources/resource-snapshot.json",
                            RequireSnapshot = true,
                            ExpectedAvailablePackages = 2,
                            VerifyContentHashes = true,
                            RequireNativeCombatClosure = false,
                            OverrideContentRoot = "resources/overrides",
                            OverrideSnapshotPath = "resources/voice-override.json"
                        }),
                        provider.GetRequiredService<ILogger<ResourceCatalog>>()));
                });
            }
        }

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (disposing && Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }

        private void PrepareContentRoot()
        {
            if (contentPrepared)
            {
                return;
            }

            var serverRoot = Path.Combine(
                FindProjectRoot(),
                "src",
                "LostFlag.Server");
            var contentRoot = Path.Combine(root, "Content");
            Directory.CreateDirectory(contentRoot);

            foreach (var settingsPath in Directory.GetFiles(serverRoot, "appsettings*.json"))
            {
                File.Copy(
                    settingsPath,
                    Path.Combine(root, Path.GetFileName(settingsPath)));
            }

            foreach (var contentPath in Directory.GetFiles(
                         Path.Combine(serverRoot, "Content"),
                         "*.json",
                         SearchOption.TopDirectoryOnly))
            {
                File.Copy(contentPath, Path.Combine(contentRoot, Path.GetFileName(contentPath)));
            }

            var resourceContentRoot = Path.Combine(root, "resources", "content");
            const string unit101StoragePath = "opaque/Sound_Voice_0000101.pack";
            const string unit201StoragePath = "opaque/Sound_Voice_0000201.pack";
            var unit201AbsolutePath = Path.Combine(
                resourceContentRoot,
                unit201StoragePath.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(unit201AbsolutePath)!);
            File.WriteAllBytes(unit201AbsolutePath, Unit201VoicePackageBytes);

            File.WriteAllText(
                SnapshotPath,
                new JsonObject
                {
                    ["format_version"] = 1,
                    ["archive_sha256"] = new string('a', 64),
                    ["counts"] = new JsonObject
                    {
                        ["manifest_entries"] = 2,
                        ["archive_pack_entries"] = 2,
                        ["verified_packages"] = 2,
                        ["missing_packages"] = 0,
                        ["unmatched_packages"] = 0
                    },
                    ["packages"] = new JsonArray
                    {
                        CreateVoicePackage(
                            "Sound_Voice_0000101",
                            "55600",
                            "Android/Sound/Voice/0000101",
                            unit101StoragePath,
                            Unit101VoicePackageBytes),
                        CreateVoicePackage(
                            "Sound_Voice_0000201",
                            "47200",
                            "Android/Sound/Voice/0000201",
                            unit201StoragePath,
                            Unit201VoicePackageBytes)
                    }
                }.ToJsonString());

            if (restoreWithOverride)
            {
                var overrideRoot = Path.Combine(root, "resources", "overrides");
                Directory.CreateDirectory(overrideRoot);
                File.WriteAllBytes(
                    Path.Combine(overrideRoot, "restored-101.pack"),
                    Unit101VoicePackageBytes);
                File.WriteAllText(
                    Path.Combine(root, "resources", "voice-override.json"),
                    new JsonObject
                    {
                        ["format_version"] = 1,
                        ["packages"] = new JsonArray
                        {
                            CreateVoicePackage(
                                "Sound_Voice_0000101",
                                "55601",
                                "Android/Sound/Voice/0000101",
                                "restored-101.pack",
                                Unit101VoicePackageBytes)
                        }
                    }.ToJsonString());
            }

            contentPrepared = true;
        }

        private static JsonObject CreateVoicePackage(
            string fileName,
            string packageVersion,
            string filePath,
            string storagePath,
            byte[] packageBytes) =>
            new()
            {
                ["file_name"] = fileName,
                ["package_version"] = packageVersion,
                ["file_path"] = filePath,
                ["file_hash"] = Convert.ToHexString(SHA512.HashData(packageBytes))
                    .ToLowerInvariant(),
                ["file_size"] = packageBytes.Length,
                ["package_type"] = "1",
                ["package_id"] = "0",
                ["remote_path"] = $"{filePath}/{fileName}_{packageVersion}.pack",
                ["storage_path"] = storagePath,
                ["archive_member"] = $"jp.aquaplus.utawarelf/files/dl/{storagePath}"
            };

        private static string FindProjectRoot()
        {
            foreach (var startingDirectory in new[]
                     {
                         AppContext.BaseDirectory,
                         Directory.GetCurrentDirectory()
                     })
            {
                for (var directory = new DirectoryInfo(startingDirectory);
                     directory is not null;
                     directory = directory.Parent)
                {
                    if (File.Exists(Path.Combine(
                            directory.FullName,
                            "src",
                            "LostFlag.Server",
                            "LostFlag.Server.csproj")))
                    {
                        return directory.FullName;
                    }
                }
            }

            throw new DirectoryNotFoundException("Could not locate the Lost Flag project root.");
        }
    }

    private sealed class OptionalVoiceCatalogFactory(string catalogScenario) :
        WebApplicationFactory<Program>
    {
        private readonly string root = Path.Combine(
            Path.GetTempPath(),
            "lost-flag-optional-unit-voice-tests",
            Guid.NewGuid().ToString("N"));
        private bool contentPrepared;

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            TestMessageCipher.Register(builder);
            PrepareContentRoot();
            builder.UseContentRoot(root);
            builder.UseSetting("Runtime:Tier", "Diagnostic");
            builder.UseSetting("Storage:Provider", "InMemory");
            builder.UseSetting("Gacha:EnablePublishedNormalGacha", "false");
            builder.UseSetting("LostFlag:RequireSessionId", "true");
            builder.UseSetting("LostFlag:ResourceServer", "http://127.0.0.1:8080/resources");

        }

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (disposing && Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }

        private void PrepareContentRoot()
        {
            if (contentPrepared)
            {
                return;
            }

            var serverRoot = Path.Combine(
                FindProjectRoot(),
                "src",
                "LostFlag.Server");
            var contentRoot = Path.Combine(root, "Content");
            Directory.CreateDirectory(contentRoot);

            foreach (var settingsPath in Directory.GetFiles(serverRoot, "appsettings*.json"))
            {
                File.Copy(
                    settingsPath,
                    Path.Combine(root, Path.GetFileName(settingsPath)));
            }

            foreach (var contentPath in Directory.GetFiles(
                         Path.Combine(serverRoot, "Content"),
                         "*.json",
                         SearchOption.TopDirectoryOnly))
            {
                if (!string.Equals(
                        Path.GetFileName(contentPath),
                        "unit-voice-publication-740.json",
                        StringComparison.Ordinal))
                {
                    File.Copy(contentPath, Path.Combine(contentRoot, Path.GetFileName(contentPath)));
                }
            }

            if (string.Equals(catalogScenario, "invalid-message-row", StringComparison.Ordinal))
            {
                var voiceCatalogPath = Path.Combine(
                    serverRoot,
                    "Content",
                    "unit-voice-publication-740.json");
                var document = JsonNode.Parse(File.ReadAllText(voiceCatalogPath))!.AsObject();
                var unit101 = document["published_units"]!
                    .AsArray()
                    .Select(node => node!.AsObject())
                    .Single(publication => publication["unit_id"]!.GetValue<int>() == 101);
                var message101001 = unit101["messages"]!
                    .AsArray()
                    .Select(node => node!.AsObject())
                    .Single(message => message["message_id"]!.GetValue<int>() == 101001);
                message101001["message_type"] = 2;
                File.WriteAllText(
                    Path.Combine(contentRoot, "unit-voice-publication-740.json"),
                    document.ToJsonString());
            }

            contentPrepared = true;
        }

        private static string FindProjectRoot()
        {
            foreach (var startingDirectory in new[]
                     {
                         AppContext.BaseDirectory,
                         Directory.GetCurrentDirectory()
                     })
            {
                for (var directory = new DirectoryInfo(startingDirectory);
                     directory is not null;
                     directory = directory.Parent)
                {
                    if (File.Exists(Path.Combine(
                            directory.FullName,
                            "src",
                            "LostFlag.Server",
                            "LostFlag.Server.csproj")))
                    {
                        return directory.FullName;
                    }
                }
            }

            throw new DirectoryNotFoundException("Could not locate the Lost Flag project root.");
        }
    }
}
