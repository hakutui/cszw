using Xunit;

namespace LostFlag.Server.Tests;

public sealed partial class PostgresPlayerStoreTests
{
    [Fact]
    public async Task LocalPostgresFreshLoginClosesOnlyItsOwnInterruptedBattlesWithoutSpendingAssets()
    {
        await using var scope = await PostgresTestScope.TryCreateAsync();
        if (scope is null) return;
        await scope.Store.InitializeAsync(CancellationToken.None);
        var userId = await CreateLoginRecoveryPlayerAsync(scope);
        var otherUserId = await CreateLoginRecoveryPlayerAsync(scope);
        await scope.ExecuteAsync(LoginRecoveryActiveFixtureSql, userId);
        await scope.ExecuteAsync(LoginRecoveryActiveFixtureSql.Replace(
            "10000000-0000-0000-0000-00000000000",
            "20000000-0000-0000-0000-00000000000"), otherUserId);

        await scope.Store.LoginAsync(userId, CancellationToken.None);

        Assert.Equal(new long[] { 1, 1, 1, 1, 90, 0, 1, 80, 6, 1, 321 },
            await scope.QueryAsync(LoginRecoverySummarySql, userId));
        Assert.Equal(new long[] { 1, 1, 1, 1, 10, 13, 1, 321 },
            await scope.QueryAsync("""
                SELECT
                    (SELECT COUNT(*) FROM battle_tickets WHERE user_id=@user_id AND state='active'),
                    (SELECT COUNT(*) FROM training_tickets WHERE user_id=@user_id AND state='active'),
                    (SELECT COUNT(*) FROM player_ruin_battles WHERE user_id=@user_id AND completed_at IS NULL),
                    (SELECT COUNT(*) FROM player_totalwar_battles WHERE user_id=@user_id AND completed_at IS NULL),
                    (SELECT status::bigint FROM player_totalwar_stages WHERE user_id=@user_id),
                    reserved_stamina::bigint,
                    (updated_at='2026-01-01 00:00:00+00'::timestamptz)::integer::bigint,
                    (SELECT amount FROM player_asset_balances
                     WHERE user_id=@user_id AND assortment_type=10000 AND asset_id=0)
                FROM player_battle_stamina WHERE user_id=@user_id;
                """, otherUserId));
    }

    [Theory]
    [InlineData(801, false, 50, 1)]
    [InlineData(801, true, 90, 0)]
    [InlineData(802, false, 90, 0)]
    [InlineData(0, false, 90, 0)]
    public async Task LocalPostgresLoginRetiresTotalwarAndRetainsDeckOnlyForSameStagePendingReward(
        int historyStageId, bool rewardCommitted, int expectedStatus, int expectedActiveDecks)
    {
        await using var scope = await PostgresTestScope.TryCreateAsync();
        if (scope is null) return;
        await scope.Store.InitializeAsync(CancellationToken.None);
        var userId = await CreateLoginRecoveryPlayerAsync(scope);
        await scope.ExecuteAsync(LoginRecoveryActiveFixtureSql, userId);
        if (historyStageId != 0)
        {
            await scope.ExecuteAsync("""
                INSERT INTO player_totalwar_battles
                    (battle_id,user_id,totalwar_id,event_phase,stage_id,boss_level,
                     started_at,updated_at,completed_at,outcome,result_json)
                VALUES ('10000000-0000-0000-0000-000000000005',@user_id,1,1,@stage,1,
                    '2026-01-01 00:00:00+00','2026-01-02 00:00:00+00',
                    '2026-01-02 00:00:00+00','finished',
                    jsonb_build_object('reward_committed',@committed,'score',17));
                """, new Dictionary<string, object>
                { ["user_id"] = userId, ["stage"] = historyStageId, ["committed"] = rewardCommitted });
        }

        await scope.Store.LoginAsync(userId, CancellationToken.None);

        Assert.Equal(new long[] { 1, expectedStatus, expectedActiveDecks, 1, historyStageId == 0 ? 0 : 1 },
            await scope.QueryAsync("""
                SELECT
                    (SELECT COUNT(*) FROM player_totalwar_battles WHERE user_id=@user_id
                     AND outcome='retired' AND completed_at>=started_at AND updated_at>=started_at),
                    status::bigint,
                    (SELECT COUNT(*) FROM player_totalwar_stage_deck_infos
                     WHERE user_id=@user_id AND deck_type=1 AND deck_json='{"marker":1}'::jsonb),
                    (SELECT COUNT(*) FROM player_totalwar_stage_deck_infos
                     WHERE user_id=@user_id AND deck_type=2 AND deck_json='{"marker":2}'::jsonb),
                    (SELECT COUNT(*) FROM player_totalwar_battles WHERE user_id=@user_id
                     AND outcome='finished' AND completed_at='2026-01-02 00:00:00+00'::timestamptz
                     AND updated_at=completed_at AND result_json->>'score'='17')
                FROM player_totalwar_stages WHERE user_id=@user_id AND stage_id=801;
                """, userId));
    }

