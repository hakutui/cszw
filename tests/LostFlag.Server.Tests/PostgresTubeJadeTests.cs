using System.Text.Json;
using LostFlag.Server.Application;
using LostFlag.Server.Storage;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed partial class PostgresNormalGachaAlphaStoreTests
{
    [Theory]
    [InlineData(true)] [InlineData(false)]
    public async Task TubeJadeSequentialTenPullAndConcurrentReplayAreAtomic(bool enabled)
    {
        await using var scope=await PostgresNormalGachaAlphaScope.CreateAsync();
        var player=await scope.CreatePlayerAsync(); await scope.GrantFreePreciousCoinAsync(player.UserId,3600);
        var config=TubeJadeTests.Config(scope.Configuration,enabled);
        var revisions=new NormalGachaPoolRevisionCatalog(NormalGachaPrizeCatalog.LoadFromContentRoot(TubeJadeTests.ContentRoot),
            LaunchGachaCatalog.LoadFromContentRoot(TubeJadeTests.ContentRoot));
        var store=new PostgresNormalGachaAlphaStore(config,scope.Catalog,revisions,scope.AssetSettlements);
        var pool=TubeJadeTests.Pool; var up=TubeJadeTests.Prize(true); var nonup=TubeJadeTests.Prize(false);
        var now=DateTimeOffset.UtcNow;
        var command=new NormalGachaAlphaSettleCommand(player.UserId,3000302,Enumerable.Repeat(up,10).ToArray(),
            "tube-jade-ten",now,s=>JsonSerializer.Serialize(s),"tube-jade-ten",pool.PoolRevision,PoolId:30003);
        var outcomes=await Task.WhenAll(store.SettleAsync(command,CancellationToken.None),store.SettleAsync(command,CancellationToken.None));
        Assert.Single(outcomes,r=>r.Status==NormalGachaAlphaSettlementStatus.Completed);
        Assert.Single(outcomes,r=>r.Status==NormalGachaAlphaSettlementStatus.Replayed);
        var settled=outcomes[0].Settlement!;
        Assert.Equal(9,settled.PrizeAcquisitions.Count(a=>a.Kind==NormalGachaAlphaAcquisitionKind.DuplicateSegment));
        Assert.Equal(360,settled.AfterAssets.Items.Single(i=>i.ItemId==2000001).Amount);
        Assert.Equal(enabled?900:0,settled.AfterAssets.GachaReductionPoint);
        if(enabled) Assert.Equal(Enumerable.Range(2,9),settled.TubeJade!.DrawIndexes); else Assert.Null(settled.TubeJade);
        Assert.Equal(600,settled.AfterAssets.FreeCoin);
        var single=command with { ButtonId=3000301,DrawPrizes=[nonup],RequestFingerprint="tube-jade-nonup",OperationId="tube-jade-nonup" };
        await store.SettleAsync(single,CancellationToken.None);
        var duplicate=await store.SettleAsync(single with { RequestFingerprint="tube-jade-nonup2",OperationId="tube-jade-nonup2" },CancellationToken.None);
        Assert.Equal(enabled?900:0,duplicate.Settlement!.AfterAssets.GachaReductionPoint);
        var rebuilt=new PostgresNormalGachaAlphaStore(config,scope.Catalog,revisions,scope.AssetSettlements);
        var replay=await rebuilt.SettleAsync(command with { ResponseFactory=_=>throw new Exception("Must not recompute") },CancellationToken.None);
        Assert.Equal(NormalGachaAlphaSettlementStatus.Replayed,replay.Status);
        Assert.Equal(outcomes[0].ResponseJson,replay.ResponseJson);
        Assert.Equal(enabled?1:0,await scope.CountAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id AND assortment_type=1050;",player.UserId));
        Assert.Equal(12,await scope.CountAsync("SELECT COUNT(*) FROM normal_gacha_alpha_prize_ledger WHERE user_id=@user_id;",player.UserId));
    }
}
