using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class PostgresExpeditionRatingTests
{
    private const int Auth = 1_000_000_111;

    [Theory]
    [InlineData("/api",false,1)] [InlineData("/api0000",true,2)]
    [InlineData("/api",true,3)] [InlineData("/api0000",false,4)]
    public async Task FrozenActualPartySelectsRatingAndNativeDropsAcrossSingleAndBatch(string prefix,bool batch,int rating)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory(Enable);
        var protocol = new ProtocolTestClient(factory.CreateClient());
        var session = await MercenarySupportTestScope.LoginAsync(protocol,prefix);
        var calculator = factory.Services.GetRequiredService<NativeUnitParameterCalculator>();
        var units = factory.Services.GetRequiredService<AlphaPlayableUnitCatalog>();
        var skills = factory.Services.GetRequiredService<UnitSkillLevelUpCatalog>();
        var equipment = factory.Services.GetRequiredService<EquipmentProtocolProjection>();
        var members = FindParty(rating,units,calculator,skills,equipment);
        await scope.ExecuteAsync("DELETE FROM player_unit_skills WHERE user_id=@user_id;" +
            "DELETE FROM player_units WHERE user_id=@user_id; UPDATE players SET user_rank=100 WHERE user_id=@user_id;",session.Id);
        foreach(var member in members)
            await scope.ExecuteAsync("INSERT INTO player_units(user_id,unit_id,level,unit_rank,promotion_level) " +
                $"VALUES(@user_id,{member.UnitId},{member.Level},{member.UnitRank},{member.PromotionLevel});",session.Id);
        await scope.ExecuteAsync("INSERT INTO player_expeditions(user_id,auth_id,run_id,request_revision,status,position,event_id," +
            "request_id,deck_id,strength,order_available_at,received_at,end_at,duration_seconds,deck_json) " +
            $"VALUES(@user_id,@auth_id,'{Guid.NewGuid():D}','expedition-permanent/v1',20,2,0,20,0,0,NOW(),NOW(),NOW()+interval '3 hours',10800,'[]');",session.Id,Auth);
        var deck=ExpeditionDeckPolicyTests.Deck(1,0);
        deck["positions"]=new JsonArray(members.Select((m,i)=>new JsonObject
            { ["pos"]=i+1,["unit_id"]=m.UnitId,["equipments"]=new JsonArray() }).ToArray());
        var accepted=Ok(protocol,session,await Post(protocol,prefix,session,"expedition/accept",new()
            { ["auth_id"]=Auth,["deck_id"]=1,["decks"]=new JsonArray(deck) }));
        Assert.DoesNotContain(ExpeditionStrengthSnapshot.Field,accepted.ToJsonString());
        await using var c=new Npgsql.NpgsqlConnection(scope.ConnectionString);
        await c.OpenAsync();
        string frozen;
        await using(var q=new Npgsql.NpgsqlCommand("SELECT deck_json FROM player_expeditions WHERE user_id=@u AND auth_id=@a",c))
        {
            q.Parameters.AddWithValue("u",session.Id);q.Parameters.AddWithValue("a",Auth);
            frozen=(string)(await q.ExecuteScalarAsync())!;
        }
        var snapshot=JsonNode.Parse(frozen)![0]![ExpeditionStrengthSnapshot.Field]!.Deserialize<ExpeditionStrengthSnapshot>()!;
        Assert.Equal(rating,snapshot.SuccessType);
        Assert.Equal(members.Length,snapshot.Members.Count);
        Assert.Equal(snapshot.Strength,await scope.ScalarAsync("SELECT strength FROM player_expeditions WHERE user_id=@user_id AND auth_id=@auth_id",session.Id,Auth));
        // Change the roster before collection. The receipt must use dispatch-time state, including after process recreation.
        await scope.ExecuteAsync("UPDATE player_units SET level=1,promotion_level=0,unit_rank=1 WHERE user_id=@user_id;" +
            "UPDATE player_expeditions SET end_at=received_at WHERE user_id=@user_id AND auth_id=@auth_id",session.Id,Auth);
        using var rebuilt=scope.Factory(Enable);
        var next=new ProtocolTestClient(rebuilt.CreateClient());
        var route=batch?"expedition/finish_auto":"expedition/finish";
        JsonObject body=batch?new(){["auth_ids"]=new JsonArray(Auth)}:new(){["auth_id"]=Auth};
        var result=Ok(next,session,await Post(next,prefix,session,route,body,"rating"));
        Assert.Equal(rating.ToString(CultureInfo.InvariantCulture),batch?
            result["success_info"]![0]!["success_type"]!.ToString():result["success_type"]!.ToString());
        var dropRows=result["rewards"]!.AsArray().Where(r=>r!["reward_type"]!.ToString()=="50").ToArray();
        Assert.Equal(rating switch{1=>1,2=>2,3=>2,_=>3},dropRows.Length);
        Assert.Equal(1,await scope.ScalarAsync("SELECT COUNT(*) FROM player_expeditions WHERE user_id=@user_id AND status=60",session.Id));
        Assert.Equal(3+dropRows.Length,await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id AND source_kind='expedition'",session.Id));
        var replay=Ok(next,session,await Post(next,prefix,session,route,body,"rating"));
        Assert.True(JsonNode.DeepEquals(result,replay));
        var single=Ok(next,session,await Post(next,prefix,session,"expedition/finish",new(){["auth_id"]=Auth}));
        Assert.Equal(rating.ToString(CultureInfo.InvariantCulture),single["success_type"]!.ToString());
        Assert.Equal(3+dropRows.Length,await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id AND source_kind='expedition'",session.Id));
    }

    private static PlayerUnitRecord[] FindParty(int rating,AlphaPlayableUnitCatalog catalog,
        NativeUnitParameterCalculator calculator,UnitSkillLevelUpCatalog skills,EquipmentProtocolProjection equipment)
    {
        foreach(var level in new[]{1,20,50,100})
        foreach(var rank in new[]{1,3,5})
        foreach(var promotion in new[]{0,5,10,15})
        {
            var candidates=new[]{101,201,301,401,501}.Select(id=>new PlayerUnitRecord(id,DateTimeOffset.UnixEpoch,
                level,0,promotion,rank,0,false,0,0)).Where(u=>calculator.TryCalculate(u,out _)).ToArray();
            for(var count=1;count<=candidates.Length;count++)
            {
                var party=candidates.Take(count).ToArray();
                var calculated=party.Select((u,i)=>ExpeditionStrengthSnapshot.Calculate(i+1,u,[],[],5,calculator,skills,equipment)).ToArray();
                if(ExpeditionStrengthSnapshot.Build(20,calculated).SuccessType==rating)return party;
            }
        }
        throw new InvalidOperationException($"No native test party for local rating {rating}");
    }

    private static void Enable(IWebHostBuilder b)
    {
        b.UseSetting("Expedition:EnablePermanentBeforeExpeditionProjection","true");
        b.UseSetting("Expedition:EnablePermanentExpeditionLifecycle","true");
        b.ConfigureServices(services=>services.AddSingleton<IExpeditionStore>(provider=>
            ActivatorUtilities.CreateInstance<PostgresExpeditionStore>(provider,(Func<int,int>)(_=>0))));
    }
    private static Task<ProtocolHttpResponse> Post(ProtocolTestClient p,string prefix,SupportTestSession s,string route,JsonObject body,string? op=null)=>
        p.PostEncryptedAsync($"{prefix}/{route}",s.Key,body.DeepClone().AsObject(),s.UserId,s.Token,s.SessionId,operationId:op);
    private static JsonObject Ok(ProtocolTestClient p,SupportTestSession s,ProtocolHttpResponse r)
    { Assert.True(r.StatusCode==HttpStatusCode.OK,r.Envelope.ToJsonString());return p.DecryptResponseBody(r,s.Key); }
}
