using System.Text.Json.Nodes;
using LostFlag.Server.Protocol;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed partial class PostgresTotalWarSettlementTests
{
    [Fact]
    public async Task ScorePhaseFutureTargetsDriveNativeProgressAndAtomicSettlementWithoutDateGate()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        var clock = new PhaseClock(DateTimeOffset.UtcNow);
        using var fixture = new SettlementFixture(scope.ConnectionString, clock: clock, scorePhases: true, raisedFutureTargets: true);
        var player = await SeedPlayerAsync(scope, 61605);
        await FinishStageAsync(fixture.Flow, player, 42, 101, clock.Now);
        await scope.ExecuteAsync("UPDATE specialized_totalwar_global_status SET alliance_score=158 WHERE totalwar_id=5;", player.UserId);
        await Run(fixture.Flow, player, "totalwar_commit_score", "future-below", CommitBody(), clock.Now);
        Assert.Equal(1, await scope.ScalarAsync("SELECT event_phase FROM specialized_totalwar_global_status WHERE totalwar_id=5;", player.UserId));
        var top = await Run(fixture.Flow, player, "totalwar_top", "", new JsonObject { ["totalwar_id"] = 5 }, clock.Now);
        Assert.Equal("1", top["totalwar_info"]!["event_phase"]!.ToString());
        Assert.Equal("250", top["totalwar_info"]!["next_event_phase_condition"]!["condition_value"]!["chunk_12_1"]!.ToString());
        await scope.ExecuteAsync("UPDATE specialized_totalwar_global_status SET alliance_score=208 WHERE totalwar_id=5;", player.UserId);
        var skip = CommitBody(); skip["skip_num"] = 1;
        await Run(fixture.Flow, player, "totalwar_commit_score_skip", "future-cross", skip, clock.Now);
        Assert.Equal(2, await scope.ScalarAsync("SELECT event_phase FROM specialized_totalwar_global_status WHERE totalwar_id=5;", player.UserId));
        top = await Run(fixture.Flow, player, "totalwar_top", "", new JsonObject { ["totalwar_id"] = 5 }, clock.Now);
        Assert.Equal("2", top["totalwar_info"]!["event_phase"]!.ToString());
        Assert.Equal("500", top["totalwar_info"]!["next_event_phase_condition"]!["condition_value"]!["chunk_12_1"]!.ToString());
        clock.Now = clock.Now.AddDays(15);
        Assert.Equal("2", (await Run(fixture.Flow, player, "totalwar_top", "", new JsonObject { ["totalwar_id"] = 5 }, clock.Now))["totalwar_info"]!["event_phase"]!.ToString());
        await scope.ExecuteAsync("UPDATE specialized_totalwar_global_status SET alliance_score=500 WHERE totalwar_id=5;", player.UserId);
        Assert.Equal("3", (await Run(fixture.Flow, player, "totalwar_top", "", new JsonObject { ["totalwar_id"] = 5 }, clock.Now))["totalwar_info"]!["event_phase"]!.ToString());
    }

    [Fact]
    public async Task ScorePhaseCommitCrossesExactThresholdAndRetainsUnpaidOldBattle()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        var clock = new PhaseClock(DateTimeOffset.UtcNow);
        using var fixture = new SettlementFixture(scope.ConnectionString, clock: clock, scorePhases: true);
        var a = await SeedPlayerAsync(scope, 61601);
        var b = await SeedPlayerAsync(scope, 61602);
        await Run(fixture.Flow, b, "totalwar_battle_start", "b-start", StartBody(42, 101), clock.Now);
        await FinishStageAsync(fixture.Flow, a, 42, 101, clock.Now);
        // First stage's native score is 42; seed the actual whole-period score
        // just below the threshold so this real settlement crosses it exactly.
        await scope.ExecuteAsync("UPDATE specialized_totalwar_global_status SET alliance_score=58 WHERE totalwar_id=5;", a.UserId);
        await Run(fixture.Flow, a, "totalwar_commit_score", "a-cross", CommitBody(), clock.Now);
        Assert.Equal(2, await scope.ScalarAsync("SELECT event_phase FROM specialized_totalwar_global_status WHERE totalwar_id=5;", a.UserId));
        var top = await Run(fixture.Flow, b, "totalwar_top", "", new JsonObject { ["totalwar_id"] = 5 }, clock.Now);
        Assert.Equal("2", top["totalwar_info"]!["event_phase"]!.ToString());
        Assert.Equal("100", top["totalwar_info"]!["current_event_phase_condition"]!["condition_value"]!["chunk_12_1"]!.ToString());
        Assert.Equal("200", top["totalwar_info"]!["next_event_phase_condition"]!["condition_value"]!["chunk_12_1"]!.ToString());
        Assert.DoesNotContain(top["user_totalwar_stages"]!.AsArray(), x => x!["event_phase"]!.ToString() == "2");
        await Run(fixture.Flow, b, "totalwar_battle_finish", "b-finish", FinishBody(42, 101), clock.Now);
        top = await Run(fixture.Flow, b, "totalwar_top", "", new JsonObject { ["totalwar_id"] = 5 }, clock.Now);
        Assert.DoesNotContain(top["user_totalwar_stages"]!.AsArray(), x => x!["event_phase"]!.ToString() == "2");
        var invalid = CommitBody(); invalid["event_phase"] = 2;
        Assert.Equal("totalwar_stages_incomplete", (await Assert.ThrowsAsync<ProtocolException>(() =>
            Run(fixture.Flow, b, "totalwar_commit_score", "b-early-inherit", invalid, clock.Now))).Code);
        var receipt = await Run(fixture.Flow, b, "totalwar_commit_score", "b-old-confirm", CommitBody(), clock.Now);
        var ledger = await scope.ScalarAsync("SELECT count(*) FROM player_asset_ledger WHERE user_id=@user_id;", b.UserId);
        Assert.True(JsonNode.DeepEquals(receipt, await Run(fixture.Flow, b, "totalwar_commit_score", "b-old-confirm", CommitBody(), clock.Now)));
        Assert.Equal(ledger, await scope.ScalarAsync("SELECT count(*) FROM player_asset_ledger WHERE user_id=@user_id;", b.UserId));
        Assert.Equal(142, await scope.ScalarAsync("SELECT alliance_score FROM specialized_totalwar_global_status WHERE totalwar_id=5;", b.UserId));
        var skip = CommitBody(); skip["skip_num"] = 1;
        Assert.Equal("totalwar_phase_not_open", (await Assert.ThrowsAsync<ProtocolException>(() =>
            Run(fixture.Flow, b, "totalwar_commit_score_skip", "b-old-skip", skip, clock.Now))).Code);
        Assert.Equal("totalwar_phase_not_open", (await Assert.ThrowsAsync<ProtocolException>(() =>
            Run(fixture.Flow, b, "totalwar_battle_start", "b-old-start", StartBody(42, 101), clock.Now))).Code);
        top = await Run(fixture.Flow, b, "totalwar_top", "", new JsonObject { ["totalwar_id"] = 5 }, clock.Now);
        Assert.Contains(top["user_totalwar_stages"]!.AsArray(), x => x!["event_phase"]!.ToString() == "2" && x["stage_id"]!.ToString() == "44");
        clock.Now = clock.Now.AddDays(15);
        top = await Run(fixture.Flow, b, "totalwar_top", "", new JsonObject { ["totalwar_id"] = 5 }, clock.Now);
        Assert.Equal("2", top["totalwar_info"]!["event_phase"]!.ToString());
        await scope.ExecuteAsync("UPDATE specialized_totalwar_global_status SET alliance_score=200 WHERE totalwar_id=5;", b.UserId);
        top = await Run(fixture.Flow, b, "totalwar_top", "", new JsonObject { ["totalwar_id"] = 5 }, clock.Now);
        Assert.Equal("3", top["totalwar_info"]!["event_phase"]!.ToString());
    }

    [Theory]
    [InlineData(42, 142, 2)]
    [InlineData(142, 342, 3)]
    public async Task ScorePhaseConcurrentOldConfirmationsAddExactlyOnce(int score, int expectedTotal, int expectedPhase)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        var clock = new PhaseClock(DateTimeOffset.UtcNow);
        using var fixture = new SettlementFixture(scope.ConnectionString, clock: clock, scorePhases: true);
        var a = await SeedPlayerAsync(scope, 61603); var b = await SeedPlayerAsync(scope, 61604);
        foreach (var player in new[] { a, b })
        {
            await Run(fixture.Flow, player, "totalwar_battle_start", "jump-start", StartBody(42, 101), clock.Now);
            var finish = FinishBody(42, 101); finish["score"]!["chunk_12_1"] = score;
            await Run(fixture.Flow, player, "totalwar_battle_finish", "jump-finish", finish, clock.Now);
        }
        await scope.ExecuteAsync("UPDATE specialized_totalwar_global_status SET alliance_score=58 WHERE totalwar_id=5;", a.UserId);
        var receipts = await Task.WhenAll(
            Run(fixture.Flow, a, "totalwar_commit_score", "parallel-a", CommitBody(), clock.Now),
            Run(fixture.Flow, b, "totalwar_commit_score", "parallel-b", CommitBody(), clock.Now));
        Assert.Equal(expectedTotal, await scope.ScalarAsync("SELECT alliance_score FROM specialized_totalwar_global_status WHERE totalwar_id=5;", a.UserId));
        Assert.Equal(expectedPhase, await scope.ScalarAsync("SELECT event_phase FROM specialized_totalwar_global_status WHERE totalwar_id=5;", a.UserId));
        Assert.Equal(2, await scope.ScalarAsync("SELECT count(*) FROM player_totalwar_battles WHERE totalwar_id=5 AND (result_json->>'reward_committed')::boolean;", a.UserId));
        Assert.True(JsonNode.DeepEquals(receipts[0], await Run(fixture.Flow, a, "totalwar_commit_score", "parallel-a", CommitBody(), clock.Now)));
        Assert.Equal(expectedTotal, await scope.ScalarAsync("SELECT alliance_score FROM specialized_totalwar_global_status WHERE totalwar_id=5;", a.UserId));
    }
}
