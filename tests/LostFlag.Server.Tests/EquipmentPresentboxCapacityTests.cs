using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Configuration;
using LostFlag.Server.Storage;
using Xunit;
using Microsoft.Extensions.Configuration;
using LostFlag.Server.Resources;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;

namespace LostFlag.Server.Tests;

public sealed class EquipmentPresentboxCapacityTests
{
    [Fact]
    public void BackpackSettingIs3000AndPendingOriginalDoesNotAppearInBackpackProjection()
    {
        Assert.Equal(3000,NativeHoldingCapGameSettingsProjectionPolicy.MaxNumEquipment);
        var record=new PlayerEquipmentRecord(5,31006,1,17,321,4,DateTimeOffset.UtcNow);
        var projection=PlayerEquipmentProtocolProjection.Build(new[]{record,record with {AuthId=6,WarehouseId=1}});
        Assert.Equal("5",Assert.Single(projection)!["auth_id"]!.GetValue<string>());
        Assert.Equal("2",projection[0]!["status"]!.GetValue<string>());
    }

    [Fact]
    public void PendingOriginalIsIdentifiedBySourceNotAnEquipmentWhitelist()
    {
        var now=DateTimeOffset.UtcNow;
        var item=new PresentboxItem(1,2,"equipment-overflow:3","equipment_overflow",3,2501,31006,1,
            "retained",now,DateTimeOffset.MaxValue,null);
        Assert.True(PostgresEquipmentPresentbox.IsInstancePresent(item));
        Assert.False(PostgresEquipmentPresentbox.IsInstancePresent(item with { SourceKind="login_bonus" }));
    }
}

public sealed class PostgresEquipmentPresentboxCapacityTests
{
    [Fact]
    public async Task ExistingAndNewOverflowKeepInstancesAndConcurrentGrantsStayAt3000()
    {
        await using var scope=await Scope.CreateAsync();
        await scope.Exec("""
            INSERT INTO player_equipments(user_id,equipment_id,status,level,exp,extended_count,got_at,updated_at)
            SELECT 700000991,31006,0,1,0,0,'2026-01-01Z'::timestamptz,'2026-01-01Z'::timestamptz
            FROM generate_series(1,3002);
            """);
        await using (var c=await scope.Open()) await PostgresEquipmentPresentbox.PreserveExistingOverflowAsync(c,default);
        Assert.Equal(3000,await scope.Number("SELECT COUNT(*) FROM player_equipments WHERE warehouse_id IS NULL"));
        Assert.Equal(2,await scope.Number("SELECT COUNT(*) FROM player_equipment_presents WHERE released_at IS NULL"));
        await scope.Exec("""
            UPDATE player_equipments SET status=1,level=17,exp=321,extended_count=4
            WHERE auth_id=(SELECT MAX(equipment_auth_id) FROM player_equipment_presents);
            """);
        var grants=await Task.WhenAll(Enumerable.Range(0,4).Select(async _=>
        {
            await using var c=await scope.Open();await using var t=await c.BeginTransactionAsync();
            var item=await PostgresPlayerEquipmentStore.InsertAsync(c,t,700000991,31006,scope.Now,default);
            await t.CommitAsync();return item;
        }));
        Assert.All(grants,item=>Assert.Equal(1,item.WarehouseId));
        Assert.Equal(3000,await scope.Number("SELECT COUNT(*) FROM player_equipments WHERE warehouse_id IS NULL"));
        Assert.Equal(6,await scope.Number("SELECT COUNT(*) FROM player_equipment_presents WHERE released_at IS NULL"));
        await using(var c=await scope.Open()) await PostgresEquipmentPresentbox.PreserveExistingOverflowAsync(c,default);
        Assert.Equal(6,await scope.Number("SELECT COUNT(*) FROM player_equipment_presents"));
        var inbox=scope.Inbox();var page=await inbox.ListAsync(700000991,0,false,"capacity-list",scope.Now,default);
        Assert.Equal(6,page.TotalCount);
        var chosenAuth=await scope.Number("SELECT equipment_auth_id FROM player_equipment_presents JOIN player_equipments ON auth_id=equipment_auth_id WHERE level=17");
        var chosen=page.Items.Single(x=>x.SourceId==chosenAuth);
        var request=scope.Claim(new[]{chosen.SlotId},"release");
        var full=await inbox.ReceiveAsync(request,default);
        var fullBody=JsonNode.Parse(full.ResponseJson!)!;
        Assert.Empty(fullBody["received_slots"]!.AsArray());
        Assert.Equal(chosen.SlotId.ToString(),Assert.Single(fullBody["ignored_slots"]!.AsArray())!.GetValue<string>());
        Assert.Equal(0,await scope.Number("SELECT COUNT(*) FROM player_operations WHERE route='presentbox/receive'"));
        Assert.Equal(6,await scope.Number("SELECT COUNT(*) FROM player_equipment_presents WHERE released_at IS NULL"));
        await scope.FreeSlotAsync();
        var received=await inbox.ReceiveAsync(request,default);
        var result=JsonNode.Parse(received.ResponseJson!)!;
        var mirror=Assert.Single(result["user_equipments"]!.AsArray())!;
        Assert.Equal(chosen.SourceId.ToString(),mirror["auth_id"]!.GetValue<string>());
        Assert.Equal("17",mirror["level"]!.GetValue<string>());
        Assert.Equal("321",mirror["exp"]!.GetValue<string>());
        Assert.Equal("4",mirror["extended_count"]!.GetValue<string>());
        Assert.Equal("2",mirror["status"]!.GetValue<string>());
        var replay=await inbox.ReceiveAsync(request,default);
        Assert.Equal(PresentboxReceiveStatus.Replayed,replay.Status);
        Assert.Equal(received.ResponseJson,replay.ResponseJson);
        Assert.Equal(3000,await scope.Number("SELECT COUNT(*) FROM player_equipments WHERE warehouse_id IS NULL AND sold_at IS NULL"));
        Assert.Equal(3006,await scope.Number("SELECT COUNT(*) FROM player_equipments"));
        Assert.Equal(5,await scope.Number("SELECT COUNT(*) FROM player_equipment_presents WHERE released_at IS NULL"));
        Assert.Equal(1,await scope.Number("SELECT COUNT(*) FROM player_asset_ledger"));
        Assert.Equal(6,await scope.Number("SELECT COUNT(*) FROM player_present_inbox WHERE expires_at=posted_at+INTERVAL '7 days'"));
    }

