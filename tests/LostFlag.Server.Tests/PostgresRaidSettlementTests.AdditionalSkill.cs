using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed partial class PostgresRaidSettlementTests
{
    [Fact]
    public async Task AdditionalSkillRaidSkipAddsOnePerPhasePerRunAndReplaysOnce()
    {
        await using var scope=await MercenarySupportTestScope.CreateAsync();
        using var fixture=new RaidFixture(scope.ConnectionString);
        var player=await SeedAsync(scope,62892);
        await FullClearAsync(fixture.Flow,player);
        await scope.ExecuteAsync("INSERT INTO player_units(user_id,unit_id,unit_rank,skill_max_step) VALUES(@user_id,18002,5,3); INSERT INTO player_unit_skills(user_id,unit_id,learning_type,skill_slot,skill_id,skill_level) VALUES(@user_id,18002,0,2,101800201,1); INSERT INTO player_specialized_decks(user_id,mode,deck_group_id,deck_id,deck_json,revision) VALUES(@user_id,1,1,1,'{\"DeckId\":1,\"Positions\":[{\"Pos\":1,\"UnitId\":18002,\"Equipments\":[]}]}'::jsonb,'specialized-decks-local/v1');",player.UserId);
        var result=await Run(fixture.Flow,player,"raid_battle_skip","skill-raid-skip",SkipBody(1,2));
        Assert.Equal(6,await scope.ScalarAsync("SELECT count(*) FROM player_raid_boss_battles b CROSS JOIN LATERAL jsonb_array_elements(b.result_json->'phases') p WHERE user_id=@user_id AND p->>'skill_reward_applied'='true' AND jsonb_array_length(p->'assets')+jsonb_array_length(p->'generators')=1;",player.UserId));
        var ledger=await scope.ScalarAsync("SELECT count(*) FROM player_asset_ledger WHERE user_id=@user_id;",player.UserId);
        using var rebuilt=new RaidFixture(scope.ConnectionString);
        Assert.True(JsonNode.DeepEquals(result,await Run(rebuilt.Flow,player,"raid_battle_skip","skill-raid-skip",SkipBody(1,2))));
        Assert.Equal(ledger,await scope.ScalarAsync("SELECT count(*) FROM player_asset_ledger WHERE user_id=@user_id;",player.UserId));
    }
    [Fact]
    public async Task AdditionalSkillUsesWinningFrozenDeckAndReplayCannotAddAnotherDrop()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var fixture = new RaidFixture(scope.ConnectionString);
        var player = await SeedAsync(scope, 62891);
        await scope.ExecuteAsync("INSERT INTO player_units(user_id,unit_id,unit_rank,skill_max_step) VALUES(@user_id,18002,5,3); INSERT INTO player_unit_skills(user_id,unit_id,learning_type,skill_slot,skill_id,skill_level) VALUES(@user_id,18002,0,2,101800201,1);", player.UserId);
        var start = StartBody(1);
        start["decks"]![0]!["positions"]![0]!["unit_id"] = "18002";
        var response = await Run(fixture.Flow,player,"raid_battle_start","skill-start",start);
        Assert.DoesNotContain(BattleMechanismSnapshot.Field,response.ToJsonString());
        await scope.ExecuteAsync("DELETE FROM player_unit_skills WHERE user_id=@user_id AND unit_id=18002;",player.UserId);
        var won = await Run(fixture.Flow,player,"raid_battle_finish","skill-win",FinishBody(1));
        var json = await ReadSkillSnapshot(scope,player.UserId);
        var phase = JsonNode.Parse(json)!["phases"]![0]!;
        Assert.True(phase["skill_reward_applied"]!.GetValue<bool>());
        Assert.Equal(1,phase["assets"]!.AsArray().Count+phase["generators"]!.AsArray().Count);
        using var rebuilt = new RaidFixture(scope.ConnectionString);
        Assert.True(JsonNode.DeepEquals(won,await Run(rebuilt.Flow,player,"raid_battle_finish","skill-win",FinishBody(1))));
        Assert.Equal(json,await ReadSkillSnapshot(scope,player.UserId));
    }
    private static async Task<string> ReadSkillSnapshot(MercenarySupportTestScope scope,long user)
    {
        await using var c = new Npgsql.NpgsqlConnection(scope.ConnectionString);
        await c.OpenAsync();
        await using var q = new Npgsql.NpgsqlCommand("SELECT result_json::text FROM player_raid_boss_battles WHERE user_id=@user",c);
        q.Parameters.AddWithValue("user",user);
        return (string)(await q.ExecuteScalarAsync())!;
    }
}
