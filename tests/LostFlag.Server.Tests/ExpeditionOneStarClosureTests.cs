using LostFlag.Server.Application;
using LostFlag.Server.Storage;
using Microsoft.Extensions.Configuration;
using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class ExpeditionOneStarClosureTests
{
    [Fact]
    public void BattleProjectionDropsOnlyTheOneStarResult()
    {
        var snapshot = OrdinaryBattleDropRollServiceTests.CreateAssetAndExpeditionDropSnapshot();
        var rewards = QuestBattleFinishFlowService.BuildGrantedBattleRewards([], snapshot);
        Assert.Equal(2, rewards.Count);
        Assert.DoesNotContain(rewards, row => row!["any_id"]!.ToString() == "13000001");
        Assert.Equal(3, snapshot.Grants.Count);
        Assert.True(ExpeditionDrawingSelectionPolicy.IsDisabled(2202, 13000001));
        foreach (var id in new long[] { 13000002, 13000003, 13000029 })
            Assert.False(ExpeditionDrawingSelectionPolicy.IsDisabled(2202, id));
        Assert.False(ExpeditionDrawingSelectionPolicy.IsDisabled(2201, 13000001));
    }

    [Fact]
    public void OneStarOnlyBattleProjectionReturnsEmptyRewards()
    {
        var snapshot = OrdinaryBattleDropRollServiceTests.CreateAssetAndExpeditionDropSnapshot();
        snapshot = snapshot with { Grants = snapshot.Grants.Where(grant => grant.AnyType == 2202 && grant.AnyId == 13000001).ToArray() };
        Assert.Single(snapshot.Grants);
        Assert.Empty(QuestBattleFinishFlowService.BuildGrantedBattleRewards([], snapshot));
    }

    [Fact]
    public void RaidPendingDropsHideOnlyOneStarAndPreserveOrder()
    {
        var drops = JsonNode.Parse("""[{"reward_type":"2202","reward_id":"13000001"},{"reward_type":"2202","reward_id":"13000002"},{"reward_type":"2201","reward_id":"13000001"}]""")!.AsArray();
        var filtered = ExpeditionDrawingSelectionPolicy.FilterDisabledRaidDrops(drops);
        Assert.Equal(2, filtered.Count);
        Assert.Equal("13000002", filtered[0]!["reward_id"]!.ToString());
        Assert.Equal("2201", filtered[1]!["reward_type"]!.ToString());
        var empty = JsonNode.Parse("""[{"reward_type":"2202","reward_id":"13000001"}]""")!.AsArray();
        Assert.Empty(ExpeditionDrawingSelectionPolicy.FilterDisabledRaidDrops(empty));
    }

    [Fact]
    public async Task RunningOneStarCanFinishWithAnEmptyRandomDropAndReplay()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        const long user = 63908;
        var now = DateTimeOffset.UtcNow;
        await scope.ExecuteAsync("INSERT INTO players(user_id,device_uuid,alias_id,user_name,crypto_key,access_token) " +
            "VALUES(@user_id,'one-star-running','one-star-running','test','key','token')", user);
        await PostgresExpeditionCapacityTests.SeedFor(scope, 1, user, now);
        await scope.ExecuteAsync("UPDATE player_expeditions SET status=30,deck_id=1,accept_fingerprint='running'," +
            "reward_revision='" + RewardReleaseCatalog.Revision + "' WHERE user_id=@user_id", user);
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            { ["ConnectionStrings:LostFlag"] = scope.ConnectionString }).Build();
        var store = new PostgresExpeditionStore(config, expeditionDropRandom: _ => 310);
        var command = new ExpeditionFinishCommand(user, 1100000001, "finish-one-star", RewardReleaseCatalog.Revision,
            now.AddDays(1), outcome => JsonSerializer.Serialize(outcome.ExtraRewards));
        var result = await store.FinishAsync(command, default);
        Assert.False(result.Replayed);
        Assert.Equal("[]", result.ResponseJson);
        Assert.True((await store.FinishAsync(command with { ResponseFactory = _ => throw new Exception("recomputed") }, default)).Replayed);
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_expeditions WHERE user_id=@user_id AND status=20", user));
        Assert.True(await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id AND source_kind='expedition'", user) > 0);
    }

    [Theory]
    [InlineData(13000002, 120)]
    [InlineData(13000003, 370)]
    [InlineData(13000029, 4)]
    public void OtherDrawingWeightsKeepTheirOriginalTotal(long drawingId, int expectedTotal)
    {
        var request = ExpeditionDrawingSelectionPolicy.SelectRequest(drawingId, total =>
        {
            Assert.Equal(expectedTotal, total);
            return 0;
        });
        Assert.Contains(request, OrdinaryBattleDropSnapshotPolicy.GetExpeditionRequests(drawingId));
    }

    [Fact]
    public async Task PostgresRemovesPendingOneStarAndGiftButPreservesRunningAndOtherDrawings()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        const long user = 63907;
        var now = DateTimeOffset.UtcNow;
        await scope.ExecuteAsync("INSERT INTO players(user_id,device_uuid,alias_id,user_name,crypto_key,access_token) " +
            "VALUES(@user_id,'one-star-device','one-star-alias','test','key','token')", user);
        await PostgresExpeditionCapacityTests.SeedFor(scope, 6, user, now);
        await scope.ExecuteAsync("UPDATE player_expeditions SET request_id=9,drawing_item_id=13000002 " +
            "WHERE user_id=@user_id AND auth_id>=1100000003; " +
            "UPDATE player_expeditions SET status=30,deck_id=1,accept_fingerprint='running' " +
            "WHERE user_id=@user_id AND auth_id=1100000001; " +
            "WITH gift AS (INSERT INTO player_present_inbox(user_id,delivery_key,delivery_fingerprint,source_kind,source_id," +
            "assortment_type,asset_id,amount,message,posted_at,expires_at,state,created_at) " +
            "SELECT user_id,'one-star-gift',repeat('a',64),'expedition_overflow',auth_id,2202,drawing_item_id,1,'gift'," +
            "received_at,order_available_at,'pending',received_at FROM player_expeditions " +
            "WHERE user_id=@user_id AND auth_id=1100000002 RETURNING slot_id,user_id,source_id) " +
            "INSERT INTO player_expedition_presents(slot_id,user_id,expedition_auth_id) " +
            "SELECT slot_id,user_id,source_id FROM gift;", user);
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            { ["ConnectionStrings:LostFlag"] = scope.ConnectionString }).Build();
        var store = new PostgresExpeditionStore(config);
        var states = await store.ListAsync(user, now, default);
        Assert.Contains(states, state => state.AuthId == 1100000001 && state.Status == ExpeditionLifecycleStatus.Running);
        Assert.Equal(4, states.Count(state => state.DrawingItemId == 13000002 && state.Status == ExpeditionLifecycleStatus.Before));
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_expeditions WHERE user_id=@user_id AND status=20 AND drawing_item_id=13000001", user));
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_present_inbox WHERE user_id=@user_id AND state='pending' AND asset_id=13000001", user));
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_present_loss_notices WHERE user_id=@user_id", user));
        Assert.Equal(1, await scope.ScalarAsync("SELECT COUNT(*) FROM player_expeditions WHERE user_id=@user_id AND status=30 AND drawing_item_id=13000001", user));
        Assert.Equal(4, await scope.ScalarAsync("SELECT COUNT(*) FROM player_expeditions WHERE user_id=@user_id AND status=20 AND drawing_item_id=13000002 AND NOT capacity_overflow", user));
    }
}
