using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed partial class PostgresRuinRescueTests
{
    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task RuinSupportCooldownUsesRequesterAndDelayedFinishRemainsIdempotent(string prefix)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory(Enable);
        var protocol = new ProtocolTestClient(factory.CreateClient(), clientVersion: 221);
        var owner = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        var helper = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        var lender = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        var mirrors = await Seed(scope, owner);
        await scope.ExecuteAsync("INSERT INTO player_units(user_id,unit_id,unit_rank,level) VALUES(@user_id,12001,5,50);", lender.Id);
        await PostgresGameplayMercenaryTests.Save(factory.Services,lender,12001);
        await scope.ExecuteAsync($"INSERT INTO friend_relationships(low_user_id,high_user_id,is_friend,revision) VALUES({Math.Min(owner.Id,lender.Id)},{Math.Max(owner.Id,lender.Id)},TRUE,'friend-relationships-local/v1');",owner.Id);
        var flow=factory.Services.GetRequiredService<RescueFlowService>();
        var now=DateTimeOffset.UtcNow;
        Task<JsonObject> Run(SupportTestSession user,string route,JsonObject body,DateTimeOffset at) =>
            flow.ExecuteAsync(user.StoreSession,route,body,null,at,default,true);
        var posted=await Run(owner,"post_request",Post(60),now);
        var identity=new JsonObject { ["auth_id"]=posted["auth_id"]!.DeepClone() };
        await Run(helper,"accept",identity,now);
        JsonObject Choice(JsonObject entry)=>new(){["deck_id"]=1,["pos"]=6,["mercenary_id"]=entry["mercenary_id"]!.DeepClone(),["auth_id"]=entry["auth_id"]!.DeepClone()};
        var firstList=await Run(helper,"mercenary_list_for_accept",new(),now);
        var selected=firstList["mercenaries"]!.AsArray().OfType<JsonObject>().Single(x=>x["user_id"]!.ToString()==lender.Id.ToString());
        await Run(helper,"save_decks",new(){["decks"]=Deck(201,mirrors[0]),["mercenary"]=Choice(selected)},now);
        var start=new JsonObject{["stage_id"]=0,["deck_id"]=1,["prologue_unit_id"]=201};
        await Run(helper,"battle_start",start,now);
        var defeat=new JsonObject{["battle_result_type"]=2};
        var failed=await Run(helper,"battle_finish",defeat,now);
        await RestoreLegacyCursor(defeat);
        await scope.ExecuteAsync("UPDATE player_operations SET completed_at=completed_at+INTERVAL '1 second' WHERE user_id=@user_id AND route='rescue/battle_finish';",helper.Id);
        Assert.Equal("rescue_battle_unavailable",(await Assert.ThrowsAsync<ProtocolException>(()=>Run(helper,"battle_finish",defeat,now.AddSeconds(40)))).Code);
        await scope.ExecuteAsync("UPDATE player_operations SET completed_at=completed_at-INTERVAL '1 second' WHERE user_id=@user_id AND route='rescue/battle_finish';",helper.Id);
        Assert.True(JsonNode.DeepEquals(failed,await Run(helper,"battle_finish",defeat,now.AddSeconds(40))));
        Assert.Equal(1,await scope.ScalarAsync("SELECT COUNT(*) FROM player_operations WHERE user_id=@user_id AND route='rescue/battle_finish';",helper.Id));
        await Run(helper,"save_decks",new(){["decks"]=Deck(201,mirrors[0]),["mercenary"]=Choice(selected)},now.AddSeconds(41));
        await Run(helper,"battle_start",start,now.AddSeconds(42));
        var victory=new JsonObject{["battle_result_type"]=1};
        var won=await Run(helper,"battle_finish",victory,now.AddSeconds(43));
        await RestoreLegacyCursor(victory);
        Assert.True(JsonNode.DeepEquals(won,await Run(helper,"battle_finish",victory,now.AddSeconds(83))));
        Assert.Equal(2,await scope.ScalarAsync("SELECT COUNT(*) FROM player_operations WHERE user_id=@user_id AND route='rescue/battle_finish';",helper.Id));
        await Run(helper,"commit_rescue_result",identity,now.AddSeconds(84));
        Assert.Equal(100,await scope.ScalarAsync("SELECT amount FROM player_asset_balances WHERE user_id=@user_id AND assortment_type=1040 AND asset_id=0;",helper.Id));
        Assert.Equal(1,await scope.ScalarAsync("SELECT COUNT(*) FROM player_present_inbox WHERE user_id=@user_id AND source_kind='rescue_requester';",owner.Id));
        var next=Post(61);next["target_battle_id"]=108;next["target_event_id"]=0;
        var second=await Run(owner,"post_request",next,now.AddSeconds(85));
        await Run(helper,"accept",new(){["auth_id"]=second["auth_id"]!.DeepClone()},now.AddSeconds(85));
        // Identity rotation cannot erase the owner-slot cooldown. The helper's
        // own directory is irrelevant: borrowing is against the publisher.
        await scope.ExecuteAsync("UPDATE player_mercenary_supports SET auth_id=DEFAULT WHERE user_id=@user_id AND mercenary_id=1;",lender.Id);
        var blocked=await Run(helper,"mercenary_list_for_accept",new(),now.AddSeconds(86));
        Assert.DoesNotContain(blocked["mercenaries"]!.AsArray().OfType<JsonObject>(),x=>x["user_id"]!.ToString()==lender.Id.ToString());
        var lastSecond=await Run(helper,"mercenary_list_for_accept",new(),now.AddHours(2).AddSeconds(42));
        Assert.DoesNotContain(lastSecond["mercenaries"]!.AsArray().OfType<JsonObject>(),x=>x["user_id"]!.ToString()==lender.Id.ToString());
        var available=await Run(helper,"mercenary_list_for_accept",new(),now.AddHours(2).AddSeconds(43));
        var fresh=available["mercenaries"]!.AsArray().OfType<JsonObject>().Single(x=>x["user_id"]!.ToString()==lender.Id.ToString());
        await Run(helper,"save_decks",new(){["decks"]=Deck(201,mirrors[0]),["mercenary"]=Choice(fresh)},now.AddHours(2).AddSeconds(44));
        // Another commission can reserve the slot after list delivery. Keep
        // the authoritative start check and return a closable native error.
        var rejected=await protocol.PostEncryptedAsync(prefix+"/rescue/battle_start",helper.Key,start,helper.UserId,helper.Token,helper.SessionId);
        Assert.Equal("4200",rejected.Envelope["error"]!["code"]!.ToString());
        Assert.Equal("rescue_mercenary_cooldown",rejected.Envelope["error"]!["reason"]!.ToString());
        Assert.Equal("50",rejected.Envelope["error"]!["btns"]![0]!["type"]!.ToString());
        await Run(helper,"battle_start",start,now.AddHours(2).AddSeconds(45));
        var otherHelper=await MercenarySupportTestScope.LoginAsync(protocol,prefix);
        var concurrent=Post(61);concurrent["target_battle_id"]=109;concurrent["target_event_id"]=0;
        var third=await Run(owner,"post_request",concurrent,now.AddHours(2).AddSeconds(46));
        await Run(otherHelper,"accept",new(){["auth_id"]=third["auth_id"]!.DeepClone()},now.AddHours(2).AddSeconds(47));
        var activeList=await Run(otherHelper,"mercenary_list_for_accept",new(),now.AddHours(5));
        Assert.DoesNotContain(activeList["mercenaries"]!.AsArray().OfType<JsonObject>(),x=>x["user_id"]!.ToString()==lender.Id.ToString());
        await Run(helper,"battle_retire",new(),now.AddHours(2).AddSeconds(46));
        Assert.Equal(0,await scope.ScalarAsync("SELECT COUNT(*) FROM player_ruin_battles WHERE user_id=@user_id AND completed_at IS NULL;",owner.Id));
        var released=await Run(otherHelper,"mercenary_list_for_accept",new(),now.AddHours(5).AddSeconds(1));
        Assert.Contains(released["mercenaries"]!.AsArray().OfType<JsonObject>(),x=>x["user_id"]!.ToString()==lender.Id.ToString());
        async Task RestoreLegacyCursor(JsonObject body)
        {
            var fingerprint=Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(body.ToJsonString())));
            var digest=Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes("native:battle_finish:"+fingerprint)));
            await scope.ExecuteAsync("UPDATE player_operations SET request_fingerprint='"+digest+"' WHERE user_id=@user_id AND route='native-transport/rescue';",helper.Id);
        }
    }
}