    [Fact]
    public async Task LocalPostgresLoginPreservesCompletedHistoryRuinVictoryAndBackgroundExploration()
    {
        await using var scope = await PostgresTestScope.TryCreateAsync();
        if (scope is null) return;
        await scope.Store.InitializeAsync(CancellationToken.None);
        var userId = await CreateLoginRecoveryPlayerAsync(scope);
        await scope.ExecuteAsync(LoginRecoveryActiveFixtureSql, userId);
        await scope.ExecuteAsync("""
            UPDATE battle_tickets SET state='completed',completed_at='2026-01-02 00:00:00+00',
                completed_request_fingerprint='finish',completed_response_json='{"retained":true}'
            WHERE user_id=@user_id;
            UPDATE training_tickets SET state='completed',completed_at='2026-01-02 00:00:00+00',
                completed_operation_id='finish',completed_request_fingerprint='finish',
                completed_response_json='{"retained":true}' WHERE user_id=@user_id;
            UPDATE player_ruin_battles SET result_type=1,completed_at='2026-01-02 00:00:00+00',
                exploration_started_at='2026-01-02 00:00:00+00',finish_response='{"retained":true}'
            WHERE user_id=@user_id;
            INSERT INTO player_ruin_battles
                (ticket_id,user_id,session_id,ruin_id,ruin_level,revision,started_at,
                 completed_at,result_type,start_request,start_response,snapshot,finish_response)
            VALUES ('10000000-0000-0000-0000-000000000006',@user_id,'old',2,1,'test',
                '2026-01-01 00:00:00+00','2026-01-02 00:00:00+00',1,'{}','{}','{}','{"retained":true}');
            INSERT INTO player_ruin_explorations
                (user_id,ruin_id,run_id,source_ticket_id,ruin_level,zone_id,revision,started_at,
                 end_at,reward_at,claimed_cycles,deck_json,reward_json)
            VALUES (@user_id,1,'10000000-0000-0000-0000-000000000007',
                '10000000-0000-0000-0000-000000000003',1,1,'test',
                '2026-01-02 00:00:00+00','2027-01-02 00:00:00+00','2026-01-02 00:00:00+00',
                4,'[]','{"retained":true}');
            UPDATE player_totalwar_battles SET outcome='finished',
                completed_at='2026-01-02 00:00:00+00',updated_at='2026-01-02 00:00:00+00',
                result_json='{"reward_committed":false,"score":17}' WHERE user_id=@user_id;
            """, userId);

        await scope.Store.LoginAsync(userId, CancellationToken.None);

        Assert.Equal(new long[] { 1, 1, 2, 1, 1, 1, 10, 2, 13 },
            await scope.QueryAsync("""
                SELECT
                    (SELECT COUNT(*) FROM battle_tickets WHERE user_id=@user_id AND state='completed'
                     AND completed_response_json='{"retained":true}' AND expired_at IS NULL
                     AND completed_at='2026-01-02 00:00:00+00'::timestamptz),
                    (SELECT COUNT(*) FROM training_tickets WHERE user_id=@user_id AND state='completed'
                     AND completed_response_json='{"retained":true}' AND expired_at IS NULL
                     AND completed_at='2026-01-02 00:00:00+00'::timestamptz),
                    (SELECT COUNT(*) FROM player_ruin_battles WHERE user_id=@user_id AND result_type=1
                     AND finish_response='{"retained":true}'::jsonb
                     AND completed_at='2026-01-02 00:00:00+00'::timestamptz),
                    (SELECT COUNT(*) FROM player_ruin_battles WHERE user_id=@user_id
                     AND ruin_id=2 AND result_type=1 AND exploration_started_at IS NULL),
                    (SELECT COUNT(*) FROM player_ruin_explorations WHERE user_id=@user_id
                     AND stopped_at IS NULL AND claimed_cycles=4 AND reward_json='{"retained":true}'::jsonb
                     AND started_at='2026-01-02 00:00:00+00'::timestamptz
                     AND end_at='2027-01-02 00:00:00+00'::timestamptz),
                    (SELECT COUNT(*) FROM player_totalwar_battles WHERE user_id=@user_id AND outcome='finished'
                     AND result_json='{"reward_committed":false,"score":17}'::jsonb
                     AND completed_at='2026-01-02 00:00:00+00'::timestamptz AND updated_at=completed_at),
                    (SELECT status::bigint FROM player_totalwar_stages WHERE user_id=@user_id),
                    (SELECT COUNT(*) FROM player_totalwar_stage_deck_infos WHERE user_id=@user_id),
                    reserved_stamina::bigint FROM player_battle_stamina WHERE user_id=@user_id;
                """, userId));
    }

