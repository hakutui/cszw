using System.Net;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;
using static LostFlag.Server.Tests.PostgresNormalShopEndpointIntegrationTests;

namespace LostFlag.Server.Tests;

public sealed partial class LaunchStoryEndpointTests
{
    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task PostgresMainlineAndCharacterRewardsRefreshBalanceOnceAndRejectLockedStories(string prefix)
    {
        await using var scope = await PostgresNormalShopEndpointScope.CreateAsync();
        using var app = CreateApp(scope);
        using var client = app.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);
        var user = long.Parse(session.UserId);
        var assets = app.Services.GetRequiredService<IPlayerAssetReader>();
        var initial = (await assets.GetAssetsAsync(user, CancellationToken.None)).FreeCoin;
        var locked = await Post(protocol, session, prefix, "/story/episode_finish", new() { ["episode_id"] = 10010001 });
        Assert.Equal("story_episode_locked", locked.Envelope["error"]!["code"]!.ToString());
        Assert.Equal(initial, (await assets.GetAssetsAsync(user, CancellationToken.None)).FreeCoin);
        await app.Services.GetRequiredService<IPlayerStore>().AdvanceIntroductionCheckpointAsync(user, session.AccessToken, 20, CancellationToken.None);
        long awarded = 0;
        foreach (var (episode, amount) in new[] { (10010001,50), (20080101,200), (20080100,0) })
        {
            var response = await Post(protocol, session, prefix, "/story/episode_finish", new() { ["episode_id"] = episode });
            Assert.True(response.StatusCode == HttpStatusCode.OK, response.Envelope.ToJsonString());
            var body = protocol.DecryptResponseBody(response, session.CryptoKey);
            Assert.Equal(amount == 0 ? 0 : 1, body["rewards"]!.AsArray().Count);
            awarded += amount;
            Assert.Equal(initial + awarded, (await assets.GetAssetsAsync(user, CancellationToken.None)).FreeCoin);
            if (amount > 0) Assert.Equal((initial + awarded).ToString(), body["user_deposit_amount"]!["free_coin"]!.ToString());
            var replay = await Post(protocol, session, prefix, "/story/episode_finish", new() { ["episode_id"] = episode });
            Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
            Assert.All(protocol.DecryptResponseBody(replay, session.CryptoKey)["rewards"]!.AsArray(), r => Assert.Equal("1", r!["is_skipped"]!.ToString()));
        }
        using var rebuilt = CreateApp(scope);
        using var rebuiltClient = rebuilt.CreateClient();
        var resumed = new ProtocolTestClient(rebuiltClient);
        session = await ReauthenticateAsync(resumed, prefix, session.DeviceUuid);
        await HomeEpisodes(resumed, session, prefix);
        Assert.Equal(initial + 250, (await rebuilt.Services.GetRequiredService<IPlayerAssetReader>().GetAssetsAsync(user, CancellationToken.None)).FreeCoin);
    }

    [Theory]
    [InlineData("/api", "/user/preload")]
    [InlineData("/api0000", "/user/home")]
    public async Task PostgresHistoricalStoryRewardsBackfillOnlyCompletedPublishedAndUnpaidEpisodes(string prefix, string route)
    {
        await using var scope = await PostgresNormalShopEndpointScope.CreateAsync();
        using var app = CreateApp(scope, koikoi:true).WithWebHostBuilder(b => b.UseSetting("Story:EnableKoikoiStoryViewing", "false"));
        using var client = app.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);
        var user = long.Parse(session.UserId);
        var stories = app.Services.GetRequiredService<IStoryStore>();
        foreach (var id in new[] {10010001,20080101,20080100,40010003,10020051,10030019})
            await stories.SaveProgressAsync(user,id,1,true,CancellationToken.None);
        await stories.SaveProgressAsync(user,20080102,1,false,CancellationToken.None);
        var assets = app.Services.GetRequiredService<IPlayerAssetReader>();
        var initial = (await assets.GetAssetsAsync(user,CancellationToken.None)).FreeCoin;
        for (var attempt=0; attempt<2; attempt++)
        {
            var response = await Post(protocol,session,prefix,route,new());
            Assert.Equal(HttpStatusCode.OK,response.StatusCode);
            var body = protocol.DecryptResponseBody(response,session.CryptoKey);
            Assert.Equal((initial+350).ToString(),body["user_deposit_amount"]!["free_coin"]!.ToString());
            Assert.Contains(body["user_units"]!.AsArray(),u=>u!["unit_id"]!.ToString()=="301");
            Assert.Single(body["user_equipments"]!.AsArray(),e=>e!["equipment_id"]!.ToString()=="31021");
        }
        // A previously paid Koi-Koi reward has the deployed ledger identity but no
        // new operation receipt. Reconciliation must adopt it without paying twice.
        var paid = KoikoiStoryRewardPolicy.Create(user,40010003,DateTimeOffset.UtcNow)!;
        Assert.Equal(PlayerAssetTransactionStatus.Completed,(await app.Services.GetRequiredService<IPlayerAssetTransactionStore>().TransactAsync(paid,CancellationToken.None)).Status);
        using var enabled = CreateApp(scope,koikoi:true);
        var store = enabled.Services.GetRequiredService<PostgresLaunchEventStoryRewardStore>();
        Assert.Equal(1,await store.ReconcileCompletedAsync(user,CancellationToken.None));
        Assert.Equal(0,await store.ReconcileCompletedAsync(user,CancellationToken.None));
        Assert.Equal(initial+400,(await assets.GetAssetsAsync(user,CancellationToken.None)).FreeCoin);
        var replay = await store.TryCompleteAsync(user,40010003,true,CancellationToken.None);
        Assert.Equal("1",Assert.Single(replay!)!["is_skipped"]!.ToString());
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task PostgresMainlineMirrorRewardReturnsRealInventoryIdImmediatelyAndAfterRebuild(string prefix)
    {
        await using var scope = await PostgresNormalShopEndpointScope.CreateAsync();
        using var app = CreateApp(scope);
        using var client = app.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol,prefix);
        var user = long.Parse(session.UserId);
        await app.Services.GetRequiredService<IPlayerStore>().AdvanceIntroductionCheckpointAsync(user,session.AccessToken,20,CancellationToken.None);
        await app.Services.GetRequiredService<IStoryStore>().SaveProgressAsync(user,10030018,1,true,CancellationToken.None);
        await using var c = new NpgsqlConnection(scope.ConnectionString);
        await c.OpenAsync();
        await using var command = new NpgsqlCommand("INSERT INTO player_stage_progress(user_id,stage_id,clear_count,is_cleared,first_cleared_at) VALUES(@user,110111010,1,TRUE,NOW());",c);
        command.Parameters.AddWithValue("user",user);
        await command.ExecuteNonQueryAsync();
        var response = await Post(protocol,session,prefix,"/story/episode_finish",new() { ["episode_id"]=10030019 });
        Assert.True(response.StatusCode==HttpStatusCode.OK,response.Envelope.ToJsonString());
        var body = protocol.DecryptResponseBody(response,session.CryptoKey);
        var reward = Assert.Single(body["rewards"]!.AsArray(),r=>r!["any_type"]!.ToString()=="2501")!;
        var mirror = Assert.Single(body["user_equipments"]!.AsArray(),e=>e!["equipment_id"]!.ToString()=="31021")!;
        Assert.Equal(mirror["auth_id"]!.ToString(),reward["uq"]!.ToString());
        using var rebuilt = CreateApp(scope);
        using var rebuiltClient = rebuilt.CreateClient();
        var resumed = new ProtocolTestClient(rebuiltClient);
        response = await Post(resumed,session,prefix,"/story/episode_finish",new() { ["episode_id"]=10030019 });
        Assert.Equal(HttpStatusCode.OK,response.StatusCode);
        var replay = resumed.DecryptResponseBody(response,session.CryptoKey);
        Assert.All(replay["rewards"]!.AsArray(),r=>Assert.Equal("1",r!["is_skipped"]!.ToString()));
        Assert.Single(replay["user_equipments"]!.AsArray(),e=>e!["equipment_id"]!.ToString()=="31021");
    }

    [Fact]
    public async Task PostgresAllMainlineCombinationRewardsPersistAndConcurrentReplaysDoNotDuplicateInventory()
    {
        await using var scope = await PostgresNormalShopEndpointScope.CreateAsync();
        using var app = CreateApp(scope);
        using var client = app.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol,"/api");
        var user = long.Parse(session.UserId);
        var store = app.Services.GetRequiredService<PostgresLaunchEventStoryRewardStore>();
        var assets = app.Services.GetRequiredService<IPlayerAssetReader>();
        var equipmentReader = app.Services.GetRequiredService<IPlayerEquipmentReader>();
        var initial = (await assets.GetAssetsAsync(user,CancellationToken.None)).FreeCoin;
        var equipmentCount = (await equipmentReader.GetEquipmentsAsync(user,CancellationToken.None)).Count;
        foreach (var episode in new[] {10020051,10030019,10030030,10040013,10040030,10050017,10050028,10070013})
        {
            var responses = await Task.WhenAll(Enumerable.Range(0,3).Select(_ => store.TryCompleteAsync(user,episode,true,CancellationToken.None)));
            Assert.Single(responses, r => r![0]!["is_skipped"]!.ToString()=="0");
            var special = responses[0]!.Single(r => r!["any_type"]!.ToString()!="1002")!;
            if (special["any_type"]!.ToString()=="2501")
            {
                var equipments = await equipmentReader.GetEquipmentsAsync(user,CancellationToken.None);
                Assert.Contains(equipments,e => e.AuthId.ToString()==special["uq"]!.ToString());
            }
        }
        Assert.Equal(initial+400,(await assets.GetAssetsAsync(user,CancellationToken.None)).FreeCoin);
        Assert.Equal(equipmentCount+4,(await equipmentReader.GetEquipmentsAsync(user,CancellationToken.None)).Count);
        var player = (await app.Services.GetRequiredService<IPlayerStore>().GetByUserIdAsync(user,CancellationToken.None))!;
        Assert.All(new[] {301,401,501,601},id => Assert.Contains(player.Units,u => u.UnitId==id));
        var skills = await app.Services.GetRequiredService<IPlayerUnitSkillReader>().GetUnitSkillsAsync(user,CancellationToken.None);
        Assert.All(new[] {301,401,501,601},id => Assert.Contains(skills,s => s.UnitId==id));
    }

    [Theory]
    [InlineData(10020051)]
    [InlineData(10030019)]
    public async Task PostgresCombinationFailureRollsBackCurrencyInventoryProgressAndReceipt(int episode)
    {
        await using var scope = await PostgresNormalShopEndpointScope.CreateAsync();
        using var app = CreateApp(scope);
        using var client = app.CreateClient();
        var session = await EstablishSessionAsync(new ProtocolTestClient(client),"/api");
        var user = long.Parse(session.UserId);
        var store = app.Services.GetRequiredService<PostgresLaunchEventStoryRewardStore>();
        var assets = app.Services.GetRequiredService<IPlayerAssetReader>();
        var units = app.Services.GetRequiredService<IPlayerStore>();
        var equipment = app.Services.GetRequiredService<IPlayerEquipmentReader>();
        var balance = (await assets.GetAssetsAsync(user,CancellationToken.None)).FreeCoin;
        var beforeUnits = (await units.GetByUserIdAsync(user,CancellationToken.None))!.Units.Count;
        var beforeMirrors = (await equipment.GetEquipmentsAsync(user,CancellationToken.None)).Count;
        await using var c = new NpgsqlConnection(scope.ConnectionString);
        await c.OpenAsync();
        await using var command = new NpgsqlCommand($"ALTER TABLE story_progress ADD CONSTRAINT test_story_failure CHECK(episode_id<>{episode});",c);
        await command.ExecuteNonQueryAsync();
        await Assert.ThrowsAsync<PostgresException>(()=>store.TryCompleteAsync(user,episode,true,CancellationToken.None));
        Assert.Equal(balance,(await assets.GetAssetsAsync(user,CancellationToken.None)).FreeCoin);
        Assert.Equal(beforeUnits,(await units.GetByUserIdAsync(user,CancellationToken.None))!.Units.Count);
        Assert.Equal(beforeMirrors,(await equipment.GetEquipmentsAsync(user,CancellationToken.None)).Count);
        Assert.Null(await app.Services.GetRequiredService<IStoryStore>().GetProgressAsync(user,episode,CancellationToken.None));
        command.CommandText="SELECT COUNT(*) FROM player_operations WHERE user_id=@user AND route='launch_story/episode_finish';";
        command.Parameters.AddWithValue("user",user);
        Assert.Equal(0L,await command.ExecuteScalarAsync());
        command.CommandText="ALTER TABLE story_progress DROP CONSTRAINT test_story_failure;";
        await command.ExecuteNonQueryAsync();
        Assert.Equal(2,(await store.TryCompleteAsync(user,episode,true,CancellationToken.None))!.Count);
        Assert.Equal(balance+50,(await assets.GetAssetsAsync(user,CancellationToken.None)).FreeCoin);
    }
}
