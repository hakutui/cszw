using System.Net;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class PostgresAdditionalSkillLifecycleTests
{
    [Theory]
    [InlineData("/api")] [InlineData("/api0000")]
    public async Task MainlineStartFreezesOwnSkillAndFinishSkipReplayGrantItOnce(string prefix)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory(b => { b.UseEnvironment("GameplayDevelopment"); });
        await factory.Services.GetRequiredService<IContentReleaseStore>().PublishContentReleaseAsync(
            "skill-lifecycle", "activity-test", DateTimeOffset.UtcNow.AddMinutes(-10), default,
            mainlineRevision: MainlineReleaseCatalog.Revision, playerGrowthRevision: BattleGrowthCatalog.RevisionId);
        var p = new ProtocolTestClient(factory.CreateClient());
        var user = await MercenarySupportTestScope.LoginAsync(p,prefix);
        await scope.SeedAsync(user.Id);
        await scope.ExecuteAsync("INSERT INTO player_units(user_id,unit_id,unit_rank,skill_max_step) VALUES(@user_id,18002,5,3); INSERT INTO player_unit_skills(user_id,unit_id,learning_type,skill_slot,skill_id,skill_level) VALUES(@user_id,18002,0,2,101800201,1);",user.Id);
        var settlement = factory.Services.GetRequiredService<IBattleSettlementStore>();
        await settlement.GetStaminaAsync(user.Id,default);
        await scope.ExecuteAsync("UPDATE player_battle_stamina SET current_stamina=999 WHERE user_id=@user_id;",user.Id);
        async Task<JsonObject> Post(string route, JsonObject body, string op)
        {
            body["user_id"]=user.Id;body["uuid"]=user.Uuid;
            var response = await p.PostEncryptedAsync(prefix+"/quest/"+route,user.Key,body,user.UserId,user.Token,user.SessionId,operationId:op);
            Assert.True(response.StatusCode==HttpStatusCode.OK,response.Envelope.ToJsonString());
            return p.DecryptResponseBody(response,user.Key);
        }
        var start = new JsonObject { ["stage_id"]=110110101,["prologue_unit_id"]=18002,
            ["deck"]=new JsonArray(new JsonObject { ["pos"]=1,["unit_id"]=18002,["mercenary"]=null,
                ["equipments"]=new JsonArray(Enumerable.Range(1,4).Select(s=>(JsonNode)new JsonObject {["slot"]=s,["auth_id"]=0}).ToArray()) }) };
        await Post("battle_start",start,"skill-start");
        var ticket = (await settlement.GetTicketAsync(user.Id,user.SessionId,DateTimeOffset.UtcNow,default))!;
        Assert.Single(ticket.DropSnapshot!.Grants,x=>x.IsAdditionalSkillReward);
        await scope.ExecuteAsync("DELETE FROM player_unit_skills WHERE user_id=@user_id AND unit_id=18002;",user.Id);
        var finish = new JsonObject { ["battle_result_type"]=1,["elapsed_time"]=1,["total_bring_damage"]=1,
            ["units"]=new JsonArray(new JsonObject {["pos"]=1,["unit_id"]=18002,["hp"]=1,["life"]=0}),
            ["enemies"]=new JsonArray(ticket.CombatSnapshot!.Enemies.Select(e=>(JsonNode)new JsonObject {["pos"]=e.Position,["hp"]=0}).ToArray()),["summoned_units"]=new JsonArray() };
        var receipt = await Post("battle_finish",finish,"skill-finish");
        Assert.Single(receipt["rewards"]!.AsArray(),row=>row!["reward_type"]!.ToString()=="70");
        var ledger=await scope.ScalarAsync("SELECT count(*) FROM player_asset_ledger WHERE user_id=@user_id;",user.Id);
        Assert.True(JsonNode.DeepEquals(receipt,await Post("battle_finish",finish,"skill-finish")));
        Assert.Equal(ledger,await scope.ScalarAsync("SELECT count(*) FROM player_asset_ledger WHERE user_id=@user_id;",user.Id));
        await scope.ExecuteAsync("INSERT INTO player_unit_skills(user_id,unit_id,learning_type,skill_slot,skill_id,skill_level) VALUES(@user_id,18002,0,2,101800201,1); INSERT INTO player_asset_balances(user_id,assortment_type,asset_id,amount,updated_at) VALUES(@user_id,2201,30000006,10,NOW()); UPDATE player_stage_progress SET mission_mask=7 WHERE user_id=@user_id AND stage_id=110110101;",user.Id);
        await factory.Services.GetRequiredService<IPlayerStore>().ReplaceNormalDecksAsync(user.Id,user.Token,user.SessionId,[new PlayerDeckRecord(1,[new PlayerDeckPositionRecord(1,18002)])],default);
        var skip=new JsonObject {["stage_id"]=110110101,["skip_num"]=2,["deck_id"]=1};
        var skipped=await Post("battle_skip",skip,"skill-skip");
        Assert.Equal(2,await scope.ScalarAsync("SELECT count(*) FROM battle_tickets t CROSS JOIN LATERAL jsonb_array_elements(t.drop_snapshot_json->'grants') g WHERE user_id=@user_id AND g->>'is_additional_skill_reward'='true' AND t.ticket_id<> '"+ticket.TicketId+"';",user.Id));
        var after=await scope.ScalarAsync("SELECT count(*) FROM player_asset_ledger WHERE user_id=@user_id;",user.Id);
        Assert.True(JsonNode.DeepEquals(skipped,await Post("battle_skip",skip,"skill-skip")));
        Assert.Equal(after,await scope.ScalarAsync("SELECT count(*) FROM player_asset_ledger WHERE user_id=@user_id;",user.Id));
    }
}
