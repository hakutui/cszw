using System.Text.Json;
using LostFlag.Server.Application;
using LostFlag.Server.Configuration;
using LostFlag.Server.Storage;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class TubeJadeTests
{
    internal static readonly DateTimeOffset Start = DateTimeOffset.Parse("2020-01-01T00:00:00Z");
    internal static string ContentRoot => Path.Combine(Environment.GetEnvironmentVariable("LOSTFLAG_TEST_REPOSITORY_PATH")
        ?? throw new InvalidOperationException("Set LOSTFLAG_TEST_REPOSITORY_PATH"), "src", "LostFlag.Server");
    internal static readonly LaunchGachaPool Pool = LaunchGachaCatalog.LoadFromContentRoot(ContentRoot).Find(30003)!;
    internal static readonly AlphaPlayableUnitCatalog Units = AlphaPlayableUnitCatalog.LoadFromContentRoot(ContentRoot);
    internal static IConfiguration Config(IConfiguration? parent = null, bool enabled = true, long testUser = 0)
    {
        var builder = new ConfigurationBuilder();
        if (parent is not null) builder.AddConfiguration(parent);
        var values = new Dictionary<string, string?> {
            ["TubeJade:Enabled"] = enabled.ToString(), ["TubeJade:StartsAtUtc"] = Start.ToString("O")
        };
        if (testUser > 0) values["TubeJade:TestUserIds:0"] = testUser.ToString();
        return builder.AddInMemoryCollection(values).Build();
    }
    internal static NormalGachaAlphaPrizeRoll Prize(bool up, bool mirror = false)
    {
        var tier = mirror ? NormalGachaPrizeTier.EquipmentThreeStar : NormalGachaPrizeTier.CharacterThreeStar;
        var prize = Pool.Boxes.Where(b => b.Tier == tier).SelectMany(b => b.Prizes).First(p => (p.PickupType == 1) == up);
        var unit = mirror ? null : Units.Units.Single(u => u.CharacterVariationId == prize.AnyId);
        return new(prize.GachaPrizeId, mirror ? NormalGachaAlphaPrizeKind.Equipment : NormalGachaAlphaPrizeKind.Unit,
            3, unit?.UnitId ?? 0, unit?.CharacterVariationId ?? 0, mirror ? (int)prize.AnyId : 0, prize.AnyType, prize.AnyId, 1);
    }
    private static NormalGachaAlphaPrizeAcquisition Acquisition(NormalGachaAlphaPrizeRoll roll,
        NormalGachaAlphaAcquisitionKind kind, int index = 0) => new(index, roll.SourcePrizeId, roll.Rarity,
        roll.UnitId, roll.CharacterVariationId, null, roll.EquipmentId, kind,
        kind == NormalGachaAlphaAcquisitionKind.DuplicateSegment ? 2201 : roll.AwardAnyType,
        kind == NormalGachaAlphaAcquisitionKind.DuplicateSegment ? 2000001 : roll.AwardAnyId,
        kind == NormalGachaAlphaAcquisitionKind.DuplicateSegment ? 40 : 1, null);
    [Theory]
    [InlineData(true, false, NormalGachaAlphaAcquisitionKind.DuplicateSegment, 100)]
    [InlineData(true, false, NormalGachaAlphaAcquisitionKind.Unit, 0)]
    [InlineData(false, false, NormalGachaAlphaAcquisitionKind.DuplicateSegment, 0)]
    [InlineData(true, true, NormalGachaAlphaAcquisitionKind.Equipment, 0)]
    public void OnlyDuplicateCurrentPoolUpAwards(bool up, bool mirror, NormalGachaAlphaAcquisitionKind kind, int expected)
    {
        var roll = Prize(up, mirror);
        var award = new TubeJadePolicy(Config()).Calculate(1, Start, Start, Pool.ToRevision(), [roll], [Acquisition(roll, kind)])!;
        Assert.Equal(expected, award.Amount);
        Assert.Equal(expected == 0 ? [] : new[] { 1 }, award.DrawIndexes);
    }
    [Fact]
    public void DefaultDisabledFutureActivationAndHistoricalRequestsDoNotAward()
    {
        var roll = Prize(true); var acquired = Acquisition(roll, NormalGachaAlphaAcquisitionKind.DuplicateSegment);
        Assert.False(new TubeJadePolicy(new TubeJadeOptions()).Available(1, Start));
        var policy = new TubeJadePolicy(new TubeJadeOptions { Enabled = true, StartsAtUtc = Start });
        Assert.Null(policy.Calculate(1, Start.AddTicks(-1), Start, Pool.ToRevision(), [roll], [acquired]));
        Assert.Null(policy.Calculate(1, Start, Start.AddTicks(-1), Pool.ToRevision(), [roll], [acquired]));
    }
    [Fact]
    public void ExplicitTestScopeDoesNotOpenForOrdinaryAccounts()
    {
        var policy = new TubeJadePolicy(Config(enabled:false, testUser:7));
        Assert.True(policy.Available(7, Start)); Assert.False(policy.Available(8, Start));
    }
    [Fact]
    public void InvalidActivationFailsClosed()
    {
        Assert.Throws<InvalidOperationException>(() => new TubeJadePolicy(new TubeJadeOptions { Enabled=true }));
        Assert.Throws<InvalidOperationException>(() => new TubeJadePolicy(new TubeJadeOptions { TestUserIds=[1] }));
        Assert.Throws<InvalidOperationException>(() => new TubeJadePolicy(new TubeJadeOptions { StartsAtUtc=Start, TestUserIds=[1,1] }));
        Assert.Throws<InvalidOperationException>(() => new TubeJadePolicy(new TubeJadeOptions { Enabled=true, StartsAtUtc=Start.ToOffset(TimeSpan.FromHours(8)) }));
    }
    [Fact]
    public void DifferentPoolOrChangedPickupFlagCannotEarn()
    {
        var roll = Prize(true); var acquired = Acquisition(roll, NormalGachaAlphaAcquisitionKind.DuplicateSegment);
        var pool = Pool with { Boxes=Pool.Boxes.Select(b=>b with { Prizes=b.Prizes.Select(p=>p with { PickupType=0 }).ToArray() }).ToArray() };
        Assert.Equal(0,new TubeJadePolicy(Config()).Calculate(1,Start,Start,pool.ToRevision(),[roll],[acquired])!.Amount);
    }
    [Fact]
    public void MismatchedAcquisitionIdentityRejectsInsteadOfAwarding()
    {
        var roll=Prize(true); var a=Acquisition(roll,NormalGachaAlphaAcquisitionKind.DuplicateSegment);
        foreach(var invalid in new[]{a with { DrawIndex=1 },a with { SourcePrizeId=a.SourcePrizeId+1 },
                    a with { UnitId=a.UnitId+1 },a with { CharacterVariationId=a.CharacterVariationId+1 }})
            Assert.Throws<InvalidOperationException>(()=>new TubeJadePolicy(Config()).Calculate(1,Start,Start,Pool.ToRevision(),[roll],[invalid]));
    }
    [Fact]
    public void RosterIsExactThirtyAndCosts2000WithoutPtExclusions()
    {
        var catalog=new CharacterShopCatalog(Config(),Units);
        Assert.Equal(30,catalog.Offers.Count); Assert.Equal(30,catalog.Offers.Select(o=>o.UnitId).Distinct().Count());
        Assert.Contains(catalog.Offers,o=>o.UnitId==8901);
        Assert.DoesNotContain(catalog.Offers,o=>o.UnitId is 11801 or 12001);
        Assert.All(catalog.Offers,o=> { Assert.Equal(8,o.Category); Assert.Equal(1050,o.PaymentType); Assert.Equal(2000,o.Price); Assert.Equal(0,o.PaymentId); });
        Assert.Empty(new CharacterShopCatalog(Config(enabled:false),Units).Offers);
    }
    [Fact]
    public void CurrencySupportsPersistenceBoundariesAndOldReceipts()
    {
        var after=PlayerAssetPolicy.ApplyMutations(PlayerAssetBalances.Empty,[new(1050,0,2000),new(1050,0,-2000)]);
        Assert.Equal(0,after.GachaReductionPoint);
        Assert.ThrowsAny<Exception>(()=>PlayerAssetPolicy.ApplyMutations(after,[new(1050,0,-1)]));
        Assert.ThrowsAny<Exception>(()=>PlayerAssetPolicy.ApplyMutations(after,[new(1050,0,(long)int.MaxValue+1)]));
        var old=new NormalGachaAlphaSettlement(1,30003,Pool.PoolRevision,3000301,300,Start,after,after,[]);
        var json=JsonSerializer.SerializeToNode(old)!.AsObject(); json.Remove("TubeJade");
        Assert.Null(json.Deserialize<NormalGachaAlphaSettlement>()!.TubeJade);
    }

    [Fact]
    public void TubeJadeNativeGateIsUniqueAndUsesCompatibilitySafeDate()
    {
        var enabled = FeatureStartDateGameSettingsProjectionPolicy.BuildGameSettings(tubeJadeAvailable: true);
        var gate = Assert.Single(enabled, x => x!["key_category"]!.ToString() == "gacha_reduction_point_start_date")!;
        Assert.Equal("9810", gate["id"]!.ToString());
        Assert.Equal("0", gate["key_id"]!.ToString());
        Assert.Equal("1", gate["value"]!.ToString());
        Assert.Equal(enabled.Count, enabled.Select(x => x!["id"]!.ToString()).Distinct().Count());
        Assert.DoesNotContain(FeatureStartDateGameSettingsProjectionPolicy.BuildGameSettings(),
            x => x!["key_category"]!.ToString() == "gacha_reduction_point_start_date");
    }

    [Fact]
    public void TubeJadeNativeTenDrawKeepsTenFansAndBothReplacementRewards()
    {
        var up = Prize(true);
        var draws = Enumerable.Range(0, 10).Select(i => Acquisition(up,
            i == 0 ? NormalGachaAlphaAcquisitionKind.Unit : NormalGachaAlphaAcquisitionKind.DuplicateSegment, i)).ToArray();
        var award = new TubeJadeAward("current-pool-duplicate-up-100/v1", 900, Enumerable.Range(2, 9).ToArray(), [up.UnitId]);
        var rows = GachaFlowService.BuildNormalPrizes(draws, award);
        var fans = rows.Where(x => x!["original_uq"]!.ToString() == string.Empty).ToArray();
        Assert.Equal(10, fans.Length);
        Assert.Equal(28, rows.Count);
        Assert.Equal(9, rows.Count(x => x!["any_type"]!.ToString() == "2201"));
        Assert.Equal(360, rows.Where(x => x!["any_type"]!.ToString() == "2201").Sum(x => int.Parse(x!["any_num"]!.ToString())));
        foreach (var fan in fans.Skip(1))
        {
            var replacements = rows.Where(x => x!["original_uq"]!.ToString() == fan!["uq"]!.ToString()).ToArray();
            Assert.Equal(new[] { "2201", "1050" }, replacements.Select(x => x!["any_type"]!.ToString()));
            var jade = replacements[1]!;
            Assert.Equal("0", jade["any_id"]!.ToString());
            Assert.Equal("100", jade["any_num"]!.ToString());
            Assert.Equal("100", jade["added_num"]!.ToString());
            Assert.Equal("1", jade["is_exchanged_from_unit"]!.ToString());
            Assert.Equal("0", jade["is_exchanged_to_item"]!.ToString());
        }
        Assert.DoesNotContain(GachaFlowService.BuildNormalPrizes(draws), x => x!["any_type"]!.ToString() == "1050");
        Assert.Throws<InvalidOperationException>(() => GachaFlowService.BuildNormalPrizes(draws, award with { DrawIndexes = [1] }));
        Assert.Throws<InvalidOperationException>(() => GachaFlowService.BuildNormalPrizes(draws, award with { DrawIndexes = [2, 2] }));
    }
}
