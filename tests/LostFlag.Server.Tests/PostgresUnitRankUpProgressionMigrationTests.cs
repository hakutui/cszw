using LostFlag.Server.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class PostgresUnitRankUpProgressionMigrationTests
{
    [Fact]
    public async Task Migration61AddsConstrainedRankUpOperationsAndIsUpgradeSafe()
    {
        var schemaConnectionString = PostgresTestEnvironment.RequireConnectionString();
        var schemaName = $"lostflag_unit_rank_up_{Guid.NewGuid():N}";
        const long userId = 900000062;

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
                60,
                CancellationToken.None);
            await ExecuteAsync(
                connectionString,
                $$"""
                INSERT INTO players
                    (user_id, device_uuid, alias_id, user_name, crypto_key, access_token,
                     session_id, is_created)
                VALUES
                    ({{userId}}, 'unit-rank-up-device', 'unit-rank-up-alias',
                     'Unit Rank Up', 'key', 'token', 'session', TRUE);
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
                    "WHERE version = 61 AND name = 'unit_rank_up_progression';"));
            Assert.Equal(
                1L,
                await ScalarInt64Async(
                    connectionString,
                    "SELECT COUNT(*) FROM information_schema.tables " +
                    "WHERE table_schema = current_schema() " +
                    "AND table_name = 'player_unit_rank_up_operations';"));
            Assert.Equal(
                1L,
                await ScalarInt64Async(
                    connectionString,
                    "SELECT COUNT(*) FROM pg_indexes " +
                    "WHERE schemaname = current_schema() " +
                    "AND indexname = 'ix_player_unit_rank_up_operations_legacy_replay' " +
                    "AND indexdef LIKE '%WHERE is_legacy_operation%';"));

            await ExecuteAsync(
                connectionString,
                BuildInsert(
                    userId,
                    Guid.NewGuid(),
                    "rank-up-migration-001",
                    "rank-up-request-001",
                    isLegacy: false,
                    replayUntilSql: "NULL",
                    beforeRank: 1,
                    afterRank: 2,
                    ruleSnapshotSql: "'{\"unit_id\":201}'::jsonb",
                    materialDebitSql: "'[{\"item_id\":2000201,\"count\":50}]'::jsonb"));
            await ExecuteAsync(
                connectionString,
                BuildInsert(
                    userId,
                    Guid.NewGuid(),
                    "rank-up-migration-legacy-001",
                    "rank-up-request-legacy-001",
                    isLegacy: true,
                    replayUntilSql: "'2026-09-01T00:00:15Z'",
                    beforeRank: 1,
                    afterRank: 2));

            var duplicate = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(
                connectionString,
                BuildInsert(
                    userId,
                    Guid.NewGuid(),
                    "rank-up-migration-001",
                    "rank-up-request-002",
                    isLegacy: false,
                    replayUntilSql: "NULL",
                    beforeRank: 2,
                    afterRank: 3)));
            Assert.Equal(PostgresErrorCodes.UniqueViolation, duplicate.SqlState);

            await AssertCheckViolationAsync(
                connectionString,
                BuildInsert(
                    userId,
                    Guid.NewGuid(),
                    "rank-up-invalid-legacy",
                    "rank-up-invalid-legacy-request",
                    isLegacy: true,
                    replayUntilSql: "'2026-09-01T00:00:00Z'",
                    beforeRank: 1,
                    afterRank: 2));
            await AssertCheckViolationAsync(
                connectionString,
                BuildInsert(
                    userId,
                    Guid.NewGuid(),
                    "rank-up-invalid-long-legacy",
                    "rank-up-invalid-long-legacy-request",
                    isLegacy: true,
                    replayUntilSql: "'2026-09-01T00:00:16Z'",
                    beforeRank: 1,
                    afterRank: 2));
            await AssertCheckViolationAsync(
                connectionString,
                BuildInsert(
                    userId,
                    Guid.NewGuid(),
                    "rank-up-invalid-transition",
                    "rank-up-invalid-transition-request",
                    isLegacy: false,
                    replayUntilSql: "NULL",
                    beforeRank: 1,
                    afterRank: 3));
            await AssertCheckViolationAsync(
                connectionString,
                BuildInsert(
                    userId,
                    Guid.NewGuid(),
                    "rank-up-invalid-rule",
                    "rank-up-invalid-rule-request",
                    isLegacy: false,
                    replayUntilSql: "NULL",
                    beforeRank: 1,
                    afterRank: 2,
                    ruleSnapshotSql: "'[]'::jsonb"));
            await AssertCheckViolationAsync(
                connectionString,
                BuildInsert(
                    userId,
                    Guid.NewGuid(),
                    "rank-up-invalid-materials",
                    "rank-up-invalid-materials-request",
                    isLegacy: false,
                    replayUntilSql: "NULL",
                    beforeRank: 1,
                    afterRank: 2,
                    materialDebitSql: "'[]'::jsonb"));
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
        int beforeRank,
        int afterRank,
        string ruleSnapshotSql = "'{\"unit_id\":201}'::jsonb",
        string materialDebitSql = "'[{\"item_id\":2000201,\"count\":50}]'::jsonb") =>
        $$"""
        INSERT INTO player_unit_rank_up_operations
            (transaction_id, user_id, operation_id, request_fingerprint,
             is_legacy_operation, replay_until, rule_revision,
             rule_snapshot_json, rule_fingerprint, material_debit_json,
             unit_id, before_rank, after_rank, response_json, created_at)
        VALUES
            ('{{transactionId:D}}', {{userId}}, '{{operationId}}', '{{requestFingerprint}}',
             {{isLegacy.ToString().ToUpperInvariant()}}, {{replayUntilSql}},
             'unit-rank-progression-57201/v1', {{ruleSnapshotSql}},
             'rank-rule-fingerprint', {{materialDebitSql}},
             201, {{beforeRank}}, {{afterRank}}, '{}', '2026-09-01T00:00:00Z');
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

    private static async Task ExecuteAsync(string connectionString, string sql)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }
}
