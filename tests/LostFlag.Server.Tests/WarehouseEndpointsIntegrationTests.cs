using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class WarehouseEndpointsIntegrationTests(LostFlagFactory factory) :
    IClassFixture<LostFlagFactory>
{
    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task WarehouseEndpointsServeTheDefaultEmptyWarehouseWithoutMutatingThePlayer(
        string prefix)
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);
        var store = factory.Services.GetRequiredService<IPlayerStore>();
        var before = JsonSerializer.SerializeToNode(
            await store.GetByUserIdAsync(
                long.Parse(session.UserId),
                CancellationToken.None));

        var stockNum = await protocol.PostEncryptedAsync(
            $"{prefix}/warehouse/stock_num",
            session.CryptoKey,
            new JsonObject(),
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.OK, stockNum.StatusCode);
        var stockNumBody = protocol.DecryptResponseBody(stockNum, session.CryptoKey);
        var stockInfo = Assert.IsType<JsonObject>(
            Assert.Single(stockNumBody["stock_info"]!.AsArray()));
        Assert.Equal("1", stockInfo["warehouse_id"]!.GetValue<string>());
        Assert.Equal("0", stockInfo["count"]!.GetValue<string>());

        var list = await protocol.PostEncryptedAsync(
            $"{prefix}/warehouse/list",
            session.CryptoKey,
            new JsonObject { ["warehouse_id"] = 1 },
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.OK, list.StatusCode);
        var listBody = protocol.DecryptResponseBody(list, session.CryptoKey);
        Assert.Empty(listBody["user_equipment_warehouses"]!.AsArray());

        var after = JsonSerializer.SerializeToNode(
            await store.GetByUserIdAsync(
                long.Parse(session.UserId),
                CancellationToken.None));
        Assert.True(
            JsonNode.DeepEquals(before, after),
            "The read-only warehouse endpoints changed the persisted player snapshot.");
    }

    [Fact]
    public async Task WarehouseListRejectsAnUnavailableWarehouse()
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api");

        var response = await protocol.PostEncryptedAsync(
            "/api/warehouse/list",
            session.CryptoKey,
            new JsonObject { ["warehouse_id"] = 2 },
            session.UserId,
            session.AccessToken,
            session.SessionId);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(
            "warehouse_not_available",
            response.Envelope["error"]!.AsObject()["code"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task WarehouseListRejectsMalformedWarehouseIdsWithProtocolErrors(string prefix)
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);
        var malformedBodies = new JsonObject[]
        {
            new(),
            new() { ["warehouse_id"] = null },
            new() { ["warehouse_id"] = "1" },
            new() { ["warehouse_id"] = new JsonObject() }
        };

        foreach (var body in malformedBodies)
        {
            var response = await protocol.PostEncryptedAsync(
                $"{prefix}/warehouse/list",
                session.CryptoKey,
                body,
                session.UserId,
                session.AccessToken,
                session.SessionId);

            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Equal(
                "invalid_warehouse_id",
                response.Envelope["error"]!.AsObject()["code"]!.GetValue<string>());
        }
    }

    [Fact]
    public async Task WarehouseListRejectsAForgedSessionWhenGlobalValidationIsRelaxed()
    {
        using var looseFactory = new MissionLooseSessionFactory();
        using var client = looseFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api");

        var response = await protocol.PostEncryptedAsync(
            "/api/warehouse/list",
            session.CryptoKey,
            new JsonObject { ["warehouse_id"] = 1 },
            session.UserId,
            session.AccessToken,
            $"{session.SessionId}-forged");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(
            "unauthorized",
            response.Envelope["error"]!.AsObject()["code"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task WarehouseMovesStayExplicitlyFailClosedWithoutPostgres(string prefix)
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);

        foreach (var path in new[] { "/warehouse/stock", "/warehouse/take_out" })
        {
            // The real client appends user_id and uuid to the two domain fields, so
            // the request has to clear the body guard and fail on persistence, not
            // on shape. Sending the bare pair alone would not cover that.
            var response = await protocol.PostEncryptedAsync(
                $"{prefix}{path}",
                session.CryptoKey,
                new JsonObject
                {
                    ["warehouse_id"] = 1,
                    ["equipment_auth_ids"] = new JsonArray(7),
                    ["user_id"] = session.UserId,
                    ["uuid"] = session.DeviceUuid
                },
                session.UserId,
                session.AccessToken,
                session.SessionId);

            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Equal(
                "warehouse_persistence_unavailable",
                response.Envelope["error"]!.AsObject()["code"]!.GetValue<string>());
        }
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task NativeWarehouseTakeOutBodyReachesPersistence(string prefix)
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);
        var response = await protocol.PostEncryptedAsync(
            $"{prefix}/warehouse/take_out",
            session.CryptoKey,
            new JsonObject
            {
                ["warehouse_id"] = 1,
                ["warehouse_auth_ids"] = new JsonArray(7),
                ["user_id"] = long.Parse(session.UserId),
                ["uuid"] = session.DeviceUuid
            },
            session.UserId,
            session.AccessToken,
            session.SessionId);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(
            "warehouse_persistence_unavailable",
            response.Envelope["error"]!.AsObject()["code"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task NativeWarehouseTakeOutRejectsMalformedClientBodies(string prefix)
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);
        var malformedIds = new JsonNode?[]
        {
            null, JsonValue.Create(7), JsonValue.Create("7"), new JsonArray(),
            new JsonArray(7, 7), new JsonArray(0), new JsonArray(-1),
            new JsonArray("7"), new JsonArray((JsonNode?)null),
            new JsonArray(Enumerable.Range(1, 501).Select(id => (JsonNode?)JsonValue.Create(id)).ToArray())
        };
        var bodies = malformedIds.Select(ids => new JsonObject
        {
            ["warehouse_id"] = 1, ["warehouse_auth_ids"] = ids
        }).ToList();
        bodies.Add(new JsonObject
        {
            ["warehouse_id"] = 1, ["warehouse_auth_ids"] = new JsonArray(7),
            ["equipment_auth_ids"] = new JsonArray(7)
        });
        bodies.Add(new JsonObject
        {
            ["warehouse_id"] = 1, ["warehouse_auth_ids"] = new JsonArray(7),
            ["unexpected_field"] = 1
        });

        foreach (var body in bodies)
        {
            body["user_id"] = long.Parse(session.UserId);
            body["uuid"] = session.DeviceUuid;
            var response = await protocol.PostEncryptedAsync(
                $"{prefix}/warehouse/take_out", session.CryptoKey, body,
                session.UserId, session.AccessToken, session.SessionId);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Equal("invalid_warehouse_request",
                response.Envelope["error"]!["code"]!.GetValue<string>());
        }

        var stockResponse = await protocol.PostEncryptedAsync(
            $"{prefix}/warehouse/stock", session.CryptoKey,
            new JsonObject { ["warehouse_id"] = 1, ["warehouse_auth_ids"] = new JsonArray(7) },
            session.UserId, session.AccessToken, session.SessionId);
        Assert.Equal(HttpStatusCode.BadRequest, stockResponse.StatusCode);
        Assert.Equal("invalid_warehouse_request",
            stockResponse.Envelope["error"]!["code"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("/warehouse/stock")]
    [InlineData("/warehouse/take_out")]
    public async Task WarehouseMovesStrictlyRejectMalformedClientBodies(string path)
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api");
        var malformedBodies = new JsonObject[]
        {
            new(),
            new() { ["warehouse_id"] = 1, ["equipment_auth_ids"] = new JsonArray() },
            new() { ["warehouse_id"] = "1", ["equipment_auth_ids"] = new JsonArray(7) },
            new() { ["warehouse_id"] = 1, ["equipment_auth_ids"] = new JsonArray(7, 7) },
            // This case used to send user_id as the "extra" key. The real client
            // appends user_id and uuid to every request body, so rejecting them
            // rejected every genuine call; an unknown key is what must fail here.
            new()
            {
                ["warehouse_id"] = 1,
                ["equipment_auth_ids"] = new JsonArray(7),
                ["unexpected_field"] = 1
            }
        };

        foreach (var body in malformedBodies)
        {
            var response = await protocol.PostEncryptedAsync(
                $"/api{path}",
                session.CryptoKey,
                body,
                session.UserId,
                session.AccessToken,
                session.SessionId);

            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Equal(
                "invalid_warehouse_request",
                response.Envelope["error"]!.AsObject()["code"]!.GetValue<string>());
        }
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task PostgresWarehouseEncryptedMovesReplayAndSurviveServiceRestart(string prefix)
    {
        var schemaConnectionString = PostgresTestEnvironment.RequireConnectionString();
        var schemaName = $"lostflag_warehouse_http_{Guid.NewGuid():N}";
        await ExecuteSchemaSqlAsync(
            schemaConnectionString,
            $"CREATE SCHEMA \"{schemaName}\";");
        try
        {
            var scopedConnectionString = new NpgsqlConnectionStringBuilder(schemaConnectionString)
            {
                SearchPath = schemaName,
                ApplicationName = schemaName
            }.ConnectionString;
            SessionCredentials session;
            int equipmentAuthId;
            JsonNode stockedBody;
            var stockOperationId = Guid.NewGuid().ToString("N");
            var takeOutOperationId = Guid.NewGuid().ToString("N");

            using (var firstFactory = CreatePostgresFactory(scopedConnectionString))
            using (var client = firstFactory.CreateClient())
            {
                var protocol = new ProtocolTestClient(client);
                session = await EstablishSessionAsync(protocol, prefix);
                equipmentAuthId = await InsertEquipmentAsync(
                    scopedConnectionString,
                    long.Parse(session.UserId));
                var request = new JsonObject
                {
                    ["warehouse_id"] = 1,
                    ["equipment_auth_ids"] = new JsonArray(equipmentAuthId)
                };

                var stocked = await protocol.PostEncryptedAsync(
                    $"{prefix}/warehouse/stock",
                    session.CryptoKey,
                    request,
                    session.UserId,
                    session.AccessToken,
                    session.SessionId,
                    operationId: stockOperationId);
                var replayed = await protocol.PostEncryptedAsync(
                    $"{prefix}/warehouse/stock",
                    session.CryptoKey,
                    request,
                    session.UserId,
                    session.AccessToken,
                    session.SessionId,
                    operationId: stockOperationId);

                Assert.Equal(HttpStatusCode.OK, stocked.StatusCode);
                Assert.Equal(HttpStatusCode.OK, replayed.StatusCode);
                stockedBody = protocol.DecryptResponseBody(stocked, session.CryptoKey);
                var replayedBody = protocol.DecryptResponseBody(replayed, session.CryptoKey);
                Assert.True(JsonNode.DeepEquals(stockedBody, replayedBody));
                Assert.Empty(stockedBody["user_equipments"]!.AsArray());
                Assert.Equal(
                    equipmentAuthId.ToString(),
                    Assert.Single(stockedBody["user_equipment_warehouses"]!.AsArray())!
                        ["auth_id"]!.GetValue<string>());
            }

            using (var restartedFactory = CreatePostgresFactory(scopedConnectionString))
            using (var client = restartedFactory.CreateClient())
            {
                var protocol = new ProtocolTestClient(client);
                var request = new JsonObject
                {
                    ["warehouse_id"] = 1,
                    ["equipment_auth_ids"] = new JsonArray(equipmentAuthId)
                };
                var stockReplayAfterRestart = await protocol.PostEncryptedAsync(
                    $"{prefix}/warehouse/stock",
                    session.CryptoKey,
                    request,
                    session.UserId,
                    session.AccessToken,
                    session.SessionId,
                    operationId: stockOperationId);
                Assert.Equal(HttpStatusCode.OK, stockReplayAfterRestart.StatusCode);
                Assert.True(JsonNode.DeepEquals(
                    stockedBody,
                    protocol.DecryptResponseBody(stockReplayAfterRestart, session.CryptoKey)));

                var listed = await protocol.PostEncryptedAsync(
                    $"{prefix}/warehouse/list",
                    session.CryptoKey,
                    new JsonObject { ["warehouse_id"] = 1 },
                    session.UserId,
                    session.AccessToken,
                    session.SessionId);
                Assert.Equal(HttpStatusCode.OK, listed.StatusCode);
                Assert.Single(
                    protocol.DecryptResponseBody(listed, session.CryptoKey)
                        ["user_equipment_warehouses"]!.AsArray());

                var takenOut = await protocol.PostEncryptedAsync(
                    $"{prefix}/warehouse/take_out",
                    session.CryptoKey,
                    request,
                    session.UserId,
                    session.AccessToken,
                    session.SessionId,
                    operationId: takeOutOperationId);
                var replayed = await protocol.PostEncryptedAsync(
                    $"{prefix}/warehouse/take_out",
                    session.CryptoKey,
                    request,
                    session.UserId,
                    session.AccessToken,
                    session.SessionId,
                    operationId: takeOutOperationId);

                Assert.Equal(HttpStatusCode.OK, takenOut.StatusCode);
                Assert.Equal(HttpStatusCode.OK, replayed.StatusCode);
                var takenOutBody = protocol.DecryptResponseBody(takenOut, session.CryptoKey);
                Assert.True(
                    JsonNode.DeepEquals(
                        takenOutBody,
                        protocol.DecryptResponseBody(replayed, session.CryptoKey)));
                Assert.Empty(takenOutBody["user_equipment_warehouses"]!.AsArray());
                Assert.Equal(
                    equipmentAuthId.ToString(),
                    Assert.Single(takenOutBody["user_equipments"]!.AsArray())!
                        ["auth_id"]!.GetValue<string>());
            }

            Assert.Equal(
                0L,
                await ScalarAsync(
                    scopedConnectionString,
                    "SELECT COUNT(*) FROM player_equipments WHERE warehouse_id IS NOT NULL;"));
        }
        catch (NpgsqlException exception)
        {
            throw PostgresTestEnvironment.Unavailable(exception);
        }
        finally
        {
            await ExecuteSchemaSqlAsync(
                schemaConnectionString,
                $"DROP SCHEMA IF EXISTS \"{schemaName}\" CASCADE;");
        }
    }

    private static async Task<SessionCredentials> EstablishSessionAsync(
        ProtocolTestClient protocol,
        string prefix)
    {
        var uuid = $"warehouse-{Guid.NewGuid():N}";
        var auth = await protocol.PostEncryptedAsync(
            $"{prefix}/user/auth",
            ProtocolCrypto.FixedKey,
            new JsonObject { ["uuid"] = uuid });
        Assert.Equal(HttpStatusCode.OK, auth.StatusCode);
        var authBody = protocol.DecryptResponseBody(auth, ProtocolCrypto.FixedKey);
        var account = new AccountCredentials(
            authBody["user_id"]!.GetValue<string>(),
            authBody["crypto_key"]!.GetValue<string>(),
            auth.Envelope["header"]!.AsObject()["access_token"]!.GetValue<string>(),
            uuid);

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
            loginBody["user_login"]!.AsObject()["session_id"]!.GetValue<string>(),
            account.DeviceUuid);
    }

    private static WebApplicationFactory<Program> CreatePostgresFactory(string connectionString) =>
        new LostFlagFactory().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Storage:Provider", "Postgres");
            builder.UseSetting("ConnectionStrings:LostFlag", connectionString);
        });

    private static async Task<int> InsertEquipmentAsync(string connectionString, long userId)
    {
        const string sql =
            """
            INSERT INTO player_equipments
                (user_id, equipment_id, status, level, exp, extended_count,
                 got_at, updated_at)
            VALUES
                (@user_id, 11001, 0, 1, 0, 0, NOW(), NOW())
            RETURNING auth_id;
            """;
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("user_id", userId);
        return Convert.ToInt32(await command.ExecuteScalarAsync());
    }

    private static async Task<long> ScalarAsync(string connectionString, string sql)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        return Convert.ToInt64(await command.ExecuteScalarAsync());
    }

    private static async Task ExecuteSchemaSqlAsync(string connectionString, string sql)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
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
        string SessionId,
        string DeviceUuid);
}