    [Fact]
    public async Task LastSlotConcurrentGrantsAndRollbackPreserveEveryCommittedInstance()
    {
        await using var scope=await Scope.CreateAsync();
        await scope.SeedAsync(2999);
        var grants=await Task.WhenAll(Enumerable.Range(0,4).Select(async _=>
        {
            await using var c=await scope.Open();await using var t=await c.BeginTransactionAsync();
            var item=await PostgresPlayerEquipmentStore.InsertAsync(c,t,700000991,31006,scope.Now,default);
            await t.CommitAsync();return item;
        }));
        Assert.Single(grants,x=>x.WarehouseId is null);
        Assert.Equal(3,grants.Count(x=>x.WarehouseId==1));
        await using(var c=await scope.Open())
        await using(var t=await c.BeginTransactionAsync())
        {
            await PostgresPlayerEquipmentStore.InsertAsync(c,t,700000991,31006,scope.Now,default);
            await t.RollbackAsync();
        }
        Assert.Equal(3003,await scope.Number("SELECT COUNT(*) FROM player_equipments"));
        Assert.Equal(3,await scope.Number("SELECT COUNT(*) FROM player_equipment_presents"));
        Assert.Equal(3000,(await scope.Equipment().GetEquipmentsAsync(700000991,default)).Count);
    }

