using LostFlag.Server.Application;
using LostFlag.Server.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class PostgresUnitSkillLevelUpProgressionMigrationTests
{
    [Fact]
    public async Task Migration62AddsConstrainedSkillOperationsAndPreservesLegacyEvidence()
    {
        var schemaConnectionString = PostgresTestEnvironment.RequireConnectionString();
        var schemaName = $"lostflag_unit_skill_up_{Guid.NewGuid():N}";
        const long userId = 900000063;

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
                61,
                CancellationToken.None);
            await ExecuteAsync(
                connectionString,
                $$"""
                INSERT INTO players
                    (user_id, device_uuid, alias_id, user_name, crypto_key, access_token,
                     session_id, is_created)
                VALUES
                    ({{userId}}, 'unit-skill-device', 'unit-skill-alias',
                     'Unit Skill', 'key', 'token', 'session', TRUE);

                INSERT INTO player_skill_transactions
                    (transaction_id, user_id, request_fingerprint, operation, unit_id,
                     learning_type, skill_slot, skill_id, before_level, after_level,
                     use_skill_pt, response_json, created_at)
                VALUES
                    ('{{Guid.NewGuid():D}}', {{userId}}, 'historical-request',
                     'unit_skill_level_up_v1', 201, 0, 1, 400020101, 1, 2,
                     240, '{"user_units":[]}', '2026-09-01T00:00:00Z');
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
                    "SELECT COUNT(*) FROM schema_migrations " +
                    "WHERE version = 62 AND name = 'unit_skill_level_up_progression';"));
            Assert.Equal(
                1L,
                await ScalarInt64Async(
                    connectionString,
                    "SELECT COUNT(*) FROM player_skill_transactions " +
                    "WHERE request_fingerprint = 'historical-request';"));
            Assert.Equal(
                0L,
                await ScalarInt64Async(
                    connectionString,
                    "SELECT COUNT(*) FROM player_unit_skill_level_up_operations;"));

            var store = new PostgresBattleSettlementStore(configuration);
            await store.InitializeAsync(CancellationToken.None);
            var historicalReplay = await store.LevelUpAsync(
                new UnitSkillLevelUpCommand(
                    userId,
                    "token",
                    "session",
                    "unit-skill-device",
                    FirstUnitSkillLevelUpPolicy.UnitId,
                    FirstUnitSkillLevelUpPolicy.LearningType,
                    FirstUnitSkillLevelUpPolicy.SkillSlot,
                    FirstUnitSkillLevelUpPolicy.SkillId,
                    FirstUnitSkillLevelUpPolicy.BeforeLevel,
                    FirstUnitSkillLevelUpPolicy.AfterLevel,
                    FirstUnitSkillLevelUpPolicy.SkillPointCost,
                    UnitSkillLevelUpProgressionPolicy.BuildLegacyOperationId(),
                    "historical-request",
                    new DateTimeOffset(2026, 9, 1, 0, 0, 1, TimeSpan.Zero),
                    IsLegacyOperation: true,
                    new UnitSkillLevelUpRule(
                        1002,
                        FirstUnitSkillLevelUpPolicy.UnitId,
                        FirstUnitSkillLevelUpPolicy.LearningType,
                        FirstUnitSkillLevelUpPolicy.SkillSlot,
                        FirstUnitSkillLevelUpPolicy.SkillId,
                        UnitSkillRole.Active,
                        FirstUnitSkillLevelUpPolicy.BeforeLevel,
                        FirstUnitSkillLevelUpPolicy.AfterLevel,
                        FirstUnitSkillLevelUpPolicy.SkillPointCost,
                        UnitRank: 1,
                        PromotionLevel: 0,
                        MaximumLevel: 3,
                        RequiresExistingSkill: false)),
                (_, _) => throw new InvalidOperationException(
                    "A historical skill response must replay without rebuilding."),
                CancellationToken.None);
            Assert.Equal(UnitSkillLevelUpStatus.Replayed, historicalReplay.Status);
            Assert.Equal("{\"user_units\":[]}", historicalReplay.StoredResponseJson);
            Assert.Equal(
                0L,
                await ScalarInt64Async(
                    connectionString,
                    "SELECT COUNT(*) FROM player_unit_skill_level_up_operations;"));
            Assert.Equal(
                0L,
                await ScalarInt64Async(
                    connectionString,
                    "SELECT COUNT(*) FROM player_asset_ledger;"));

            await ExecuteAsync(
                connectionString,
                BuildInsert(
                    userId,
                    Guid.NewGuid(),
                    "skill-operation-001",
                    "skill-request-001",
                    isLegacy: false,
                    replayUntilSql: "NULL",
                    beforeLevel: 1,
                    afterLevel: 3));
            await ExecuteAsync(
                connectionString,
                BuildInsert(
                    userId,
                    Guid.NewGuid(),
                    "skill-operation-legacy-001",
                    "skill-request-legacy-001",
                    isLegacy: true,
                    replayUntilSql: "'2026-09-01T00:00:15Z'",
                    beforeLevel: 1,
                    afterLevel: 2));

            var duplicate = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(
                connectionString,
                BuildInsert(
                    userId,
                    Guid.NewGuid(),
                    "skill-operation-001",
                    "skill-request-conflict",
                    isLegacy: false,
                    replayUntilSql: "NULL",
                    beforeLevel: 3,
                    afterLevel: 4)));
            Assert.Equal(PostgresErrorCodes.UniqueViolation, duplicate.SqlState);

            await AssertCheckViolationAsync(
                connectionString,
                BuildInsert(
                    userId,
                    Guid.NewGuid(),
                    "skill-invalid-legacy",
                    "skill-invalid-legacy-request",
                    isLegacy: true,
                    replayUntilSql: "'2026-09-01T00:00:14Z'",
                    beforeLevel: 1,
                    afterLevel: 2));
            await AssertCheckViolationAsync(
                connectionString,
                BuildInsert(
                    userId,
                    Guid.NewGuid(),
                    "skill-invalid-level",
                    "skill-invalid-level-request",
                    isLegacy: false,
                    replayUntilSql: "NULL",
                    beforeLevel: 3,
                    afterLevel: 3));
            await AssertCheckViolationAsync(
                connectionString,
                BuildInsert(
                    userId,
                    Guid.NewGuid(),
                    "skill-invalid-rule",
                    "skill-invalid-rule-request",
                    isLegacy: false,
                    replayUntilSql: "NULL",
                    beforeLevel: 1,
                    afterLevel: 2,
                    ruleSnapshotSql: "'[]'::jsonb"));
            await AssertCheckViolationAsync(
                connectionString,
                BuildInsert(
                    userId,
                    Guid.NewGuid(),
                    "skill-invalid-rule-columns",
                    "skill-invalid-rule-columns-request",
                    isLegacy: false,
                    replayUntilSql: "NULL",
                    beforeLevel: 1,
                    afterLevel: 2,
                    ruleSnapshotSql:
                        "'{\"revision\":\"unit-skill-progression-57701/v1\"," +
                        "\"unit_id\":999,\"learning_type\":0,\"skill_slot\":1," +
                        "\"skill_id\":400020101,\"before_level\":1," +
                        "\"after_level\":2,\"skill_point_cost\":240}'::jsonb"));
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

    private static string BuildInsert(
        long userId,
        Guid transactionId,
        string operationId,
        string requestFingerprint,
        bool isLegacy,
        string replayUntilSql,
        int beforeLevel,
        int afterLevel,
        string? ruleSnapshotSql = null)
    {
        var effectiveRuleSnapshotSql = ruleSnapshotSql ??
            $"'{{\"revision\":\"unit-skill-progression-57701/v1\"," +
            $"\"unit_id\":201,\"learning_type\":0,\"skill_slot\":1," +
            $"\"skill_id\":400020101,\"before_level\":{beforeLevel}," +
            $"\"after_level\":{afterLevel},\"skill_point_cost\":240}}'::jsonb";
        return $$"""
        INSERT INTO player_unit_skill_level_up_operations
            (transaction_id, user_id, operation_id, request_fingerprint,
             is_legacy_operation, replay_until, rule_revision,
             rule_snapshot_json, rule_fingerprint, unit_id, learning_type,
             skill_slot, skill_id, before_level, after_level, use_skill_pt,
             response_json, created_at)
        VALUES
            ('{{transactionId:D}}', {{userId}}, '{{operationId}}', '{{requestFingerprint}}',
             {{isLegacy.ToString().ToUpperInvariant()}}, {{replayUntilSql}},
             'unit-skill-progression-57701/v1', {{effectiveRuleSnapshotSql}},
             'skill-rule-fingerprint', 201, 0, 1, 400020101,
             {{beforeLevel}}, {{afterLevel}}, 240, '{}', '2026-09-01T00:00:00Z');
        """;
    }

    private static async Task AssertCheckViolationAsync(string connectionString, string sql)
    {
        var exception = await Assert.ThrowsAsync<PostgresException>(
            () => ExecuteAsync(connectionString, sql));
        Assert.Equal(PostgresErrorCodes.CheckViolation, exception.SqlState);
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
