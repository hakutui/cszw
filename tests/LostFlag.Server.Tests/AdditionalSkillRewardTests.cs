using LostFlag.Server.Application;
using LostFlag.Server.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.FileProviders;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class AdditionalSkillRewardTests
{
    private static string Root => Path.Combine(Environment.GetEnvironmentVariable("LOSTFLAG_TEST_REPOSITORY_PATH")!, "src", "LostFlag.Server");
    private static BattleDeckPositionSnapshot Own(int unit = 18002, int skill = 101800201) =>
        BattleStartMechanismPolicyTests.Unit(unit, skill, 1);
    private sealed class Random(bool upper = false) : IOrdinaryBattleDropRandomSource, IEventBattleDropRandomSource
    { public int GetInt32(int max) => upper ? max - 1 : 0; }

    [Theory]
    [InlineData(18002,101800201)] [InlineData(8906,100890601)] [InlineData(23501,102350101)]
    public void OwnSkillAddsExactlyOneMainlineDrawIncludingCoinSupplement(int unit, int skill)
    {
        var catalog = OrdinaryMainlineDropCatalog.LoadFromContentRoot(Root, MainlineStageLedgerCatalog.LoadFromContentRoot(Root));
        foreach (var upper in new[] { false, true })
        {
            var service = new OrdinaryBattleDropRollService(catalog, new Random(upper));
            var baseline = service.Roll(110110101);
            var result = service.Roll(110110101, [Own(unit, skill)]);
            Assert.Equal(baseline.Grants.Count + 1, result.Grants.Count);
            Assert.Equal(baseline.Grants, result.Grants.Where(x => !x.IsAdditionalSkillReward));
            Assert.Single(result.Grants, x => x.IsAdditionalSkillReward);
            Assert.True(OrdinaryBattleDropSnapshotPolicy.IsComplete(result, 110110101, catalog));
            var two = result.Grants.Append(result.Grants.Last() with { Ordinal = result.Grants.Count + 1 }).ToArray();
            Assert.False(OrdinaryBattleDropSnapshotPolicy.IsComplete(result with { Grants = two },110110101,catalog));
            var clone = System.Text.Json.JsonSerializer.Deserialize<OrdinaryBattleDropSnapshot>(System.Text.Json.JsonSerializer.Serialize(result))!;
            Assert.True(OrdinaryBattleDropSnapshotPolicy.IsComplete(clone,110110101,catalog));
        }
    }

    [Fact]
    public void EveryMainlineAndEventStageCanSettleAnOwnedSkillAndNeverRollsConditionalPool()
    {
        var main = OrdinaryMainlineDropCatalog.LoadFromContentRoot(Root, MainlineStageLedgerCatalog.LoadFromContentRoot(Root));
        var events = EventBattleDropCatalog.LoadFromContentRoot(Root);
        var deck = new[] { Own(), Own(8906,100890601) with { Position = 2 } };
        var now = DateTimeOffset.UtcNow;
        foreach (var upper in new[] { false,true })
        {
            var ordinary = new OrdinaryBattleDropRollService(main,new Random(upper));
            foreach (var stage in main.Stages)
            {
                var row = ordinary.Roll(stage.StageId,deck);
                Assert.Single(row.Grants,x=>x.IsAdditionalSkillReward);
                Assert.True(OrdinaryBattleDropSnapshotPolicy.IsComplete(row,stage.StageId,main));
            }
            var service = new EventBattleDropRollService(events,new Random(upper));
            foreach (var stage in events.Stages)
            {
                var baseline = service.Roll(stage.StageId);
                var row = service.Roll(stage.StageId,deck,null,null,now);
                var extras = row.Grants.Where(x=>x.IsAdditionalSkillReward).ToArray();
                Assert.Equal(events.GetBoxesForStage(stage.StageId).Any(x=>x.Probability>0)?1:0,extras.Length);
                Assert.Equal(baseline.Grants,row.Grants.Where(x=>!x.IsAdditionalSkillReward && x.EventBonusDrawOrdinal==0));
                Assert.All(extras,x=> Assert.True(events.GetBoxesForStage(stage.StageId).Single(b=>b.BoxId==x.BoxId).Probability>0));
                Assert.True(EventBattleDropSnapshotPolicy.IsComplete(row,stage.StageId,events));
            }
        }
    }

    [Fact]
    public void UnlearnedOrWrongSkillCannotAddAReward()
    {
        var catalog = OrdinaryMainlineDropCatalog.LoadFromContentRoot(Root,MainlineStageLedgerCatalog.LoadFromContentRoot(Root));
        var service = new OrdinaryBattleDropRollService(catalog,new Random());
        foreach(var position in new[] { Own() with {UnitState=null}, Own(18002,100890601), BattleStartMechanismPolicyTests.Unit(18002,101800201,0) })
            Assert.DoesNotContain(service.Roll(110110101,[position]).Grants,x=>x.IsAdditionalSkillReward);
    }

    [Fact]
    public void RuinAddsOneOrdinaryPickPerCycleSeparatelyFromEventPicks()
    {
        var catalog = new RecoveredRuinExplorationCatalog(new Host());
        var definition = catalog.Resolve(1,1);
        foreach(var cycles in new[] {1,6})
        {
            var baseCalls=0;var extraCalls=0;
            RecoveredRuinExplorationCatalog.Roll(definition with {BonusPickCount=2},cycles,max=>{baseCalls++;return 0;});
            RecoveredRuinExplorationCatalog.Roll(definition with {BonusPickCount=2,SkillPickCount=1},cycles,max=>{extraCalls++;return 0;});
            Assert.Equal(cycles,extraCalls-baseCalls);
        }
        Assert.Throws<ArgumentException>(()=>RecoveredRuinExplorationCatalog.Roll(definition with {SkillPickCount=2},1));
    }
    private sealed class Host : IWebHostEnvironment
    {
        public string ApplicationName {get;set;}="LostFlag.Server";
        public string EnvironmentName {get;set;}="Test";
        public string ContentRootPath {get;set;}=Root;
        public IFileProvider ContentRootFileProvider {get;set;}=new NullFileProvider();
        public string WebRootPath {get;set;}=Root;
        public IFileProvider WebRootFileProvider {get;set;}=new NullFileProvider();
    }
}
