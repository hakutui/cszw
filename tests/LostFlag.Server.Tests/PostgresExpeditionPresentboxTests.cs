using System.Net;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Configuration;
using Npgsql;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class PostgresExpeditionPresentboxTests
{
    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task PlayerSelectsExactGiftAfterFreeingSlotAndReplayCannotDuplicateOrHideIt(string prefix)
    {
        await using var scope=await MercenarySupportTestScope.CreateAsync();
        using var factory=scope.Factory();var protocol=new ProtocolTestClient(factory.CreateClient());
        var session=await MercenarySupportTestScope.LoginAsync(protocol,prefix);
        var now=DateTimeOffset.UtcNow;
        await PostgresExpeditionCapacityTests.SeedFor(scope,12,session.Id,now);
        var store=factory.Services.GetRequiredService<IExpeditionStore>();
        Assert.Equal(4,(await store.ListAsync(session.Id,now,default)).Count);
        var inbox=factory.Services.GetRequiredService<IPresentboxStore>();
        var page=await inbox.ListAsync(session.Id,0,false,"select-drawing",now,default);
        Assert.Equal(8,page.TotalCount);
        Assert.All(page.Items,x=>{Assert.Equal(2202,x.AssortmentType);Assert.Equal(1,x.Amount);});
        var chosen=page.Items.Single(x=>x.SourceId==1100000011);
        var original=await Original(scope,session.Id,chosen.SourceId);
        await using(var c=new NpgsqlConnection(scope.ConnectionString))
        {
            await c.OpenAsync();
            await using var q=new NpgsqlCommand("SELECT order_available_at FROM player_expeditions WHERE user_id=@u AND auth_id=@a",c);
            q.Parameters.AddWithValue("u",session.Id);q.Parameters.AddWithValue("a",chosen.SourceId);
            Assert.Equal((DateTime)(await q.ExecuteScalarAsync())!,chosen.ExpiresAtUtc.UtcDateTime);
        }
        var slots=new JsonObject { ["slots"]=new JsonArray(chosen.SlotId),
            ["posted_time_latest"]=PresentboxPolicy.FormatProtocolTime(now)};
        async Task<JsonObject> Receive()
        {
            var raw=await protocol.PostEncryptedAsync(prefix+"/presentbox/receive",session.Key,slots,
                session.UserId,session.Token,session.SessionId);
            Assert.True(raw.StatusCode==HttpStatusCode.OK,raw.Envelope.ToJsonString());
            return protocol.DecryptResponseBody(raw,session.Key);
        }
        var blocked=await Receive();Assert.Empty(blocked["received_slots"]!.AsArray());
        Assert.Equal(chosen.SlotId.ToString(),Assert.Single(blocked["ignored_slots"]!.AsArray())!.GetValue<string>());
        await store.DiscardAsync(new(session.Id,1100000001,false,now,"free-selected",_=>"{}"),default);
        Assert.DoesNotContain(await store.ListAsync(session.Id,now,default),x=>x.AuthId==chosen.SourceId);
        var received=await Receive();
        Assert.Equal(chosen.SlotId.ToString(),Assert.Single(received["received_slots"]!.AsArray())!.GetValue<string>());
        Assert.Null(received["__refresh_expedition_requests"]);
        var projected=received["user_expedition_requests"]!.AsArray();
        Assert.Equal(5,projected.Count);
        Assert.Single(projected,x=>x!["auth_id"]!.GetValue<string>()==chosen.SourceId.ToString());
        Assert.Equal(original,await Original(scope,session.Id,chosen.SourceId));
        var replay=await Receive();Assert.Equal(received["received_slots"]!.ToJsonString(),replay["received_slots"]!.ToJsonString());
        Assert.Equal(1,await scope.ScalarAsync("SELECT COUNT(*) FROM player_expedition_presents WHERE user_id=@user_id AND released_at IS NOT NULL",session.Id));
        Assert.Equal(12,await scope.ScalarAsync("SELECT COUNT(*) FROM player_expeditions WHERE user_id=@user_id",session.Id));
        Assert.Equal(0,await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id AND assortment_type=2202",session.Id));
        Assert.Equal(7,(await inbox.ListAsync(session.Id,0,false,"after-select",now,default)).TotalCount);
    }

    [Fact]
    public async Task ConcurrentSelectionsShareLastSlotAndKeepOtherGiftPending()
    {
        await using var scope=await MercenarySupportTestScope.CreateAsync();
        using var factory=scope.Factory();var protocol=new ProtocolTestClient(factory.CreateClient());
        var session=await MercenarySupportTestScope.LoginAsync(protocol,"/api");var now=DateTimeOffset.UtcNow;
        await PostgresExpeditionCapacityTests.SeedFor(scope,6,session.Id,now);
        var inbox=factory.Services.GetRequiredService<IPresentboxStore>();
        var page=await inbox.ListAsync(session.Id,0,false,"concurrent",now,default);
        Assert.Equal(2,page.TotalCount);
        await factory.Services.GetRequiredService<IExpeditionStore>().DiscardAsync(
            new(session.Id,1100000001,false,now,"one-space",_=>"{}"),default);
        var results=await Task.WhenAll(page.Items.Select(x=>inbox.ReceiveAsync(
            new(session.Id,[x.SlotId],now,now,"choose-"+x.SlotId,"choose-"+x.SlotId),default)));
        Assert.Equal(1,results.Sum(x=>JsonNode.Parse(x.ResponseJson!)!["received_slots"]!.AsArray().Count));
        Assert.Equal(4,await scope.ScalarAsync("SELECT COUNT(*) FROM player_expeditions WHERE user_id=@user_id AND status IN(20,30,50) AND NOT capacity_overflow",session.Id));
        Assert.Equal(1,(await inbox.ListAsync(session.Id,0,false,"remaining",now,default)).TotalCount);
    }

    [Fact]
    public async Task MigrationKeepsExactOriginalsRunningTripsAndExpiredGiftsNeverReturn()
    {
        await using var scope=await MercenarySupportTestScope.CreateAsync(185);
        // PostgreSQL stores microseconds; use an exact protocol second at the expiry boundary.
        const long user=63902;var now=PresentboxPolicy.TruncateToProtocolSecond(DateTimeOffset.UtcNow);
        await scope.ExecuteAsync("INSERT INTO players(user_id,device_uuid,alias_id,user_name,crypto_key,access_token) VALUES(@user_id,'migration-gift','migration-gift','gift','key','token')",user);
        await PostgresExpeditionCapacityTests.SeedFor(scope,3100,user,now);
        await scope.ExecuteAsync("UPDATE player_expeditions SET status=30,deck_id=1,accept_fingerprint='running' WHERE user_id=@user_id AND auth_id=1100003100",user);
        var before=await Original(scope,user);
        var cfg=new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?> { ["ConnectionStrings:LostFlag"]=scope.ConnectionString }).Build();
        await PostgresTestEnvironment.MigrateAsync(cfg,default);
        Assert.Equal(before,await Original(scope,user));
        Assert.Equal(3096,await scope.ScalarAsync("SELECT COUNT(*) FROM player_expedition_presents WHERE user_id=@user_id",user));
        Assert.Equal(0,await scope.ScalarAsync("SELECT COUNT(*) FROM player_expeditions WHERE user_id=@user_id AND status=30 AND capacity_overflow",user));
        var store=new PostgresExpeditionStore(cfg);
        Assert.Equal(4,(await store.ListAsync(user,now,default)).Count);
        await store.ListAsync(user,now.AddDays(1),default);
        Assert.Equal(3096,await scope.ScalarAsync("SELECT COUNT(*) FROM player_present_inbox WHERE user_id=@user_id AND state='expired'",user));
        Assert.Equal(3,await scope.ScalarAsync("SELECT COUNT(*) FROM player_expeditions WHERE user_id=@user_id AND is_expired AND status=40",user));
        Assert.Equal(3100,await scope.ScalarAsync("SELECT COUNT(*) FROM player_expeditions WHERE user_id=@user_id",user));
    }

    private static async Task<string> Original(MercenarySupportTestScope scope,long user,long auth=0)
    {
        await using var c=new NpgsqlConnection(scope.ConnectionString);await c.OpenAsync();
        await using var q=new NpgsqlCommand("SELECT jsonb_agg(to_jsonb(e)-'capacity_overflow'-'position' ORDER BY auth_id)::text FROM player_expeditions e WHERE user_id=@u AND (@a=0 OR auth_id=@a)",c);
        q.Parameters.AddWithValue("u",user);q.Parameters.AddWithValue("a",auth);return (string)(await q.ExecuteScalarAsync())!;
    }
}