    [Fact]
    public async Task LocalPostgresRepeatedLoginDoesNotRewriteClosedBattleResultsOrReleaseStaminaAgain()
    {
        await using var scope = await PostgresTestScope.TryCreateAsync();
        if (scope is null) return;
        await scope.Store.InitializeAsync(CancellationToken.None);
        var userId = await CreateLoginRecoveryPlayerAsync(scope);
        await scope.ExecuteAsync(LoginRecoveryActiveFixtureSql, userId);
        var firstLogin = await scope.Store.LoginAsync(userId, CancellationToken.None);
        var summary = await scope.QueryAsync(LoginRecoverySummarySql, userId);
        var timestamps = await scope.QueryAsync(LoginRecoveryTimestampsSql, userId);

        var secondLogin = await scope.Store.LoginAsync(userId, CancellationToken.None);

        Assert.NotEqual(firstLogin.SessionId, secondLogin.SessionId);
        Assert.Equal(new long[] { 1, 1, 1, 1, 90, 0, 1, 80, 6, 1, 321 }, summary);
        Assert.Equal(summary, await scope.QueryAsync(LoginRecoverySummarySql, userId));
        Assert.Equal(timestamps, await scope.QueryAsync(LoginRecoveryTimestampsSql, userId));
    }

    [Fact]
    public async Task LocalPostgresConcurrentFreshLoginsCloseInterruptedBattlesOnce()
    {
        await using var scope = await PostgresTestScope.TryCreateAsync();
        if (scope is null) return;
        await scope.Store.InitializeAsync(CancellationToken.None);
        var userId = await CreateLoginRecoveryPlayerAsync(scope);
        await scope.ExecuteAsync(LoginRecoveryActiveFixtureSql, userId);
        var before = await scope.QueryAsync(
            "SELECT total_login_count::bigint FROM players WHERE user_id=@user_id;", userId);

        var sessions = await Task.WhenAll(Enumerable.Range(0, 4).Select(
            _ => scope.Store.LoginAsync(userId, CancellationToken.None)));

        Assert.Equal(4, sessions.Select(session => session.SessionId).Distinct().Count());
        Assert.Equal(new long[] { before[0] + 4 }, await scope.QueryAsync(
            "SELECT total_login_count::bigint FROM players WHERE user_id=@user_id;", userId));
        Assert.Equal(new long[] { 1, 1, 1, 1, 90, 0, 1, 80, 6, 1, 321 },
            await scope.QueryAsync(LoginRecoverySummarySql, userId));
    }

