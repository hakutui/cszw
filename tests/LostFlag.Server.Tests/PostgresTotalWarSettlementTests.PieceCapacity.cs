using System.Text.Json.Nodes;
using LostFlag.Server.Protocol;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed partial class PostgresTotalWarSettlementTests
{
    [Fact]
    public async Task PieceCapTotalWarFullRejectsNewStageAndSweepWithoutSpending()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var fixture = new SettlementFixture(scope.ConnectionString);
        var player = await SeedPlayerAsync(scope, 62970);
        await scope.ExecuteAsync("""
            INSERT INTO player_totalwar_pieces(user_id,totalwar_id,totalwar_piece_element_id,rarity,cost,
                totalwar_piece_effect_id,effect_size,effect_value,got_at,updated_at)
            SELECT @user_id,5,101,1,1,1,1,1,NOW(),NOW() FROM generate_series(1,3000);
            """, player.UserId);
        var now = DateTimeOffset.UtcNow;
        var start = await Assert.ThrowsAsync<ProtocolException>(() =>
            Run(fixture.Flow, player, "totalwar_battle_start", "cap-start", StartBody(42, 101), now));
        Assert.Equal("specialized_piece_capacity_reached", start.Code);
        var body = CommitBody(); body["skip_num"] = 1;
        var skip = await Assert.ThrowsAsync<ProtocolException>(() =>
            Run(fixture.Flow, player, "totalwar_commit_score_skip", "cap-skip", body, now));
        Assert.Equal("specialized_piece_capacity_reached", skip.Code);
        Assert.Equal(3000, await scope.ScalarAsync("SELECT COUNT(*) FROM player_totalwar_pieces WHERE user_id=@user_id;", player.UserId));
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_totalwar_battles WHERE user_id=@user_id;", player.UserId));
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_operations WHERE user_id=@user_id;", player.UserId));
        Assert.Equal(100, await scope.ScalarAsync("SELECT current_stamina FROM player_battle_stamina WHERE user_id=@user_id;", player.UserId));
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id;", player.UserId));
    }
    [Fact]
    public async Task PieceCapOtherPeriodOverCapacityDoesNotBlockCurrentStage()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var fixture = new SettlementFixture(scope.ConnectionString);
        var player = await SeedPlayerAsync(scope, 62971);
        await scope.ExecuteAsync("""
            INSERT INTO player_totalwar_pieces(user_id,totalwar_id,totalwar_piece_element_id,rarity,cost,
                totalwar_piece_effect_id,effect_size,effect_value,got_at,updated_at)
            SELECT @user_id,2,101,1,1,1,1,1,NOW(),NOW() FROM generate_series(1,6756);
            """, player.UserId);
        await Run(fixture.Flow, player, "totalwar_battle_start", "period-start", StartBody(42, 101), DateTimeOffset.UtcNow);
        Assert.Equal(6756, await scope.ScalarAsync("SELECT COUNT(*) FROM player_totalwar_pieces WHERE user_id=@user_id AND totalwar_id=2 AND disposed_at IS NULL;", player.UserId));
        Assert.Equal(1, await scope.ScalarAsync("SELECT COUNT(*) FROM player_totalwar_battles WHERE user_id=@user_id AND totalwar_id=5;", player.UserId));
    }

}
