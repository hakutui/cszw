using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Configuration;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class PostgresEquipmentLockEndpointIntegrationTests
{
    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task EncryptedEquipmentLockReplaysAcrossFactoryRebuildsAndRelogin(
        string prefix)
    {
        await using var scope = await PostgresEquipmentLockEndpointScope.CreateAsync();
        SessionCredentials session;
        JsonObject lockedBody;
        JsonObject unlockedBody;
        int authId;
        long userId;
        long assetLedgerCountBeforeLock;

        const string lockOperationId = "postgres-equipment-lock-endpoint-lock-001";
        const string unlockOperationId = "postgres-equipment-lock-endpoint-unlock-001";
        using (var factory = scope.CreateFactory(randomValues: [55, 0]))
        {
            using var client = factory.CreateClient();
            var protocol = new ProtocolTestClient(client);
            session = await EstablishSessionAsync(protocol, prefix);

            var tutorial = await protocol.PostEncryptedAsync(
                $"{prefix}/gacha/play",
                session.CryptoKey,
                new JsonObject { ["gacha_button_id"] = 4000101 },
                session.UserId,
                session.AccessToken,
                session.SessionId);
            Assert.Equal(HttpStatusCode.OK, tutorial.StatusCode);
            Assert.Equal(
                10,
                protocol.DecryptResponseBody(tutorial, session.CryptoKey)["prizes"]!.AsArray().Count);

            var draw = await protocol.PostEncryptedAsync(
                $"{prefix}/gacha/play",
                session.CryptoKey,
                new JsonObject
                {
                    ["gacha_button_id"] = NormalGachaAlphaPolicy.SingleDrawButtonId
                },
                session.UserId,
                session.AccessToken,
                session.SessionId,
                operationId: "postgres-equipment-lock-setup-draw-001");
            Assert.Equal(HttpStatusCode.OK, draw.StatusCode);
            var prize = Assert.Single(
                protocol.DecryptResponseBody(draw, session.CryptoKey)["prizes"]!.AsArray())!
                .AsObject();
            Assert.Equal("2501", RequiredString(prize, "any_type"));
            authId = int.Parse(RequiredString(prize, "uq"), CultureInfo.InvariantCulture);
            userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);

            var initialPreload = await PostEncryptedAsync(
                protocol,
                prefix,
                "/user/preload",
                session,
                new JsonObject());
            Assert.Equal(HttpStatusCode.OK, initialPreload.StatusCode);
            AssertEquipmentStatus(
                protocol.DecryptResponseBody(initialPreload, session.CryptoKey),
                authId,
                expectedStatus: 1);

            // The first startup projection seeds the koikoi account and hands its starter
            // items out, so the ledger baseline is sampled after it; the assertion below
            // is about the lock route itself staying free of asset side effects.
            assetLedgerCountBeforeLock = await scope.CountAsync(
                "SELECT COUNT(*) FROM player_asset_ledger WHERE user_id = @user_id;",
                userId);

            var lockRequest = BuildEquipmentLockBody(session, authId, isLocked: true);
            var locked = await protocol.PostEncryptedAsync(
                $"{prefix}/equipment/lock",
                session.CryptoKey,
                lockRequest,
                session.UserId,
                session.AccessToken,
                session.SessionId,
                operationId: lockOperationId);
            var lockReplay = await protocol.PostEncryptedAsync(
                $"{prefix}/equipment/lock",
                session.CryptoKey,
                lockRequest,
                session.UserId,
                session.AccessToken,
                session.SessionId,
                operationId: lockOperationId);
            var lockConflict = await protocol.PostEncryptedAsync(
                $"{prefix}/equipment/lock",
                session.CryptoKey,
                BuildEquipmentLockBody(session, authId, isLocked: false),
                session.UserId,
                session.AccessToken,
                session.SessionId,
                operationId: lockOperationId);

            Assert.Equal(HttpStatusCode.OK, locked.StatusCode);
            Assert.Equal(HttpStatusCode.OK, lockReplay.StatusCode);
            lockedBody = protocol.DecryptResponseBody(locked, session.CryptoKey);
            Assert.True(JsonNode.DeepEquals(
                lockedBody,
                protocol.DecryptResponseBody(lockReplay, session.CryptoKey)));
            Assert.Equal(
                new[] { "user_equipment", "opened_event_ids" },
                lockedBody.Select(property => property.Key));
            Assert.Equal(
                "2",
                RequiredString(lockedBody["user_equipment"]!.AsObject(), "status"));
            Assert.Equal(HttpStatusCode.BadRequest, lockConflict.StatusCode);
            Assert.Equal(
                "equipment_lock_request_conflict",
                RequiredString(lockConflict.Envelope["error"]!.AsObject(), "code"));
        }

        using (var rebuiltFactory = scope.CreateFactory())
        {
            using var rebuiltClient = rebuiltFactory.CreateClient();
            var rebuiltProtocol = new ProtocolTestClient(rebuiltClient);
            var reauthenticated = await ReauthenticateAsync(
                rebuiltProtocol,
                prefix,
                session.DeviceUuid,
                session.CryptoKey);

            var lockReplayAfterRebuild = await rebuiltProtocol.PostEncryptedAsync(
                $"{prefix}/equipment/lock",
                reauthenticated.CryptoKey,
                BuildEquipmentLockBody(reauthenticated, authId, isLocked: true),
                reauthenticated.UserId,
                reauthenticated.AccessToken,
                reauthenticated.SessionId,
                operationId: lockOperationId);
            Assert.Equal(HttpStatusCode.OK, lockReplayAfterRebuild.StatusCode);
            Assert.True(JsonNode.DeepEquals(
                lockedBody,
                rebuiltProtocol.DecryptResponseBody(
                    lockReplayAfterRebuild,
                    reauthenticated.CryptoKey)));

            var lockedPreload = await PostEncryptedAsync(
                rebuiltProtocol,
                prefix,
                "/user/preload",
                reauthenticated,
                new JsonObject());
            var lockedHome = await PostEncryptedAsync(
                rebuiltProtocol,
                prefix,
                "/user/home",
                reauthenticated,
                new JsonObject());
            Assert.Equal(HttpStatusCode.OK, lockedPreload.StatusCode);
            Assert.Equal(HttpStatusCode.OK, lockedHome.StatusCode);
            AssertEquipmentStatus(
                rebuiltProtocol.DecryptResponseBody(lockedPreload, reauthenticated.CryptoKey),
                authId,
                expectedStatus: 2);
            AssertEquipmentStatus(
                rebuiltProtocol.DecryptResponseBody(lockedHome, reauthenticated.CryptoKey),
                authId,
                expectedStatus: 2);

            var unlockRequest = BuildEquipmentLockBody(reauthenticated, authId, isLocked: false);
            var unlocked = await rebuiltProtocol.PostEncryptedAsync(
                $"{prefix}/equipment/lock",
                reauthenticated.CryptoKey,
                unlockRequest,
                reauthenticated.UserId,
                reauthenticated.AccessToken,
                reauthenticated.SessionId,
                operationId: unlockOperationId);
            var unlockReplay = await rebuiltProtocol.PostEncryptedAsync(
                $"{prefix}/equipment/lock",
                reauthenticated.CryptoKey,
                unlockRequest,
                reauthenticated.UserId,
                reauthenticated.AccessToken,
                reauthenticated.SessionId,
                operationId: unlockOperationId);

            Assert.Equal(HttpStatusCode.OK, unlocked.StatusCode);
            Assert.Equal(HttpStatusCode.OK, unlockReplay.StatusCode);
            unlockedBody = rebuiltProtocol.DecryptResponseBody(unlocked, reauthenticated.CryptoKey);
            Assert.True(JsonNode.DeepEquals(
                unlockedBody,
                rebuiltProtocol.DecryptResponseBody(unlockReplay, reauthenticated.CryptoKey)));
            Assert.Equal(
                "1",
                RequiredString(unlockedBody["user_equipment"]!.AsObject(), "status"));
        }

        using (var rebuiltFactory = scope.CreateFactory())
        {
            using var rebuiltClient = rebuiltFactory.CreateClient();
            var rebuiltProtocol = new ProtocolTestClient(rebuiltClient);
            var reauthenticated = await ReauthenticateAsync(
                rebuiltProtocol,
                prefix,
                session.DeviceUuid,
                session.CryptoKey);

            var unlockReplayAfterRebuild = await rebuiltProtocol.PostEncryptedAsync(
                $"{prefix}/equipment/lock",
                reauthenticated.CryptoKey,
                BuildEquipmentLockBody(reauthenticated, authId, isLocked: false),
                reauthenticated.UserId,
                reauthenticated.AccessToken,
                reauthenticated.SessionId,
                operationId: unlockOperationId);
            Assert.Equal(HttpStatusCode.OK, unlockReplayAfterRebuild.StatusCode);
            Assert.True(JsonNode.DeepEquals(
                unlockedBody,
                rebuiltProtocol.DecryptResponseBody(
                    unlockReplayAfterRebuild,
                    reauthenticated.CryptoKey)));

            var unlockedPreload = await PostEncryptedAsync(
                rebuiltProtocol,
                prefix,
                "/user/preload",
                reauthenticated,
                new JsonObject());
            var unlockedHome = await PostEncryptedAsync(
                rebuiltProtocol,
                prefix,
                "/user/home",
                reauthenticated,
                new JsonObject());
            Assert.Equal(HttpStatusCode.OK, unlockedPreload.StatusCode);
            Assert.Equal(HttpStatusCode.OK, unlockedHome.StatusCode);
            AssertEquipmentStatus(
                rebuiltProtocol.DecryptResponseBody(unlockedPreload, reauthenticated.CryptoKey),
                authId,
                expectedStatus: 1);
            AssertEquipmentStatus(
                rebuiltProtocol.DecryptResponseBody(unlockedHome, reauthenticated.CryptoKey),
                authId,
                expectedStatus: 1);
        }

        Assert.Equal(1, await scope.CountAsync(
            "SELECT COUNT(*) FROM player_equipments WHERE user_id = @user_id AND auth_id = @auth_id AND status = 0;",
            userId,
            authId));
        Assert.Equal(2, await scope.CountAsync(
            "SELECT COUNT(*) FROM player_operations WHERE user_id = @user_id AND route = 'equipment/lock' AND state = 'completed';",
            userId));
        Assert.Equal(assetLedgerCountBeforeLock, await scope.CountAsync(
            "SELECT COUNT(*) FROM player_asset_ledger WHERE user_id = @user_id;",
            userId));
    }

    private static async Task<SessionCredentials> EstablishSessionAsync(
        ProtocolTestClient protocol,
        string prefix)
    {
        var uuid = $"postgres-equipment-lock-endpoint-{Guid.NewGuid():N}";
        var auth = await protocol.PostEncryptedAsync(
            $"{prefix}/user/auth",
            ProtocolCrypto.FixedKey,
            new JsonObject { ["uuid"] = uuid });
        Assert.Equal(HttpStatusCode.OK, auth.StatusCode);
        var authBody = protocol.DecryptResponseBody(auth, ProtocolCrypto.FixedKey);
        var userId = RequiredString(authBody, "user_id");
        var cryptoKey = RequiredString(authBody, "crypto_key");
        var accessToken = RequiredString(auth.Envelope["header"]!.AsObject(), "access_token");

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
            RequiredString(login.Envelope["header"]!.AsObject(), "access_token"),
            RequiredString(loginBody["user_login"]!.AsObject(), "session_id"),
            uuid);
    }

    private static async Task<SessionCredentials> ReauthenticateAsync(
        ProtocolTestClient protocol,
        string prefix,
        string uuid,
        string cryptoKey)
    {
        var auth = await protocol.PostEncryptedAsync(
            $"{prefix}/user/auth",
            ProtocolCrypto.FixedKey,
            new JsonObject { ["uuid"] = uuid });
        Assert.Equal(HttpStatusCode.OK, auth.StatusCode);
        var authBody = protocol.DecryptResponseBody(auth, ProtocolCrypto.FixedKey);
        var userId = RequiredString(authBody, "user_id");
        var accessToken = RequiredString(auth.Envelope["header"]!.AsObject(), "access_token");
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
            RequiredString(login.Envelope["header"]!.AsObject(), "access_token"),
            RequiredString(loginBody["user_login"]!.AsObject(), "session_id"),
            uuid);
    }

    private static Task<ProtocolHttpResponse> PostEncryptedAsync(
        ProtocolTestClient protocol,
        string prefix,
        string route,
        SessionCredentials session,
        JsonObject body) =>
        protocol.PostEncryptedAsync(
            $"{prefix}{route}",
            session.CryptoKey,
            body,
            session.UserId,
            session.AccessToken,
            session.SessionId);

    private static JsonObject BuildEquipmentLockBody(
        SessionCredentials session,
        int authId,
        bool isLocked) =>
        new()
        {
            ["user_id"] = long.Parse(session.UserId, CultureInfo.InvariantCulture),
            ["auth_id"] = authId,
            ["is_lock"] = isLocked ? 1 : 0
        };

    private static void AssertEquipmentStatus(
        JsonObject projection,
        int authId,
        int expectedStatus)
    {
        var equipment = Assert.Single(
            projection["user_equipments"]!.AsArray(),
            candidate => candidate is not null &&
                RequiredString(candidate.AsObject(), "auth_id") ==
                    authId.ToString(CultureInfo.InvariantCulture))!.AsObject();
        Assert.Equal(
            expectedStatus.ToString(CultureInfo.InvariantCulture),
            RequiredString(equipment, "status"));
    }

    private static string RequiredString(JsonObject node, string propertyName) =>
        node[propertyName]?.GetValue<string>()
        ?? throw new InvalidOperationException($"Expected '{propertyName}' to be a string.");

    private sealed record SessionCredentials(
        string UserId,
        string CryptoKey,
        string AccessToken,
        string SessionId,
        string DeviceUuid);

    private sealed class PostgresEquipmentLockEndpointScope : IAsyncDisposable
    {
        private readonly string schemaConnectionString;
        private readonly string schemaName;

        private PostgresEquipmentLockEndpointScope(
            string schemaConnectionString,
            string schemaName,
            string connectionString)
        {
            this.schemaConnectionString = schemaConnectionString;
            this.schemaName = schemaName;
            ConnectionString = connectionString;
        }

        public string ConnectionString { get; }

        public static async Task<PostgresEquipmentLockEndpointScope> CreateAsync()
        {
            var schemaConnectionString = PostgresTestEnvironment.RequireConnectionString();
            var schemaName = $"lostflag_equipment_lock_endpoint_{Guid.NewGuid():N}";
            try
            {
                await using var connection = new NpgsqlConnection(schemaConnectionString);
                await connection.OpenAsync();
                await using var command = new NpgsqlCommand(
                    $"CREATE SCHEMA \"{schemaName}\";",
                    connection);
                await command.ExecuteNonQueryAsync();

                var connectionString = new NpgsqlConnectionStringBuilder(schemaConnectionString)
                {
                    SearchPath = schemaName,
                    ApplicationName = schemaName
                }.ConnectionString;
                var configuration = new ConfigurationBuilder()
                    .AddInMemoryCollection(new Dictionary<string, string?>
                    {
                        ["ConnectionStrings:LostFlag"] = connectionString
                    })
                    .Build();
                await PostgresTestEnvironment.MigrateAsync(
                    configuration,
                    CancellationToken.None);
                return new PostgresEquipmentLockEndpointScope(
                    schemaConnectionString,
                    schemaName,
                    connectionString);
            }
            catch
            {
                await DropSchemaAsync(schemaConnectionString, schemaName);
                throw;
            }
        }

        public PostgresEquipmentLockEndpointFactory CreateFactory(
            IReadOnlyList<int>? randomValues = null) =>
            new(ConnectionString, randomValues);

        public Task<long> CountAsync(string sql, long userId, int? authId = null) =>
            ReadScalarAsync<long>(sql, userId, authId);

        public async ValueTask DisposeAsync()
        {
            await DropSchemaAsync(schemaConnectionString, schemaName);
        }

        private async Task<T> ReadScalarAsync<T>(string sql, long userId, int? authId)
        {
            await using var connection = new NpgsqlConnection(ConnectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(sql, connection);
            command.Parameters.AddWithValue("user_id", userId);
            if (authId is not null)
            {
                command.Parameters.AddWithValue("auth_id", authId.Value);
            }

            return (T)(await command.ExecuteScalarAsync()
                ?? throw new InvalidOperationException("Expected PostgreSQL scalar result."));
        }

        private static async Task DropSchemaAsync(
            string schemaConnectionString,
            string schemaName)
        {
            await using var connection = new NpgsqlConnection(schemaConnectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(
                $"DROP SCHEMA IF EXISTS \"{schemaName}\" CASCADE;",
                connection);
            await command.ExecuteNonQueryAsync();
        }
    }

    private sealed class PostgresEquipmentLockEndpointFactory(
        string connectionString,
        IReadOnlyList<int>? randomValues = null) :
        WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            TestMessageCipher.Register(builder);
            builder.UseSetting("Runtime:Tier", RuntimeTier.Diagnostic.ToString());
            builder.UseSetting("Storage:Provider", "Postgres");
            builder.UseSetting("ConnectionStrings:LostFlag", connectionString);
            builder.UseSetting("Gacha:EnablePublishedNormalGacha", "true");
            builder.UseSetting(
                "Gacha:PublishedAlphaRevision",
                NormalGachaAlphaPolicy.PoolRevision);
            builder.UseSetting("LostFlag:RequireSessionId", "true");
            builder.UseSetting("PublicBeta:Enabled", "false");
            builder.UseSetting("PublicBeta:EventShopEnabled", "false");

            if (randomValues is not null)
            {
                builder.ConfigureServices(
                    services =>
                    {
                        services.RemoveAll<INormalGachaRandomSource>();
                        services.AddSingleton<INormalGachaRandomSource>(
                            new SequenceRandomSource(randomValues));
                    });
            }
        }
    }

    private sealed class SequenceRandomSource(IReadOnlyList<int> values) :
        INormalGachaRandomSource
    {
        private int index;

        public int GetInt32(int exclusiveUpperBound)
        {
            if (index >= values.Count)
            {
                throw new InvalidOperationException(
                    "The deterministic normal-gacha test sequence was exhausted.");
            }

            var value = values[index++];
            if (value < 0 || value >= exclusiveUpperBound)
            {
                throw new InvalidOperationException(
                    $"The deterministic normal-gacha test value {value} is outside 0..{exclusiveUpperBound - 1}.");
            }

            return value;
        }
    }
}
