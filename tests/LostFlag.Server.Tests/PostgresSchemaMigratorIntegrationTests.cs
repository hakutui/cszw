using LostFlag.Server.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class PostgresSchemaMigratorIntegrationTests
{
    [Fact]
    public async Task EnhancementMigrationPreservesExistingActiveEquipmentRows()
    {
        var schemaConnectionString = PostgresTestEnvironment.RequireConnectionString();
        var schemaName = $"lostflag_enhancement_migration_{Guid.NewGuid():N}";
        try
        {
            await ExecuteSchemaSqlAsync(
                schemaConnectionString,
                $"CREATE SCHEMA \"{schemaName}\";");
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
                32,
                CancellationToken.None);
            await ExecuteSchemaSqlAsync(
                connectionString,
                """
                INSERT INTO players
                    (user_id, device_uuid, alias_id, user_name, crypto_key, access_token)
                VALUES
                    (3301, 'enhancement-migration-device', 'E3301',
                     'Migration Player', 'migration-key', 'migration-token');
                INSERT INTO player_equipments
                    (user_id, equipment_id, status, level, exp,
                     extended_count, got_at, updated_at)
                VALUES
                    (3301, 11001, 0, 1, 0, 0,
                     TIMESTAMPTZ '2026-08-31 00:00:00+00',
                     TIMESTAMPTZ '2026-08-31 00:00:00+00');
                """);

            var migrator = new PostgresSchemaMigrator(
                configuration,
                NullLogger<PostgresSchemaMigrator>.Instance);
            await migrator.MigrateAsync(CancellationToken.None);
            await migrator.MigrateAsync(CancellationToken.None);

            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync();
            Assert.Equal(
                1L,
                await ScalarInt64Async(
                    connection,
                    """
                    SELECT COUNT(*)
                    FROM player_equipments
                    WHERE user_id = 3301
                      AND equipment_id = 11001
                      AND sold_at IS NULL
                      AND consumed_at IS NULL
                      AND consumed_by_enhancement_id IS NULL;
                    """));
            Assert.Equal(
                1L,
                await ScalarInt64Async(
                    connection,
                    "SELECT COUNT(*) FROM schema_migrations WHERE version = 33 AND name = 'equipment_enhancement_local_rule';"));
            Assert.Equal(
                1L,
                await ScalarInt64Async(
                    connection,
                    "SELECT COUNT(*) FROM schema_migrations WHERE version = 34 AND name = 'equipment_enhancement_material_identity';"));

            await using var invalid = new NpgsqlCommand(
                "UPDATE player_equipments SET consumed_at = NOW() WHERE user_id = 3301;",
                connection);
            var exception = await Assert.ThrowsAsync<PostgresException>(
                () => invalid.ExecuteNonQueryAsync());
            Assert.Equal(PostgresErrorCodes.CheckViolation, exception.SqlState);
        }
        catch (NpgsqlException exception)
        {
            throw PostgresTestEnvironment.Unavailable(exception);
        }
        finally
        {
            try
            {
                await ExecuteSchemaSqlAsync(
                    schemaConnectionString,
                    $"DROP SCHEMA IF EXISTS \"{schemaName}\" CASCADE;");
            }
            catch (NpgsqlException exception)
            {
                throw PostgresTestEnvironment.Unavailable(exception);
            }
        }
    }

    [Fact]
    public async Task MaterialIdentityMigrationUpgradesVersion33OrdersAndEnforcesBinding()
    {
        var schemaConnectionString = PostgresTestEnvironment.RequireConnectionString();
        var schemaName = $"lostflag_enhancement_identity_{Guid.NewGuid():N}";
        var legacyEnhancementId = Guid.NewGuid();
        var validEnhancementId = Guid.NewGuid();
        var invalidEnhancementId = Guid.NewGuid();
        try
        {
            await ExecuteSchemaSqlAsync(
                schemaConnectionString,
                $"CREATE SCHEMA \"{schemaName}\";");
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
                33,
                CancellationToken.None);
            await ExecuteSchemaSqlAsync(
                connectionString,
                $$"""
                INSERT INTO players
                    (user_id, device_uuid, alias_id, user_name, crypto_key, access_token)
                VALUES
                    (3401, 'enhancement-identity-legacy', 'E3401',
                     'Legacy Enhancement Player', 'legacy-key', 'legacy-token');
                INSERT INTO player_equipments
                    (auth_id, user_id, equipment_id, status, level, exp,
                     extended_count, got_at, updated_at)
                    OVERRIDING SYSTEM VALUE
                VALUES
                    (34001, 3401, 11001, 0, 1, 0, 0,
                     TIMESTAMPTZ '2026-08-31 00:00:00+00',
                     TIMESTAMPTZ '2026-08-31 00:00:00+00'),
                    (34002, 3401, 11002, 0, 1, 0, 0,
                     TIMESTAMPTZ '2026-08-31 00:00:00+00',
                     TIMESTAMPTZ '2026-08-31 00:00:00+00');
                INSERT INTO equipment_enhancement_orders
                    (enhancement_id, user_id, operation_id, request_fingerprint,
                     rule_revision, base_auth_id, material_auth_ids_json,
                     before_level, before_exp, after_level, after_exp, added_exp,
                     response_json, requested_at, replay_until, completed_at)
                VALUES
                    ('{{legacyEnhancementId:D}}', 3401, NULL, 'legacy-material-identity',
                     'lostflag-equipment-enhance-master-57701-levels/v1',
                     34001, '[34002]'::jsonb, 1, 0, 2, 24, 24, '{}',
                     TIMESTAMPTZ '2026-08-31 00:00:00+00',
                     TIMESTAMPTZ '2026-08-31 00:00:15+00',
                     TIMESTAMPTZ '2026-08-31 00:00:00+00');
                UPDATE player_equipments
                SET consumed_at = TIMESTAMPTZ '2026-08-31 00:00:00+00',
                    consumed_by_enhancement_id = '{{legacyEnhancementId:D}}'
                WHERE user_id = 3401 AND auth_id = 34002;
                """);

            var migrator = new PostgresSchemaMigrator(
                configuration,
                NullLogger<PostgresSchemaMigrator>.Instance);
            await migrator.MigrateAsync(CancellationToken.None);
            await migrator.MigrateAsync(CancellationToken.None);

            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync();
            Assert.Equal(
                34002L,
                await ScalarInt64Async(
                    connection,
                    $"SELECT material_auth_id FROM equipment_enhancement_orders WHERE enhancement_id = '{legacyEnhancementId:D}'::uuid;"));
            Assert.Equal(
                1L,
                await ScalarInt64Async(
                    connection,
                    "SELECT COUNT(*) FROM schema_migrations WHERE version = 34 AND name = 'equipment_enhancement_material_identity';"));

            await ExecuteSchemaSqlAsync(
                connectionString,
                """
                INSERT INTO players
                    (user_id, device_uuid, alias_id, user_name, crypto_key, access_token)
                VALUES
                    (3402, 'enhancement-identity-valid', 'E3402',
                     'Valid Enhancement Player', 'valid-key', 'valid-token'),
                    (3403, 'enhancement-identity-invalid', 'E3403',
                     'Invalid Enhancement Player', 'invalid-key', 'invalid-token');
                INSERT INTO player_equipments
                    (auth_id, user_id, equipment_id, status, level, exp,
                     extended_count, got_at, updated_at)
                    OVERRIDING SYSTEM VALUE
                VALUES
                    (34201, 3402, 11001, 0, 1, 0, 0,
                     TIMESTAMPTZ '2026-08-31 00:00:00+00',
                     TIMESTAMPTZ '2026-08-31 00:00:00+00'),
                    (34202, 3402, 11002, 0, 1, 0, 0,
                     TIMESTAMPTZ '2026-08-31 00:00:00+00',
                     TIMESTAMPTZ '2026-08-31 00:00:00+00'),
                    (34301, 3403, 11001, 0, 1, 0, 0,
                     TIMESTAMPTZ '2026-08-31 00:00:00+00',
                     TIMESTAMPTZ '2026-08-31 00:00:00+00'),
                    (34302, 3403, 11002, 0, 1, 0, 0,
                     TIMESTAMPTZ '2026-08-31 00:00:00+00',
                     TIMESTAMPTZ '2026-08-31 00:00:00+00');
                """);

            await using (var validTransaction = await connection.BeginTransactionAsync())
            {
                await ExecuteInTransactionAsync(
                    connection,
                    validTransaction,
                    $$"""
                    UPDATE player_equipments
                    SET consumed_at = TIMESTAMPTZ '2026-08-31 00:00:00+00',
                        consumed_by_enhancement_id = '{{validEnhancementId:D}}'
                    WHERE user_id = 3402 AND auth_id = 34202;
                    INSERT INTO equipment_enhancement_orders
                        (enhancement_id, user_id, operation_id, request_fingerprint,
                         rule_revision, base_auth_id, material_auth_id,
                         material_auth_ids_json, before_level, before_exp,
                         after_level, after_exp, added_exp, response_json,
                         requested_at, replay_until, completed_at)
                    VALUES
                        ('{{validEnhancementId:D}}', 3402, NULL, 'valid-material-identity',
                         'lostflag-equipment-enhance-master-57701-levels/v1',
                         34201, 34202, '[34202]'::jsonb, 1, 0, 2, 24, 24, '{}',
                         TIMESTAMPTZ '2026-08-31 00:00:00+00',
                         TIMESTAMPTZ '2026-08-31 00:00:15+00',
                         TIMESTAMPTZ '2026-08-31 00:00:00+00');
                    """);
                await validTransaction.CommitAsync();
            }

            await using (var invalidTransaction = await connection.BeginTransactionAsync())
            {
                await ExecuteInTransactionAsync(
                    connection,
                    invalidTransaction,
                    $$"""
                    UPDATE player_equipments
                    SET consumed_at = TIMESTAMPTZ '2026-08-31 00:00:00+00',
                        consumed_by_enhancement_id = '{{invalidEnhancementId:D}}'
                    WHERE user_id = 3403 AND auth_id = 34302;
                    INSERT INTO equipment_enhancement_orders
                        (enhancement_id, user_id, operation_id, request_fingerprint,
                         rule_revision, base_auth_id, material_auth_id,
                         material_auth_ids_json, before_level, before_exp,
                         after_level, after_exp, added_exp, response_json,
                         requested_at, replay_until, completed_at)
                    VALUES
                        ('{{invalidEnhancementId:D}}', 3403, NULL, 'invalid-material-identity',
                         'lostflag-equipment-enhance-master-57701-levels/v1',
                         34301, 34303, '[34303]'::jsonb, 1, 0, 2, 24, 24, '{}',
                         TIMESTAMPTZ '2026-08-31 00:00:00+00',
                         TIMESTAMPTZ '2026-08-31 00:00:15+00',
                         TIMESTAMPTZ '2026-08-31 00:00:00+00');
                    """);
                var exception = await Assert.ThrowsAsync<PostgresException>(
                    () => invalidTransaction.CommitAsync());
                Assert.Equal(PostgresErrorCodes.ForeignKeyViolation, exception.SqlState);
            }

            await using var deletePlayer = new NpgsqlCommand(
                "DELETE FROM players WHERE user_id IN (3401, 3402);",
                connection);
            Assert.Equal(2, await deletePlayer.ExecuteNonQueryAsync());
        }
        catch (NpgsqlException exception)
        {
            throw PostgresTestEnvironment.Unavailable(exception);
        }
        finally
        {
            try
            {
                await ExecuteSchemaSqlAsync(
                    schemaConnectionString,
                    $"DROP SCHEMA IF EXISTS \"{schemaName}\" CASCADE;");
            }
            catch (NpgsqlException exception)
            {
                throw PostgresTestEnvironment.Unavailable(exception);
            }
        }
    }

    [Fact]
    public async Task MigratorAppliesEmbeddedCatalogOnceAndSurvivesRestart()
    {
        var schemaConnectionString = PostgresTestEnvironment.RequireConnectionString();
        var schemaName = $"lostflag_schema_migrations_{Guid.NewGuid():N}";
        try
        {
            await ExecuteSchemaSqlAsync(
                schemaConnectionString,
                $"CREATE SCHEMA \"{schemaName}\";");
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

            var first = new PostgresSchemaMigrator(
                configuration,
                NullLogger<PostgresSchemaMigrator>.Instance);
            await first.MigrateAsync(CancellationToken.None);
            var restarted = new PostgresSchemaMigrator(
                configuration,
                NullLogger<PostgresSchemaMigrator>.Instance);
            await restarted.MigrateAsync(CancellationToken.None);

            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync();
            Assert.Equal(
                (long)PostgresSchemaMigrator.LoadEmbeddedMigrations(
                    typeof(PostgresSchemaMigrator).Assembly).Count,
                await ScalarInt64Async(
                    connection,
                    "SELECT COUNT(*) FROM schema_migrations;"));
            Assert.Equal(
                1L,
                await ScalarInt64Async(
                    connection,
                    "SELECT COUNT(*) FROM information_schema.tables WHERE table_schema = current_schema() AND table_name = 'player_operations';"));
            Assert.Equal(
                3L,
                await ScalarInt64Async(
                    connection,
                    """
                    SELECT COUNT(*)
                    FROM information_schema.key_column_usage
                    WHERE table_schema = current_schema()
                      AND table_name = 'player_operations'
                      AND constraint_name = 'player_operations_pkey';
                    """));
            Assert.Equal(
                5L,
                await ScalarInt64Async(
                    connection,
                    """
                    SELECT COUNT(*)
                    FROM information_schema.tables
                    WHERE table_schema = current_schema()
                      AND table_name IN (
                          'players',
                          'player_asset_ledger',
                          'normal_shop_orders',
                          'normal_gacha_alpha_orders',
                          'accounts');
                    """));
        }
        catch (NpgsqlException exception)
        {
            throw PostgresTestEnvironment.Unavailable(exception);
        }
        finally
        {
            try
            {
                await ExecuteSchemaSqlAsync(
                    schemaConnectionString,
                    $"DROP SCHEMA IF EXISTS \"{schemaName}\" CASCADE;");
            }
            catch (NpgsqlException exception)
            {
                throw PostgresTestEnvironment.Unavailable(exception);
            }
        }
    }

    private static async Task<long> ScalarInt64Async(
        NpgsqlConnection connection,
        string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        return Convert.ToInt64(await command.ExecuteScalarAsync());
    }

    private static async Task ExecuteInTransactionAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task ExecuteSchemaSqlAsync(string connectionString, string sql)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }
}
