using LostFlag.Server.Storage;
using Microsoft.Extensions.Configuration;
using Npgsql;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class PostgresSocialRuinHistoryProjectionTests
{
    [Fact]
    public async Task UpgradeFrom196PreservesReceiptsAndBackfillsExactHistorySemantics()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync(196);
        await scope.ExecuteAsync(Fixtures, 1);
        var before = await ReceiptsAsync(scope);
        await PostgresTestEnvironment.MigrateAsync(Configuration(scope), CancellationToken.None);
        await PostgresTestEnvironment.MigrateAsync(Configuration(scope), CancellationToken.None);
        Assert.Equal(before, await ReceiptsAsync(scope));
        await AssertProjectionsAsync(scope);
        Assert.Equal(3, await scope.ScalarAsync("SELECT use_count FROM mercenary_directory_use_stats WHERE kind='expedition';", 1));
        Assert.Equal(1, await scope.ScalarAsync("SELECT use_count FROM mercenary_directory_use_stats WHERE kind='raid';", 1));
        Assert.Equal(4, await scope.ScalarAsync("SELECT COUNT(*) FROM player_ruin_first_reward_claims;", 1));
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_ruin_first_reward_claims WHERE ruin_level IN (2,4,5,6,8,9);", 1));
        await AssertKoikoiReaderAsync(scope, 5, 60, [1, 2, 3]);
    }

    [Fact]
    public async Task TransactionalTriggersHandleEitherRaidOrderReplaysCancellationsAndSparseRuinClaims()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        await scope.ExecuteAsync(Fixtures, 1);
        await AssertProjectionsAsync(scope);
        var before = await ReceiptsAsync(scope);
        await using (var c = new NpgsqlConnection(scope.ConnectionString))
        {
            await c.OpenAsync();
            await using var t = await c.BeginTransactionAsync();
            await using var q = new NpgsqlCommand("""
                UPDATE player_raid_boss_battles SET outcome='finished',completed_at=NOW() WHERE battle_id=md5('raid3')::uuid;
                UPDATE mercenary_battle_uses SET settled_at=NOW() WHERE settled_at IS NULL;
                UPDATE player_ruin_battles SET snapshot='{"first_reward_levels":[5,8]}' WHERE ruin_level=7;
                UPDATE player_koikoi_matches SET mission_yaku_ids=ARRAY[99] WHERE match_id=md5('koikoi2')::uuid;
                """, c, t);
            await q.ExecuteNonQueryAsync();
            await t.RollbackAsync();
        }
        Assert.Equal(before, await ReceiptsAsync(scope));
        await AssertProjectionsAsync(scope);
        await scope.ExecuteAsync("""
            -- Existing settled use becomes eligible only when its raid finishes.
            UPDATE player_raid_boss_battles SET outcome='finished',completed_at=NOW() WHERE battle_id=md5('raid3')::uuid;
            UPDATE player_raid_boss_battles SET outcome='finished' WHERE battle_id=md5('raid3')::uuid;
            -- Reverse order: completed raid exists before its use is settled.
            UPDATE mercenary_gameplay_uses SET settled_at=NULL WHERE use_id=md5('gameplay1')::uuid;
            UPDATE mercenary_gameplay_uses SET settled_at='2026-11-08T09:00:00Z' WHERE use_id=md5('gameplay1')::uuid;
            UPDATE mercenary_gameplay_uses SET settled_at=settled_at;
            UPDATE mercenary_battle_uses SET settled_at='2026-11-08T09:00:00Z' WHERE settled_at IS NULL;
            UPDATE mercenary_battle_uses SET settled_at=settled_at;
            -- The slot's old auth remains in normal history and in expedition cooldowns.
            UPDATE mercenary_expedition_uses SET auth_id=999;
            UPDATE player_rescue_requests SET status=5;
            INSERT INTO player_rescue_requests(rescue_code,requester_user_id,target_event_id,target_battle_category,
                target_battle_id,target_battle_level,status,created_at,updated_at)
            VALUES('later-canceled',1,17,3,9,1,5,'2026-11-08T09:00:00Z','2026-11-08T09:00:00Z');
            UPDATE player_ruin_battles SET snapshot='{"first_reward_levels":[1,3,5,5]}' WHERE ruin_level=3;
            """, 1);
        await AssertProjectionsAsync(scope);
        Assert.Equal(2, await scope.ScalarAsync("SELECT use_count FROM mercenary_directory_use_stats WHERE kind='raid';", 1));
        Assert.Equal(2, await scope.ScalarAsync("SELECT use_count FROM mercenary_directory_use_stats WHERE kind='normal' AND auth_id=501;", 1));
        Assert.Equal(3, await scope.ScalarAsync("SELECT request_count FROM player_rescue_request_stats WHERE target_event_id=17 AND target_battle_level=1;", 1));
        Assert.Equal(1, await scope.ScalarAsync("SELECT COUNT(*) FROM player_ruin_first_reward_claims WHERE ruin_level=5;", 1));
    }

    [Fact]
    public async Task CorrectionsAndDeletesMaintainMaximaAndYakuWithoutRetainingPerMatchProjectionRows()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        await scope.ExecuteAsync(Fixtures, 1);
        await scope.ExecuteAsync("""
            UPDATE player_raid_boss_battles SET outcome='retired' WHERE battle_id=md5('raid1')::uuid;
            DELETE FROM mercenary_expedition_uses WHERE run_id=md5('expedition3')::uuid;
            DELETE FROM player_rescue_requests WHERE rescue_code='request2';
            UPDATE player_koikoi_matches SET outcome='retired' WHERE match_id=md5('koikoi4')::uuid;
            UPDATE player_koikoi_matches SET mission_yaku_ids=ARRAY[2,4,4] WHERE match_id=md5('koikoi2')::uuid;
            """, 1);
        await AssertProjectionsAsync(scope);
        await AssertKoikoiReaderAsync(scope, 4, 50, [1, 2, 4]);
        await scope.ExecuteAsync("""
            DELETE FROM player_koikoi_matches WHERE match_id=md5('koikoi1')::uuid;
            UPDATE player_koikoi_matches SET outcome='finished' WHERE match_id=md5('koikoi3')::uuid;
            """, 1);
        await AssertProjectionsAsync(scope);
        await AssertKoikoiReaderAsync(scope, 4, 130, [2, 4, 9]);
        Assert.Equal(1, await scope.ScalarAsync("SELECT COUNT(*) FROM player_koikoi_mission_stats;", 1));
    }

    private static IConfiguration Configuration(MercenarySupportTestScope scope) =>
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            { ["ConnectionStrings:LostFlag"] = scope.ConnectionString }).Build();

    private static async Task AssertKoikoiReaderAsync(MercenarySupportTestScope scope, long wins, long best, int[] yaku)
    {
        var reader = new PostgresKoikoiMissionCountStore(Configuration(scope));
        Assert.Equal(wins, Assert.Single(await reader.GetWinCountsAsync(1, CancellationToken.None)).Value);
        Assert.Equal(best, Assert.Single(await reader.GetBestWinningPointsAsync(1, CancellationToken.None)).Value);
        Assert.True(Assert.Single(await reader.GetYakuAsync(1, CancellationToken.None)).Value.SetEquals(yaku));
    }

    private static async Task<string> ReceiptsAsync(MercenarySupportTestScope scope)
    {
        await using var c = new NpgsqlConnection(scope.ConnectionString);
        await c.OpenAsync();
        await using var q = new NpgsqlCommand("""
            SELECT jsonb_build_array(
                (SELECT jsonb_agg(to_jsonb(t) ORDER BY ticket_id) FROM mercenary_battle_uses t),
                (SELECT jsonb_agg(to_jsonb(t) ORDER BY run_id) FROM mercenary_expedition_uses t),
                (SELECT jsonb_agg(to_jsonb(t) ORDER BY use_id) FROM mercenary_gameplay_uses t),
                (SELECT jsonb_agg(to_jsonb(t) ORDER BY battle_id) FROM player_raid_boss_battles t),
                (SELECT jsonb_agg(to_jsonb(t) ORDER BY auth_id) FROM player_rescue_requests t),
                (SELECT jsonb_agg(to_jsonb(t) ORDER BY ticket_id) FROM player_ruin_battles t),
                (SELECT jsonb_agg(to_jsonb(t) ORDER BY match_id) FROM player_koikoi_matches t))::text;
            """, c);
        return (string)(await q.ExecuteScalarAsync())!;
    }

    private static async Task AssertProjectionsAsync(MercenarySupportTestScope scope)
    {
        foreach (var (expected, actual) in ProjectionQueries)
            Assert.Equal(0, await scope.ScalarAsync($"""
                WITH expected AS ({expected}), actual AS ({actual})
                SELECT COUNT(*) FROM ((TABLE expected EXCEPT TABLE actual)
                    UNION ALL (TABLE actual EXCEPT TABLE expected)) differences;
                """, 1));
    }

    private static readonly (string Expected, string Actual)[] ProjectionQueries =
    [
        ("""
            SELECT borrower_user_id,owner_user_id,mercenary_id,'normal'::text,auth_id,COUNT(*),NULL::timestamptz
            FROM mercenary_battle_uses WHERE settled_at IS NOT NULL GROUP BY borrower_user_id,owner_user_id,mercenary_id,auth_id
            UNION ALL SELECT borrower_user_id,owner_user_id,mercenary_id,'expedition',0,COUNT(*),MAX(started_at)
            FROM mercenary_expedition_uses GROUP BY borrower_user_id,owner_user_id,mercenary_id
            UNION ALL SELECT u.borrower_user_id,u.owner_user_id,u.mercenary_id,u.mode,0,COUNT(*),MAX(u.settled_at)
            FROM mercenary_gameplay_uses u WHERE u.settled_at IS NOT NULL AND (u.mode<>'raid' OR EXISTS(
                SELECT 1 FROM player_raid_boss_battles b WHERE b.battle_id=u.battle_id AND b.user_id=u.borrower_user_id AND b.outcome='finished'))
            GROUP BY u.borrower_user_id,u.owner_user_id,u.mercenary_id,u.mode
            """, "SELECT * FROM mercenary_directory_use_stats"),
        ("""
            SELECT requester_user_id,target_event_id,target_battle_category,target_battle_id,target_battle_level,COUNT(*),MAX(created_at)
            FROM player_rescue_requests GROUP BY requester_user_id,target_event_id,target_battle_category,target_battle_id,target_battle_level
            """, "SELECT * FROM player_rescue_request_stats"),
        ("""
            SELECT user_id,ruin_id,ruin_level FROM player_ruin_battles WHERE result_type=1
            UNION SELECT b.user_id,b.ruin_id,rewarded.level::integer FROM player_ruin_battles b
            CROSS JOIN LATERAL jsonb_array_elements_text(COALESCE(b.snapshot->'first_reward_levels','[]'::jsonb)) rewarded(level)
            WHERE b.result_type=1
            """, "SELECT * FROM player_ruin_first_reward_claims"),
        ("""
            SELECT user_id,minigame_koikoi_unit_id,COUNT(*),MAX(CASE WHEN economy_version=2 THEN winning_point ELSE point_user+30 END)
            FROM player_koikoi_matches WHERE outcome='finished' AND point_user IS NOT NULL AND point_rival IS NOT NULL
                AND point_user>point_rival GROUP BY user_id,minigame_koikoi_unit_id
            """, "SELECT * FROM player_koikoi_mission_stats"),
        ("""
            SELECT m.user_id,m.minigame_koikoi_unit_id,y.yaku_id,COUNT(*) FROM player_koikoi_matches m
            CROSS JOIN LATERAL (SELECT DISTINCT unnest(m.mission_yaku_ids) AS yaku_id) y
            WHERE outcome='finished' GROUP BY m.user_id,m.minigame_koikoi_unit_id,y.yaku_id
            """, "SELECT * FROM player_koikoi_mission_yaku_stats")
    ];

    private const string Fixtures = """
        INSERT INTO players(user_id,device_uuid,alias_id,user_name,crypto_key,access_token,session_id,is_created)
        VALUES(1,'history-borrower','H1','Borrower','key','token','session',true),
              (2,'history-owner','H2','Owner','key','token','session',true);
        INSERT INTO battle_tickets(ticket_id,user_id,session_fingerprint,stage_id,deck_json,request_fingerprint,started_at,stamina_cost,state)
        SELECT md5('normal'||n)::uuid,1,'fixture',110110101,'{}','fixture','2026-11-08T00:00:00Z',0,'expired' FROM generate_series(1,3) n;
        INSERT INTO mercenary_battle_uses(ticket_id,borrower_user_id,owner_user_id,mercenary_id,auth_id,rule_revision,mode,
            business_date,started_at,reward_ordinary_coin,settled_at)
        SELECT md5('normal'||n)::uuid,1,2,1,CASE WHEN n=2 THEN 502 ELSE 501 END,'fixture','normal',
            '2026-11-08','2026-11-08T00:00:00Z',100,CASE WHEN n<3 THEN '2026-11-08T01:00:00Z'::timestamptz END FROM generate_series(1,3) n;
        INSERT INTO mercenary_expedition_uses(run_id,borrower_user_id,owner_user_id,mercenary_id,auth_id,rule_revision,
            business_date,started_at,mercenary_json,reward_ordinary_coin,settled_at)
        SELECT md5('expedition'||n)::uuid,1,2,1,500+n,'mercenary-expedition-local/v1','2026-11-08',
            '2026-11-08T00:00:00Z'::timestamptz+n*interval '1 hour','{}',100,
            CASE WHEN n<3 THEN '2026-11-08T01:00:00Z'::timestamptz END FROM generate_series(1,3) n;
        INSERT INTO player_raid_boss_battles(battle_id,user_id,raid_id,raid_level,level_zone_id,current_phase_no,max_phase_no,
            status,remaining_boss_hp,revision,started_at,updated_at,completed_at,outcome)
        SELECT md5('raid'||n)::uuid,1,17,1,1,1,3,3,1,'fixture','2026-11-08T00:00:00Z','2026-11-08T00:00:00Z',
            CASE WHEN n<3 THEN '2026-11-08T01:00:00Z'::timestamptz END,
            CASE WHEN n=1 THEN 'finished' WHEN n=2 THEN 'retired' END FROM generate_series(1,3) n;
        INSERT INTO mercenary_gameplay_uses(use_id,mode,battle_id,borrower_user_id,owner_user_id,mercenary_id,auth_id,
            business_date,started_at,mercenary_json,rule_revision,reward_ordinary_coin,settled_at)
        SELECT md5('gameplay'||n)::uuid,CASE WHEN n<=4 THEN 'raid' WHEN n=5 THEN 'ruin' ELSE 'totalwar' END,
            md5('raid'||n)::uuid,1,2,1,500+n,'2026-11-08','2026-11-08T00:00:00Z','{}','fixture',100,
            '2026-11-08T00:00:00Z'::timestamptz+n*interval '1 hour' FROM generate_series(1,6) n;
        INSERT INTO player_rescue_requests(rescue_code,requester_user_id,target_event_id,target_battle_category,
            target_battle_id,target_battle_level,status,created_at,updated_at)
        SELECT 'request'||n,1,CASE WHEN n=3 THEN 18 ELSE 17 END,3,9,CASE WHEN n=4 THEN 2 ELSE 1 END,5,
            '2026-11-08T00:00:00Z'::timestamptz+n*interval '1 hour','2026-11-08T09:00:00Z' FROM generate_series(1,4) n;
        INSERT INTO player_ruin_battles(ticket_id,user_id,session_id,ruin_id,ruin_level,revision,started_at,completed_at,
            result_type,start_request,start_response,snapshot,finish_response)
        SELECT md5('ruin'||n)::uuid,1,'fixture',101,CASE n WHEN 1 THEN 3 WHEN 2 THEN 7 WHEN 3 THEN 10 ELSE 9 END,
            'fixture','2026-11-08T00:00:00Z','2026-11-08T01:00:00Z',CASE WHEN n=4 THEN 0 ELSE 1 END,
            'fixture','{}',CASE n WHEN 1 THEN '{"first_reward_levels":[1,3]}'::jsonb
                WHEN 2 THEN '{"first_reward_levels":[]}'::jsonb WHEN 3 THEN '{}'::jsonb
                ELSE '{"first_reward_levels":[2,9]}'::jsonb END,'{}' FROM generate_series(1,4) n;
        INSERT INTO player_koikoi_matches(match_id,user_id,session_id,minigame_koikoi_unit_id,difficulty,is_skip,is_first,
            deal_seed_x,deal_seed_y,deal_seed_z,deal_seed_w,ai_seed_x,ai_seed_y,ai_seed_z,ai_seed_w,started_at,completed_at,
            outcome,point_user,point_rival,granted_minigame_point,mission_yaku_ids,economy_version,point_rate,is_practice,winning_point)
        SELECT md5('koikoi'||n)::uuid,1,'fixture',101,1,false,false,1,2,3,4,1,2,3,4,
            '2026-11-08T00:00:00Z','2026-11-08T01:00:00Z',CASE WHEN n=3 THEN 'retired' ELSE 'finished' END,
            CASE n WHEN 1 THEN 20 WHEN 2 THEN 5 WHEN 3 THEN 100 ELSE 30 END,10,0,
            CASE n WHEN 1 THEN ARRAY[1,2,2] WHEN 2 THEN ARRAY[2,3] WHEN 3 THEN ARRAY[9] ELSE ARRAY[]::integer[] END,
            CASE WHEN n=4 THEN 2 ELSE 1 END,CASE WHEN n=4 THEN 1 ELSE 0 END,n=4,CASE WHEN n=4 THEN 60 END
        FROM generate_series(1,4) n;
        INSERT INTO player_koikoi_fixed_win_skip_counts(user_id,minigame_koikoi_unit_id,win_count,updated_at)
        VALUES(1,101,3,'2026-11-08T00:00:00Z');
        """;
}