    [Fact]
    public async Task MixedClaimLeavesMirrorsPendingAndConcurrentRetryReleasesOnlyOneOriginal()
    {
        await using var scope=await Scope.CreateAsync();
        await scope.SeedAsync(3000);
        await using(var c=await scope.Open())
        await using(var t=await c.BeginTransactionAsync())
        {
            await PostgresPlayerEquipmentStore.InsertAsync(c,t,700000991,31006,scope.Now,default);
            await t.CommitAsync();
        }
        var inbox=scope.Inbox();
        var mirror=(await inbox.ListAsync(700000991,0,false,"mixed",scope.Now,default)).Items.Single();
        var coin=await inbox.DeliverAsync(new(700000991,"mixed-coin","test",1,1002,0,50,"test",scope.Now,null,null),default);
        var received=await inbox.ReceiveAsync(scope.Claim(new[]{mirror.SlotId,coin.Item!.SlotId},"mixed"),default);
        var body=JsonNode.Parse(received.ResponseJson!)!;
        Assert.Equal(mirror.SlotId.ToString(),Assert.Single(body["ignored_slots"]!.AsArray())!.GetValue<string>());
        Assert.Equal(coin.Item.SlotId.ToString(),Assert.Single(body["received_slots"]!.AsArray())!.GetValue<string>());
        await scope.Exec("INSERT INTO players(user_id,device_uuid,alias_id,user_name,crypto_key,access_token) VALUES(700000992,'other','L700000992','other','key','token')");
        await inbox.ReceiveAsync(scope.Claim(new[]{mirror.SlotId},"other") with {UserId=700000992},default);
        Assert.Equal(1,await scope.Number("SELECT COUNT(*) FROM player_equipment_presents WHERE released_at IS NULL"));
        await scope.FreeSlotAsync();
        var request=scope.Claim(new[]{mirror.SlotId},"concurrent-release");
        var results=await Task.WhenAll(inbox.ReceiveAsync(request,default),scope.Inbox().ReceiveAsync(request,default));
        Assert.Single(results,x=>x.Status==PresentboxReceiveStatus.Completed);
        Assert.Single(results,x=>x.Status==PresentboxReceiveStatus.Replayed);
        Assert.Equal(results[0].ResponseJson,results[1].ResponseJson);
        Assert.Equal(0,await scope.Number("SELECT COUNT(*) FROM player_equipment_presents WHERE released_at IS NULL"));
        Assert.Equal(3000,(await scope.Equipment().GetEquipmentsAsync(700000991,default)).Count);
        Assert.Equal(50,await scope.Number("SELECT amount FROM player_asset_balances WHERE user_id=700000991 AND assortment_type=1002 AND asset_id=0"));
    }

    [Fact]
    public async Task HistoricalTrimKeepsInUseLockedAndProgressedMirrorsAndRetainsOriginalTimes()
    {
        await using var scope=await Scope.CreateAsync();
        await scope.SeedAsync(3004);
        await scope.Exec("""
            UPDATE player_equipments SET status=1 WHERE auth_id=(SELECT MAX(auth_id) FROM player_equipments);
            UPDATE player_equipments SET level=17,exp=321,extended_count=4 WHERE auth_id=(SELECT MAX(auth_id)-1 FROM player_equipments);
            INSERT INTO player_specialized_decks(user_id,mode,deck_group_id,deck_id,deck_json,revision)
            VALUES(700000991,3,1,1,'{"DeckId":1}','specialized-decks-local/v1');
            INSERT INTO player_specialized_deck_equipments(user_id,mode,deck_group_id,deck_id,equipment_auth_id)
            SELECT 700000991,3,1,1,MAX(auth_id)-2 FROM player_equipments;
            """);
        await scope.Equipment().InitializeAsync(default);
        Assert.Equal(3000,(await scope.Equipment().GetEquipmentsAsync(700000991,default)).Count);
        Assert.Equal(3,await scope.Number("SELECT COUNT(*) FROM player_equipments WHERE warehouse_id IS NULL AND auth_id>=(SELECT MAX(auth_id)-2 FROM player_equipments)"));
        Assert.Equal(4,await scope.Number("SELECT COUNT(*) FROM player_equipment_presents"));
        Assert.Equal(3004,await scope.Number("SELECT COUNT(*) FROM player_equipments WHERE got_at='2026-01-01Z'::timestamptz AND updated_at='2026-01-01Z'::timestamptz"));
        var page=await scope.Inbox().ListAsync(700000991,0,false,"within-seven-days",scope.Now,default);
        Assert.Equal(4,page.TotalCount);
        Assert.Equal(4,PresentboxProtocolProjection.BuildList(page,scope.Now,scope.Now)["user_presents"]!.AsArray().Count);
        var held=checked((int)page.Items[0].SourceId);
        var sale=new PlayerEquipmentSaleCommand(700000991,"token","session","mirror-cap-device",new[]{held},
            PlayerEquipmentSalePolicy.BuildRequestFingerprint(new[]{held}),scope.Now,
            id=>new PlayerEquipmentSalePrice(id,PlayerEquipmentSalePolicy.OrdinaryEquipmentType,1000),_=>"{}","held-sale");
        Assert.Equal(PlayerEquipmentSaleStatus.InWarehouse,(await scope.Equipment().SellAsync(sale,default)).Status);
    }

