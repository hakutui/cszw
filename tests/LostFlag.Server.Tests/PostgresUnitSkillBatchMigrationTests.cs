using LostFlag.Server.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class PostgresUnitSkillBatchMigrationTests
{
    [Fact]
    public async Task Migration94PreservesSingleRowsAndIsIdempotent()
    {
        var schemaConnectionString = PostgresTestEnvironment.RequireConnectionString();
        var schemaName = $"lostflag_unit_skill_batch_{Guid.NewGuid():N}";
        const long userId = 900000094;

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
                93,
                CancellationToken.None);
            await SeedPlayerAsync(connectionString, userId);
            await ExecuteAsync(connectionString, BuildSingleInsert(userId));
            var historicalSnapshot = await ScalarTextAsync(connectionString,
                "SELECT rule_snapshot_json::text FROM player_unit_skill_level_up_operations " +
                "WHERE operation_id = 'pre-94-single';");

            var migrator = new PostgresSchemaMigrator(
                configuration,
                NullLogger<PostgresSchemaMigrator>.Instance);
            await migrator.MigrateAsync(CancellationToken.None);
            var checksum = await ScalarTextAsync(
                connectionString,
                "SELECT checksum FROM schema_migrations WHERE version = 94;");
            await migrator.MigrateAsync(CancellationToken.None);

            Assert.Equal(historicalSnapshot, await ScalarTextAsync(connectionString,
                "SELECT rule_snapshot_json::text FROM player_unit_skill_level_up_operations " +
                "WHERE operation_id = 'pre-94-single';"));
            Assert.Equal(
                checksum,
                await ScalarTextAsync(
                    connectionString,
                    "SELECT checksum FROM schema_migrations WHERE version = 94;"));
            Assert.Equal(
                1L,
                await ScalarInt64Async(
                    connectionString,
                    "SELECT COUNT(*) FROM schema_migrations WHERE version = 94 " +
                    "AND name = 'unit_skill_level_up_batch';"));
            Assert.Equal(
                1L,
                await ScalarInt64Async(
                    connectionString,
                    "SELECT COUNT(*) FROM player_unit_skill_level_up_operations " +
                    "WHERE operation_id = 'pre-94-single' AND entry_count = 1 " +
                    "AND learning_type = 0 AND skill_slot = 1 AND skill_id = 400020101 " +
                    "AND before_level = 1 AND after_level = 2 AND use_skill_pt = 240 " +
                    "AND response_json = '{\"user_units\":[]}'"));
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
    public async Task Migration94RejectsMalformedBatchSnapshots()
    {
        var schemaConnectionString = PostgresTestEnvironment.RequireConnectionString();
        var schemaName = $"lostflag_unit_skill_batch_invalid_{Guid.NewGuid():N}";
        const long userId = 900000095;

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
                93,
                CancellationToken.None);
            await SeedPlayerAsync(connectionString, userId);
            var migrator = new PostgresSchemaMigrator(
                configuration,
                NullLogger<PostgresSchemaMigrator>.Instance);
            await migrator.MigrateAsync(CancellationToken.None);

            await ExecuteAsync(
                connectionString,
                BuildBatchInsert(userId, "valid-batch", 2, "NULL", ValidBatchSnapshot));

            await AssertCheckViolationAsync(
                connectionString,
                BuildBatchInsert(userId, "batch-single-columns", 2, "0", ValidBatchSnapshot));
            await AssertCheckViolationAsync(
                connectionString,
                BuildBatchInsert(userId, "batch-wrong-length", 2, "NULL", OneSkillSnapshot));
            await AssertCheckViolationAsync(
                connectionString,
                BuildBatchInsert(userId, "batch-duplicate-slot", 2, "NULL", DuplicateSlotSnapshot));
            await AssertCheckViolationAsync(
                connectionString,
                BuildBatchInsert(userId, "batch-wrong-total", 2, "NULL", WrongTotalSnapshot));
            await AssertCheckViolationAsync(connectionString,
                BuildBatchInsert(userId, "batch-missing-unit", 2, "NULL",
                    $"({ValidBatchSnapshot} #- '{{skills,0,unit_id}}')"));
            await AssertCheckViolationAsync(connectionString,
                BuildBatchInsert(userId, "batch-missing-revision", 2, "NULL",
                    $"({ValidBatchSnapshot} - 'revision')"));
            await AssertCheckViolationAsync(connectionString,
                BuildBatchInsert(userId, "batch-wrong-revision", 2, "NULL",
                    $"jsonb_set({ValidBatchSnapshot}, '{{skills,1,revision}}', '\"wrong-revision\"'::jsonb)"));
            await AssertCheckViolationAsync(connectionString,
                BuildBatchInsert(userId, "batch-duplicate-id", 2, "NULL",
                    $"jsonb_set({ValidBatchSnapshot}, '{{skills,1,skill_id}}', '400020101'::jsonb)"));
            Assert.Equal(
                1L,
                await ScalarInt64Async(
                    connectionString,
                    "SELECT COUNT(*) FROM player_unit_skill_level_up_operations " +
                    "WHERE entry_count = 2;"));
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

    private const string FirstSkill =
        "{\"revision\":\"unit-skill-progression-57701/v1\",\"unit_id\":201," +
        "\"learning_type\":0,\"skill_slot\":1,\"skill_id\":400020101," +
        "\"role\":0,\"before_level\":1,\"after_level\":2," +
        "\"skill_point_cost\":240,\"unit_rank\":1,\"promotion_level\":0," +
        "\"maximum_level\":3,\"requires_existing_skill\":false}";

    private const string SecondSkill =
        "{\"revision\":\"unit-skill-progression-57701/v1\",\"unit_id\":201," +
        "\"learning_type\":0,\"skill_slot\":2,\"skill_id\":400020102," +
        "\"role\":0,\"before_level\":1,\"after_level\":2," +
        "\"skill_point_cost\":240,\"unit_rank\":1,\"promotion_level\":0," +
        "\"maximum_level\":3,\"requires_existing_skill\":false}";

    private const string DuplicateSlotSkill =
        "{\"revision\":\"unit-skill-progression-57701/v1\",\"unit_id\":201," +
        "\"learning_type\":0,\"skill_slot\":1,\"skill_id\":400020102," +
        "\"role\":0,\"before_level\":1,\"after_level\":2," +
        "\"skill_point_cost\":240,\"unit_rank\":1,\"promotion_level\":0," +
        "\"maximum_level\":3,\"requires_existing_skill\":false}";

    private const string ValidBatchSnapshot =
        "'{\"revision\":\"unit-skill-progression-57701/v1\",\"unit_id\":201," +
        "\"skill_point_cost\":480,\"skills\":[" + FirstSkill + "," + SecondSkill + "]}'::jsonb";

    private const string OneSkillSnapshot =
        "'{\"revision\":\"unit-skill-progression-57701/v1\",\"unit_id\":201," +
        "\"skill_point_cost\":480,\"skills\":[" + FirstSkill + "]}'::jsonb";

    private const string DuplicateSlotSnapshot =
        "'{\"revision\":\"unit-skill-progression-57701/v1\",\"unit_id\":201," +
        "\"skill_point_cost\":480,\"skills\":[" + FirstSkill + "," + DuplicateSlotSkill + "]}'::jsonb";

    private const string WrongTotalSnapshot =
        "'{\"revision\":\"unit-skill-progression-57701/v1\",\"unit_id\":201," +
        "\"skill_point_cost\":481,\"skills\":[" + FirstSkill + "," + SecondSkill + "]}'::jsonb";

    private static async Task SeedPlayerAsync(string connectionString, long userId) =>
        await ExecuteAsync(
            connectionString,
            $$"""
            INSERT INTO players
                (user_id, device_uuid, alias_id, user_name, crypto_key, access_token,
                 session_id, is_created)
            VALUES
                ({{userId}}, 'unit-skill-batch-device', 'unit-skill-batch-alias',
                 'Unit Skill Batch', 'key', 'token', 'session', TRUE);
            """);

    private static string BuildSingleInsert(long userId) =>
        $$"""
        INSERT INTO player_unit_skill_level_up_operations
            (transaction_id, user_id, operation_id, request_fingerprint,
             is_legacy_operation, replay_until, rule_revision,
             rule_snapshot_json, rule_fingerprint, unit_id, learning_type,
             skill_slot, skill_id, before_level, after_level, use_skill_pt,
             response_json, created_at)
        VALUES
            ('{{Guid.NewGuid():D}}', {{userId}}, 'pre-94-single', 'pre-94-request',
             FALSE, NULL, 'unit-skill-progression-57701/v1',
             '{"revision":"unit-skill-progression-57701/v1","unit_id":201,
               "learning_type":0,"skill_slot":1,"skill_id":400020101,
               "before_level":1,"after_level":2,"skill_point_cost":240}'::jsonb,
             'pre-94-rule', 201, 0, 1, 400020101, 1, 2, 240,
             '{"user_units":[]}', '2026-09-05T00:00:00Z');
        """;

    private static string BuildBatchInsert(
        long userId,
        string operationId,
        int entryCount,
        string learningTypeSql,
        string ruleSnapshotSql) =>
        $$"""
        INSERT INTO player_unit_skill_level_up_operations
            (transaction_id, user_id, operation_id, request_fingerprint,
             is_legacy_operation, replay_until, rule_revision,
             rule_snapshot_json, rule_fingerprint, unit_id, learning_type,
             skill_slot, skill_id, before_level, after_level, use_skill_pt,
             entry_count, response_json, created_at)
        VALUES
            ('{{Guid.NewGuid():D}}', {{userId}}, '{{operationId}}', '{{operationId}}-request',
             FALSE, NULL, 'unit-skill-progression-57701/v1',
             {{ruleSnapshotSql}}, 'batch-rule', 201, {{learningTypeSql}},
             NULL, NULL, NULL, NULL, 480, {{entryCount}}, '{}', '2026-09-05T00:00:00Z');
        """;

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

    private static async Task<string> ScalarTextAsync(string connectionString, string sql)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        return Convert.ToString(await command.ExecuteScalarAsync())!;
    }

    private static async Task ExecuteAsync(string connectionString, string sql)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }
}
