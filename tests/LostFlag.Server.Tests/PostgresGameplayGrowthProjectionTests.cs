using LostFlag.Server.Application;
using LostFlag.Server.Storage;
using Microsoft.Extensions.Configuration;
using Npgsql;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class PostgresGameplayGrowthProjectionTests
{
    [Fact]
    public async Task LaunchFeaturedMissionKeepsItsOwnOpeningInsideAnAggregatedHour()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        await scope.ExecuteAsync(Fixture, 1);
        var catalog = LaunchEventMissionCatalog.Load();
        var mission = catalog.Missions.First(m => m.ConditionType == 311 && m.StartsAfterSeconds>0 && m.EndsAfterSeconds>m.StartsAfterSeconds);
        var start = DateTimeOffset.Parse("2026-11-08T00:00:17Z");
        var deployment = new EventReleaseDeployment(Guid.NewGuid(),Guid.NewGuid(),mission.EventGroupId,
            start,start.AddDays(3).AddSeconds(31),start,null,null);
        var opened = LaunchEventMissionCatalog.AvailableFrom(mission, deployment);
        Assert.NotEqual(0, opened.UtcTicks % TimeSpan.TicksPerHour);
        await using var c = new NpgsqlConnection(scope.ConnectionString);
        await c.OpenAsync();
        await using var q = new NpgsqlCommand("""
            INSERT INTO battle_tickets(ticket_id,user_id,session_fingerprint,stage_id,deck_json,request_fingerprint,
                started_at,stamina_cost,state,completed_at,completed_request_fingerprint,completed_response_json)
            SELECT gen_random_uuid(),1,'fixture',110110101,jsonb_build_array(jsonb_build_object('UnitId',@unit)),
                'fixture',@start,0,'completed',@opened+n*interval '1 second','done','{}'
            FROM generate_series(-1,1) n;
            """, c);
        q.Parameters.AddWithValue("unit",mission.SubCondition);
        q.Parameters.AddWithValue("start",start);
        // PostgreSQL stores microseconds; place the first counted fight at the
        // first representable instant at or after the exact catalog opening.
        q.Parameters.AddWithValue("opened",opened.ToUniversalTime().AddTicks((10-opened.UtcTicks%10)%10));
        await q.ExecuteNonQueryAsync();
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?>
            { ["ConnectionStrings:LostFlag"] = scope.ConnectionString }).Build();
        var store = new PostgresLaunchEventMissionStore(configuration,null!,catalog);
        var progress = await store.ListAsync(1,deployment,opened.AddSeconds(2),CancellationToken.None);
        Assert.Equal(2,Assert.Single(progress,p => p.Mission.MissionId==mission.MissionId).Progress);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BackfillAndLiveWritesPreserveDistinctRostersExactBoundariesAndRankingPhases(bool upgrade)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync(upgrade ? 196 : null);
        await scope.ExecuteAsync(Fixture, 1);
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?>
            { ["ConnectionStrings:LostFlag"] = scope.ConnectionString }).Build();
        await PostgresTestEnvironment.MigrateAsync(config, CancellationToken.None);
        await PostgresTestEnvironment.MigrateAsync(config, CancellationToken.None);
        await AssertProjectionAsync(scope);
        await using var c = new NpgsqlConnection(scope.ConnectionString);
        await c.OpenAsync();
        var start = DateTimeOffset.Parse("2026-11-08T00:10:00Z");
        var end = start.AddHours(3).AddMinutes(10);
        var cut = start.AddMinutes(31);
        var featured = await SpecializedGameplayMissionService.ReadFeaturedProgressAsync(c, null, 1, start, end,
            CancellationToken.None, [cut]);
        await using var expected = new NpgsqlCommand("""
            SELECT COALESCE(SUM(victory_count),0)::bigint FROM featured_victory_facts
            WHERE user_id=1 AND unit_id=101 AND completed_at>=@cut AND completed_at<@end;
            """, c);
        expected.Parameters.AddWithValue("cut", cut);
        expected.Parameters.AddWithValue("end", end);
        Assert.Equal((long)(await expected.ExecuteScalarAsync())!, featured.Victories.Where(v => v.UnitId == 101 && v.At >= cut).Sum(v => v.Count));
        Assert.DoesNotContain(featured.Victories, v => v.UnitId == 999);
        Assert.Equal(3, await scope.ScalarAsync("SELECT SUM(victory_count) FROM featured_victory_facts WHERE source_kind='ordinary' AND unit_id=101;", 1));
        Assert.Equal(6, await scope.ScalarAsync("SELECT SUM(victory_count) FROM featured_victory_facts WHERE source_kind='skip' AND unit_id=101;", 1));
        Assert.Equal(7, await scope.ScalarAsync("SELECT win_count FROM raid_ranking_players WHERE raid_id=17;", 1));
        Assert.Equal(2, await scope.ScalarAsync("SELECT COUNT(*) FROM totalwar_ranking_best WHERE include_prior=false;", 1));
        Assert.Equal(20, await scope.ScalarAsync("SELECT score FROM totalwar_ranking_best WHERE phase=2 AND include_prior=true;", 1));
        Assert.Equal(15, await scope.ScalarAsync("SELECT score FROM totalwar_ranking_best WHERE phase=2 AND include_prior=false;", 1));
        Assert.Equal(60, await scope.ScalarAsync("SELECT score FROM totalwar_ranking_totals WHERE phase=2;", 1));
        Assert.Equal(3, await scope.ScalarAsync("SELECT COUNT(*) FROM ruin_mission_cycles;", 1));
        // A rolled-back completion cannot leak progress; no-op receipt rewrites cannot count twice.
        var before = await scope.ScalarAsync("SELECT SUM(victory_count) FROM featured_victory_hours;", 1);
        await using (var t = await c.BeginTransactionAsync())
        {
            await using var q = new NpgsqlCommand("""
                INSERT INTO player_operations(user_id,route,operation_id,request_fingerprint,state,response_json,created_at,updated_at,completed_at)
                SELECT user_id,route,operation_id||'-rollback',request_fingerprint,state,response_json,created_at,updated_at,completed_at
                FROM player_operations WHERE operation_id='skip';
                """, c, t);
            await q.ExecuteNonQueryAsync();
            await t.RollbackAsync();
        }
        await scope.ExecuteAsync("""
            UPDATE battle_tickets SET state=state;
            UPDATE player_totalwar_battles SET result_json=result_json;
            UPDATE player_raid_boss_battles SET outcome=outcome;
            UPDATE player_operations SET response_json=response_json;
            """, 1);
        Assert.Equal(before, await scope.ScalarAsync("SELECT SUM(victory_count) FROM featured_victory_hours;", 1));
        await AssertProjectionAsync(scope);
    }

    [Fact]
    public async Task FiftyThousandBattleRostersReadHourlyCountsInsteadOfHistoryJson()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        await scope.ExecuteAsync(Fixture, 1);
        await scope.ExecuteAsync("""
            INSERT INTO battle_tickets(ticket_id,user_id,session_fingerprint,stage_id,deck_json,request_fingerprint,
                started_at,stamina_cost,state,completed_at,completed_request_fingerprint,completed_response_json)
            SELECT md5('large'||n)::uuid,1,'fixture',110110101,
                '[{"UnitId":101},{"UnitId":201},{"UnitId":101},{"UnitId":999,"Mercenary":{}}]',
                'fixture','2026-11-08T00:00:00Z',0,'completed',
                '2026-11-08T00:00:00Z'::timestamptz+(n%86400)*interval '1 second','done','{}'
            FROM generate_series(1,50000) n;
            """, 1);
        await using var c = new NpgsqlConnection(scope.ConnectionString);
        await c.OpenAsync();
        var timer = System.Diagnostics.Stopwatch.StartNew();
        var progress = await SpecializedGameplayMissionService.ReadFeaturedProgressAsync(c, null, 1,
            DateTimeOffset.Parse("2026-11-08T00:00Z"), DateTimeOffset.Parse("2026-11-09T00:00Z"), CancellationToken.None);
        Console.WriteLine($"50000 ordinary battles, projected records={progress.Victories.Count}, read={timer.ElapsedMilliseconds}ms");
        Assert.True(progress.Victories.Count < 100);
        Assert.Equal(50009, progress.Victories.Where(v => v.UnitId == 101).Sum(v => v.Count));
        await AssertProjectionAsync(scope);
    }

    private static async Task AssertProjectionAsync(MercenarySupportTestScope scope)
    {
        await scope.ExecuteAsync("""
            DO $$ BEGIN
                IF EXISTS (
                    (SELECT user_id,unit_id,date_bin('1 hour',completed_at,'2000-01-01Z'),SUM(victory_count)::bigint
                     FROM featured_victory_facts GROUP BY user_id,unit_id,date_bin('1 hour',completed_at,'2000-01-01Z')
                     EXCEPT SELECT user_id,unit_id,hour,victory_count FROM featured_victory_hours WHERE victory_count<>0)
                    UNION ALL
                    (SELECT user_id,unit_id,hour,victory_count FROM featured_victory_hours WHERE victory_count<>0
                     EXCEPT SELECT user_id,unit_id,date_bin('1 hour',completed_at,'2000-01-01Z'),SUM(victory_count)::bigint
                     FROM featured_victory_facts GROUP BY user_id,unit_id,date_bin('1 hour',completed_at,'2000-01-01Z'))
                ) THEN RAISE EXCEPTION 'featured counters differ'; END IF;
                IF EXISTS (
                    SELECT 1 FROM raid_ranking_players p JOIN (
                        SELECT user_id,raid_id,MAX(raid_level) level,COUNT(*) wins,MAX(completed_at) last_at
                        FROM player_raid_boss_battles WHERE outcome='finished' AND completed_at IS NOT NULL GROUP BY user_id,raid_id
                    ) b USING(user_id,raid_id) WHERE (p.max_level,p.win_count,p.last_win) IS DISTINCT FROM (b.level,b.wins,b.last_at)
                ) THEN RAISE EXCEPTION 'raid counters differ'; END IF;
            END $$;
            """, 1);
    }

    private const string Fixture = """
        INSERT INTO players(user_id,device_uuid,alias_id,user_name,crypto_key,access_token,session_id,is_created)
        VALUES(1,'growth-user','G1','Growth','key','token','session',true);
        INSERT INTO battle_tickets(ticket_id,user_id,session_fingerprint,stage_id,deck_json,request_fingerprint,
            started_at,stamina_cost,state,completed_at,completed_request_fingerprint,completed_response_json)
        SELECT md5('ordinary'||n)::uuid,1,'fixture',110110101,
            '[{"UnitId":101},{"UnitId":101},{"UnitId":999,"Mercenary":{}},{"UnitId":0}]',
            'fixture','2026-11-08T00:00:00Z',0,CASE WHEN n<4 THEN 'completed' ELSE 'expired' END,
            '2026-11-08T00:00:00Z'::timestamptz+n*interval '30 minutes',CASE WHEN n<4 THEN 'done' END,'{}'
        FROM generate_series(1,4) n;
        INSERT INTO player_operations(user_id,route,operation_id,request_fingerprint,state,response_json,created_at,updated_at,completed_at)
        VALUES(1,'specialized/totalwar_skip_participation','skip','fixture','completed','{"units":[101,101,201],"count":3}',
            '2026-11-08T00:00:00Z','2026-11-08T01:41:00Z','2026-11-08T01:41:00Z');
        INSERT INTO player_raid_boss_battles(battle_id,user_id,raid_id,raid_level,level_zone_id,current_phase_no,max_phase_no,
            status,remaining_boss_hp,revision,started_at,updated_at,completed_at,outcome)
        SELECT md5('rankraid'||n)::uuid,1,17,n,1,1,3,3,1,'fixture',
            '2026-11-08T00:00:00Z','2026-11-08T03:00:00Z','2026-11-08T00:00:00Z'::timestamptz+n*interval '10 minutes','finished'
        FROM generate_series(1,7) n;
        INSERT INTO player_totalwar_battles(battle_id,user_id,totalwar_id,event_phase,stage_id,boss_level,deck_json,
            started_at,updated_at,completed_at,outcome,result_json)
        SELECT md5('rankwar'||n)::uuid,1,2,CASE WHEN n<3 THEN 1 ELSE 2 END,1,1,'{"positions":[]}',
            '2026-11-08T00:00:00Z','2026-11-08T03:00:00Z','2026-11-08T00:00:00Z'::timestamptz+n*interval '10 minutes','finished',
            jsonb_build_object('commit_id',CASE WHEN n<3 THEN 'one' ELSE 'two' END,
                'commit_snapshot',jsonb_build_array(jsonb_build_object('score',jsonb_build_object('chunk_36_25',0,'chunk_24_13',0,'chunk_12_1',CASE WHEN n<3 THEN 20 ELSE 15 END))))
        FROM generate_series(1,4) n;
        INSERT INTO player_totalwar_mission_commits(user_id,operation_id,totalwar_id,event_phase,commit_count,single_score,committed_at)
        VALUES(1,'first',2,1,1,20,'2026-11-08T00:10:00Z'),(1,'second',2,2,4,15,'2026-11-08T00:30:00Z');
        INSERT INTO player_ruin_reward_cycle_history(cycle_id,user_id,ruin_id,run_id,cycles,claimed_at,ruin_level)
        SELECT md5('cycle'||n)::uuid,1,101,md5('run'||n)::uuid,n,
            CASE WHEN n<3 THEN '2026-11-08T01:00:00Z'::timestamptz END,CASE WHEN n<3 THEN n END
        FROM generate_series(1,3) n;
        """;
}
