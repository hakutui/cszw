using System.Globalization;
using System.Text.RegularExpressions;
using LostFlag.Server.Application;
using LostFlag.Server.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using NpgsqlTypes;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class PostgresFollowupActivityMigrationTests
{
    [Theory]
    [InlineData("ck_battle_tickets_stage_id")]
    [InlineData("ck_player_stage_progress_stage_id")]
    [InlineData("ck_battle_reward_ledger_stage_id")]
    public void FollowupStageWhitelistsPreserveDeployedStagesAndAdmitEveryNativeStage(string constraintName)
    {
        var migrations = PostgresSchemaMigrator.LoadEmbeddedMigrations(typeof(PostgresSchemaMigrator).Assembly);
        var deployed = Assert.Single(migrations, migration => migration.Version == 118);
        var followup = Assert.Single(migrations, migration => migration.Version == 162);
        // Historical version 162 stays immutable; the later migration admits VH5.
        var stages = FollowupStages().Where(stage => stage.StageId != 5009117).ToArray();
        Assert.Equal(577, stages.Length);
        var expected = ReadStageWhitelist(deployed.Sql, constraintName);
        expected.UnionWith(stages.Select(stage => stage.StageId));
        Assert.Equal(expected.Order(), ReadStageWhitelist(followup.Sql, constraintName).Order());
    }

    [Fact]
    public async Task Version176UpgradePreservesSnapshotAndGachaGuardsAndAdmitsTheFifthStage()
    {
        var schemaConnectionString = PostgresTestEnvironment.RequireConnectionString();
        var schemaName = $"lostflag_followup_migration_{Guid.NewGuid():N}";
        try
        {
            await ExecuteAsync(schemaConnectionString, $"CREATE SCHEMA \"{schemaName}\";");
            var connectionString = new NpgsqlConnectionStringBuilder(schemaConnectionString)
            {
                SearchPath = schemaName
            }.ConnectionString;
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(
                new Dictionary<string, string?> { ["ConnectionStrings:LostFlag"] = connectionString }).Build();
            await PostgresTestEnvironment.ApplyMigrationsThroughAsync(configuration, 176, CancellationToken.None);
            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync();
            var ordinaryCombatBefore = await ReadCheckAsync(connection, "battle_tickets", "ck_battle_tickets_combat_snapshot");
            var gachaGuardBefore = await ReadCheckAsync(connection, "normal_gacha_alpha_orders", "ck_launch_gacha_pool_button");
            var deployedChecksums = await ScalarTextAsync(connection,
                "SELECT string_agg(version::text || ':' || checksum, ',' ORDER BY version) FROM schema_migrations WHERE version <= 176;");
            var migrator = new PostgresSchemaMigrator(configuration, NullLogger<PostgresSchemaMigrator>.Instance);
            await migrator.MigrateAsync(CancellationToken.None);
            await migrator.MigrateAsync(CancellationToken.None);
            Assert.Equal("177:177", await ScalarTextAsync(connection,
                "SELECT COUNT(*)::text || ':' || MAX(version)::text FROM schema_migrations;"));
            Assert.Equal(deployedChecksums, await ScalarTextAsync(connection,
                "SELECT string_agg(version::text || ':' || checksum, ',' ORDER BY version) FROM schema_migrations WHERE version <= 176;"));
            Assert.Equal(ordinaryCombatBefore,
                await ReadCheckAsync(connection, "battle_tickets", "ck_battle_tickets_combat_snapshot"));
            Assert.Equal(gachaGuardBefore, await ReadCheckAsync(connection, "normal_gacha_alpha_orders", "ck_launch_gacha_pool_button"));

            // Probe the actual installed PostgreSQL predicates, keeping unrelated
            // player/ledger foreign keys out of this migration acceptance test.
            await using (var create = new NpgsqlCommand("""
                CREATE TEMP TABLE followup_ticket_guard_probe (
                    stage_id INTEGER NOT NULL, event_group_id INTEGER NOT NULL, state TEXT NOT NULL,
                    combat_snapshot_json JSONB, event_combat_snapshot_json JSONB,
                    drop_revision TEXT, drop_snapshot_json JSONB);
                """, connection))
                await create.ExecuteNonQueryAsync();
            foreach (var name in new[] { "ck_battle_tickets_stage_id", "ck_battle_tickets_combat_snapshot",
                         "ck_battle_tickets_event_combat_snapshot", "ck_battle_tickets_drop_snapshot" })
            {
                var predicate = await ReadCheckAsync(connection, "battle_tickets", name);
                await using var add = new NpgsqlCommand(
                    $"ALTER TABLE followup_ticket_guard_probe ADD CONSTRAINT {name} CHECK ({predicate});", connection);
                await add.ExecuteNonQueryAsync();
            }
            var stages = FollowupStages();
            await using (var insert = new NpgsqlCommand("""
                INSERT INTO followup_ticket_guard_probe
                SELECT stage_id, event_group_id, 'active', NULL,
                    jsonb_build_object('schema_version', 'lostflag-event-battle-combat-snapshot/v1',
                        'revision_id', 'recovered-events-740/v1', 'stage_id', stage_id, 'enemy_deck_id', 1,
                        'enemy_slots', (SELECT jsonb_agg(jsonb_build_object('position', position,
                            'enemy_id', CASE WHEN position = 1 THEN 1 ELSE 0 END) ORDER BY position)
                            FROM generate_series(1, 9) AS slots(position))),
                    'lostflag-event-drop-local/v1',
                    jsonb_build_object('schema_version', 'lostflag-event-battle-drop-snapshot/v1',
                        'rule_revision', 'lostflag-event-drop-local/v1', 'master_revision', 'event-drop-master-57601/v1',
                        'stage_id', stage_id, 'grants', '[]'::jsonb)
                FROM unnest(@stage_ids, @group_ids) AS native(stage_id, event_group_id);
                """, connection))
            {
                insert.Parameters.AddWithValue("stage_ids", NpgsqlDbType.Array | NpgsqlDbType.Integer,
                    stages.Select(stage => stage.StageId).ToArray());
                insert.Parameters.AddWithValue("group_ids", NpgsqlDbType.Array | NpgsqlDbType.Integer,
                    stages.Select(stage => stage.EventGroupId).ToArray());
                Assert.Equal(578, await insert.ExecuteNonQueryAsync());
            }
            foreach (var (table, name) in new[] {
                         ("player_stage_progress", "ck_player_stage_progress_stage_id"),
                         ("battle_reward_ledger", "ck_battle_reward_ledger_stage_id") })
            {
                var predicate = await ReadCheckAsync(connection, table, name);
                await using var verify = new NpgsqlCommand(
                    $"SELECT COUNT(*) FROM followup_ticket_guard_probe WHERE NOT ({predicate});", connection);
                Assert.Equal(0L, Convert.ToInt64(await verify.ExecuteScalarAsync()));
            }
            foreach (var (name, group, combat, eventCombat, drops) in new[] {
                         ("ck_battle_tickets_combat_snapshot", "event_group_id", "'{}'::jsonb", "event_combat_snapshot_json", "drop_snapshot_json"),
                         ("ck_battle_tickets_event_combat_snapshot", "event_group_id", "NULL", "'{}'::jsonb", "drop_snapshot_json"),
                         ("ck_battle_tickets_event_combat_snapshot", "event_group_id", "NULL", "NULL", "drop_snapshot_json"),
                         ("ck_battle_tickets_drop_snapshot", "45", "NULL", "event_combat_snapshot_json", "drop_snapshot_json"),
                         ("ck_battle_tickets_drop_snapshot", "event_group_id", "NULL", "event_combat_snapshot_json", "drop_snapshot_json || '{\"stage_id\":5045101}'::jsonb") })
            {
                await using var invalid = new NpgsqlCommand($"""
                    INSERT INTO followup_ticket_guard_probe
                    SELECT stage_id, {group}, state, {combat}, {eventCombat}, drop_revision, {drops}
                    FROM followup_ticket_guard_probe WHERE stage_id = 5037101 LIMIT 1;
                    """, connection);
                var exception = await Assert.ThrowsAsync<PostgresException>(() => invalid.ExecuteNonQueryAsync());
                Assert.Equal(PostgresErrorCodes.CheckViolation, exception.SqlState);
                Assert.Equal(name, exception.ConstraintName);
            }
            await using var legacy = new NpgsqlCommand("""
                INSERT INTO followup_ticket_guard_probe
                SELECT stage_id, event_group_id, terminal.state, NULL, NULL, NULL, NULL
                FROM followup_ticket_guard_probe CROSS JOIN (VALUES ('completed'), ('expired')) AS terminal(state)
                WHERE stage_id = 5037101;
                """, connection);
            Assert.Equal(2, await legacy.ExecuteNonQueryAsync());
        }
        catch (NpgsqlException exception)
        {
            throw PostgresTestEnvironment.Unavailable(exception);
        }
        finally
        {
            await ExecuteAsync(schemaConnectionString, $"DROP SCHEMA IF EXISTS \"{schemaName}\" CASCADE;");
        }
    }

    private static (int StageId, int EventGroupId)[] FollowupStages()
    {
        var configured = Environment.GetEnvironmentVariable("LOSTFLAG_TEST_REPOSITORY_PATH");
        var projectRoot = new DirectoryInfo(!string.IsNullOrEmpty(configured) &&
            File.Exists(Path.Combine(configured, "LostFlag.sln")) ? configured : AppContext.BaseDirectory);
        while (projectRoot is not null && !File.Exists(Path.Combine(projectRoot.FullName, "LostFlag.sln")))
            projectRoot = projectRoot.Parent;
        var contentRoot = Path.Combine((projectRoot ?? throw new DirectoryNotFoundException("Lost Flag project root was not found.")).FullName,
            "src", "LostFlag.Server", "Content");
        return LaunchEventStageCatalog.LoadFromContentRoot(contentRoot, "launch-event-stage-closure-followup-v1.json")
            .Groups.Where(group => group.EventGroupId >= 7)
            .SelectMany(group => group.Stages.Select(stage =>
                (stage.StageId, LaunchEventMissionCatalog.ResolveMissionFamily(group.EventGroupId)))).ToArray();
    }

    private static HashSet<int> ReadStageWhitelist(string sql, string constraintName)
    {
        var match = Regex.Match(sql, $@"ADD CONSTRAINT {Regex.Escape(constraintName)}\s+CHECK\s*\((.*?)\);",
            RegexOptions.Singleline | RegexOptions.CultureInvariant);
        Assert.True(match.Success, $"Missing stage whitelist {constraintName}.");
        var stages = new HashSet<int>();
        foreach (Match range in Regex.Matches(match.Groups[1].Value, @"stage_id BETWEEN (\d+) AND (\d+)"))
        {
            var start = int.Parse(range.Groups[1].Value, CultureInfo.InvariantCulture);
            var end = int.Parse(range.Groups[2].Value, CultureInfo.InvariantCulture);
            stages.UnionWith(Enumerable.Range(start, end - start + 1));
        }
        foreach (Match ids in Regex.Matches(match.Groups[1].Value, @"stage_id IN \(([^)]+)\)"))
            stages.UnionWith(ids.Groups[1].Value.Split(',').Select(id => int.Parse(id, CultureInfo.InvariantCulture)));
        return stages;
    }

    private static async Task<string> ReadCheckAsync(NpgsqlConnection connection, string table, string name)
    {
        await using var command = new NpgsqlCommand("""
            SELECT pg_get_expr(conbin, conrelid) FROM pg_constraint
            WHERE conrelid = @table::regclass AND conname = @name AND contype = 'c';
            """, connection);
        command.Parameters.AddWithValue("table", table);
        command.Parameters.AddWithValue("name", name);
        return Convert.ToString(await command.ExecuteScalarAsync())
            ?? throw new InvalidOperationException($"Missing installed constraint {name}.");
    }

    private static async Task<string> ScalarTextAsync(NpgsqlConnection connection, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        return Convert.ToString(await command.ExecuteScalarAsync()) ?? throw new InvalidOperationException("Expected a text scalar.");
    }

    private static async Task ExecuteAsync(string connectionString, string sql)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }
}