    [Fact]
    public async Task LocalPostgresLoginInvalidatesPendingStoryAndRetiresOnlyActiveRescue()
    {
        await using var scope = await PostgresTestScope.TryCreateAsync();
        if (scope is null) return;
        await scope.Store.InitializeAsync(CancellationToken.None);
        var userId = await CreateLoginRecoveryPlayerAsync(scope);
        await scope.ExecuteAsync("""
            INSERT INTO story_exhibition_battles
                (user_id,episode_id,exhibition_stage_id,state,session_fingerprint,deck_json,
                 start_request_fingerprint,started_at,has_victory,first_victory_at)
            VALUES (@user_id,1,1,'pending','old','[]','start','2026-01-02 00:00:00+00',
                TRUE,'2026-01-01 00:00:00+00');
            INSERT INTO story_exhibition_battles
                (user_id,episode_id,exhibition_stage_id,state,session_fingerprint,deck_json,
                 start_request_fingerprint,finish_request_fingerprint,stored_response_json,
                 started_at,finished_at,has_victory,first_victory_at)
            VALUES (@user_id,2,1,'victory','keep','[]','start','finish','{"retained":true}',
                '2026-01-01 00:00:00+00','2026-01-02 00:00:00+00',TRUE,'2026-01-02 00:00:00+00');
            INSERT INTO player_rescue_requests
                (rescue_code,requester_user_id,target_battle_category,target_battle_id,status,
                 accepted_user_id,accepted_at,created_at,updated_at,completed_at,result_json)
            SELECT 'login-recovery-'||@user_id||'-'||s,@user_id,1,1,s,@user_id,
                '2026-01-01 00:00:00+00'::timestamptz,'2026-01-01 00:00:00+00'::timestamptz,
                '2026-01-02 00:00:00+00'::timestamptz,
                CASE WHEN s=3 THEN '2026-01-02 00:00:00+00'::timestamptz END,
                '{"retained":true}'::jsonb FROM (VALUES(1),(2),(3)) AS states(s);
            """, userId);

        await scope.Store.LoginAsync(userId, CancellationToken.None);
        await scope.Store.LoginAsync(userId, CancellationToken.None);

        Assert.Equal(new long[] { 1, 1, 1, 1, 1 }, await scope.QueryAsync("""
            SELECT
                (SELECT COUNT(*) FROM story_exhibition_battles WHERE user_id=@user_id
                 AND episode_id=1 AND state='pending' AND session_fingerprint=''
                 AND has_victory AND first_victory_at='2026-01-01 00:00:00+00'::timestamptz),
                (SELECT COUNT(*) FROM story_exhibition_battles WHERE user_id=@user_id
                 AND episode_id=2 AND state='victory' AND session_fingerprint='keep'
                 AND stored_response_json='{"retained":true}' AND has_victory),
                (SELECT COUNT(*) FROM player_rescue_requests WHERE accepted_user_id=@user_id
                 AND status=5 AND completed_at IS NULL),
                (SELECT COUNT(*) FROM player_rescue_requests WHERE accepted_user_id=@user_id
                 AND status=1 AND updated_at='2026-01-02 00:00:00+00'::timestamptz),
                (SELECT COUNT(*) FROM player_rescue_requests WHERE accepted_user_id=@user_id
                 AND status=3 AND completed_at='2026-01-02 00:00:00+00'::timestamptz
                 AND result_json='{"retained":true}'::jsonb);
            """, userId));
    }

    private static async Task<long> CreateLoginRecoveryPlayerAsync(PostgresTestScope scope) =>
        (await scope.Store.GetOrCreatePendingAsync(
            $"login-recovery-{Guid.NewGuid():N}", CancellationToken.None)).UserId;