    private static EquipmentProtocolProjection BuildProjection()
    {
        var env=new CatalogEnvironment();
        var resources=new ResourceCatalog(env,Options.Create(new ResourceCatalogOptions()),NullLogger<ResourceCatalog>.Instance);
        return new(new EquipmentCatalogService(env,resources),EquipmentProgressionCatalog.LoadFromContentRoot(env.ContentRootPath));
    }
    private sealed class CatalogEnvironment:IHostEnvironment
    {
        public string EnvironmentName {get;set;}="Testing";
        public string ApplicationName {get;set;}="LostFlag.Server";
        public string ContentRootPath {get;set;}=Path.Combine(Environment.GetEnvironmentVariable("LOSTFLAG_TEST_REPOSITORY_PATH")!,"src","LostFlag.Server");
        public IFileProvider ContentRootFileProvider {get;set;}=new NullFileProvider();
    }

    private sealed class Scope(string setupDb,string cs,string schema):IAsyncDisposable
    {
        public DateTimeOffset Now {get;}=DateTimeOffset.UtcNow.AddMinutes(1);
        public static async Task<Scope> CreateAsync()
        {
            var setupDb=PostgresTestEnvironment.RequireConnectionString();var schema="mirror_cap_"+Guid.NewGuid().ToString("N");
            await using(var c=new Npgsql.NpgsqlConnection(setupDb))
            {await c.OpenAsync();await using var q=new Npgsql.NpgsqlCommand($"CREATE SCHEMA \"{schema}\"",c);await q.ExecuteNonQueryAsync();}
            var cs=new Npgsql.NpgsqlConnectionStringBuilder(setupDb){SearchPath=schema}.ConnectionString;
            var s=new Scope(setupDb,cs,schema);
            await PostgresTestEnvironment.MigrateAsync(s.Config(),default);
            await s.Exec("INSERT INTO players(user_id,device_uuid,alias_id,user_name,crypto_key,access_token,session_id,is_created) VALUES(700000991,'mirror-cap-device','L700000991','Mirror Cap','key','token','session',true)");
            return s;
        }
        private Microsoft.Extensions.Configuration.IConfiguration Config()=>new Microsoft.Extensions.Configuration.ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string,string?>{{"ConnectionStrings:LostFlag",cs}}).Build();
        public PostgresPlayerEquipmentStore Equipment()=>new(Config(),new PostgresPlayerAssetStore(Config()));
        public async Task FreeSlotAsync()
        {
            var auth=checked((int)await Number("SELECT MIN(auth_id) FROM player_equipments WHERE warehouse_id IS NULL AND sold_at IS NULL AND status=0"));
            var command=new PlayerEquipmentSaleCommand(700000991,"token","session","mirror-cap-device",new[]{auth},
                PlayerEquipmentSalePolicy.BuildRequestFingerprint(new[]{auth}),Now.AddSeconds(1),
                id=>new PlayerEquipmentSalePrice(id,PlayerEquipmentSalePolicy.OrdinaryEquipmentType,1000),
                _=>"{}","free-slot-"+Guid.NewGuid().ToString("N"));
            Assert.Equal(PlayerEquipmentSaleStatus.Completed,(await Equipment().SellAsync(command,default)).Status);
        }
        public Task SeedAsync(int amount)=>Exec($"INSERT INTO player_equipments(user_id,equipment_id,status,level,exp,extended_count,got_at,updated_at) SELECT 700000991,31006,0,1,0,0,'2026-01-01Z'::timestamptz,'2026-01-01Z'::timestamptz FROM generate_series(1,{amount})");
        public PostgresPresentboxStore Inbox()=>new(Config(),new PostgresPlayerAssetStore(Config()),
            BuildProjection());
        public PresentboxReceiveCommand Claim(int[] slots,string id)=>new(700000991,slots,Now,Now,id,id);
        public async Task<Npgsql.NpgsqlConnection> Open(){var c=new Npgsql.NpgsqlConnection(cs);await c.OpenAsync();return c;}
        public async Task Exec(string sql){await using var c=await Open();await using var q=new Npgsql.NpgsqlCommand(sql,c);await q.ExecuteNonQueryAsync();}
        public async Task<long> Number(string sql){await using var c=await Open();await using var q=new Npgsql.NpgsqlCommand(sql,c);return Convert.ToInt64(await q.ExecuteScalarAsync());}
        public async ValueTask DisposeAsync(){Npgsql.NpgsqlConnection.ClearAllPools();await using var c=new Npgsql.NpgsqlConnection(setupDb);await c.OpenAsync();await using var q=new Npgsql.NpgsqlCommand($"DROP SCHEMA \"{schema}\" CASCADE",c);await q.ExecuteNonQueryAsync();}
    }
}
