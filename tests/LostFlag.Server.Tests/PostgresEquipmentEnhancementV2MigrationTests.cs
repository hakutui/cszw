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
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class PostgresEquipmentEnhancementV2MigrationTests
{
    [Fact]
    public async Task Migration63PreservesLegacyOrderConsumptionAndTransportReplay()
    {
        var schemaConnectionString = PostgresTestEnvironment.RequireConnectionString();
        var schemaName = $"lostflag_equipment_enhance_v2_{Guid.NewGuid():N}";
        const long userId = 900000064;
        const string legacyFailureMessage =
            "旧版仅支持强化1级且经验为0的普通装备。";
        const string legacyFailureCode =
            "legacy_equipment_enhance_target_state";
        var enhancementId = Guid.NewGuid();
        var fingerprint = PlayerEquipmentEnhancementPolicy.BuildRequestFingerprint(
            64_001,
            [64_002]);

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
                62,
                CancellationToken.None);
            await ExecuteAsync(
                connectionString,
                $$"""
                INSERT INTO players
                    (user_id, device_uuid, alias_id, user_name, crypto_key,
                     access_token, session_id, is_created)
                VALUES
                    ({{userId}}, 'equipment-v2-device', 'equipment-v2-alias',
                     'Equipment V2', 'key', 'token', 'session', TRUE);

                INSERT INTO player_equipments
                    (auth_id, user_id, equipment_id, status, level, exp,
                     extended_count, got_at, updated_at)
                    OVERRIDING SYSTEM VALUE
                VALUES
                    (64001, {{userId}}, 11001, 0, 2, 24, 0,
                     '2026-09-01T00:00:00Z', '2026-09-01T00:00:00Z'),
                    (64002, {{userId}}, 11002, 0, 1, 0, 0,
                     '2026-09-01T00:00:00Z', '2026-09-01T00:00:00Z');

                INSERT INTO equipment_enhancement_orders
                    (enhancement_id, user_id, operation_id, request_fingerprint,
                     rule_revision, base_auth_id, material_auth_id,
                     material_auth_ids_json, before_level, before_exp,
                     after_level, after_exp, added_exp, response_json,
                     requested_at, replay_until, completed_at)
                VALUES
                    ('{{enhancementId:D}}', {{userId}}, NULL, '{{fingerprint}}',
                     '{{PlayerEquipmentEnhancementPolicy.LegacyRuleRevision}}',
                     64001, 64002, '[64002]'::jsonb, 1, 0, 2, 24, 24,
                     '{"user_equipments":[],"user_ornaments":[],"user_growth_equipments":[]}',
                     '2026-09-01T00:00:00Z', '2026-09-01T00:00:15Z',
                     '2026-09-01T00:00:00Z');

                UPDATE player_equipments
                SET consumed_at = '2026-09-01T00:00:00Z',
                    consumed_by_enhancement_id = '{{enhancementId:D}}'
                WHERE user_id = {{userId}} AND auth_id = 64002;

                INSERT INTO player_operations
                    (user_id, route, operation_id, request_fingerprint, state,
                     response_json, error_code, created_at, updated_at, completed_at)
                VALUES
                    ({{userId}}, 'equipment/enhance', 'legacy-explicit-replay',
                     '{{fingerprint}}', 'completed',
                     '{"user_equipments":[],"user_ornaments":[],"user_growth_equipments":[]}',
                     NULL,
                     '2026-09-01T00:00:00Z', '2026-09-01T00:00:00Z',
                     '2026-09-01T00:00:00Z'),
                    ({{userId}}, 'equipment/enhance', 'legacy-failed-replay',
                     '{{fingerprint}}', 'failed',
                     '{"code":"{{legacyFailureCode}}","mes":"{{legacyFailureMessage}}"}',
                     '{{legacyFailureCode}}',
                     '2026-09-01T00:00:00Z', '2026-09-01T00:00:00Z',
                     '2026-09-01T00:00:00Z');
                """);

            var migrator = new PostgresSchemaMigrator(
                configuration,
                NullLogger<PostgresSchemaMigrator>.Instance);
            await migrator.MigrateAsync(CancellationToken.None);
            await migrator.MigrateAsync(CancellationToken.None);

            Assert.Equal(1, await ScalarAsync(
                connectionString,
                "SELECT COUNT(*) FROM equipment_enhancement_orders;"));
            Assert.Equal(0, await ScalarAsync(
                connectionString,
                "SELECT COUNT(*) FROM equipment_enhancement_v2_orders;"));
            Assert.Equal(1, await ScalarAsync(
                connectionString,
                "SELECT COUNT(*) FROM player_equipments " +
                "WHERE consumed_by_enhancement_id IS NOT NULL " +
                "AND consumed_by_enhancement_v2_id IS NULL;"));

            var store = new PostgresPlayerEquipmentStore(
                configuration,
                new PostgresPlayerAssetStore(configuration));
            await store.InitializeAsync(CancellationToken.None);
            var replay = await store.EnhanceAsync(
                new PlayerEquipmentEnhancementCommand(
                    userId,
                    "token",
                    "session",
                    "equipment-v2-device",
                    64_001,
                    [64_002],
                    fingerprint,
                    new DateTimeOffset(2026, 9, 1, 0, 0, 1, TimeSpan.Zero),
                    _ => throw new InvalidOperationException(
                        "Legacy replay must not resolve current Master data."),
                    (_, _, _) => throw new InvalidOperationException(
                        "Legacy replay must not resolve a v2 rule."),
                    _ => throw new InvalidOperationException(
                        "Legacy replay must not rebuild its response."),
                    OperationId: null),
                CancellationToken.None);

            Assert.Equal(PlayerEquipmentEnhancementStatus.Replayed, replay.Status);
            Assert.Equal(
                "{\"user_equipments\":[],\"user_ornaments\":[]," +
                "\"user_growth_equipments\":[]}",
                replay.ResponseJson);

            var explicitReplay = await store.EnhanceAsync(
                new PlayerEquipmentEnhancementCommand(
                    userId,
                    "token",
                    "session",
                    "equipment-v2-device",
                    64_001,
                    [64_002],
                    fingerprint,
                    new DateTimeOffset(2026, 9, 1, 0, 0, 30, TimeSpan.Zero),
                    _ => throw new InvalidOperationException(
                        "Explicit legacy replay must not resolve current Master data."),
                    (_, _, _) => throw new InvalidOperationException(
                        "Explicit legacy replay must not resolve a v2 rule."),
                    _ => throw new InvalidOperationException(
                        "Explicit legacy replay must not rebuild its response."),
                    "legacy-explicit-replay"),
                CancellationToken.None);
            Assert.Equal(PlayerEquipmentEnhancementStatus.Replayed, explicitReplay.Status);
            Assert.Equal(replay.ResponseJson, explicitReplay.ResponseJson);

            using var factory = new MigrationEndpointFactory(connectionString);
            using var client = factory.CreateClient();
            var protocol = new ProtocolTestClient(client);
            var failedResponse = await protocol.PostEncryptedAsync(
                "/api/equipment/enhance",
                "key",
                new JsonObject
                {
                    ["user_id"] = userId,
                    ["base_auth_id"] = 64_001,
                    ["material_auth_ids"] = new JsonArray(64_002),
                    ["growth_equipment_info"] = new JsonArray()
                },
                userId.ToString(CultureInfo.InvariantCulture),
                "token",
                "session",
                operationId: "legacy-failed-replay");
            Assert.Equal(HttpStatusCode.BadRequest, failedResponse.StatusCode);
            Assert.True(JsonNode.DeepEquals(
                new JsonObject
                {
                    ["code"] = legacyFailureCode,
                    ["cap"] = "Protocol error",
                    ["mes"] = legacyFailureMessage,
                    ["debug"] = null,
                    ["btns"] = new JsonArray()
                },
                failedResponse.Envelope["error"]));
            Assert.Equal(1, await ScalarAsync(
                connectionString,
                "SELECT COUNT(*) FROM equipment_enhancement_orders;"));
            Assert.Equal(0, await ScalarAsync(
                connectionString,
                "SELECT COUNT(*) FROM equipment_enhancement_v2_orders;"));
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
    public async Task Migration63RejectsAnOrderWithoutMatchingConsumedMaterialLines()
    {
        var schemaConnectionString = PostgresTestEnvironment.RequireConnectionString();
        var schemaName = $"lostflag_equipment_enhance_v2_guard_{Guid.NewGuid():N}";
        try
        {
            await ExecuteAsync(schemaConnectionString, $"CREATE SCHEMA \"{schemaName}\";");
            var connectionString = new NpgsqlConnectionStringBuilder(schemaConnectionString)
            {
                SearchPath = schemaName
            }.ConnectionString;
            var configuration = Configuration(connectionString);
            await PostgresTestEnvironment.MigrateAsync(configuration, CancellationToken.None);
            await ExecuteAsync(
                connectionString,
                """
                INSERT INTO players
                    (user_id, device_uuid, alias_id, user_name, crypto_key,
                     access_token, session_id, is_created)
                VALUES
                    (900000065, 'equipment-v2-guard-device', 'equipment-v2-guard-alias',
                     'Equipment V2 Guard', 'key', 'token', 'session', TRUE);
                INSERT INTO player_equipments
                    (auth_id, user_id, equipment_id, status, level, exp,
                     extended_count, got_at, updated_at)
                    OVERRIDING SYSTEM VALUE
                VALUES
                    (65001, 900000065, 11001, 0, 1, 0, 0,
                     '2026-09-01T00:00:00Z', '2026-09-01T00:00:00Z'),
                    (65002, 900000065, 11002, 0, 1, 0, 0,
                     '2026-09-01T00:00:00Z', '2026-09-01T00:00:00Z');
                """);

            var exception = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(
                connectionString,
                $$"""
                INSERT INTO equipment_enhancement_v2_orders
                    (enhancement_id, user_id, operation_id, request_fingerprint,
                     rule_revision, catalog_revision, base_auth_id,
                     target_equipment_id, material_auth_ids_json, material_count,
                     before_level, before_exp, before_extended_count,
                     after_level, after_exp, after_extended_count,
                     level_cap, cap_exp, offered_exp, applied_exp, overflow_exp,
                     response_json, requested_at, replay_until, completed_at)
                VALUES
                    ('{{Guid.NewGuid():D}}', 900000065, NULL, 'missing-material-lines',
                     '{{PlayerEquipmentEnhancementPolicy.LocalRuleRevision}}',
                     '{{EquipmentProgressionCatalog.RevisionId}}', 65001, 11001,
                     '[65002]'::jsonb, 1, 1, 0, 0, 2, 24, 0,
                     10, 888, 24, 24, 0, '{}',
                     '2026-09-01T00:00:00Z', '2026-09-01T00:00:15Z',
                     '2026-09-01T00:00:00Z');
                """));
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

    private sealed class MigrationEndpointFactory(string connectionString) :
        WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            TestMessageCipher.Register(builder);
            builder.UseSetting("Runtime:Tier", RuntimeTier.Diagnostic.ToString());
            builder.UseSetting("Storage:Provider", "Postgres");
            builder.UseSetting("ConnectionStrings:LostFlag", connectionString);
            builder.UseSetting("LostFlag:RequireSessionId", "true");
            builder.UseSetting("PublicBeta:Enabled", "false");
            builder.UseSetting("PublicBeta:EventShopEnabled", "false");

        }
    }
}
