using LostFlag.Server.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class PostgresUnitRankPassiveMigrationTests
{
    [Fact]
    public async Task Migration93BackfillsOnlyEligibleMissingRankPassivesAndIsIdempotent()
    {
        await using var scope = await RankPassiveMigrationScope.CreateAsync();
        await scope.ApplyThrough92Async();
        await scope.SeedPlayerAsync();
        await scope.SeedUnitAsync(101, 2);
        await scope.SeedUnitAsync(201, 3);
        await scope.SeedUnitAsync(301, 5);
        await scope.SeedSkillAsync(301, 3, 870000003, 4);

        var beforeUnits = await scope.CountAsync("SELECT COUNT(*) FROM player_units;");
        var beforeAssets = await scope.CountAsync("SELECT COUNT(*) FROM player_asset_ledger;");
        await scope.MigrateFullAsync();
        await scope.MigrateFullAsync();

        Assert.Equal(1, await scope.CountAsync(
            "SELECT COUNT(*) FROM schema_migrations WHERE version = 93 " +
            "AND name = 'unit_rank_passive_unlock';"));
        Assert.Equal(beforeUnits, await scope.CountAsync("SELECT COUNT(*) FROM player_units;"));
        Assert.Equal(beforeAssets, await scope.CountAsync("SELECT COUNT(*) FROM player_asset_ledger;"));
        Assert.Equal(3, await scope.CountAsync(
            "SELECT COUNT(*) FROM player_units WHERE (unit_id = 101 AND unit_rank = 2) " +
            "OR (unit_id = 201 AND unit_rank = 3) OR (unit_id = 301 AND unit_rank = 5);"));
        Assert.Equal(0, await scope.CountAsync(
            "SELECT COUNT(*) FROM player_unit_skills WHERE unit_id = 101 AND skill_slot = 3;"));
        Assert.Equal(1, await scope.CountAsync(
            "SELECT COUNT(*) FROM player_unit_skills WHERE unit_id = 201 AND learning_type = 0 " +
            "AND skill_slot = 3 AND skill_id = 870000002 AND skill_level = 1;"));
        Assert.Equal(1, await scope.CountAsync(
            "SELECT COUNT(*) FROM player_unit_skills WHERE unit_id = 301 AND learning_type = 0 " +
            "AND skill_slot = 3 AND skill_id = 870000003 AND skill_level = 4;"));
        Assert.Equal(2, await scope.CountAsync("SELECT COUNT(*) FROM player_unit_skills WHERE skill_slot = 3;"));
    }

    [Theory]
    [InlineData(3, 999999999)]
    [InlineData(1, 870000002)]
    public async Task Migration93ConflictRejectsTheWholeBackfillWithoutPartialRows(
        int conflictSlot,
        int conflictSkillId)
    {
        await using var scope = await RankPassiveMigrationScope.CreateAsync();
        await scope.ApplyThrough92Async();
        await scope.SeedPlayerAsync();
        await scope.SeedUnitAsync(101, 3);
        await scope.SeedUnitAsync(201, 3);
        await scope.SeedSkillAsync(201, conflictSlot, conflictSkillId, 1);

        var exception = await Assert.ThrowsAsync<PostgresException>(scope.MigrateFullAsync);

        Assert.Equal(PostgresErrorCodes.RaiseException, exception.SqlState);
        Assert.Equal(0, await scope.CountAsync(
            "SELECT COUNT(*) FROM player_unit_skills WHERE unit_id = 101 AND skill_slot = 3;"));
        Assert.Equal(1, await scope.CountAsync(
            "SELECT COUNT(*) FROM player_unit_skills WHERE unit_id = 201;"));
        Assert.Equal(0, await scope.CountAsync(
            "SELECT COUNT(*) FROM schema_migrations WHERE version = 93;"));
    }

    private sealed class RankPassiveMigrationScope : IAsyncDisposable
    {
        private readonly string schemaConnectionString;
        private readonly string schemaName;

        private RankPassiveMigrationScope(
            string schemaConnectionString,
            string schemaName,
            IConfiguration configuration,
            string connectionString)
        {
            this.schemaConnectionString = schemaConnectionString;
            this.schemaName = schemaName;
            Configuration = configuration;
            ConnectionString = connectionString;
        }

        public IConfiguration Configuration { get; }
        public string ConnectionString { get; }

        public static async Task<RankPassiveMigrationScope> CreateAsync()
        {
            var schemaConnectionString = PostgresTestEnvironment.RequireConnectionString();
            var schemaName = $"lostflag_rank_passive_migration_{Guid.NewGuid():N}";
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
                return new RankPassiveMigrationScope(
                    schemaConnectionString,
                    schemaName,
                    configuration,
                    connectionString);
            }
            catch
            {
                await DropSchemaAsync(schemaConnectionString, schemaName);
                throw;
            }
        }

        public Task ApplyThrough92Async() => PostgresTestEnvironment.ApplyMigrationsThroughAsync(
            Configuration,
            92,
            CancellationToken.None);

        public async Task MigrateFullAsync()
        {
            var migrator = new PostgresSchemaMigrator(
                Configuration,
                NullLogger<PostgresSchemaMigrator>.Instance);
            await migrator.MigrateAsync(CancellationToken.None);
        }

        public Task SeedPlayerAsync() => ExecuteAsync(
            ConnectionString,
            """
            CREATE TABLE catalog_rank_passives (unit_id INTEGER PRIMARY KEY, skill_id INTEGER NOT NULL);
                INSERT INTO catalog_rank_passives VALUES (101,870000001),(201,870000002),(301,870000003);
                INSERT INTO players
                (user_id, device_uuid, alias_id, user_name, crypto_key, access_token,
                 session_id, is_created)
            VALUES (9040093, 'rank-passive-device', 'rank-passive-alias',
                    'Rank Passive', 'key', 'token', 'session', TRUE);
            """);

        public Task SeedUnitAsync(int unitId, int rank) => ExecuteAsync(
            ConnectionString,
            $"INSERT INTO player_units (user_id, unit_id, unit_rank) VALUES (9040093, {unitId}, {rank});");

        public Task SeedSkillAsync(int unitId, int slot, int skillId, int level) => ExecuteAsync(
            ConnectionString,
            $"""
            INSERT INTO player_unit_skills
                (user_id, unit_id, learning_type, skill_slot, skill_id, skill_level, updated_at)
            VALUES (9040093, {unitId}, 0, {slot}, {skillId}, {level}, NOW());
            """);

        public async Task<long> CountAsync(string sql)
        {
            await using var connection = new NpgsqlConnection(ConnectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(sql, connection);
            return Convert.ToInt64(await command.ExecuteScalarAsync());
        }

        public async ValueTask DisposeAsync() =>
            await DropSchemaAsync(schemaConnectionString, schemaName);

        private static async Task ExecuteAsync(string connectionString, string sql)
        {
            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(sql, connection);
            await command.ExecuteNonQueryAsync();
        }

        private static async Task DropSchemaAsync(string schemaConnectionString, string schemaName)
        {
            await using var connection = new NpgsqlConnection(schemaConnectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(
                $"DROP SCHEMA IF EXISTS \"{schemaName}\" CASCADE;",
                connection);
            await command.ExecuteNonQueryAsync();
        }
    }
}
