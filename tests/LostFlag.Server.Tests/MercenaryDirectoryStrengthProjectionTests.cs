using LostFlag.Server.Application;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class MercenaryDirectoryStrengthProjectionTests
{
    [Fact]
    public void UsesActualActiveAndPassiveLevelsAndDoesNotAddMissingSkills()
    {
        var (parameters, skills) = Catalogs();
        var unit = new PlayerUnitRecord(101, DateTimeOffset.UnixEpoch, 50, 0, 2, 4, 2, false, 0, 0);
        var snapshot = new MercenaryUnitSnapshot(21, 1, 43, unit,
            [new(101,0,1,400010101,5),new(101,0,2,100010101,7),new(101,0,3,TestCatalogLookup.RankPassive(101),9)], []);
        var result = MercenaryDirectoryStrengthProjection.BuildInfo(snapshot, parameters, skills);
        Assert.Equal("4590", result["total_power"]!.GetValue<string>());
        Assert.Equal("16", result["skill_level_sum"]!.GetValue<string>());
        result = MercenaryDirectoryStrengthProjection.BuildInfo(snapshot with { Skills = [] }, parameters, skills);
        Assert.Equal("4380", result["total_power"]!.GetValue<string>());
        Assert.Equal("0", result["skill_level_sum"]!.GetValue<string>());
        Assert.Empty(result["skills"]!.AsArray());
        result = MercenaryDirectoryStrengthProjection.BuildInfo(snapshot with
            { Skills = [new(101,0,1,400010101,5)] }, parameters, skills);
        Assert.Equal("4430", result["total_power"]!.GetValue<string>());
        Assert.Equal("0", result["skill_level_sum"]!.GetValue<string>());
    }

    [Fact]
    public void OrdinaryGearIsPreservedWithoutFabricatingOrnamentStrength()
    {
        var (parameters, skills) = Catalogs();
        var unit = new PlayerUnitRecord(101, DateTimeOffset.UnixEpoch, 50, 0, 2, 4, 2, false, 0, 0);
        var snapshot = new MercenaryUnitSnapshot(21, 1, 43, unit, [],
            [new(1,new(99,11001,1,40,0,4,DateTimeOffset.UnixEpoch))]);
        var result = MercenaryDirectoryStrengthProjection.BuildInfo(snapshot, parameters, skills);
        Assert.Equal("4380", result["total_power"]!.GetValue<string>());
        Assert.Equal("40", result["equipments"]![0]!["level"]!.GetValue<string>());
        Assert.Empty(result["equipments"]![0]!["skills"]!.AsArray());
    }

    [Theory]
    [InlineData(400020101,1)]
    [InlineData(100010101,1)]
    [InlineData(400010101,4)]
    public void ForeignOrMismatchedMasterSkillCannotInflateReturnedPower(int skillId, int slot)
    {
        var (parameters, skills) = Catalogs();
        var snapshot = new MercenaryUnitSnapshot(21, 1, 43,
            new(101,DateTimeOffset.UnixEpoch,1,0,0,1,0,false,0,0), [new(101,0,slot,skillId,1)], []);
        var error = Assert.Throws<ProtocolException>(() =>
            MercenaryDirectoryStrengthProjection.BuildInfo(snapshot, parameters, skills));
        Assert.Equal("mercenary_unavailable", error.Code);
        Assert.Matches("[\u4e00-\u9fff]", error.Message);
    }

    private static (NativeUnitParameterCalculator, UnitSkillLevelUpCatalog) Catalogs(
        [System.Runtime.CompilerServices.CallerFilePath] string source = "")
    {
        var root = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(source)!, "../../src/LostFlag.Server"));
        var units = AlphaPlayableUnitCatalog.LoadFromContentRoot(root);
        return (new(units, UnitRankUpCatalog.LoadFromContentRoot(root,units),
            UnitPromotionCatalog.LoadFromContentRoot(root,units)), UnitSkillLevelUpCatalog.LoadFromContentRoot(root,units));
    }
}
