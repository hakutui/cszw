using LostFlag.Server.Storage;
using Microsoft.Extensions.Configuration;
using Npgsql;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class PostgresEquipmentEnhancementGrowthMigrationTests
{
    [Fact]
    public async Task Migration133AcceptsPureGrowthAndRejectsUnmatchedGrowthDebit()
    {
        var schemaConnectionString = PostgresTestEnvironment.RequireConnectionString();
        var schemaName = $"lostflag_equipment_enhance_growth_{Guid.NewGuid():N}";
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
                132,
                CancellationToken.None);

            await ExecuteAsync(connectionString, LoadMigration133Sql());
            Assert.Equal(1, await ScalarAsync(
                connectionString,
                "SELECT COUNT(*) FROM information_schema.tables " +
                "WHERE table_schema = current_schema() " +
                "AND table_name = 'equipment_enhancement_v2_order_growth_materials';"));
            Assert.Equal(2, await ScalarAsync(
                connectionString,
                "SELECT COUNT(*) FROM information_schema.columns " +
                "WHERE table_schema = current_schema() " +
                "AND table_name = 'equipment_enhancement_v2_orders' " +
                "AND column_name IN ('growth_asset_operation_key', 'growth_material_count');"));
            await ExecuteTransactionAsync(
                connectionString,
                """
                INSERT INTO players
                    (user_id, device_uuid, alias_id, user_name, crypto_key,
                     access_token, session_id, is_created)
                VALUES
                    (900000131, 'enhance-growth-valid-device',
                     'enhance-growth-valid-alias', 'Enhance Growth Valid',
                     'key', 'token', 'session', TRUE);

                INSERT INTO player_equipments
                    (auth_id, user_id, equipment_id, status, level, exp,
                     extended_count, got_at, updated_at)
                    OVERRIDING SYSTEM VALUE
                VALUES
                    (131001, 900000131, 11001, 0, 2, 40, 0,
                     '2026-09-30T00:00:00Z', '2026-09-30T00:00:00Z');

                INSERT INTO player_asset_balances
                    (user_id, assortment_type, asset_id, amount, updated_at)
                VALUES
                    (900000131, 2501, 12001, 0, '2026-09-30T00:00:00Z');

                INSERT INTO player_asset_transactions
                    (transaction_id, user_id, operation_key, request_fingerprint,
                     source_kind, source_id, before_assets_json, after_assets_json,
                     response_json, created_at)
                VALUES
                    ('13100000-0000-0000-0000-000000000001', 900000131,
                     'equipment_enhance:13100000000000000000000000000001',
                     'growth-migration-valid', 'equipment_enhancement', 11001,
                     '{"GrowthEquipments":[{"EquipmentId":12001,"Amount":1}]}',
                     '{"GrowthEquipments":[{"EquipmentId":12001,"Amount":0}]}',
                     '{}', '2026-09-30T00:00:00Z');

                INSERT INTO player_asset_ledger
                    (user_id, source_key, ticket_id, source_kind, source_id,
                     assortment_type, asset_id, delta, created_at)
                VALUES
                    (900000131,
                     'asset_transaction:equipment_enhance:13100000000000000000000000000001:0',
                     NULL, 'equipment_enhancement', 11001, 2501, 12001, -1,
                     '2026-09-30T00:00:00Z');

                INSERT INTO equipment_enhancement_v2_orders
                    (enhancement_id, user_id, operation_id, request_fingerprint,
                     growth_asset_operation_key, rule_revision, catalog_revision,
                     base_auth_id, target_equipment_id, material_auth_ids_json,
                     material_count, growth_material_count,
                     before_level, before_exp, before_extended_count,
                     after_level, after_exp, after_extended_count,
                     level_cap, cap_exp, offered_exp, applied_exp, overflow_exp,
                     response_json, requested_at, replay_until, completed_at)
                VALUES
                    ('13100000-0000-0000-0000-000000000001', 900000131, NULL,
                     'growth-migration-valid',
                     'equipment_enhance:13100000000000000000000000000001',
                     'lostflag-equipment-enhance-master-57701-levels/v2',
                     'equipment-progression-57701/v1', 131001, 11001, '[]'::jsonb,
                     0, 1, 1, 0, 0, 2, 40, 0, 10, 888, 40, 40, 0, '{}',
                     '2026-09-30T00:00:00Z', '2026-09-30T00:00:15Z',
                     '2026-09-30T00:00:00Z');

                INSERT INTO equipment_enhancement_v2_order_growth_materials
                    (enhancement_id, user_id, material_index, assortment_type,
                     equipment_id, before_num, consumed_num, after_num, material_exp)
                VALUES
                    ('13100000-0000-0000-0000-000000000001', 900000131, 1,
                     2501, 12001, 1, 1, 0, 40);
                """);
            Assert.Equal(1, await ScalarAsync(
                connectionString,
                "SELECT COUNT(*) FROM equipment_enhancement_v2_orders " +
                "WHERE user_id = 900000131 AND material_count = 0 " +
                "AND growth_material_count = 1;"));

            var exception = await Assert.ThrowsAsync<PostgresException>(() =>
                ExecuteTransactionAsync(
                    connectionString,
                    """
                INSERT INTO players
                    (user_id, device_uuid, alias_id, user_name, crypto_key,
                     access_token, session_id, is_created)
                VALUES
                    (900000132, 'enhance-growth-device', 'enhance-growth-alias',
                     'Enhance Growth', 'key', 'token', 'session', TRUE);

                INSERT INTO player_equipments
                    (auth_id, user_id, equipment_id, status, level, exp,
                     extended_count, got_at, updated_at)
                    OVERRIDING SYSTEM VALUE
                VALUES
                    (132001, 900000132, 11001, 0, 2, 40, 0,
                     '2026-09-30T00:00:00Z', '2026-09-30T00:00:00Z');

                INSERT INTO player_asset_balances
                    (user_id, assortment_type, asset_id, amount, updated_at)
                VALUES
                    (900000132, 2501, 12001, 0, '2026-09-30T00:00:00Z');

                INSERT INTO player_asset_transactions
                    (transaction_id, user_id, operation_key, request_fingerprint,
                     source_kind, source_id, before_assets_json, after_assets_json,
                     response_json, created_at)
                VALUES
                    ('13200000-0000-0000-0000-000000000001', 900000132,
                     'equipment_enhance:13200000000000000000000000000001',
                     'growth-migration-guard', 'equipment_enhancement', 11001,
                     '{"GrowthEquipments":[{"EquipmentId":12001,"Amount":1}]}',
                     '{"GrowthEquipments":[{"EquipmentId":12001,"Amount":0}]}',
                     '{}', '2026-09-30T00:00:00Z');

                -- The requested audit says one mirror was consumed, but this ledger row
                -- claims two. The deferred v2 guard must reject the whole transaction.
                INSERT INTO player_asset_ledger
                    (user_id, source_key, ticket_id, source_kind, source_id,
                     assortment_type, asset_id, delta, created_at)
                VALUES
                    (900000132,
                     'asset_transaction:equipment_enhance:13200000000000000000000000000001:0',
                     NULL, 'equipment_enhancement', 11001, 2501, 12001, -2,
                     '2026-09-30T00:00:00Z');

                INSERT INTO equipment_enhancement_v2_orders
                    (enhancement_id, user_id, operation_id, request_fingerprint,
                     growth_asset_operation_key, rule_revision, catalog_revision,
                     base_auth_id, target_equipment_id, material_auth_ids_json,
                     material_count, growth_material_count,
                     before_level, before_exp, before_extended_count,
                     after_level, after_exp, after_extended_count,
                     level_cap, cap_exp, offered_exp, applied_exp, overflow_exp,
                     response_json, requested_at, replay_until, completed_at)
                VALUES
                    ('13200000-0000-0000-0000-000000000001', 900000132, NULL,
                     'growth-migration-guard',
                     'equipment_enhance:13200000000000000000000000000001',
                     'lostflag-equipment-enhance-master-57701-levels/v2',
                     'equipment-progression-57701/v1', 132001, 11001, '[]'::jsonb,
                     0, 1, 1, 0, 0, 2, 40, 0, 10, 888, 40, 40, 0, '{}',
                     '2026-09-30T00:00:00Z', '2026-09-30T00:00:15Z',
                     '2026-09-30T00:00:00Z');

                INSERT INTO equipment_enhancement_v2_order_growth_materials
                    (enhancement_id, user_id, material_index, assortment_type,
                     equipment_id, before_num, consumed_num, after_num, material_exp)
                VALUES
                    ('13200000-0000-0000-0000-000000000001', 900000132, 1,
                     2501, 12001, 1, 1, 0, 40);
                """));
            Assert.Equal(PostgresErrorCodes.CheckViolation, exception.SqlState);
            Assert.Equal(0, await ScalarAsync(
                connectionString,
                "SELECT COUNT(*) FROM players WHERE user_id = 900000132;"));
            Assert.Equal(1, await ScalarAsync(
                connectionString,
                "SELECT COUNT(*) FROM equipment_enhancement_v2_orders " +
                "WHERE user_id = 900000131;"));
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

    private static string LoadMigration133Sql()
    {
        var assembly = typeof(PostgresSchemaMigrator).Assembly;
        var resourceName = Assert.Single(
            assembly.GetManifestResourceNames(),
            name => name.EndsWith(
                ".Storage.Migrations.0133__equipment_enhancement_growth_materials.sql",
                StringComparison.Ordinal));
        using var stream = assembly.GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException("Migration 0133 could not be opened.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private static async Task<long> ScalarAsync(string connectionString, string sql)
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

    private static async Task ExecuteTransactionAsync(string connectionString, string sql)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        await command.ExecuteNonQueryAsync();
        await transaction.CommitAsync();
    }
}
