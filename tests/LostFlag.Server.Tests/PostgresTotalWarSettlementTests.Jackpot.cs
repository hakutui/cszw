using System.Text.Json.Nodes;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed partial class PostgresTotalWarSettlementTests
{
    [Fact]
    public async Task JackpotQualificationUsesSuccessfulCommitOrSkipAndIsPersonalAndReplaySafe()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        var clock = new PhaseClock(DateTimeOffset.UtcNow);
        using var fixture = new SettlementFixture(scope.ConnectionString, clock: clock, withJackpot: true);
        var player = await SeedPlayerAsync(scope, 61191);
        var other = await SeedPlayerAsync(scope, 61192);
        await FinishStageAsync(fixture.Flow, player, 42, 101, clock.Now);
        var first = await Run(fixture.Flow, player, "totalwar_commit_score", "jackpot-first", CommitBody(), clock.Now);
        Assert.Equal(1, await scope.ScalarAsync("SELECT count(*) FROM totalwar_jackpot_qualifications WHERE user_id=@user_id;", player.UserId));
        var replay = await Run(fixture.Flow, player, "totalwar_commit_score", "jackpot-first", CommitBody(), clock.Now);
        Assert.True(JsonNode.DeepEquals(first, replay));
        Assert.Equal(1, await scope.ScalarAsync("SELECT count(*) FROM totalwar_jackpot_qualifications WHERE user_id=@user_id;", player.UserId));
        var top = await fixture.Flow.ExecuteAsync(player, "totalwar_top", new JsonObject { ["totalwar_id"] = 5 }, null, clock.Now, default);
        Assert.Equal("1", top["totalwar_info"]!["jackpot_info"]!["is_applied_next_lottery"]!.ToString());
        var otherTop = await fixture.Flow.ExecuteAsync(other, "totalwar_top", new JsonObject { ["totalwar_id"] = 5 }, null, clock.Now, default);
        Assert.Equal("0", otherTop["totalwar_info"]!["jackpot_info"]!["is_applied_next_lottery"]!.ToString());
        await scope.ExecuteAsync("DELETE FROM totalwar_jackpot_qualifications WHERE user_id=@user_id;", player.UserId);
        var skip = CommitBody(); skip["skip_num"] = 1;
        await Run(fixture.Flow, player, "totalwar_commit_score_skip", "jackpot-skip", skip, clock.Now);
        Assert.Equal(1, await scope.ScalarAsync("SELECT count(*) FROM totalwar_jackpot_qualifications WHERE user_id=@user_id;", player.UserId));
        Assert.Equal(0, await scope.ScalarAsync("SELECT count(*) FROM player_totalwar_jackpots WHERE user_id=@user_id;", player.UserId));
    }
}
