using System.Net;
using System.Text.Json.Nodes;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Microsoft.Extensions.Configuration;
using Npgsql;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class WarehouseRetirementIntegrationTests(LostFlagFactory factory) :
    IClassFixture<LostFlagFactory>
{
    [Theory]
    [InlineData("/api", 214)]
    [InlineData("/api0000", 214)]
    [InlineData("/api", 215)]
    [InlineData("/api0000", 215)]
    [InlineData("/api", 216)]
    [InlineData("/api0000", 216)]
    public async Task RetiredWarehouseQueriesAndTakeOutAreSafeWhileStockIsRejected(string prefix, int version)
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client, clientVersion: version);
        var session = await PostgresNormalShopEndpointIntegrationTests.EstablishSessionAsync(
            protocol,
            prefix);

        foreach (var (path, body) in new[]
                 {
                     ("/warehouse/stock_num", new JsonObject()),
                     ("/warehouse/list", new JsonObject { ["warehouse_id"] = 1 }),
                     ("/warehouse/stock", new JsonObject
                     {
                         ["warehouse_id"] = 1,
                         ["equipment_auth_ids"] = new JsonArray(7)
                     }),
                     ("/warehouse/take_out", new JsonObject
                     {
                         ["warehouse_id"] = 1,
                         ["warehouse_auth_ids"] = new JsonArray(7)
                     })
                 })
        {
            var response = await protocol.PostEncryptedAsync(
                prefix + path,
                session.CryptoKey,
                body,
                session.UserId,
                session.AccessToken,
                session.SessionId);

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            if (path == "/warehouse/stock")
            {
                Assert.Equal("4200", response.Envelope["error"]!["code"]!.GetValue<string>());
                Assert.Equal("warehouse_retired", response.Envelope["error"]!["reason"]!.GetValue<string>());
                Assert.Equal("50", Assert.Single(response.Envelope["error"]!["btns"]!.AsArray())!["type"]!.GetValue<string>());
            }
            else
            {
                var data = protocol.DecryptResponseBody(response, session.CryptoKey);
                if (path != "/warehouse/list")
                    Assert.Equal("0", data["stock_info"]![0]!["count"]!.GetValue<string>());
                if (path != "/warehouse/stock_num")
                    Assert.Empty(data["user_equipment_warehouses"]!.AsArray());
                if (path == "/warehouse/take_out")
                {
                    var repeated = await protocol.PostEncryptedAsync(prefix + path, session.CryptoKey,
                        body.DeepClone().AsObject(), session.UserId, session.AccessToken, session.SessionId);
                    Assert.Equal(HttpStatusCode.OK, repeated.StatusCode);
                    var replay = protocol.DecryptResponseBody(repeated, session.CryptoKey);
                    Assert.True(JsonNode.DeepEquals(data["user_equipments"], replay["user_equipments"]));
                }
            }
        }
    }
}

public sealed class WarehouseRetirementMigrationTests
{
    [Fact]
    public async Task MigrationReturnsAllStoredRowsWithoutChangingEquipmentFieldsAndIsIdempotent()
    {
        var schemaConnectionString = PostgresTestEnvironment.RequireConnectionString();
        var schemaName = $"lostflag_warehouse_retire_{Guid.NewGuid():N}";
        try
        {
            await ExecuteAsync(schemaConnectionString, $"CREATE SCHEMA \"{schemaName}\";");
            var connectionString = new NpgsqlConnectionStringBuilder(schemaConnectionString)
            {
                SearchPath = schemaName
            }.ConnectionString;
            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ConnectionStrings:LostFlag"] = connectionString
                })
                .Build();
            await PostgresTestEnvironment.ApplyMigrationsThroughAsync(
                configuration,
                181,
                CancellationToken.None);
            await ExecuteAsync(
                connectionString,
                """
                INSERT INTO players
                    (user_id, device_uuid, alias_id, user_name, crypto_key, access_token)
                VALUES
                    (700000901, 'warehouse-retire-device', 'L700000901', 'Warehouse Retire',
                     'warehouse-retire-key', 'warehouse-retire-token');
                INSERT INTO player_equipments
                    (user_id, equipment_id, status, level, exp, extended_count,
                     warehouse_id, got_at, updated_at)
                VALUES
                    (700000901, 31006, 1, 17, 321, 4, 1,
                     '2026-01-02T03:04:05Z', '2026-02-03T04:05:06Z'),
                    (700000901, 31007, 0, 2, 9, 1, 1,
                     '2026-03-04T05:06:07Z', '2026-03-05T06:07:08Z');
                """);

            var migrator = new PostgresSchemaMigrator(
                configuration,
                Microsoft.Extensions.Logging.Abstractions.NullLogger<PostgresSchemaMigrator>.Instance);
            await migrator.MigrateAsync(CancellationToken.None);
            await migrator.MigrateAsync(CancellationToken.None);

            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync();
            var rows = new List<string>();
            await using (var command = new NpgsqlCommand(
                """
                SELECT equipment_id, status, level, exp, extended_count,
                       warehouse_id, got_at, updated_at
                FROM player_equipments
                WHERE user_id = 700000901
                ORDER BY auth_id;
                """,
                connection))
            {
                await using var reader = await command.ExecuteReaderAsync();
                while (await reader.ReadAsync())
                {
                    rows.Add(string.Join(",", [
                        reader.GetInt32(0), reader.GetInt32(1), reader.GetInt32(2),
                        reader.GetInt32(3), reader.GetInt32(4),
                        reader.IsDBNull(5) ? "null" : reader.GetInt32(5).ToString(),
                        reader.GetFieldValue<DateTimeOffset>(6).ToString("O"),
                        reader.GetFieldValue<DateTimeOffset>(7).ToString("O")
                    ]));
                }
            }

            Assert.Equal(2, rows.Count);
            Assert.All(rows, row => Assert.Contains(",null,2026-", row));
            Assert.Contains(rows, row => row.StartsWith("31006,1,17,321,4,null,2026-01-02", StringComparison.Ordinal));
            Assert.Contains(rows, row => row.StartsWith("31007,0,2,9,1,null,2026-03-04", StringComparison.Ordinal));
            Assert.Equal(
                1L,
                await ScalarAsync(
                    connection,
                    "SELECT COUNT(*) FROM schema_migrations WHERE version = 182 AND name = 'retire_equipment_warehouse';"));
        }
        catch (NpgsqlException exception)
        {
            throw PostgresTestEnvironment.Unavailable(exception);
        }
        finally
        {
            await ExecuteAsync(schemaConnectionString, $"DROP SCHEMA IF EXISTS \"{schemaName}\" CASCADE;");
        }
    }

    private static async Task ExecuteAsync(string connectionString, string sql)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<long> ScalarAsync(NpgsqlConnection connection, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        return Convert.ToInt64(await command.ExecuteScalarAsync());
    }
}
