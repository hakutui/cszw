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

public sealed class PostgresEquipmentWarehouseEndpointIntegrationTests
{
    [Theory]
    [InlineData("/api", false)]
    [InlineData("/api0000", false)]
    [InlineData("/api", true)]
    [InlineData("/api0000", true)]
    public async Task EncryptedEquipmentWarehouseFlowReplaysAcrossFactoryRebuildsAndRelogin(
        string prefix,
        bool nativeTakeOut)
    {
        await using var scope = await PostgresEquipmentWarehouseEndpointScope.CreateAsync();
        SessionCredentials session;
        JsonObject stockedBody;
        JsonObject takenOutBody;
        int authId;
        long userId;
        long assetLedgerCountBeforeWarehouse;

        const string stockOperationId = "postgres-equipment-warehouse-stock-001";
        const string takeOutOperationId = "postgres-equipment-warehouse-take-out-001";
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
                operationId: "postgres-equipment-warehouse-setup-draw-001");
            Assert.Equal(HttpStatusCode.OK, draw.StatusCode);
            var prize = Assert.Single(
                protocol.DecryptResponseBody(draw, session.CryptoKey)["prizes"]!.AsArray())!
                .AsObject();
            Assert.Equal("2501", RequiredString(prize, "any_type"));
            authId = int.Parse(RequiredString(prize, "uq"), CultureInfo.InvariantCulture);
            userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);

            // Drain the first startup projection before sampling the ledger: it seeds the
            // koikoi account and hands its starter items out, which would otherwise land
            // between the baseline and the warehouse assertions at the end of the test.
            var seedPreload = await PostEncryptedAsync(
                protocol,
                prefix,
                "/user/preload",
                session,
                new JsonObject());
            Assert.Equal(HttpStatusCode.OK, seedPreload.StatusCode);

            assetLedgerCountBeforeWarehouse = await scope.CountAsync(
                "SELECT COUNT(*) FROM player_asset_ledger WHERE user_id = @user_id;",
                userId);

            var initialStockNum = await PostStockNumAsync(protocol, prefix, session);
            AssertWarehouseCount(
                protocol.DecryptResponseBody(initialStockNum, session.CryptoKey),
                0);

            var initialList = await PostWarehouseListAsync(protocol, prefix, session);
            Assert.Equal(HttpStatusCode.OK, initialList.StatusCode);
            Assert.Empty(
                protocol.DecryptResponseBody(initialList, session.CryptoKey)
                    ["user_equipment_warehouses"]!.AsArray());

            var stockRequest = BuildWarehouseMoveBody(authId);
            var stocked = await protocol.PostEncryptedAsync(
                $"{prefix}/warehouse/stock",
                session.CryptoKey,
                stockRequest,
                session.UserId,
                session.AccessToken,
                session.SessionId,
                operationId: stockOperationId);
            var stockReplay = await protocol.PostEncryptedAsync(
                $"{prefix}/warehouse/stock",
                session.CryptoKey,
                stockRequest,
                session.UserId,
                session.AccessToken,
                session.SessionId,
                operationId: stockOperationId);
            var stockConflict = await protocol.PostEncryptedAsync(
                $"{prefix}/warehouse/stock",
                session.CryptoKey,
                BuildWarehouseMoveBody(authId + 1),
                session.UserId,
                session.AccessToken,
                session.SessionId,
                operationId: stockOperationId);

            Assert.Equal(HttpStatusCode.OK, stocked.StatusCode);
            Assert.Equal(HttpStatusCode.OK, stockReplay.StatusCode);
            stockedBody = protocol.DecryptResponseBody(stocked, session.CryptoKey);
            Assert.True(JsonNode.DeepEquals(
                stockedBody,
                protocol.DecryptResponseBody(stockReplay, session.CryptoKey)));
            MirrorErrorAssertions.Rejected(stockConflict);
            Assert.Equal(
                "warehouse_request_conflict",
                RequiredString(stockConflict.Envelope["error"]!.AsObject(), "code"));
            AssertWarehouseCount(stockedBody, 1);
            AssertWarehouseContains(stockedBody, authId);
            AssertEquipmentIsHidden(stockedBody, authId);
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

            var stockReplayAfterRebuild = await rebuiltProtocol.PostEncryptedAsync(
                $"{prefix}/warehouse/stock",
                reauthenticated.CryptoKey,
                BuildWarehouseMoveBody(authId),
                reauthenticated.UserId,
                reauthenticated.AccessToken,
                reauthenticated.SessionId,
                operationId: stockOperationId);
            Assert.Equal(HttpStatusCode.OK, stockReplayAfterRebuild.StatusCode);
            Assert.True(JsonNode.DeepEquals(
                stockedBody,
                rebuiltProtocol.DecryptResponseBody(
                    stockReplayAfterRebuild,
                    reauthenticated.CryptoKey)));

            var stockedStockNum = await PostStockNumAsync(rebuiltProtocol, prefix, reauthenticated);
            AssertWarehouseCount(
                rebuiltProtocol.DecryptResponseBody(stockedStockNum, reauthenticated.CryptoKey),
                1);

            var listed = await PostWarehouseListAsync(rebuiltProtocol, prefix, reauthenticated);
            Assert.Equal(HttpStatusCode.OK, listed.StatusCode);
            AssertWarehouseContains(
                rebuiltProtocol.DecryptResponseBody(listed, reauthenticated.CryptoKey),
                authId);

            var preload = await PostEncryptedAsync(
                rebuiltProtocol,
                prefix,
                "/user/preload",
                reauthenticated,
                new JsonObject());
            var home = await PostEncryptedAsync(
                rebuiltProtocol,
                prefix,
                "/user/home",
                reauthenticated,
                new JsonObject());
            Assert.Equal(HttpStatusCode.OK, preload.StatusCode);
            Assert.Equal(HttpStatusCode.OK, home.StatusCode);
            AssertEquipmentIsHidden(
                rebuiltProtocol.DecryptResponseBody(preload, reauthenticated.CryptoKey),
                authId);
            AssertEquipmentIsHidden(
                rebuiltProtocol.DecryptResponseBody(home, reauthenticated.CryptoKey),
                authId);

            var takeOutRequest = BuildWarehouseMoveBody(authId);
            if (nativeTakeOut)
            {
                takeOutRequest.Remove("equipment_auth_ids");
                takeOutRequest["warehouse_auth_ids"] = new JsonArray(authId);
                takeOutRequest["user_id"] = userId;
                takeOutRequest["uuid"] = reauthenticated.DeviceUuid;
            }
            var takenOut = await rebuiltProtocol.PostEncryptedAsync(
                $"{prefix}/warehouse/take_out",
                reauthenticated.CryptoKey,
                takeOutRequest,
                reauthenticated.UserId,
                reauthenticated.AccessToken,
                reauthenticated.SessionId,
                operationId: takeOutOperationId);
            var takeOutReplay = await rebuiltProtocol.PostEncryptedAsync(
                $"{prefix}/warehouse/take_out",
                reauthenticated.CryptoKey,
                takeOutRequest,
                reauthenticated.UserId,
                reauthenticated.AccessToken,
                reauthenticated.SessionId,
                operationId: takeOutOperationId);

            Assert.Equal(HttpStatusCode.OK, takenOut.StatusCode);
            Assert.Equal(HttpStatusCode.OK, takeOutReplay.StatusCode);
            takenOutBody = rebuiltProtocol.DecryptResponseBody(takenOut, reauthenticated.CryptoKey);
            Assert.True(JsonNode.DeepEquals(
                takenOutBody,
                rebuiltProtocol.DecryptResponseBody(takeOutReplay, reauthenticated.CryptoKey)));
            AssertWarehouseCount(takenOutBody, 0);
            Assert.Empty(takenOutBody["user_equipment_warehouses"]!.AsArray());
            AssertEquipmentIsVisible(takenOutBody, authId);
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

            var takeOutReplayAfterRebuild = await rebuiltProtocol.PostEncryptedAsync(
                $"{prefix}/warehouse/take_out",
                reauthenticated.CryptoKey,
                BuildWarehouseMoveBody(authId),
                reauthenticated.UserId,
                reauthenticated.AccessToken,
                reauthenticated.SessionId,
                operationId: takeOutOperationId);
            Assert.Equal(HttpStatusCode.OK, takeOutReplayAfterRebuild.StatusCode);
            Assert.True(JsonNode.DeepEquals(
                takenOutBody,
                rebuiltProtocol.DecryptResponseBody(
                    takeOutReplayAfterRebuild,
                    reauthenticated.CryptoKey)));

            var finalStockNum = await PostStockNumAsync(rebuiltProtocol, prefix, reauthenticated);
            AssertWarehouseCount(
                rebuiltProtocol.DecryptResponseBody(finalStockNum, reauthenticated.CryptoKey),
                0);

            var finalList = await PostWarehouseListAsync(rebuiltProtocol, prefix, reauthenticated);
            Assert.Equal(HttpStatusCode.OK, finalList.StatusCode);
            Assert.Empty(
                rebuiltProtocol.DecryptResponseBody(finalList, reauthenticated.CryptoKey)
                    ["user_equipment_warehouses"]!.AsArray());

            var preload = await PostEncryptedAsync(
                rebuiltProtocol,
                prefix,
                "/user/preload",
                reauthenticated,
                new JsonObject());
            var home = await PostEncryptedAsync(
                rebuiltProtocol,
                prefix,
                "/user/home",
                reauthenticated,
                new JsonObject());
            Assert.Equal(HttpStatusCode.OK, preload.StatusCode);
            Assert.Equal(HttpStatusCode.OK, home.StatusCode);
            AssertEquipmentIsVisible(
                rebuiltProtocol.DecryptResponseBody(preload, reauthenticated.CryptoKey),
                authId);
            AssertEquipmentIsVisible(
                rebuiltProtocol.DecryptResponseBody(home, reauthenticated.CryptoKey),
                authId);
        }

        Assert.Equal(1, await scope.CountAsync(
            "SELECT COUNT(*) FROM player_equipments WHERE user_id = @user_id AND auth_id = @auth_id AND warehouse_id IS NULL;",
            userId,
            authId));
        Assert.Equal(1, await scope.CountAsync(
            "SELECT COUNT(*) FROM player_operations WHERE user_id = @user_id AND route = 'warehouse/stock' AND state = 'completed';",
            userId));
        Assert.Equal(1, await scope.CountAsync(
            "SELECT COUNT(*) FROM player_operations WHERE user_id = @user_id AND route = 'warehouse/take_out' AND state = 'completed';",
            userId));
        Assert.Equal(assetLedgerCountBeforeWarehouse, await scope.CountAsync(
            "SELECT COUNT(*) FROM player_asset_ledger WHERE user_id = @user_id;",
            userId));
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task NativeWarehouseTakeOutBatchKeepsOwnershipAtomicityAndTransportReplay(string prefix)
    {
        await using var scope = await PostgresEquipmentWarehouseEndpointScope.CreateAsync();
        using var factory = scope.CreateFactory();
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);
        var other = await EstablishSessionAsync(protocol, prefix);
        var userId = long.Parse(session.UserId);
        var first = await scope.SeedEquipmentAsync(userId, status: 1, level: 10, extendedCount: 1);
        var second = await scope.SeedEquipmentAsync(userId, status: 0, level: 1, extendedCount: 0);
        var backpack = await scope.SeedEquipmentAsync(userId, status: 0, level: 1, extendedCount: 0);
        var foreign = await scope.SeedEquipmentAsync(long.Parse(other.UserId), status: 0, level: 1, extendedCount: 0);
        var ledgerBefore = await scope.CountAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id;", userId);

        var stock = await PostEncryptedAsync(protocol, prefix, "/warehouse/stock", session,
            new JsonObject { ["warehouse_id"] = 1, ["equipment_auth_ids"] = new JsonArray(first, second) });
        Assert.Equal(HttpStatusCode.OK, stock.StatusCode);

        JsonObject TakeOutBody(params int[] ids) => new()
        {
            ["warehouse_id"] = 1,
            ["warehouse_auth_ids"] = new JsonArray(ids.Select(id => (JsonNode?)JsonValue.Create(id)).ToArray()),
            ["user_id"] = userId, ["uuid"] = session.DeviceUuid
        };
        foreach (var (invalidId, error) in new[]
        {
            (backpack, "warehouse_equipment_not_stored"),
            (foreign, "warehouse_equipment_not_owned")
        })
        {
            var rejected = await PostEncryptedAsync(protocol, prefix, "/warehouse/take_out", session,
                TakeOutBody(first, invalidId));
            MirrorErrorAssertions.Rejected(rejected);
            Assert.Equal(error, MirrorErrorAssertions.Reason(rejected));
            Assert.Equal(2, await scope.CountAsync(
                "SELECT COUNT(*) FROM player_equipments WHERE user_id=@user_id AND warehouse_id=1;", userId));
            Assert.Equal(0, await scope.CountAsync(
                "SELECT COUNT(*) FROM equipment_warehouse_transport_replays WHERE user_id=@user_id AND route='warehouse/take_out';", userId));
        }

        var takenOut = await PostEncryptedAsync(protocol, prefix, "/warehouse/take_out", session,
            TakeOutBody(second, first));
        Assert.Equal(HttpStatusCode.OK, takenOut.StatusCode);
        var body = protocol.DecryptResponseBody(takenOut, session.CryptoKey);
        AssertWarehouseCount(body, 0);
        Assert.Empty(body["user_equipment_warehouses"]!.AsArray());
        AssertEquipmentIsVisible(body, first);
        AssertEquipmentIsVisible(body, second);
        AssertEquipmentIsVisible(body, backpack);
        AssertEquipmentIsHidden(body, foreign);
        var preserved = Assert.Single(body["user_equipments"]!.AsArray(),
            node => node!["auth_id"]!.GetValue<string>() == first.ToString())!;
        Assert.Equal("2", preserved["status"]!.GetValue<string>());
        Assert.Equal("10", preserved["level"]!.GetValue<string>());
        Assert.Equal("1", preserved["extended_count"]!.GetValue<string>());

        // Native and historical field names identify the same transport request,
        // including order-independent batches, so a retry cannot move assets twice.
        var replay = await PostEncryptedAsync(protocol, prefix, "/warehouse/take_out", session,
            new JsonObject { ["warehouse_id"] = 1, ["equipment_auth_ids"] = new JsonArray(first, second) });
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        Assert.True(JsonNode.DeepEquals(body, protocol.DecryptResponseBody(replay, session.CryptoKey)));
        Assert.Equal(1, await scope.CountAsync(
            "SELECT COUNT(*) FROM equipment_warehouse_transport_replays WHERE user_id=@user_id AND route='warehouse/take_out';", userId));
        Assert.Equal(3, await scope.CountAsync(
            "SELECT COUNT(*) FROM player_equipments WHERE user_id=@user_id AND warehouse_id IS NULL;", userId));
        Assert.Equal(ledgerBefore, await scope.CountAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id;", userId));
    }

    private static async Task<SessionCredentials> EstablishSessionAsync(
        ProtocolTestClient protocol,
        string prefix)
    {
        var uuid = $"postgres-equipment-warehouse-endpoint-{Guid.NewGuid():N}";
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

    private static Task<ProtocolHttpResponse> PostStockNumAsync(
        ProtocolTestClient protocol,
        string prefix,
        SessionCredentials session) =>
        PostEncryptedAsync(protocol, prefix, "/warehouse/stock_num", session, new JsonObject());

    private static Task<ProtocolHttpResponse> PostWarehouseListAsync(
        ProtocolTestClient protocol,
        string prefix,
        SessionCredentials session) =>
        PostEncryptedAsync(
            protocol,
            prefix,
            "/warehouse/list",
            session,
            new JsonObject { ["warehouse_id"] = 1 });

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

    private static JsonObject BuildWarehouseMoveBody(int authId) =>
        new()
        {
            ["warehouse_id"] = 1,
            ["equipment_auth_ids"] = new JsonArray(authId)
        };

    private static void AssertWarehouseCount(JsonObject body, int expectedCount)
    {
        var stockInfo = Assert.Single(body["stock_info"]!.AsArray())!.AsObject();
        Assert.Equal("1", RequiredString(stockInfo, "warehouse_id"));
        Assert.Equal(expectedCount.ToString(CultureInfo.InvariantCulture), RequiredString(stockInfo, "count"));
    }

    private static void AssertWarehouseContains(JsonObject body, int authId)
    {
        var equipment = Assert.Single(
            body["user_equipment_warehouses"]!.AsArray(),
            candidate => candidate is not null &&
                RequiredString(candidate.AsObject(), "auth_id") ==
                    authId.ToString(CultureInfo.InvariantCulture))!.AsObject();
        Assert.Equal("1", RequiredString(equipment, "warehouse_id"));
    }

    private static void AssertEquipmentIsHidden(JsonObject projection, int authId) =>
        Assert.DoesNotContain(
            projection["user_equipments"]!.AsArray(),
            equipment => equipment is not null &&
                RequiredString(equipment.AsObject(), "auth_id") ==
                    authId.ToString(CultureInfo.InvariantCulture));

    private static void AssertEquipmentIsVisible(JsonObject projection, int authId) =>
        Assert.Contains(
            projection["user_equipments"]!.AsArray(),
            equipment => equipment is not null &&
                RequiredString(equipment.AsObject(), "auth_id") ==
                    authId.ToString(CultureInfo.InvariantCulture));

    private static string RequiredString(JsonObject node, string propertyName) =>
        node[propertyName]?.GetValue<string>()
        ?? throw new InvalidOperationException($"Expected '{propertyName}' to be a string.");

    private sealed record SessionCredentials(
        string UserId,
        string CryptoKey,
        string AccessToken,
        string SessionId,
        string DeviceUuid);

    private sealed class PostgresEquipmentWarehouseEndpointScope : IAsyncDisposable
    {
        private readonly string schemaConnectionString;
        private readonly string schemaName;

        private PostgresEquipmentWarehouseEndpointScope(
            string schemaConnectionString,
            string schemaName,
            string connectionString)
        {
            this.schemaConnectionString = schemaConnectionString;
            this.schemaName = schemaName;
            ConnectionString = connectionString;
        }

        public string ConnectionString { get; }

        public static async Task<PostgresEquipmentWarehouseEndpointScope> CreateAsync()
        {
            var schemaConnectionString = PostgresTestEnvironment.RequireConnectionString();
            var schemaName = $"lostflag_equipment_warehouse_endpoint_{Guid.NewGuid():N}";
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
                return new PostgresEquipmentWarehouseEndpointScope(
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

        public PostgresEquipmentWarehouseEndpointFactory CreateFactory(
            IReadOnlyList<int>? randomValues = null) =>
            new(ConnectionString, randomValues);

        public Task<long> CountAsync(string sql, long userId, int? authId = null) =>
            ReadScalarAsync<long>(sql, userId, authId);

        public async Task<int> SeedEquipmentAsync(long userId, int status, int level, int extendedCount)
        {
            await using var connection = new NpgsqlConnection(ConnectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(
                """
                INSERT INTO player_equipments
                    (user_id, equipment_id, status, level, exp, extended_count, got_at, updated_at)
                VALUES (@user_id, 11001, @status, @level, 0, @extended_count, NOW(), NOW())
                RETURNING auth_id;
                """, connection);
            command.Parameters.AddWithValue("user_id", userId);
            command.Parameters.AddWithValue("status", status);
            command.Parameters.AddWithValue("level", level);
            command.Parameters.AddWithValue("extended_count", extendedCount);
            return Convert.ToInt32(await command.ExecuteScalarAsync());
        }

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

    private sealed class PostgresEquipmentWarehouseEndpointFactory(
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
