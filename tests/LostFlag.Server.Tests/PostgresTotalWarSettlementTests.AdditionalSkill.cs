using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed partial class PostgresTotalWarSettlementTests
{
    [Fact]
    public async Task AdditionalSkillSurvivesFinishCommitSkipAndReplayWithOneExtraOrdinaryDrop()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var fixture = new SettlementFixture(scope.ConnectionString);
        var player = await SeedPlayerAsync(scope,61091);
        await scope.ExecuteAsync("INSERT INTO player_units(user_id,unit_id,unit_rank,skill_max_step) VALUES(@user_id,18002,5,3); INSERT INTO player_unit_skills(user_id,unit_id,learning_type,skill_slot,skill_id,skill_level) VALUES(@user_id,18002,0,2,101800201,1); UPDATE player_battle_stamina SET current_stamina=999 WHERE user_id=@user_id;",player.UserId);
        var now = DateTimeOffset.UtcNow;
        var start = await Run(fixture.Flow,player,"totalwar_battle_start","skill-start",StartBody(42,18002),now);
        Assert.DoesNotContain(BattleMechanismSnapshot.Field,start.ToJsonString());
        await scope.ExecuteAsync("DELETE FROM player_unit_skills WHERE user_id=@user_id AND unit_id=18002;",player.UserId);
        await Run(fixture.Flow,player,"totalwar_battle_finish","skill-finish",FinishBody(42,18002),now);
        var first = await Run(fixture.Flow,player,"totalwar_commit_score","skill-commit",CommitBody(),now);
        Assert.DoesNotContain(BattleMechanismSnapshot.Field,first.ToJsonString());
        Assert.NotEmpty(first["rewards"]!.AsArray());
        var ledger = await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id;",player.UserId);
        using var rebuilt = new SettlementFixture(scope.ConnectionString);
        Assert.True(JsonNode.DeepEquals(first,await Run(rebuilt.Flow,player,"totalwar_commit_score","skill-commit",CommitBody(),now)));
        Assert.Equal(ledger,await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id;",player.UserId));
        var body = CommitBody();body["skip_num"]=1;
        var skipped = await Run(rebuilt.Flow,player,"totalwar_commit_score_skip","skill-skip",body,now);
        Assert.NotEmpty(skipped["rewards"]!.AsArray());
        var after = await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id;",player.UserId);
        Assert.True(JsonNode.DeepEquals(skipped,await Run(rebuilt.Flow,player,"totalwar_commit_score_skip","skill-skip",body,now)));
        Assert.Equal(after,await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id;",player.UserId));
    }
}