    private const string LoginRecoveryActiveFixtureSql = """
        INSERT INTO player_battle_stamina (user_id,max_stamina,current_stamina,reserved_stamina,updated_at)
        VALUES (@user_id,100,80,13,'2026-01-01 00:00:00+00')
        ON CONFLICT (user_id) DO UPDATE SET max_stamina=100,current_stamina=80,
            reserved_stamina=13,updated_at='2026-01-01 00:00:00+00';
        INSERT INTO player_asset_balances (user_id,assortment_type,asset_id,amount,updated_at)
        VALUES (@user_id,10000,0,321,'2026-01-01 00:00:00+00')
        ON CONFLICT (user_id,assortment_type,asset_id) DO UPDATE SET amount=321;
        INSERT INTO battle_tickets
            (ticket_id,user_id,session_fingerprint,stage_id,deck_json,request_fingerprint,started_at,stamina_cost,state)
        VALUES ('10000000-0000-0000-0000-000000000001',@user_id,'old',110110101,'[]','start',
            '2026-01-01 00:00:00+00',7,'active');
        INSERT INTO training_tickets
            (ticket_id,user_id,session_fingerprint,category_id,stage_id,deck_json,request_fingerprint,
             started_at,business_date,training_revision,reward_revision,reward_snapshot_json,state)
        VALUES ('10000000-0000-0000-0000-000000000002',@user_id,'old',4,401,'[]','start',
            '2026-01-01 00:00:00+00','2026-01-01','test','test','{}','active');
        INSERT INTO player_ruin_battles
            (ticket_id,user_id,session_id,ruin_id,ruin_level,revision,started_at,start_request,start_response,snapshot)
        VALUES ('10000000-0000-0000-0000-000000000003',@user_id,'old',1,1,'test',
            '2026-01-01 00:00:00+00','{}','{}','{}');
        INSERT INTO player_totalwar_stages
            (user_id,totalwar_id,event_phase,stage_id,status,created_at,updated_at)
        VALUES (@user_id,1,1,801,10,'2026-01-01 00:00:00+00','2026-01-01 00:00:00+00');
        INSERT INTO player_totalwar_battles
            (battle_id,user_id,totalwar_id,event_phase,stage_id,boss_level,started_at,updated_at)
        VALUES ('10000000-0000-0000-0000-000000000004',@user_id,1,1,801,1,
            '2026-01-01 00:00:00+00','2026-01-01 00:00:00+00');
        INSERT INTO player_totalwar_stage_deck_infos
            (user_id,totalwar_id,event_phase,stage_id,deck_type,deck_id,deck_json,cleared_at,updated_at)
        SELECT @user_id,1,1,801,deck_type,1,jsonb_build_object('marker',deck_type),
            '2026-01-01 00:00:00+00'::timestamptz,'2026-01-01 00:00:00+00'::timestamptz
        FROM (VALUES (1),(2)) AS decks(deck_type);
        """;

    private const string LoginRecoverySummarySql = """
        SELECT
            (SELECT COUNT(*) FROM battle_tickets WHERE user_id=@user_id AND state='expired' AND expired_at IS NOT NULL),
            (SELECT COUNT(*) FROM training_tickets WHERE user_id=@user_id AND state='expired' AND expired_at IS NOT NULL),
            (SELECT COUNT(*) FROM player_ruin_battles WHERE user_id=@user_id AND result_type=0 AND completed_at>=started_at
             AND finish_response='{"reward_event_point":"0","first_achieve_rewards":[],"is_first_clear":"0"}'::jsonb),
            (SELECT COUNT(*) FROM player_totalwar_battles WHERE user_id=@user_id AND outcome='retired' AND completed_at>=started_at),
            (SELECT status::bigint FROM player_totalwar_stages WHERE user_id=@user_id),
            (SELECT COUNT(*) FROM player_totalwar_stage_deck_infos WHERE user_id=@user_id AND deck_type=1),
            (SELECT COUNT(*) FROM player_totalwar_stage_deck_infos WHERE user_id=@user_id AND deck_type=2),
            current_stamina::bigint,reserved_stamina::bigint,
            (updated_at='2026-01-01 00:00:00+00'::timestamptz)::integer::bigint,
            (SELECT amount FROM player_asset_balances WHERE user_id=@user_id AND assortment_type=10000 AND asset_id=0)
        FROM player_battle_stamina WHERE user_id=@user_id;
        """;

    private const string LoginRecoveryTimestampsSql = """
        SELECT
            (SELECT (EXTRACT(EPOCH FROM expired_at)*1000000)::bigint FROM battle_tickets WHERE user_id=@user_id),
            (SELECT (EXTRACT(EPOCH FROM expired_at)*1000000)::bigint FROM training_tickets WHERE user_id=@user_id),
            (SELECT (EXTRACT(EPOCH FROM completed_at)*1000000)::bigint FROM player_ruin_battles WHERE user_id=@user_id),
            (SELECT (EXTRACT(EPOCH FROM completed_at)*1000000)::bigint FROM player_totalwar_battles WHERE user_id=@user_id),
            (SELECT (EXTRACT(EPOCH FROM updated_at)*1000000)::bigint FROM player_totalwar_stages WHERE user_id=@user_id);
        """;
}
