using LostFlag.Server.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class PostgresEquipmentExtensionMigrationTests
{
    [Fact]
    public async Task Migration64PreservesEnhancementHistoryAndAcceptsAConsistentExtensionOrder()
    {
        var schemaConnectionString = PostgresTestEnvironment.RequireConnectionString();
        var schemaName = $"lostflag_equipment_extension_{Guid.NewGuid():N}";
        const long userId = 900000066;
        var legacyEnhancementId = Guid.NewGuid();
        var v2EnhancementId = Guid.NewGuid();
        var extensionId = Guid.NewGuid();

        try
        {
            await ExecuteAsync(schemaConnectionString, $"CREATE SCHEMA \"{schemaName}\";");
            var connectionString = new NpgsqlConnectionStringBuilder(schemaConnectionString)
            {
                SearchPath = schemaName
            }.ConnectionString;
            var configuration = Configuration(connectionString);
            await PostgresTestEnvironment.ApplyMigrationsThroughAsync(
                configuration,
                63,
                CancellationToken.None);

            await ExecuteTransactionAsync(
                connectionString,
                $$"""
                INSERT INTO players
                    (user_id, device_uuid, alias_id, user_name, crypto_key,
                     access_token, session_id, is_created)
                VALUES
                    ({{userId}}, 'equipment-extension-device', 'equipment-extension-alias',
                     'Equipment Extension', 'key', 'token', 'session', TRUE);

                INSERT INTO player_equipments
                    (auth_id, user_id, equipment_id, status, level, exp,
                     extended_count, got_at, updated_at)
                    OVERRIDING SYSTEM VALUE
                VALUES
                    (66001, {{userId}}, 11001, 0, 2, 24, 0,
                     '2026-09-01T00:00:00Z', '2026-09-01T00:00:00Z'),
                    (66002, {{userId}}, 11002, 0, 1, 0, 0,
                     '2026-09-01T00:00:00Z', '2026-09-01T00:00:00Z'),
                    (66003, {{userId}}, 11003, 0, 2, 24, 0,
                     '2026-09-01T00:00:00Z', '2026-09-01T00:00:00Z'),
                    (66004, {{userId}}, 11004, 0, 1, 0, 0,
                     '2026-09-01T00:00:00Z', '2026-09-01T00:00:00Z'),
                    (66005, {{userId}}, 11005, 1, 10, 200, 3,
                     '2026-09-01T00:00:00Z', '2026-09-01T00:00:00Z'),
                    (66006, {{userId}}, 11005, 0, 1, 0, 0,
                     '2026-09-01T00:00:00Z', '2026-09-01T00:00:00Z');

                INSERT INTO equipment_enhancement_orders
                    (enhancement_id, user_id, operation_id, request_fingerprint,
                     rule_revision, base_auth_id, material_auth_id,
                     material_auth_ids_json, before_level, before_exp,
                     after_level, after_exp, added_exp, response_json,
                     requested_at, replay_until, completed_at)
                VALUES
                    ('{{legacyEnhancementId:D}}', {{userId}}, NULL, 'legacy-enhancement',
                     'lostflag-equipment-enhance-master-57701-levels/v1',
                     66001, 66002, '[66002]'::jsonb, 1, 0, 2, 24, 24, '{}',
                     '2026-09-01T00:00:00Z', '2026-09-01T00:00:15Z',
                     '2026-09-01T00:00:00Z');

                UPDATE player_equipments
                SET consumed_at = '2026-09-01T00:00:00Z',
                    consumed_by_enhancement_id = '{{legacyEnhancementId:D}}'
                WHERE user_id = {{userId}} AND auth_id = 66002;

                INSERT INTO equipment_enhancement_v2_orders
                    (enhancement_id, user_id, operation_id, request_fingerprint,
                     rule_revision, catalog_revision, base_auth_id,
                     target_equipment_id, material_auth_ids_json, material_count,
                     before_level, before_exp, before_extended_count,
                     after_level, after_exp, after_extended_count,
                     level_cap, cap_exp, offered_exp, applied_exp, overflow_exp,
                     response_json, requested_at, replay_until, completed_at)
                VALUES
                    ('{{v2EnhancementId:D}}', {{userId}}, NULL, 'v2-enhancement',
                     'lostflag-equipment-enhance-master-57701-levels/v2',
                     'equipment-progression-57701/v1', 66003, 11003,
                     '[66004]'::jsonb, 1, 1, 0, 0, 2, 24, 0,
                     10, 888, 24, 24, 0, '{}',
                     '2026-09-01T00:00:00Z', '2026-09-01T00:00:15Z',
                     '2026-09-01T00:00:00Z');

                INSERT INTO equipment_enhancement_v2_order_materials
                    (enhancement_id, user_id, material_index, material_auth_id,
                     material_equipment_id, material_exp, before_level, before_exp,
                     before_extended_count)
                VALUES
                    ('{{v2EnhancementId:D}}', {{userId}}, 1, 66004, 11004, 24, 1, 0, 0);

                UPDATE player_equipments
                SET consumed_at = '2026-09-01T00:00:00Z',
                    consumed_by_enhancement_v2_id = '{{v2EnhancementId:D}}',
                    consumed_by_enhancement_v2_material_index = 1
                WHERE user_id = {{userId}} AND auth_id = 66004;
                """);

            var migrator = new PostgresSchemaMigrator(
                configuration,
                NullLogger<PostgresSchemaMigrator>.Instance);
            await migrator.MigrateAsync(CancellationToken.None);
            await migrator.MigrateAsync(CancellationToken.None);

            Assert.Equal(1, await ScalarAsync(
                connectionString,
                "SELECT COUNT(*) FROM schema_migrations " +
                "WHERE version = 64 AND name = 'equipment_extend_local_rule';"));
            Assert.Equal(1, await ScalarAsync(
                connectionString,
                "SELECT COUNT(*) FROM equipment_enhancement_orders " +
                $"WHERE enhancement_id = '{legacyEnhancementId:D}'::uuid AND user_id = {userId};"));
            Assert.Equal(1, await ScalarAsync(
                connectionString,
                "SELECT COUNT(*) FROM equipment_enhancement_v2_orders " +
                $"WHERE enhancement_id = '{v2EnhancementId:D}'::uuid AND user_id = {userId};"));
            Assert.Equal(1, await ScalarAsync(
                connectionString,
                "SELECT COUNT(*) FROM player_equipments " +
                "WHERE consumed_by_enhancement_id IS NOT NULL " +
                "AND consumed_by_enhancement_v2_id IS NULL " +
                "AND consumed_by_extension_id IS NULL;"));
            Assert.Equal(1, await ScalarAsync(
                connectionString,
                "SELECT COUNT(*) FROM player_equipments " +
                "WHERE consumed_by_enhancement_id IS NULL " +
                "AND consumed_by_enhancement_v2_id IS NOT NULL " +
                "AND consumed_by_extension_id IS NULL;"));

            await ExecuteTransactionAsync(
                connectionString,
                $$"""
                INSERT INTO player_asset_balances
                    (user_id, assortment_type, asset_id, amount, updated_at)
                VALUES
                    ({{userId}}, 2501, 13001, 5, '2026-09-01T00:00:00Z');

                INSERT INTO player_asset_transactions
                    (transaction_id, user_id, operation_key, request_fingerprint,
                     source_kind, source_id, before_assets_json, after_assets_json,
                     response_json, created_at)
                VALUES
                    ('{{Guid.NewGuid():D}}', {{userId}},
                     'equipment_extend:{{extensionId:D}}', 'extension-66005',
                     'equipment_extension', 11005,
                     '{"SkillPoints":0,"OrdinaryCoin":0,"FreeCoin":0,"Items":[],"GrowthEquipments":[{"EquipmentId":13001,"Amount":5}]}',
                     '{"SkillPoints":0,"OrdinaryCoin":0,"FreeCoin":0,"Items":[],"GrowthEquipments":[{"EquipmentId":13001,"Amount":3}]}',
                     '{}',
                     '2026-09-01T00:00:00Z');

                INSERT INTO player_asset_ledger
                    (user_id, source_key, ticket_id, source_kind, source_id,
                     assortment_type, asset_id, delta, created_at)
                VALUES
                    ({{userId}},
                     'asset_transaction:equipment_extend:{{extensionId:D}}:0',
                     NULL, 'equipment_extension', 11005, 2501, 13001, -2,
                     '2026-09-01T00:00:00Z');

                INSERT INTO equipment_extension_orders
                    (extension_id, user_id, operation_id, growth_asset_operation_key,
                     request_fingerprint,
                     rule_revision, catalog_revision, base_auth_id, target_equipment_id,
                     step_requirements_json,
                     required_material_count, required_growth_material_count,
                     normal_material_count, growth_material_count,
                     gold_cost,
                     before_level, before_exp, before_extended_count,
                     before_level_cap, after_level, after_exp, after_extended_count,
                     after_level_cap,
                     response_json, requested_at, replay_until, completed_at)
                VALUES
                    ('{{extensionId:D}}', {{userId}}, NULL,
                     'equipment_extend:{{extensionId:D}}', 'extension-66005',
                     'lostflag-equipment-extend-local/v1',
                     'equipment-progression-57701/v1', 66005, 11005,
                     '[{"extended_count":2,"level_cap":15,"material_count":1,"growth_material_only":false},{"extended_count":3,"level_cap":20,"material_count":2,"growth_material_only":true}]'::jsonb,
                     3, 2, 1, 2, 0,
                     10, 200, 1, 10, 10, 200, 3, 20, '{}',
                     '2026-09-01T00:00:00Z', '2026-09-01T00:00:15Z',
                     '2026-09-01T00:00:00Z');

                INSERT INTO equipment_extension_order_materials
                    (extension_id, user_id, material_index, material_auth_id,
                     material_equipment_id, before_level, before_exp,
                     before_extended_count)
                VALUES
                    ('{{extensionId:D}}', {{userId}}, 1, 66006, 11005, 1, 0, 0);

                INSERT INTO equipment_extension_order_growth_materials
                    (extension_id, user_id, material_index, assortment_type, equipment_id,
                     before_num, consumed_num, after_num)
                VALUES
                    ('{{extensionId:D}}', {{userId}}, 1, 2501, 13001, 5, 2, 3);

                UPDATE player_equipments
                SET consumed_at = '2026-09-01T00:00:00Z',
                    consumed_by_extension_id = '{{extensionId:D}}',
                    consumed_by_extension_material_index = 1
                WHERE user_id = {{userId}} AND auth_id = 66006;

                UPDATE player_asset_balances
                SET amount = 3,
                    updated_at = '2026-09-01T00:00:00Z'
                WHERE user_id = {{userId}}
                  AND assortment_type = 2501
                  AND asset_id = 13001;
                """);

            Assert.Equal(1, await ScalarAsync(
                connectionString,
                "SELECT COUNT(*) FROM equipment_extension_orders;"));
            Assert.Equal(1, await ScalarAsync(
                connectionString,
                "SELECT COUNT(*) FROM equipment_extension_order_materials;"));
            Assert.Equal(1, await ScalarAsync(
                connectionString,
                "SELECT COUNT(*) FROM equipment_extension_order_growth_materials;"));
            Assert.Equal(3, await ScalarAsync(
                connectionString,
                "SELECT amount FROM player_asset_balances " +
                $"WHERE user_id = {userId} AND assortment_type = 2501 " +
                "AND asset_id = 13001;"));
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

    [Fact]
    public async Task Migration64RejectsInconsistentOrdinaryGrowthTargetAndRepeatedConsumption()
    {
        var schemaConnectionString = PostgresTestEnvironment.RequireConnectionString();
        var schemaName = $"lostflag_equipment_extension_guards_{Guid.NewGuid():N}";
        const long userId = 900000067;

        try
        {
            await ExecuteAsync(schemaConnectionString, $"CREATE SCHEMA \"{schemaName}\";");
            var connectionString = new NpgsqlConnectionStringBuilder(schemaConnectionString)
            {
                SearchPath = schemaName
            }.ConnectionString;
            var configuration = Configuration(connectionString);
            await PostgresTestEnvironment.MigrateAsync(configuration, CancellationToken.None);
            await SeedGuardRowsAsync(connectionString, userId);

            var invalidOrdinary = await Assert.ThrowsAsync<PostgresException>(() =>
                ExecuteTransactionAsync(
                    connectionString,
                    BuildExtensionSql(
                        Guid.NewGuid(), userId, 67001, 67002, 13001,
                        consumeOrdinaryMaterial: false,
                        actualGrowthAmount: 3)));
            Assert.Equal(PostgresErrorCodes.CheckViolation, invalidOrdinary.SqlState);

            var invalidGrowth = await Assert.ThrowsAsync<PostgresException>(() =>
                ExecuteTransactionAsync(
                    connectionString,
                    BuildExtensionSql(
                        Guid.NewGuid(), userId, 67003, 67004, 13001,
                        consumeOrdinaryMaterial: true,
                        actualGrowthAmount: 4)));
            Assert.Equal(PostgresErrorCodes.CheckViolation, invalidGrowth.SqlState);

            var invalidTarget = await Assert.ThrowsAsync<PostgresException>(() =>
                ExecuteTransactionAsync(
                    connectionString,
                    BuildExtensionSql(
                        Guid.NewGuid(), userId, 67005, 67006, 13001,
                        consumeOrdinaryMaterial: true,
                        actualGrowthAmount: 3)));
            Assert.Equal(PostgresErrorCodes.CheckViolation, invalidTarget.SqlState);

            var firstExtensionId = Guid.NewGuid();
            await ExecuteTransactionAsync(
                connectionString,
                BuildExtensionSql(
                    firstExtensionId, userId, 67007, 67008, 13001,
                    consumeOrdinaryMaterial: true,
                    actualGrowthAmount: 3));

            var reusedAssetTransaction = await Assert.ThrowsAsync<PostgresException>(() =>
                ExecuteTransactionAsync(
                    connectionString,
                    $$"""
                    INSERT INTO equipment_extension_orders
                        (extension_id, user_id, operation_id, growth_asset_operation_key,
                         request_fingerprint, rule_revision, catalog_revision,
                         base_auth_id, target_equipment_id, step_requirements_json,
                         required_material_count, required_growth_material_count,
                         normal_material_count, growth_material_count, gold_cost,
                         before_level, before_exp, before_extended_count,
                         before_level_cap, after_level, after_exp,
                         after_extended_count, after_level_cap, response_json,
                         requested_at, replay_until, completed_at)
                    SELECT '{{Guid.NewGuid():D}}', user_id, NULL,
                           growth_asset_operation_key, request_fingerprint,
                           rule_revision, catalog_revision, base_auth_id,
                           target_equipment_id, step_requirements_json,
                           required_material_count, required_growth_material_count,
                           normal_material_count, growth_material_count, gold_cost,
                           before_level, before_exp, before_extended_count,
                           before_level_cap, after_level, after_exp,
                           after_extended_count, after_level_cap, response_json,
                           requested_at, replay_until, completed_at
                    FROM equipment_extension_orders
                    WHERE extension_id = '{{firstExtensionId:D}}';
                    """));
            Assert.Equal(PostgresErrorCodes.UniqueViolation, reusedAssetTransaction.SqlState);

            var repeatedConsumption = await Assert.ThrowsAsync<PostgresException>(() =>
                ExecuteTransactionAsync(
                    connectionString,
                    BuildExtensionSql(
                        Guid.NewGuid(), userId, 67009, 67008, 13001,
                        consumeOrdinaryMaterial: true,
                        actualGrowthAmount: 3)));
            Assert.Equal(PostgresErrorCodes.CheckViolation, repeatedConsumption.SqlState);

            var assets = new PostgresPlayerAssetStore(configuration);
            await assets.InitializeAsync(CancellationToken.None);
            var laterGrant = await assets.TransactAsync(
                new PlayerAssetTransactionCommand(
                    userId,
                    $"growth-later:{firstExtensionId:D}",
                    $"growth-later-request:{firstExtensionId:D}",
                    "equipment_extension_followup_test",
                    13_001,
                    [new PlayerAssetMutation(
                        PlayerAssetPolicy.GrowthEquipmentAssortmentType,
                        13_001,
                        5)],
                    "{\"result\":\"stored\"}",
                    DateTimeOffset.UtcNow),
                CancellationToken.None);
            Assert.Equal(PlayerAssetTransactionStatus.Completed, laterGrant.Status);
            Assert.Equal(8, laterGrant.AfterAssets.GrowthEquipments
                .Single(item => item.EquipmentId == 13_001).Amount);

            await ExecuteTransactionAsync(
                connectionString,
                $"UPDATE player_equipments SET warehouse_id = 1 " +
                $"WHERE user_id = {userId} AND auth_id = 67007;");
            await ExecuteTransactionAsync(
                connectionString,
                $"UPDATE equipment_extension_orders SET response_json = response_json " +
                $"WHERE extension_id = '{firstExtensionId:D}'::uuid;");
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

    private static string BuildExtensionSql(
        Guid extensionId,
        long userId,
        int baseAuthId,
        int materialAuthId,
        int growthEquipmentId,
        bool consumeOrdinaryMaterial,
        int actualGrowthAmount)
    {
        var ordinaryConsumptionSql = consumeOrdinaryMaterial
            ? $$"""
              UPDATE player_equipments
              SET consumed_at = '2026-09-01T00:00:00Z',
                  consumed_by_extension_id = '{{extensionId:D}}',
                  consumed_by_extension_material_index = 1
              WHERE user_id = {{userId}} AND auth_id = {{materialAuthId}};
              """
            : string.Empty;

        return $$"""
            INSERT INTO player_asset_transactions
                (transaction_id, user_id, operation_key, request_fingerprint,
                 source_kind, source_id, before_assets_json, after_assets_json,
                 response_json, created_at)
            VALUES
                ('{{Guid.NewGuid():D}}', {{userId}},
                 'equipment_extend:{{extensionId:D}}', 'extension-{{baseAuthId}}',
                 'equipment_extension', 11001,
                 '{"SkillPoints":0,"OrdinaryCoin":0,"FreeCoin":0,"Items":[],"GrowthEquipments":[{"EquipmentId":{{growthEquipmentId}},"Amount":5}]}',
                 '{"SkillPoints":0,"OrdinaryCoin":0,"FreeCoin":0,"Items":[],"GrowthEquipments":[{"EquipmentId":{{growthEquipmentId}},"Amount":3}]}',
                 '{}',
                 '2026-09-01T00:00:00Z');

            INSERT INTO player_asset_ledger
                (user_id, source_key, ticket_id, source_kind, source_id,
                 assortment_type, asset_id, delta, created_at)
            VALUES
                ({{userId}},
                 'asset_transaction:equipment_extend:{{extensionId:D}}:0',
                 NULL, 'equipment_extension', 11001, 2501,
                 {{growthEquipmentId}}, -2, '2026-09-01T00:00:00Z');

            INSERT INTO equipment_extension_orders
                (extension_id, user_id, operation_id, growth_asset_operation_key,
                 request_fingerprint,
                 rule_revision, catalog_revision, base_auth_id, target_equipment_id,
                 step_requirements_json,
                 required_material_count, required_growth_material_count,
                 normal_material_count, growth_material_count,
                 gold_cost,
                 before_level, before_exp, before_extended_count,
                 before_level_cap, after_level, after_exp, after_extended_count,
                 after_level_cap,
                 response_json, requested_at, replay_until, completed_at)
            VALUES
                ('{{extensionId:D}}', {{userId}}, NULL,
                 'equipment_extend:{{extensionId:D}}', 'extension-{{baseAuthId}}',
                 'lostflag-equipment-extend-local/v1',
                 'equipment-progression-57701/v1', {{baseAuthId}}, 11001,
                 '[{"extended_count":2,"level_cap":15,"material_count":1,"growth_material_only":false},{"extended_count":3,"level_cap":20,"material_count":2,"growth_material_only":true}]'::jsonb,
                 3, 2, 1, 2, 0,
                 10, 200, 1, 10, 10, 200, 3, 20, '{}',
                 '2026-09-01T00:00:00Z', '2026-09-01T00:00:15Z',
                 '2026-09-01T00:00:00Z');

            INSERT INTO equipment_extension_order_materials
                (extension_id, user_id, material_index, material_auth_id,
                 material_equipment_id, before_level, before_exp,
                 before_extended_count)
            VALUES
                ('{{extensionId:D}}', {{userId}}, 1, {{materialAuthId}}, 11001, 1, 0, 0);

            INSERT INTO equipment_extension_order_growth_materials
                (extension_id, user_id, material_index, assortment_type, equipment_id,
                 before_num, consumed_num, after_num)
            VALUES
                ('{{extensionId:D}}', {{userId}}, 1, 2501,
                 {{growthEquipmentId}}, 5, 2, 3);

            {{ordinaryConsumptionSql}}

            UPDATE player_asset_balances
            SET amount = {{actualGrowthAmount}},
                updated_at = '2026-09-01T00:00:00Z'
            WHERE user_id = {{userId}}
              AND assortment_type = 2501
              AND asset_id = {{growthEquipmentId}};
            """;
    }

    private static Task SeedGuardRowsAsync(string connectionString, long userId) =>
        ExecuteTransactionAsync(
            connectionString,
            $$"""
            INSERT INTO players
                (user_id, device_uuid, alias_id, user_name, crypto_key,
                 access_token, session_id, is_created)
            VALUES
                ({{userId}}, 'equipment-extension-guard-device',
                 'equipment-extension-guard-alias', 'Equipment Extension Guard',
                 'key', 'token', 'session', TRUE);

            INSERT INTO player_equipments
                (auth_id, user_id, equipment_id, status, level, exp,
                 extended_count, got_at, updated_at)
                OVERRIDING SYSTEM VALUE
            VALUES
                (67001, {{userId}}, 11001, 0, 10, 200, 3,
                 '2026-09-01T00:00:00Z', '2026-09-01T00:00:00Z'),
                (67002, {{userId}}, 11001, 0, 1, 0, 0,
                 '2026-09-01T00:00:00Z', '2026-09-01T00:00:00Z'),
                (67003, {{userId}}, 11001, 0, 10, 200, 3,
                 '2026-09-01T00:00:00Z', '2026-09-01T00:00:00Z'),
                (67004, {{userId}}, 11001, 0, 1, 0, 0,
                 '2026-09-01T00:00:00Z', '2026-09-01T00:00:00Z'),
                (67005, {{userId}}, 11001, 0, 10, 200, 1,
                 '2026-09-01T00:00:00Z', '2026-09-01T00:00:00Z'),
                (67006, {{userId}}, 11001, 0, 1, 0, 0,
                 '2026-09-01T00:00:00Z', '2026-09-01T00:00:00Z'),
                (67007, {{userId}}, 11001, 0, 10, 200, 3,
                 '2026-09-01T00:00:00Z', '2026-09-01T00:00:00Z'),
                (67008, {{userId}}, 11001, 0, 1, 0, 0,
                 '2026-09-01T00:00:00Z', '2026-09-01T00:00:00Z'),
                (67009, {{userId}}, 11001, 0, 10, 200, 3,
                 '2026-09-01T00:00:00Z', '2026-09-01T00:00:00Z');

            INSERT INTO player_asset_balances
                (user_id, assortment_type, asset_id, amount, updated_at)
            VALUES
                ({{userId}}, 2501, 13001, 5, '2026-09-01T00:00:00Z');
            """);

    private static IConfiguration Configuration(string connectionString) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>
                {
                    ["ConnectionStrings:LostFlag"] = connectionString
                })
            .Build();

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
