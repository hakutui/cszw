using LostFlag.Server.Application;
using LostFlag.Server.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using System.Net;
using System.Text.Json.Nodes;
using Xunit;
namespace LostFlag.Server.Tests;

public sealed class PostgresPresentboxRetentionTests
{
    [Fact]
    public async Task ConcurrentLastSlotDropsRemainDroppedAndNoticesArePrivate()
    {
        await using var scope=await MercenarySupportTestScope.CreateAsync();using var factory=scope.Factory();
        var protocol=new ProtocolTestClient(factory.CreateClient());var owner=await MercenarySupportTestScope.LoginAsync(protocol,"/api");
        var other=await MercenarySupportTestScope.LoginAsync(protocol,"/api");var now=DateTimeOffset.UtcNow;
        var store=factory.Services.GetRequiredService<IPresentboxStore>();
        await Fill(scope,owner.Id,9998);
        var commands=Enumerable.Range(0,12).Select(i=>PresentboxRetentionTests.Delivery(owner.Id,"concurrent-"+i,now)).ToArray();
        var results=await Task.WhenAll(commands.Select(x=>store.DeliverAsync(x,default)));
        Assert.Equal(1,results.Count(x=>x.Item!.LossReason is null));Assert.Equal(11,results.Count(x=>x.Item!.LossReason=="capacity"));
        Assert.Equal(9999,await store.CountPendingAsync(owner.Id,now.AddMinutes(1),default));
        var notice=Assert.Single(await store.ListLossNoticesAsync(owner.Id,now,default));Assert.Equal(11,notice.Items["1002:0"]);
        Assert.Empty(await store.ListLossNoticesAsync(other.Id,now,default));
        foreach(var prefix in new[]{"/api","/api0000"})
        {
            foreach(var route in new[]{"/user/home","/user/preload","/presentbox/get_inbox_list"})
            {
                var screen=await protocol.PostEncryptedAsync(prefix+route,owner.Key,new JsonObject { ["offset"]=0,["is_asc"]=1 },owner.UserId,owner.Token,owner.SessionId);
                Assert.Equal(HttpStatusCode.OK,screen.StatusCode);
                var ids=protocol.DecryptResponseBody(screen,owner.Key)["information_ids"]!.AsArray();
                if(prefix=="/api") Assert.Contains(ids,x=>x!.GetValue<string>()==notice.Id.ToString());
                else Assert.DoesNotContain(ids,x=>x!.GetValue<string>()==notice.Id.ToString());
            }
            var raw=await protocol.PostEncryptedAsync(prefix+"/information/details",owner.Key,new JsonObject { ["ids"]=new JsonArray(notice.Id.ToString()) },owner.UserId,owner.Token,owner.SessionId);
            Assert.Equal(HttpStatusCode.OK,raw.StatusCode);var body=protocol.DecryptResponseBody(raw,owner.Key);
            Assert.Contains("宝珠 × 11",Assert.Single(body["information_bodies"]!.AsArray())!["message"]!.GetValue<string>());
            var denied=await protocol.PostEncryptedAsync(prefix+"/information/details",other.Key,new JsonObject { ["ids"]=new JsonArray(notice.Id.ToString()) },other.UserId,other.Token,other.SessionId);
            Assert.Empty(protocol.DecryptResponseBody(denied,other.Key)["information_bodies"]!.AsArray());
        }
        var page=await store.ListAsync(owner.Id,0,true,"cap-stable",now.AddMinutes(1),default);
        await store.ReceiveAsync(new(owner.Id,page.Items.Select(x=>x.SlotId).ToArray(),now.AddMinutes(1),now.AddMinutes(1),"first-page","first-page"),default);
        var next=await store.ListAsync(owner.Id,100,true,"cap-stable",now.AddMinutes(1),default);
        Assert.Equal(100,next.Items.Count);Assert.DoesNotContain(next.Items,x=>page.Items.Any(y=>y.SlotId==x.SlotId));
        for(int i=0;i<commands.Length;i++) Assert.Equal(PresentboxDeliveryStatus.Replayed,(await store.DeliverAsync(commands[i],default)).Status);
        Assert.Equal(11,Assert.Single(await store.ListLossNoticesAsync(owner.Id,now,default)).Items["1002:0"]);
        Assert.Equal(9899,await store.CountPendingAsync(owner.Id,now.AddMinutes(1),default));
        Assert.Null((await store.DeliverAsync(PresentboxRetentionTests.Delivery(owner.Id,"fresh",now),default)).Item!.LossReason);
    }
    [Fact]
    public async Task FullBoxDiscardsMirrorAndDrawingOriginalsAndNeverRequeuesThem()
    {
        await using var scope=await MercenarySupportTestScope.CreateAsync();using var factory=scope.Factory();
        var protocol=new ProtocolTestClient(factory.CreateClient());var player=await MercenarySupportTestScope.LoginAsync(protocol,"/api");
        var now=DateTimeOffset.UtcNow;await Fill(scope,player.Id,9999);
        await using(var c=new NpgsqlConnection(scope.ConnectionString))
        {
            await c.OpenAsync();await using var t=await c.BeginTransactionAsync();
            await using var seed=new NpgsqlCommand("INSERT INTO player_equipments(user_id,equipment_id,got_at,updated_at) VALUES(@u,11001,@now,@now) RETURNING auth_id",c,t);
            seed.Parameters.AddWithValue("u",player.Id);seed.Parameters.AddWithValue("now",now);var auth=(int)(await seed.ExecuteScalarAsync())!;
            await PostgresEquipmentPresentbox.HoldAsync(c,t,player.Id,auth,11001,now,default);await t.CommitAsync();
        }
        Assert.Equal(1,await scope.ScalarAsync("SELECT COUNT(*) FROM player_equipment_presents WHERE user_id=@user_id AND discarded_at IS NOT NULL AND released_at IS NULL",player.Id));
        Assert.Equal(1,await scope.ScalarAsync("SELECT COUNT(*) FROM player_equipments WHERE user_id=@user_id AND consumed_at IS NOT NULL AND consumed_by_present_slot IS NOT NULL AND warehouse_id IS NULL",player.Id));
        await PostgresExpeditionCapacityTests.SeedFor(scope,6,player.Id,now);
        var expeditions=factory.Services.GetRequiredService<IExpeditionStore>();await expeditions.ListAsync(player.Id,now,default);
        Assert.Equal(2,await scope.ScalarAsync("SELECT COUNT(*) FROM player_expedition_presents WHERE user_id=@user_id AND discarded_at IS NOT NULL",player.Id));
        Assert.Equal(2,await scope.ScalarAsync("SELECT COUNT(*) FROM player_expeditions WHERE user_id=@user_id AND status=40 AND capacity_overflow",player.Id));
        await expeditions.ListAsync(player.Id,now,default);
        Assert.Equal(2,await scope.ScalarAsync("SELECT COUNT(*) FROM player_expedition_presents WHERE user_id=@user_id",player.Id));
        var store=factory.Services.GetRequiredService<IPresentboxStore>();var notice=Assert.Single(await store.ListLossNoticesAsync(player.Id,now,default));
        Assert.Equal(3,notice.Items.Sum(x=>x.Value));Assert.Equal(9999,await store.CountPendingAsync(player.Id,now.AddMinutes(1),default));
    }
    [Fact]
    public async Task MigrationGrantsSevenDaysGraceAndWorkerExpiresOfflineMirrors()
    {
        await using var scope=await MercenarySupportTestScope.CreateAsync(186);const long user=90001;
        await scope.ExecuteAsync("INSERT INTO players(user_id,device_uuid,alias_id,user_name,crypto_key,access_token) VALUES(@user_id,'grace','grace','grace','key','token'); INSERT INTO player_present_inbox(user_id,delivery_key,delivery_fingerprint,source_kind,source_id,assortment_type,asset_id,amount,message,posted_at,expires_at,state,created_at) VALUES(@user_id,'old',repeat('a',64),'test',1,1002,0,1,'old',NOW()-INTERVAL '60 days',NOW()+INTERVAL '30 days','pending',NOW()),(@user_id,'early',repeat('b',64),'test',2,1002,0,1,'early',NOW(),NOW()+INTERVAL '1 day','pending',NOW())",user);
        var cfg=new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?>{["ConnectionStrings:LostFlag"]=scope.ConnectionString}).Build();
        var before=DateTimeOffset.UtcNow;await PostgresTestEnvironment.MigrateAsync(cfg,default);var after=DateTimeOffset.UtcNow;
        await using(var c=new NpgsqlConnection(scope.ConnectionString))
        {
            await c.OpenAsync();await using var q=new NpgsqlCommand("SELECT expires_at FROM player_present_inbox WHERE user_id=@u ORDER BY delivery_key",c);q.Parameters.AddWithValue("u",user);
            await using var read=await q.ExecuteReaderAsync();Assert.True(await read.ReadAsync());Assert.InRange(read.GetFieldValue<DateTimeOffset>(0),before.AddHours(23),after.AddHours(25));
            Assert.True(await read.ReadAsync());Assert.InRange(read.GetFieldValue<DateTimeOffset>(0),before.AddDays(7),after.AddDays(7));
        }
        using var factory=scope.Factory();var store=factory.Services.GetRequiredService<IPresentboxStore>();
        Assert.Contains(factory.Services.GetServices<Microsoft.Extensions.Hosting.IHostedService>(),x=>x is PresentboxExpiryWorker);
        using(var worker=new PresentboxExpiryWorker(store,new FixedClock(after.AddDays(7)),Microsoft.Extensions.Logging.Abstractions.NullLogger<PresentboxExpiryWorker>.Instance))
        {
            await worker.StartAsync(default);
            try
            {
                for(var attempt=0;attempt<100;attempt++)
                {
                    if(await scope.ScalarAsync("SELECT COUNT(*) FROM player_present_inbox WHERE user_id=@user_id AND state='pending'",user)==0) break;
                    await Task.Delay(50);
                }
                Assert.Equal(0,await scope.ScalarAsync("SELECT COUNT(*) FROM player_present_inbox WHERE user_id=@user_id AND state='pending'",user));
            }
            finally { await worker.StopAsync(default); }
        }
        Assert.Equal(0,await store.CountPendingAsync(user,after.AddDays(7),default));
        Assert.Equal(2,Assert.Single(await store.ListLossNoticesAsync(user,after.AddDays(7),default)).Items["1002:0"]);
        var replay=await store.DeliverAsync(PresentboxRetentionTests.Delivery(user,"new-seven",after) with {ExpiresAtUtc=after.AddDays(30)},default);
        Assert.Equal(PresentboxPolicy.TruncateToProtocolSecond(after).AddDays(7),replay.Item!.ExpiresAtUtc);
    }
    [Fact]
    public async Task ExpiryRetiresOriginalMirrorWithoutSaleAndCannotClaimItAgain()
    {
        await using var scope=await MercenarySupportTestScope.CreateAsync();using var factory=scope.Factory();
        var protocol=new ProtocolTestClient(factory.CreateClient());var player=await MercenarySupportTestScope.LoginAsync(protocol,"/api");var now=DateTimeOffset.UtcNow;
        await using(var c=new NpgsqlConnection(scope.ConnectionString))
        {
            await c.OpenAsync();await using var t=await c.BeginTransactionAsync();
            await using var q=new NpgsqlCommand("INSERT INTO player_equipments(user_id,equipment_id,got_at,updated_at) VALUES(@u,11001,@now,@now) RETURNING auth_id",c,t);
            q.Parameters.AddWithValue("u",player.Id);q.Parameters.AddWithValue("now",now);var auth=(int)(await q.ExecuteScalarAsync())!;
            await PostgresEquipmentPresentbox.HoldAsync(c,t,player.Id,auth,11001,now,default);await t.CommitAsync();
        }
        var store=factory.Services.GetRequiredService<IPresentboxStore>();var gift=Assert.Single((await store.ListAsync(player.Id,0,false,"mirror",now.AddSeconds(1),default)).Items);
        await store.ExpireAsync(now.AddDays(7).AddSeconds(1),default);
        Assert.Equal(0,await store.CountPendingAsync(player.Id,now.AddDays(7).AddSeconds(1),default));
        Assert.Equal(1,await scope.ScalarAsync("SELECT COUNT(*) FROM player_equipments WHERE user_id=@user_id AND consumed_by_present_slot IS NOT NULL AND consumed_at IS NOT NULL AND sold_at IS NULL AND sale_id IS NULL",player.Id));
        var receipt=await store.ReceiveAsync(new(player.Id,[gift.SlotId],now.AddDays(7),now.AddDays(7).AddSeconds(1),"expired-mirror","expired-mirror"),default);
        Assert.Empty(JsonNode.Parse(receipt.ResponseJson!)!["received_slots"]!.AsArray());
        Assert.Equal(1,Assert.Single(await store.ListLossNoticesAsync(player.Id,now.AddDays(7).AddSeconds(1),default)).Items["2501:11001"]);
    }
    private static Task Fill(MercenarySupportTestScope scope,long user,int count)=>scope.ExecuteAsync($"INSERT INTO player_present_inbox(user_id,delivery_key,delivery_fingerprint,source_kind,source_id,assortment_type,asset_id,amount,message,posted_at,expires_at,state,created_at) SELECT @user_id,'seed-'||n,repeat('a',64),'test',n,1002,0,1,'seed',NOW(),NOW()+INTERVAL '7 days','pending',NOW() FROM generate_series(1,{count}) n",user);

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow()=>now;
    }

    [Fact]
    public async Task BatchKeepsLastSlotAndAuditFailureRollsBackLossAndNotification()
    {
        await using var scope=await MercenarySupportTestScope.CreateAsync();using var factory=scope.Factory();
        var protocol=new ProtocolTestClient(factory.CreateClient());var player=await MercenarySupportTestScope.LoginAsync(protocol,"/api");
        var now=PresentboxPolicy.TruncateToProtocolSecond(DateTimeOffset.UtcNow);
        var store=factory.Services.GetRequiredService<IPresentboxStore>();await Fill(scope,player.Id,9998);
        var commands=Enumerable.Range(1,3).Select(i=>PresentboxRetentionTests.Delivery(player.Id,"batch-"+i,now) with { Amount=i }).ToArray();
        var batch=await store.DeliverBatchAsync(commands,null,default);
        Assert.Null(batch[0].LossReason);Assert.All(batch.Skip(1),x=>Assert.Equal("capacity",x.LossReason));
        Assert.Equal(9999,await store.CountPendingAsync(player.Id,now.AddSeconds(1),default));
        var notice=Assert.Single(await store.ListLossNoticesAsync(player.Id,now,default));Assert.Equal(5,notice.Items["1002:0"]);
        await store.DeliverBatchAsync(commands,null,default);
        Assert.Equal(5,Assert.Single(await store.ListLossNoticesAsync(player.Id,now,default)).Items["1002:0"]);
        await store.MarkLossNoticeReadAsync(player.Id,notice.Id,notice.UpdatedAtUtc,now,default);
        await scope.ExecuteAsync("CREATE FUNCTION reject_loss_audit() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN RAISE EXCEPTION 'test audit failure'; END $$; CREATE TRIGGER reject_loss_audit BEFORE INSERT ON audit_events FOR EACH ROW EXECUTE FUNCTION reject_loss_audit()",player.Id);
        var lost=PresentboxRetentionTests.Delivery(player.Id,"audit-loss",now) with { Amount=4,AuditAction="reward.delivered",AuditRequestId="loss-audit",AuditReason="test" };
        await Assert.ThrowsAsync<PostgresException>(()=>store.DeliverAsync(lost,default));
        Assert.Equal(0,await scope.ScalarAsync("SELECT COUNT(*) FROM player_present_inbox WHERE user_id=@user_id AND delivery_key='audit-loss'",player.Id));
        var unchanged=Assert.Single(await store.ListLossNoticesAsync(player.Id,now,default));Assert.Equal(5,unchanged.Items["1002:0"]);Assert.NotNull(unchanged.ReadAtUtc);
        await scope.ExecuteAsync("DROP TRIGGER reject_loss_audit ON audit_events; DROP FUNCTION reject_loss_audit()",player.Id);
        Assert.Equal("capacity",(await store.DeliverAsync(lost,default)).Item!.LossReason);
        await store.MarkLossNoticeReadAsync(player.Id,notice.Id,notice.UpdatedAtUtc,now,default);
        var updated=Assert.Single(await store.ListLossNoticesAsync(player.Id,now,default));Assert.Equal(9,updated.Items["1002:0"]);Assert.Null(updated.ReadAtUtc);
        Assert.True(updated.UpdatedAtUtc>notice.UpdatedAtUtc);
        var screen=await protocol.PostEncryptedAsync("/api/user/home",player.Key,new JsonObject(),player.UserId,player.Token,player.SessionId);
        Assert.Contains(protocol.DecryptResponseBody(screen,player.Key)["information_ids"]!.AsArray(),x=>x!.GetValue<string>()==notice.Id.ToString());
    }

    [Fact]
    public async Task MigrationTrimsExistingOverflowKeepsOldestAndRecordsExactLoss()
    {
        await using var scope=await MercenarySupportTestScope.CreateAsync(186);const long user=90002;
        await scope.ExecuteAsync("INSERT INTO players(user_id,device_uuid,alias_id,user_name,crypto_key,access_token) VALUES(@user_id,'trim','trim','trim','key','token')",user);
        await Fill(scope,user,10002);
        var cfg=new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?>{["ConnectionStrings:LostFlag"]=scope.ConnectionString}).Build();
        await PostgresTestEnvironment.MigrateAsync(cfg,default);
        Assert.Equal(9999,await scope.ScalarAsync("SELECT COUNT(*) FROM player_present_inbox WHERE user_id=@user_id AND state='pending'",user));
        Assert.Equal(3,await scope.ScalarAsync("SELECT COUNT(*) FROM player_present_inbox WHERE user_id=@user_id AND source_id>9999 AND loss_reason='capacity' AND state='expired'",user));
        Assert.Equal(0,await scope.ScalarAsync("SELECT COUNT(*) FROM player_present_inbox WHERE user_id=@user_id AND source_id<=9999 AND state<>'pending'",user));
        using var factory=scope.Factory();var store=factory.Services.GetRequiredService<IPresentboxStore>();
        Assert.Equal(3,Assert.Single(await store.ListLossNoticesAsync(user,DateTimeOffset.UtcNow,default)).Items["1002:0"]);
    }
}
