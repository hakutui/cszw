using System.Numerics;
using System.Reflection;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using Npgsql;
using NpgsqlTypes;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed partial class PostgresTotalWarSettlementTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CommitLookupSeparatesBestScoreFromLatestGrowthAcrossPhases(bool latestIsRetained)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var fixture = new SettlementFixture(scope.ConnectionString);
        var player = await SeedPlayerAsync(scope, 61990);
        var at = DateTimeOffset.UtcNow.AddHours(-1);
        await SaveLookupBattle(scope, player.UserId, 1, "reused", LookupSnapshot(11, 900), at);
        await SaveLookupBattle(scope, player.UserId, 1, "independent", LookupSnapshot(12, 300), at.AddMinutes(1));
        await SaveLookupRetained(scope, player.UserId, 1, "retained-best", LookupSnapshot(13, 500), at.AddMinutes(2));
        // A later copy of this commit supersedes the high score even in an earlier phase.
        await SaveLookupBattle(scope, player.UserId, 2, "reused", LookupSnapshot(14, 20), at.AddMinutes(3));
        if (latestIsRetained)
            await SaveLookupRetained(scope, player.UserId, 2, "latest-growth", LookupSnapshot(99, 1, 4), at.AddMinutes(4));
        else
            await SaveLookupBattle(scope, player.UserId, 2, "latest-growth", LookupSnapshot(99, 1, 4), at.AddMinutes(4));
        await SaveLookupBattle(scope, player.UserId, 3, "future", LookupSnapshot(100, 999), at.AddMinutes(5));

        var phaseOne = await ReadLookupHistory(fixture.Flow, scope, player.UserId, 1);
        Assert.Equal(11, Assert.Single(phaseOne.Best).Deck["deck_id"]!.GetValue<int>());
        Assert.Equal(13, Assert.Single(phaseOne.Latest).Deck["deck_id"]!.GetValue<int>());
        var phaseTwo = await ReadLookupHistory(fixture.Flow, scope, player.UserId, 2);
        Assert.Equal(13, Assert.Single(phaseTwo.Best).Deck["deck_id"]!.GetValue<int>());
        Assert.Equal(new BigInteger(500), Assert.Single(phaseTwo.Best).Score);
        Assert.Equal(99, Assert.Single(phaseTwo.Latest).Deck["deck_id"]!.GetValue<int>());
        Assert.Equal(4, Assert.Single(phaseTwo.Latest).ExtraSlots);
        var phaseThree = await ReadLookupHistory(fixture.Flow, scope, player.UserId, 3);
        Assert.Equal(100, Assert.Single(phaseThree.Best).Deck["deck_id"]!.GetValue<int>());
        Assert.Equal(100, Assert.Single(phaseThree.Latest).Deck["deck_id"]!.GetValue<int>());
    }

    [Fact]
    public async Task CommitLookupKeepsNullAndEmptyCommitIdentitiesDistinctWhenDeduplicating()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var fixture = new SettlementFixture(scope.ConnectionString);
        var player = await SeedPlayerAsync(scope, 61991);
        var at = DateTimeOffset.UtcNow.AddHours(-1);
        await SaveLookupBattle(scope, player.UserId, 1, null, LookupSnapshot(11, 900), at);
        await SaveLookupBattle(scope, player.UserId, 2, "", LookupSnapshot(12, 700), at.AddMinutes(1));
        await SaveLookupBattle(scope, player.UserId, 2, null, LookupSnapshot(13, 5), at.AddMinutes(2));
        var history = await ReadLookupHistory(fixture.Flow, scope, player.UserId, 2);
        Assert.Equal(12, Assert.Single(history.Best).Deck["deck_id"]!.GetValue<int>());
        Assert.Equal(13, Assert.Single(history.Latest).Deck["deck_id"]!.GetValue<int>());
    }

    [Fact]
    public async Task CommitLookupPreservesNativeAndRetainedTieBreaksAndFullNativeScorePrecision()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var fixture = new SettlementFixture(scope.ConnectionString);
        var player = await SeedPlayerAsync(scope, 61992);
        var at = DateTimeOffset.UtcNow.AddHours(-1);
        JsonArray Score(int deck) => LookupSnapshot(deck, 999999999999, high: 999999999999, middle: 999999999999);
        await SaveLookupBattle(scope, player.UserId, 1, "b-native", Score(12), at,
            Guid.Parse("80000000-0000-0000-0000-000000000002"));
        await SaveLookupBattle(scope, player.UserId, 1, "a-native", Score(11), at,
            Guid.Parse("80000000-0000-0000-0000-000000000001"));
        await SaveLookupRetained(scope, player.UserId, 1, "z-retained", Score(14), at);
        await SaveLookupRetained(scope, player.UserId, 1, "a-retained", Score(13), at);
        var history = await ReadLookupHistory(fixture.Flow, scope, player.UserId, 1);
        Assert.Equal(11, Assert.Single(history.Best).Deck["deck_id"]!.GetValue<int>());
        Assert.Equal(BigInteger.Pow(10, 36) - 1, Assert.Single(history.Best).Score);
        Assert.Equal(14, Assert.Single(history.Latest).Deck["deck_id"]!.GetValue<int>());

        await scope.ExecuteAsync("DELETE FROM player_operations WHERE user_id=@user_id;", player.UserId);
        history = await ReadLookupHistory(fixture.Flow, scope, player.UserId, 1);
        Assert.Equal(12, Assert.Single(history.Latest).Deck["deck_id"]!.GetValue<int>());
        await SaveLookupRetained(scope, player.UserId, 1, "z-retained", Score(14), at);
        await SaveLookupRetained(scope, player.UserId, 1, "a-retained", Score(13), at);
        await scope.ExecuteAsync("DELETE FROM player_totalwar_battles WHERE user_id=@user_id;", player.UserId);
        history = await ReadLookupHistory(fixture.Flow, scope, player.UserId, 1);
        Assert.Equal(13, Assert.Single(history.Best).Deck["deck_id"]!.GetValue<int>());
        Assert.Equal(14, Assert.Single(history.Latest).Deck["deck_id"]!.GetValue<int>());
    }

    [Fact]
    public async Task CommitLookupIndexesServeTwentyThousandHistoricalSnapshotsWithoutDisablingSequentialScans()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        var player = await SeedPlayerAsync(scope, 61993);
        await using var connection = new NpgsqlConnection(scope.ConnectionString);
        await connection.OpenAsync();
        await using (var seed = new NpgsqlCommand("""
            INSERT INTO player_totalwar_battles(battle_id,user_id,totalwar_id,event_phase,stage_id,boss_level,
                started_at,updated_at,completed_at,outcome,result_json)
            SELECT md5('lookup-battle-'||g)::uuid,@user,5,1,42,1,
                NOW()-INTERVAL '1 day'+g*INTERVAL '1 second',NOW(),NOW(),'finished',
                jsonb_build_object('commit_id',g::text,'commit_snapshot',@snapshot::jsonb,
                    'stage_deck',jsonb_build_object('history',g))
            FROM generate_series(1,20000) g;
            INSERT INTO player_operations(user_id,route,operation_id,request_fingerprint,state,response_json,created_at,updated_at,completed_at)
            SELECT @user,'specialized/totalwar_retained_commit','history-'||g,'fixture','completed',
                jsonb_build_object('totalwar_id',5,'event_phase',1,'snapshot',@snapshot::jsonb)::text,
                NOW()-INTERVAL '1 day'+g*INTERVAL '1 second',NOW(),NOW()
            FROM generate_series(1,20000) g;
            ANALYZE player_totalwar_battles;
            ANALYZE player_operations;
            """, connection) { CommandTimeout = 90 })
        {
            seed.Parameters.AddWithValue("user", player.UserId);
            seed.Parameters.AddWithValue("snapshot", LookupSnapshot(1, 100).ToJsonString());
            await seed.ExecuteNonQueryAsync();
        }
        var queries = new (string Index, string Query)[]
        {
            ("totalwar_skip_best_snapshot", """
                SELECT result_json->'commit_snapshot' FROM player_totalwar_battles
                WHERE user_id=@user AND totalwar_id=5 AND event_phase=1 AND outcome='finished'
                    AND result_json ? 'commit_snapshot'
                ORDER BY totalwar_commit_snapshot_score(result_json->'commit_snapshot') DESC,
                    result_json->>'commit_id' ASC NULLS LAST,started_at DESC LIMIT 1
                """),
            ("totalwar_skip_commit_latest", """
                SELECT started_at FROM player_totalwar_battles
                WHERE user_id=@user AND totalwar_id=5 AND outcome='finished' AND result_json ? 'commit_snapshot'
                    AND COALESCE(result_json->>'commit_id','')='10000' AND event_phase<=2
                ORDER BY started_at DESC LIMIT 1
                """),
            ("totalwar_skip_last_snapshot", """
                SELECT result_json->'commit_snapshot' FROM player_totalwar_battles
                WHERE user_id=@user AND totalwar_id=5 AND event_phase=1 AND outcome='finished'
                    AND result_json ? 'commit_snapshot'
                ORDER BY completed_at DESC,started_at DESC,battle_id::text DESC LIMIT 1
                """),
            ("totalwar_retained_best_snapshot", """
                SELECT response_json::jsonb->'snapshot' FROM player_operations
                WHERE user_id=@user AND route='specialized/totalwar_retained_commit' AND state='completed'
                    AND (response_json::jsonb->>'totalwar_id')::int=5 AND (response_json::jsonb->>'event_phase')::int=1
                ORDER BY totalwar_commit_snapshot_score(response_json::jsonb->'snapshot') DESC,operation_id LIMIT 1
                """),
            ("totalwar_retained_last_snapshot", """
                SELECT response_json::jsonb->'snapshot' FROM player_operations
                WHERE user_id=@user AND route='specialized/totalwar_retained_commit' AND state='completed'
                    AND (response_json::jsonb->>'totalwar_id')::int=5 AND (response_json::jsonb->>'event_phase')::int=1
                ORDER BY completed_at DESC,created_at DESC,operation_id DESC LIMIT 1
                """),
            ("totalwar_retained_equipment_history", """
                SELECT battle_id FROM player_totalwar_battles
                WHERE user_id=@user AND totalwar_id=5 AND event_phase<=2
                    AND outcome='finished' AND completed_at IS NOT NULL
                    AND md5(COALESCE(result_json->'stage_deck',result_json->'ranking_deck')::text)=md5('{"history":10000}'::jsonb::text)
                    AND COALESCE(result_json->'stage_deck',result_json->'ranking_deck')='{"history":10000}'::jsonb
                """)
        };
        foreach (var (index, query) in queries)
        {
            await using var explain = new NpgsqlCommand("EXPLAIN (ANALYZE,FORMAT JSON) " + query, connection) { CommandTimeout = 30 };
            explain.Parameters.AddWithValue("user", player.UserId);
            var plan = (string)(await explain.ExecuteScalarAsync())!;
            Assert.Contains(index, plan);
            Assert.DoesNotContain("Seq Scan", plan);
            Assert.Equal(1, JsonNode.Parse(plan)![0]!["Plan"]!["Actual Rows"]!.GetValue<int>());
        }
    }

    private static JsonArray LookupSnapshot(int deck, long low, int slots = 0, long high = 0, long middle = 0)
    {
        var formation = StartBody(42, 101)["deck"]!.DeepClone().AsObject();
        formation["deck_id"] = deck;
        return new JsonArray(new JsonObject
        {
            ["battle_id"] = Guid.NewGuid().ToString(), ["stage_id"] = 42, ["boss_level"] = 1,
            ["deck"] = formation, ["boost_drop_box_num"] = 0, ["extended_equipment_slots"] = slots,
            ["score"] = new JsonObject { ["chunk_36_25"] = high.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["chunk_24_13"] = middle.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["chunk_12_1"] = low.ToString(System.Globalization.CultureInfo.InvariantCulture) }
        });
    }

    private static async Task SaveLookupBattle(MercenarySupportTestScope scope, long user, int phase,
        string? commit, JsonArray snapshot, DateTimeOffset at, Guid? battle = null)
    {
        var result = new JsonObject { ["commit_snapshot"] = snapshot };
        if (commit is not null) result["commit_id"] = commit;
        await using var connection = new NpgsqlConnection(scope.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("""
            INSERT INTO player_totalwar_battles(battle_id,user_id,totalwar_id,event_phase,stage_id,boss_level,
                started_at,updated_at,completed_at,outcome,result_json)
            VALUES(@battle,@user,5,@phase,42,1,@at,@completed,@completed,'finished',@result);
            """, connection);
        command.Parameters.AddWithValue("battle", battle ?? Guid.NewGuid());
        command.Parameters.AddWithValue("user", user); command.Parameters.AddWithValue("phase", phase);
        command.Parameters.AddWithValue("at", at); command.Parameters.AddWithValue("completed", at.AddSeconds(1));
        command.Parameters.AddWithValue("result", NpgsqlDbType.Jsonb, result.ToJsonString());
        await command.ExecuteNonQueryAsync();
    }

    private static async Task SaveLookupRetained(MercenarySupportTestScope scope, long user, int phase,
        string operation, JsonArray snapshot, DateTimeOffset at)
    {
        var receipt = new JsonObject { ["totalwar_id"] = 5, ["event_phase"] = phase, ["snapshot"] = snapshot };
        await using var connection = new NpgsqlConnection(scope.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("""
            INSERT INTO player_operations(user_id,route,operation_id,request_fingerprint,state,response_json,created_at,updated_at,completed_at)
            VALUES(@user,'specialized/totalwar_retained_commit',@operation,'fixture','completed',@response,@at,@completed,@completed);
            """, connection);
        command.Parameters.AddWithValue("user", user); command.Parameters.AddWithValue("operation", operation);
        command.Parameters.AddWithValue("response", receipt.ToJsonString()); command.Parameters.AddWithValue("at", at);
        command.Parameters.AddWithValue("completed", at.AddSeconds(1));
        await command.ExecuteNonQueryAsync();
    }

    // Exercise the production queries directly: publication windows and settlement writes
    // would otherwise obscure historical selection and cross-phase tie behavior.
    private static async Task<(List<(Guid Id, int Stage, int Level, JsonObject Deck, BigInteger Score, int BonusDrops, int ExtraSlots)> Best,
        List<(int Stage, JsonObject Deck, int ExtraSlots)> Latest)> ReadLookupHistory(
        SpecializedGameplayFlowService flow, MercenarySupportTestScope scope, long user, int phase)
    {
        await using var connection = new NpgsqlConnection(scope.ConnectionString);
        await connection.OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        object[] args = [connection, transaction, user, 5, phase, CancellationToken.None];
        var bestMethod = typeof(SpecializedGameplayFlowService).GetMethod("ReadBestTotalWarCommitAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var lastMethod = typeof(SpecializedGameplayFlowService).GetMethod("ReadLastTotalWarGrowthDecksAsync", BindingFlags.Static | BindingFlags.NonPublic)!;
        var best = await (Task<List<(Guid, int, int, JsonObject, BigInteger, int, int)>>)bestMethod.Invoke(flow, args)!;
        var latest = await (Task<List<(int, JsonObject, int)>>)lastMethod.Invoke(null, args)!;
        return (best, latest);
    }
}
