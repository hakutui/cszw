using System.Text.Json.Nodes;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed partial class PostgresRuinExplorationTests
{
    [Theory]
    [InlineData("/api")] [InlineData("/api0000")]
    public async Task AdditionalSkillIsFrozenAtVictoryAndExplorationReplayNeverGrantsTwice(string prefix)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        var clock = new Clock();
        using var factory = scope.Factory(clock.Configure);
        var p = new ProtocolTestClient(factory.CreateClient());
        var user = await MercenarySupportTestScope.LoginAsync(p,prefix);
        await scope.SeedAsync(user.Id);
        await scope.ExecuteAsync("INSERT INTO player_units(user_id,unit_id,unit_rank,skill_max_step) VALUES(@user_id,18002,5,3); INSERT INTO player_unit_skills(user_id,unit_id,learning_type,skill_slot,skill_id,skill_level) VALUES(@user_id,18002,0,2,101800201,1);",user.Id);
        var body = new JsonObject {["ruin_id"]=1,["ruin_level"]=1,["prologue_unit_id"]=18002,["deck"]=new JsonArray(Position(1,18002,0))};
        Ok(p,user,await Post(p,prefix,user,"battle_start",body,"skill-start"));
        var frozen=await SnapshotAsync(scope,user.Id);
        Assert.True(frozen["additional_reward_slot"]!.GetValue<bool>());
        Assert.Equal(1,frozen["definition"]!["SkillPickCount"]!.GetValue<int>());
        await scope.ExecuteAsync("DELETE FROM player_unit_skills WHERE user_id=@user_id AND unit_id=18002;",user.Id);
        Ok(p,user,await Post(p,prefix,user,"battle_finish",new JsonObject {["battle_result_type"]=1},"skill-win"));
        Ok(p,user,await Post(p,prefix,user,"exploration_start",new JsonObject {["is_update"]=false},"skill-explore"));
        var exploration=await ExplorationSnapshotAsync(scope,user.Id);
        Assert.Contains("SkillPickCount",exploration.ToJsonString());
        clock.Now=clock.Now.AddHours(12);
        var claim=Ok(p,user,await Post(p,prefix,user,"exploration_get_reward",new JsonObject(),"skill-claim"));
        var ledger=await scope.ScalarAsync("SELECT count(*) FROM player_asset_ledger WHERE user_id=@user_id;",user.Id);
        Assert.True(JsonNode.DeepEquals(claim,Ok(p,user,await Post(p,prefix,user,"exploration_get_reward",new JsonObject(),"skill-claim"))));
        Assert.Equal(ledger,await scope.ScalarAsync("SELECT count(*) FROM player_asset_ledger WHERE user_id=@user_id;",user.Id));
    }
}
