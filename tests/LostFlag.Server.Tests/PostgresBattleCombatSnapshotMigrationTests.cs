using System.Text.Json;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class PostgresBattleCombatSnapshotMigrationTests
{
    private static readonly JsonSerializerOptions SnapshotJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };

    [Fact]
    public async Task MigrationPreservesLegacyRowsAndProtectsCurrentCombatSnapshots()
    {
        var schemaConnectionString = PostgresTestEnvironment.RequireConnectionString();
        var schemaName = $"lostflag_battle_snapshot_{Guid.NewGuid():N}";
        var legacyActiveTicketId = Guid.NewGuid();
        var legacyCompletedTicketId = Guid.NewGuid();
        var currentTicketId = Guid.NewGuid();
        const long userId = 900000081;
        const long currentUserId = 900000082;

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
                80,
                CancellationToken.None);
            await ExecuteAsync(
                connectionString,
                $$"""
                INSERT INTO players
                    (user_id, device_uuid, alias_id, user_name, crypto_key, access_token)
                VALUES
                    ({{userId}}, 'combat-snapshot-device', 'combat-snapshot-alias',
                     'Combat snapshot', 'key', 'token'),
                    ({{currentUserId}}, 'current-combat-snapshot-device',
                     'current-combat-snapshot-alias', 'Current combat snapshot', 'key', 'token');

                INSERT INTO battle_tickets
                    (ticket_id, user_id, session_fingerprint, stage_id, deck_json,
                     request_fingerprint, started_at, stamina_cost, state)
                VALUES
                    ('{{legacyActiveTicketId:D}}', {{userId}}, 'legacy-active', 110110101,
                     '[]'::jsonb, 'legacy-active-request', '2026-09-02T00:00:00Z', 6, 'active');

                INSERT INTO battle_tickets
                    (ticket_id, user_id, session_fingerprint, stage_id, deck_json,
                     request_fingerprint, started_at, stamina_cost, state,
                     completed_request_fingerprint, completed_response_json, completed_at)
                VALUES
                    ('{{legacyCompletedTicketId:D}}', {{userId}}, 'legacy-completed', 110110101,
                     '[]'::jsonb, 'legacy-completed-request', '2026-09-02T00:01:00Z', 6,
                     'completed', 'legacy-finish', '{"ok":true}', '2026-09-02T00:02:00Z');
                """);

            var migrator = new PostgresSchemaMigrator(
                configuration,
                NullLogger<PostgresSchemaMigrator>.Instance);
            await migrator.MigrateAsync(CancellationToken.None);

            Assert.Equal(
                2L,
                await ScalarInt64Async(
                    connectionString,
                    "SELECT COUNT(*) FROM battle_tickets WHERE combat_snapshot_json IS NULL;"));

            var compatibleTicketId = Guid.NewGuid();
            await ExecuteAsync(
                connectionString,
                $$"""
                INSERT INTO battle_tickets
                    (ticket_id, user_id, session_fingerprint, stage_id, deck_json,
                     request_fingerprint, started_at, stamina_cost, state, expired_at)
                VALUES
                    ('{{compatibleTicketId:D}}', {{userId}}, 'new-compatible', 110110101,
                      '[]'::jsonb, 'new-missing-request', '2026-09-02T00:03:00Z', 6,
                      'expired', '2026-09-02T00:03:01Z');
                """);
            Assert.Equal(
                3L,
                await ScalarInt64Async(
                    connectionString,
                    "SELECT COUNT(*) FROM battle_tickets WHERE combat_snapshot_json IS NULL;"));

            var catalog = MainlineStageLedgerCatalog.LoadFromContentRoot(AppContext.BaseDirectory);
            var snapshot = BattleStageCombatSnapshotPolicy.ResolveMainline(
                FirstNormalStageSettlementPolicy.StageId,
                catalog)!;
            var snapshotJson = JsonSerializer.Serialize(snapshot, SnapshotJsonOptions);
            await InsertCurrentTicketAsync(
                connectionString,
                currentTicketId,
                currentUserId,
                FirstNormalStageSettlementPolicy.StageId,
                snapshotJson);

            Assert.Equal(
                1L,
                await ScalarInt64Async(
                    connectionString,
                    $"SELECT COUNT(*) FROM battle_tickets WHERE ticket_id = '{currentTicketId:D}' " +
                    "AND combat_snapshot_json ->> 'schema_version' = " +
                    $"'{BattleStageCombatSnapshotPolicy.SchemaVersion}';"));

            var incompleteSnapshot = JsonNode.Parse(snapshotJson)!.AsObject();
            incompleteSnapshot.Remove("enemies");
            var incomplete = await Assert.ThrowsAsync<PostgresException>(() =>
                InsertCurrentTicketAsync(
                    connectionString,
                    Guid.NewGuid(),
                    currentUserId,
                    FirstNormalStageSettlementPolicy.StageId,
                    incompleteSnapshot.ToJsonString()));
            Assert.Equal(PostgresErrorCodes.CheckViolation, incomplete.SqlState);

            var immutable = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(
                connectionString,
                $"UPDATE battle_tickets SET combat_snapshot_json = " +
                "jsonb_set(combat_snapshot_json, '{time_limit_seconds}', '91') " +
                $"WHERE ticket_id = '{currentTicketId:D}';"));
            Assert.Contains("snapshot columns are immutable", immutable.MessageText);

            await ExecuteAsync(
                connectionString,
                $"UPDATE battle_tickets SET state = 'expired', expired_at = " +
                $"'2026-09-02T00:05:00Z' WHERE ticket_id = '{currentTicketId:D}';");
            Assert.Equal(
                1L,
                await ScalarInt64Async(
                    connectionString,
                    $"SELECT COUNT(*) FROM battle_tickets WHERE ticket_id = '{currentTicketId:D}' " +
                    "AND state = 'expired';"));

            var stageMismatch = await Assert.ThrowsAsync<PostgresException>(() =>
                InsertCurrentTicketAsync(
                    connectionString,
                    Guid.NewGuid(),
                    currentUserId,
                    stageId: 110110102,
                    snapshotJson));
            Assert.Equal(PostgresErrorCodes.CheckViolation, stageMismatch.SqlState);

            Assert.Equal(
                1L,
                await ScalarInt64Async(
                    connectionString,
                    "SELECT COUNT(*) FROM schema_migrations " +
                    "WHERE version = 81 AND name = 'battle_combat_input_snapshot';"));
        }
        catch (NpgsqlException exception)
        {
            throw PostgresTestEnvironment.Unavailable(exception);
        }
        finally
        {
            try
            {
                await ExecuteAsync(
                    schemaConnectionString,
                    $"DROP SCHEMA IF EXISTS \"{schemaName}\" CASCADE;");
            }
            catch (NpgsqlException exception)
            {
                throw PostgresTestEnvironment.Unavailable(exception);
            }
        }
    }

    private static async Task InsertCurrentTicketAsync(
        string connectionString,
        Guid ticketId,
        long userId,
        int stageId,
        string snapshotJson)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        const string sql =
            """
            INSERT INTO battle_tickets
                (ticket_id, user_id, session_fingerprint, stage_id, deck_json,
                 request_fingerprint, started_at, stamina_cost, combat_snapshot_json, state)
            VALUES
                (@ticket_id, @user_id, @session_fingerprint, @stage_id, '[]'::jsonb,
                 @request_fingerprint, @started_at, 6, @combat_snapshot_json::jsonb, 'active');
            """;
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("ticket_id", ticketId);
        command.Parameters.AddWithValue("user_id", userId);
        command.Parameters.AddWithValue("session_fingerprint", $"current-{ticketId:N}");
        command.Parameters.AddWithValue("stage_id", stageId);
        command.Parameters.AddWithValue("request_fingerprint", $"request-{ticketId:N}");
        command.Parameters.AddWithValue(
            "started_at",
            new DateTimeOffset(2026, 9, 2, 0, 4, 0, TimeSpan.Zero));
        command.Parameters.AddWithValue("combat_snapshot_json", snapshotJson);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<long> ScalarInt64Async(string connectionString, string sql)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        return Convert.ToInt64(await command.ExecuteScalarAsync());
    }

    private static async Task ExecuteAsync(string connectionString, string sql)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }
}
