using System.Diagnostics;
using System.Text.Json.Nodes;
using LostFlag.Server.Storage;
using Microsoft.Extensions.Configuration;
using Npgsql;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed partial class PostgresRaidSettlementTests
{
    [Fact]
    public async Task LevelClearMigrationPreservesLegacyGapsAndOnlyCompletedClaimsAtomically()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync(migrationVersion: 194);
        var player = await SeedAsync(scope, 62901);
        await scope.ExecuteAsync("""
            INSERT INTO player_raid_boss_battles(battle_id,user_id,raid_id,raid_level,level_zone_id,
                current_phase_no,max_phase_no,status,remaining_boss_hp,revision,result_json,
                started_at,updated_at,completed_at,outcome)
            SELECT gen_random_uuid(),@user_id,raid,level,1,1,1,status,hp,'history-test',snapshot,
                NOW(),NOW(),CASE WHEN outcome IS NULL THEN NULL ELSE NOW() END,outcome
            FROM (VALUES
                (1,3,30,0,'finished','{}'::jsonb),
                (1,7,30,0,'finished','{"claimed_level_clear_levels":[7,9]}'::jsonb),
                (1,11,30,0,'finished','{"claimed_level_clear_levels":[]}'::jsonb),
                (2,3,30,0,'finished','{"claimed_level_clear_levels":[1,2]}'::jsonb),
                (1,12,20,0,NULL,'{"claimed_level_clear_levels":[12]}'::jsonb),
                (1,13,3,0,'retired','{"claimed_level_clear_levels":[13]}'::jsonb),
                (1,14,30,1,'finished','{"claimed_level_clear_levels":[14]}'::jsonb)
            ) AS history(raid,level,status,hp,outcome,snapshot);
            """, player.UserId);
        await using var connection = new NpgsqlConnection(scope.ConnectionString);
        await connection.OpenAsync();
        async Task<string> SnapshotAsync()
        {
            await using var command = new NpgsqlCommand("SELECT string_agg(result_json::text,'|' ORDER BY raid_id,raid_level) FROM player_raid_boss_battles;", connection);
            return (string)(await command.ExecuteScalarAsync())!;
        }
        var before = await SnapshotAsync();
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?>
            { ["ConnectionStrings:LostFlag"] = scope.ConnectionString }).Build();
        await PostgresTestEnvironment.MigrateAsync(config, CancellationToken.None);
        Assert.Equal(before, await SnapshotAsync());
        await using var paid = new NpgsqlCommand("SELECT string_agg(raid_id||':'||raid_level,',' ORDER BY raid_id,raid_level) FROM player_raid_level_clear_claims;", connection);
        Assert.Equal("1:3,1:7,1:9,2:1,2:2", await paid.ExecuteScalarAsync());
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await using var update = new NpgsqlCommand("UPDATE player_raid_boss_battles SET result_json='{}',status=30,outcome='finished',completed_at=NOW(),updated_at=NOW() WHERE user_id=62901 AND raid_level=12;", connection, transaction);
            await update.ExecuteNonQueryAsync();
            await transaction.RollbackAsync();
        }
        Assert.Equal("1:3,1:7,1:9,2:1,2:2", await paid.ExecuteScalarAsync());
        await scope.ExecuteAsync("UPDATE player_raid_boss_battles SET result_json='{}',status=30,outcome='finished',completed_at=NOW(),updated_at=NOW() WHERE user_id=@user_id AND raid_level=12;", player.UserId);
        Assert.Equal("1:3,1:7,1:9,1:12,2:1,2:2", await paid.ExecuteScalarAsync());
        await PostgresTestEnvironment.MigrateAsync(config, CancellationToken.None);
        Assert.Equal("1:3,1:7,1:9,1:12,2:1,2:2", await paid.ExecuteScalarAsync());
    }

    [Fact]
    public async Task TenSkipsWithFifteenThousandLargeReceiptsUseCompactClaimsAndReplayOnce()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        var player = await SeedAsync(scope, 62902);
        await PrepareJumpPlayerAsync(scope, player.UserId, 1);
        using var fixture = new RaidFixture(scope.ConnectionString, raidId: 1);
        await ClearLevelAsync(fixture, player, 1, 999, "history-first");
        await scope.ExecuteAsync("""
            INSERT INTO player_raid_boss_battles(battle_id,user_id,raid_id,raid_level,level_zone_id,
                current_phase_no,max_phase_no,status,remaining_boss_hp,revision,result_json,
                started_at,updated_at,completed_at,outcome)
            SELECT gen_random_uuid(),@user_id,1,999,1,3,3,30,0,'history-test',
                jsonb_build_object('claimed_level_clear_levels','[]'::jsonb,'ranking_decks',padding),
                NOW(),NOW(),NOW(),'finished'
            FROM generate_series(1,15014) AS receipt(n)
            CROSS JOIN LATERAL (SELECT string_agg(md5(n::text||':'||part::text),'') AS padding
                FROM generate_series(1,200) AS segment(part)) AS payload;
            """, player.UserId);
        var timer = Stopwatch.StartNew();
        await using (var connection = new NpgsqlConnection(scope.ConnectionString))
        {
            await connection.OpenAsync();
            await using var oldQuery = new NpgsqlCommand("SELECT raid_level,(result_json->'claimed_level_clear_levels')::text FROM player_raid_boss_battles WHERE user_id=62902 AND raid_id=1 AND outcome='finished' AND status=30 AND remaining_boss_hp=0 AND completed_at IS NOT NULL;", connection);
            await using var rows = await oldQuery.ExecuteReaderAsync();
            while (await rows.ReadAsync()) _ = rows.GetString(1);
        }
        var oldScanMs = timer.ElapsedMilliseconds;
        var beforeLedger = await scope.ScalarAsync("SELECT count(*) FROM player_asset_ledger WHERE user_id=@user_id;", player.UserId);
        var body = SkipBody(999, 10); body["raid_id"] = 1;
        timer.Restart();
        var response = await Run(fixture.Flow, player, "raid_battle_skip", "large-history-ten", body);
        var skipMs = timer.ElapsedMilliseconds;
        Assert.Equal("1500", response["extends_rewards"]!["event_point"]!["base_reward"]!.ToString());
        Assert.Equal(15025, await scope.ScalarAsync("SELECT count(*) FROM player_raid_boss_battles WHERE user_id=@user_id;", player.UserId));
        Assert.Equal(999, await scope.ScalarAsync("SELECT count(*) FROM player_raid_level_clear_claims WHERE user_id=@user_id;", player.UserId));
        var afterLedger = await scope.ScalarAsync("SELECT count(*) FROM player_asset_ledger WHERE user_id=@user_id;", player.UserId);
        Assert.True(afterLedger > beforeLedger);
        using var rebuilt = new RaidFixture(scope.ConnectionString, raidId: 1);
        Assert.True(JsonNode.DeepEquals(response, await Run(rebuilt.Flow, player,"raid_battle_skip","large-history-ten",body)));
        Assert.Equal(afterLedger, await scope.ScalarAsync("SELECT count(*) FROM player_asset_ledger WHERE user_id=@user_id;", player.UserId));
        Console.WriteLine($"Large-history comparison: 15015 receipts, original single JSON scan={oldScanMs}ms, fixed complete ten skips={skipMs}ms.");
    }
}
