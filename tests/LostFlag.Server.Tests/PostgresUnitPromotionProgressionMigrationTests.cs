using LostFlag.Server.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class PostgresUnitPromotionProgressionMigrationTests
{
    [Fact]
    public async Task Migration60BackfillsLegacyMinagiPromotionAndIsUpgradeSafe()
    {
        var schemaConnectionString = PostgresTestEnvironment.RequireConnectionString();
        var schemaName = $"lostflag_unit_promotion_{Guid.NewGuid():N}";
        var legacyTransactionId = Guid.NewGuid();
        var duplicateOperationTransactionId = Guid.NewGuid();
        const long userId = 900000061;
        const string requestFingerprint = "legacy-minagi-promotion";
        const string legacyResponseJson =
            """{"user_units":[{"unit_id":"201","promotion_level":"1"}],"user_items":[]}""";
        var migratedOperationId = $"migrated-promotion:{legacyTransactionId:D}";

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
                59,
                CancellationToken.None);
            await ExecuteAsync(
                connectionString,
                $$"""
                INSERT INTO players
                    (user_id, device_uuid, alias_id, user_name, crypto_key, access_token,
                     session_id, is_created)
                VALUES
                    ({{userId}}, 'unit-promotion-device', 'unit-promotion-alias',
                     'Unit Promotion', 'key', 'token', 'session', TRUE);

                INSERT INTO player_unit_promotion_transactions
                    (transaction_id, user_id, request_fingerprint, operation,
                     unit_id, before_promotion_level, after_promotion_level,
                     response_json, created_at)
                VALUES
                    ('{{legacyTransactionId:D}}', {{userId}}, '{{requestFingerprint}}',
                     'unit_promotion:v1', 201, 0, 1,
                     '{{legacyResponseJson}}', '2026-09-01T00:00:00Z');
                """);

            var migrator = new PostgresSchemaMigrator(
                configuration,
                NullLogger<PostgresSchemaMigrator>.Instance);
            await migrator.MigrateAsync(CancellationToken.None);
            await migrator.MigrateAsync(CancellationToken.None);

            Assert.Equal(
                1L,
                await ScalarInt64Async(
                    connectionString,
                    $$"""
                    SELECT COUNT(*)
                    FROM player_unit_promotion_transactions
                    WHERE transaction_id = '{{legacyTransactionId:D}}'
                      AND user_id = {{userId}};
                    """));
            Assert.Equal(
                1L,
                await ScalarInt64Async(
                    connectionString,
                    $$"""
                    SELECT COUNT(*)
                    FROM player_unit_promotion_operations
                    WHERE transaction_id = '{{legacyTransactionId:D}}'
                      AND user_id = {{userId}}
                      AND operation_id = '{{migratedOperationId}}'
                      AND request_fingerprint = '{{requestFingerprint}}'
                      AND is_legacy_operation
                      AND replay_until = created_at + INTERVAL '15 seconds'
                      AND rule_revision = 'unit-promotion-preview-legacy/v1'
                      AND rule_fingerprint = '{{requestFingerprint}}'
                      AND unit_id = 201
                      AND before_promotion_level = 0
                      AND after_promotion_level = 1
                      AND response_json = '{{legacyResponseJson}}';
                    """));
            Assert.Equal(
                1L,
                await ScalarInt64Async(
                    connectionString,
                    $$"""
                    SELECT COUNT(*)
                    FROM player_unit_promotion_operations
                    WHERE transaction_id = '{{legacyTransactionId:D}}'
                      AND rule_snapshot_json @> '{
                          "source_id": 20101,
                          "unit_id": 201,
                          "before_promotion_level": 0,
                          "after_promotion_level": 1,
                          "minimum_unit_rank": 0,
                          "minimum_unit_level": 1,
                          "skill_max_step": 2,
                          "materials": [
                              {"assortment_type": 2201, "item_id": 4000201, "count": 1},
                              {"assortment_type": 2201, "item_id": 4000301, "count": 1},
                              {"assortment_type": 2201, "item_id": 4000601, "count": 2}
                          ]
                      }'::jsonb
                      AND jsonb_array_length(rule_snapshot_json -> 'materials') = 3;
                    """));
            Assert.Equal(
                1L,
                await ScalarInt64Async(
                    connectionString,
                    "SELECT COUNT(*) FROM information_schema.tables " +
                    "WHERE table_schema = current_schema() " +
                    "AND table_name = 'player_unit_promotion_transactions';"));
            Assert.Equal(
                1L,
                await ScalarInt64Async(
                    connectionString,
                    "SELECT COUNT(*) FROM schema_migrations " +
                    "WHERE version = 60 AND name = 'unit_promotion_progression';"));

            await ExecuteAsync(
                connectionString,
                $$"""
                INSERT INTO player_unit_promotion_operations
                    (transaction_id, user_id, operation_id, request_fingerprint,
                     is_legacy_operation, replay_until, rule_revision,
                     rule_snapshot_json, rule_fingerprint, unit_id,
                     before_promotion_level, after_promotion_level, response_json, created_at)
                VALUES
                    ('{{duplicateOperationTransactionId:D}}', {{userId}}, 'promotion-duplicate',
                     'promotion-duplicate-request', FALSE, NULL, 'test-rule/v1',
                     '{"unit_id": 201}'::jsonb, 'test-rule-fingerprint', 201,
                     0, 1, '{}', '2026-09-01T00:01:00Z');
                """);

            var duplicate = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(
                connectionString,
                $$"""
                INSERT INTO player_unit_promotion_operations
                    (transaction_id, user_id, operation_id, request_fingerprint,
                     is_legacy_operation, replay_until, rule_revision,
                     rule_snapshot_json, rule_fingerprint, unit_id,
                     before_promotion_level, after_promotion_level, response_json, created_at)
                VALUES
                    ('{{Guid.NewGuid():D}}', {{userId}}, 'promotion-duplicate',
                     'promotion-duplicate-conflict', FALSE, NULL, 'test-rule/v1',
                     '{"unit_id": 201}'::jsonb, 'test-rule-fingerprint', 201,
                     1, 2, '{}', '2026-09-01T00:02:00Z');
                """));
            Assert.Equal(PostgresErrorCodes.UniqueViolation, duplicate.SqlState);

            var invalidLegacyReplay = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(
                connectionString,
                $$"""
                INSERT INTO player_unit_promotion_operations
                    (transaction_id, user_id, operation_id, request_fingerprint,
                     is_legacy_operation, replay_until, rule_revision,
                     rule_snapshot_json, rule_fingerprint, unit_id,
                     before_promotion_level, after_promotion_level, response_json, created_at)
                VALUES
                    ('{{Guid.NewGuid():D}}', {{userId}}, 'promotion-invalid-legacy',
                     'promotion-invalid-legacy-request', TRUE, NULL, 'test-rule/v1',
                     '{"unit_id": 201}'::jsonb, 'test-rule-fingerprint', 201,
                     0, 1, '{}', '2026-09-01T00:03:00Z');
                """));
            Assert.Equal(PostgresErrorCodes.CheckViolation, invalidLegacyReplay.SqlState);

            var invalidPromotionLevel = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(
                connectionString,
                $$"""
                INSERT INTO player_unit_promotion_operations
                    (transaction_id, user_id, operation_id, request_fingerprint,
                     is_legacy_operation, replay_until, rule_revision,
                     rule_snapshot_json, rule_fingerprint, unit_id,
                     before_promotion_level, after_promotion_level, response_json, created_at)
                VALUES
                    ('{{Guid.NewGuid():D}}', {{userId}}, 'promotion-invalid-level',
                     'promotion-invalid-level-request', FALSE, NULL, 'test-rule/v1',
                     '{"unit_id": 201}'::jsonb, 'test-rule-fingerprint', 201,
                     0, 0, '{}', '2026-09-01T00:04:00Z');
                """));
            Assert.Equal(PostgresErrorCodes.CheckViolation, invalidPromotionLevel.SqlState);

            var invalidRuleSnapshot = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(
                connectionString,
                $$"""
                INSERT INTO player_unit_promotion_operations
                    (transaction_id, user_id, operation_id, request_fingerprint,
                     is_legacy_operation, replay_until, rule_revision,
                     rule_snapshot_json, rule_fingerprint, unit_id,
                     before_promotion_level, after_promotion_level, response_json, created_at)
                VALUES
                    ('{{Guid.NewGuid():D}}', {{userId}}, 'promotion-invalid-snapshot',
                     'promotion-invalid-snapshot-request', FALSE, NULL, 'test-rule/v1',
                     '[]'::jsonb, 'test-rule-fingerprint', 201,
                     0, 1, '{}', '2026-09-01T00:05:00Z');
                """));
            Assert.Equal(PostgresErrorCodes.CheckViolation, invalidRuleSnapshot.SqlState);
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
