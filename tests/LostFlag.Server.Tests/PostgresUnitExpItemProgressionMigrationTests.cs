using LostFlag.Server.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class PostgresUnitExpItemProgressionMigrationTests
{
    [Fact]
    public async Task MigrationAddsGeneralOperationsAndPreservesHistoricalPreviewReplay()
    {
        var schemaConnectionString = PostgresTestEnvironment.RequireConnectionString();
        var schemaName = $"lostflag_unit_exp_{Guid.NewGuid():N}";
        const long userId = 900000060;

        try
        {
            await ExecuteAsync(schemaConnectionString, $"CREATE SCHEMA \"{schemaName}\";");
            var connectionString = new NpgsqlConnectionStringBuilder(schemaConnectionString)
            {
                SearchPath = schemaName
            }.ConnectionString;
            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(
                    new Dictionary<string, string?>
                    {
                        ["ConnectionStrings:LostFlag"] = connectionString
                    })
                .Build();

            await PostgresTestEnvironment.ApplyMigrationsThroughAsync(
                configuration,
                58,
                CancellationToken.None);
            await ExecuteAsync(
                connectionString,
                $$"""
                INSERT INTO players
                    (user_id, device_uuid, alias_id, user_name, crypto_key, access_token,
                     session_id, is_created)
                VALUES
                    ({{userId}}, 'unit-exp-device', 'unit-exp-alias',
                     'Unit EXP', 'key', 'token', 'session', TRUE);

                INSERT INTO player_unit_exp_item_transactions
                    (transaction_id, user_id, request_fingerprint, operation,
                     unit_id, item_id, item_count, before_level, before_exp,
                     after_level, after_exp, response_json, created_at)
                VALUES
                    ('{{Guid.NewGuid():D}}', {{userId}}, 'legacy-preview',
                     'unit_use_exp_items_preview_v1', 201, 3000001, 1,
                     1, 0, 2, 40, '{}', '2026-09-01T00:00:00Z');
                """);

            var migrator = new PostgresSchemaMigrator(
                configuration,
                NullLogger<PostgresSchemaMigrator>.Instance);
            await migrator.MigrateAsync(CancellationToken.None);

            Assert.Equal(
                1L,
                await ScalarInt64Async(
                    connectionString,
                    $"SELECT COUNT(*) FROM player_unit_exp_item_transactions WHERE user_id = {userId};"));
            Assert.Equal(
                1L,
                await ScalarInt64Async(
                    connectionString,
                    $"SELECT COUNT(*) FROM player_unit_exp_item_operations WHERE user_id = {userId};"));
            Assert.Equal(
                1L,
                await ScalarInt64Async(
                    connectionString,
                    $"SELECT COUNT(*) FROM player_unit_exp_item_operations " +
                    $"WHERE user_id = {userId} AND request_fingerprint = 'legacy-preview' " +
                    "AND is_legacy_operation AND replay_until = 'infinity'::timestamptz;"));
            Assert.Equal(
                1L,
                await ScalarInt64Async(
                    connectionString,
                    "SELECT COUNT(*) FROM schema_migrations " +
                    "WHERE version = 59 AND name = 'unit_exp_item_progression';"));

            var store = new PostgresBattleSettlementStore(configuration);
            await store.InitializeAsync(CancellationToken.None);
            var replay = await ((IUnitExpItemUseStore)store).UseExpItemsAsync(
                new UnitExpItemUseCommand(
                    userId,
                    "token",
                    "session",
                    "unit-exp-device",
                    201,
                    [new UnitExpItemUseLine(3000001, 1)],
                    1,
                    UnitExpItemProgressionPolicy.BuildLegacyOperationId(),
                    "legacy-preview",
                    DateTimeOffset.UtcNow,
                    IsLegacyOperation: true),
                (_, _) => throw new InvalidOperationException(
                    "A migrated preview must replay its original response."),
                CancellationToken.None);
            Assert.Equal(UnitExpItemUseStatus.Replayed, replay.Status);
            Assert.Equal("{}", replay.StoredResponseJson);

            await ExecuteAsync(
                connectionString,
                $$"""
                INSERT INTO player_unit_exp_item_operations
                    (transaction_id, user_id, operation_id, request_fingerprint,
                     is_legacy_operation, replay_until, rule_revision, unit_id,
                     item_lines, credited_exp, before_level, before_exp,
                     after_level, after_exp, response_json, created_at)
                VALUES
                    ('{{Guid.NewGuid():D}}', {{userId}}, 'unit-exp-migration-001',
                     'request-001', FALSE, NULL,
                     '{{UnitExpItemProgressionPolicy.Revision}}', 201,
                     '[{"ItemId":3000001,"ItemCount":1}]'::jsonb,
                     40, 1, 0, 2, 40, '{}', '2026-09-01T00:01:00Z');
                """);

            var duplicate = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(
                connectionString,
                $$"""
                INSERT INTO player_unit_exp_item_operations
                    (transaction_id, user_id, operation_id, request_fingerprint,
                     is_legacy_operation, replay_until, rule_revision, unit_id,
                     item_lines, credited_exp, before_level, before_exp,
                     after_level, after_exp, response_json, created_at)
                VALUES
                    ('{{Guid.NewGuid():D}}', {{userId}}, 'unit-exp-migration-001',
                     'request-002', FALSE, NULL,
                     '{{UnitExpItemProgressionPolicy.Revision}}', 201,
                     '[{"ItemId":3000001,"ItemCount":1}]'::jsonb,
                     7, 2, 40, 2, 47, '{}', '2026-09-01T00:02:00Z');
                """));
            Assert.Equal(PostgresErrorCodes.UniqueViolation, duplicate.SqlState);

            var invalidLegacy = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(
                connectionString,
                $$"""
                INSERT INTO player_unit_exp_item_operations
                    (transaction_id, user_id, operation_id, request_fingerprint,
                     is_legacy_operation, replay_until, rule_revision, unit_id,
                     item_lines, credited_exp, before_level, before_exp,
                     after_level, after_exp, response_json, created_at)
                VALUES
                    ('{{Guid.NewGuid():D}}', {{userId}}, 'legacy-unit-exp-invalid',
                     'request-003', TRUE, NULL,
                     '{{UnitExpItemProgressionPolicy.Revision}}', 201,
                     '[{"ItemId":3000001,"ItemCount":1}]'::jsonb,
                     7, 2, 40, 2, 47, '{}', '2026-09-01T00:03:00Z');
                """));
            Assert.Equal(PostgresErrorCodes.CheckViolation, invalidLegacy.SqlState);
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
