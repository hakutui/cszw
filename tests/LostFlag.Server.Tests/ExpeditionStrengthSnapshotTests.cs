using LostFlag.Server.Application;
using LostFlag.Server.Configuration;
using LostFlag.Server.Resources;
using LostFlag.Server.Storage;
using System.Text.Json.Nodes;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class ExpeditionStrengthSnapshotTests
{
    [Theory]
    [InlineData(0,1)] [InlineData(4943,1)] [InlineData(4944,2)] [InlineData(15604,2)]
    [InlineData(15605,3)] [InlineData(31209,3)] [InlineData(31210,4)] [InlineData(1000000,4)]
    public void ApprovedLocalTierBoundariesUseNativeThreshold(int strength, int rating)
    {
        var terms = PermanentExpeditionDrops.StrengthTerms(20);
        Assert.Equal((4944,15605L,5), terms);
        Assert.Equal(rating, ExpeditionStrengthSnapshot.Rate(strength, terms.Recommended, terms.GreatThreshold));
    }

    [Fact]
    public void EveryRequestRetainsNativeTermsAndEveryBoundaryIsMonotone()
    {
        for (var id=1; id<=28; id++)
        {
            var (recommended,great,_) = PermanentExpeditionDrops.StrengthTerms(id);
            Assert.Equal(ExpeditionRequestCompatibilityPolicy.ResolveRecommendedStrength(id),recommended);
            Assert.Equal(1,ExpeditionStrengthSnapshot.Rate(recommended-1,recommended,great));
            Assert.Equal(2,ExpeditionStrengthSnapshot.Rate(recommended,recommended,great));
            Assert.Equal(3,ExpeditionStrengthSnapshot.Rate(great,recommended,great));
            Assert.Equal(4,ExpeditionStrengthSnapshot.Rate(great*2,recommended,great));
        }
    }

    [Fact]
    public void ActualUnitMirrorGrowthSkillsAndPublishedAttributeRateContribute()
    {
        var env = new CatalogEnvironment();
        var units = AlphaPlayableUnitCatalog.LoadFromContentRoot(env.ContentRootPath);
        var parameters = new NativeUnitParameterCalculator(units,UnitRankUpCatalog.LoadFromContentRoot(env.ContentRootPath,units),
            UnitPromotionCatalog.LoadFromContentRoot(env.ContentRootPath,units));
        var skills = UnitSkillLevelUpCatalog.LoadFromContentRoot(env.ContentRootPath,units);
        var equipment = new EquipmentProtocolProjection(new EquipmentCatalogService(env,new ResourceCatalog(env,
            Options.Create(new ResourceCatalogOptions()),NullLogger<ResourceCatalog>.Instance)),
            EquipmentProgressionCatalog.LoadFromContentRoot(env.ContentRootPath));
        var unit = new PlayerUnitRecord(101,DateTimeOffset.UnixEpoch,50,0,2,4,2,false,0,0);
        var noGear = ExpeditionStrengthSnapshot.Calculate(1,unit,[],[],5,parameters,skills,equipment);
        Assert.Equal(4380,noGear.Strength);
        var learned = new PlayerUnitSkillRecord[] { new(101,0,1,400010101,5),new(101,0,2,100010101,7),new(101,0,3,TestCatalogLookup.RankPassive(101),9) };
        var mirror = new PlayerEquipmentRecord(1,11001,0,40,0,4,DateTimeOffset.UnixEpoch);
        var row = equipment.Build(mirror);
        long mirrorPower = (long)MathF.Floor(int.Parse(row["additional_parameters"]!["max_hp"]!.ToString())*0.1f) +
            int.Parse(row["additional_parameters"]!["attack"]!.ToString()) +
            10*row["skills"]!.AsArray().Sum(s=>int.Parse(s!["skill_level"]!.ToString()));
        var neutral = ExpeditionStrengthSnapshot.Calculate(1,unit,learned,[mirror],5,parameters,skills,equipment);
        Assert.Equal(4590+mirrorPower,neutral.Strength);
        var effective = ExpeditionStrengthSnapshot.Calculate(1,unit,learned,[mirror],1,parameters,skills,equipment);
        Assert.Equal(neutral.Strength*2,effective.Strength);
        Assert.Equal(neutral.Strength,effective.AttributeBonus);
        Assert.Equal(OpenScreenGameSettingsProjectionPolicy.AttributeAdditionValue,10_000);
        var enhanced = ExpeditionStrengthSnapshot.Calculate(1,unit,learned,[mirror with { Level=1 }],5,parameters,skills,equipment);
        Assert.True(neutral.Strength>enhanced.Strength);
        var bad = learned.Select(s=>s with { SkillId=99999 }).ToArray();
        Assert.Throws<InvalidDataException>(()=>ExpeditionStrengthSnapshot.Calculate(1,unit,bad,[],1,parameters,skills,equipment));
    }

    [Fact]
    public void NativePotentialViewUsesPartyLevelMaxRankContractSynonymsAndCurrentMirrorExtendCap()
    {
        var env = new CatalogEnvironment();
        var units = AlphaPlayableUnitCatalog.LoadFromContentRoot(env.ContentRootPath);
        var parameters = new NativeUnitParameterCalculator(units, UnitRankUpCatalog.LoadFromContentRoot(env.ContentRootPath, units),
            UnitPromotionCatalog.LoadFromContentRoot(env.ContentRootPath, units));
        var skills = UnitSkillLevelUpCatalog.LoadFromContentRoot(env.ContentRootPath, units);
        var progression = EquipmentProgressionCatalog.LoadFromContentRoot(env.ContentRootPath);
        var equipment = new EquipmentProtocolProjection(new EquipmentCatalogService(env, new ResourceCatalog(env,
            Options.Create(new ResourceCatalogOptions()), NullLogger<ResourceCatalog>.Instance)), progression);
        var synonyms = new RecoveredSynonymCatalog(JsonNode.Parse(File.ReadAllText(Path.Combine(env.ContentRootPath,
            "Content", RecoveredSynonymCatalog.FileName)))!.AsObject());
        var unit = new PlayerUnitRecord(101, DateTimeOffset.UnixEpoch, 1, 0, 0, 1, 0, false, 0, 0);
        var mirror = new PlayerEquipmentRecord(1, 11001, 0, 1, 0, 0, DateTimeOffset.UnixEpoch);
        Assert.Equal(2970, synonyms.SlotLevel(99).Strength);
        // Native float32: each of four default slots contributes HP23760 and attack594.
        var expectedUnit = unit with { Level = 80, UnitRank = 5, PromotionLevel = 15, SynonymMaxHp = 95040, SynonymAttack = 2376 };
        var expectedSkills = new PlayerUnitSkillRecord[] { new(101,0,1,400010101,10), new(101,0,2,100010101,15), new(101,0,3,TestCatalogLookup.RankPassive(101),15) };
        var cap = progression.FindExtendStep(11001, 0)!.LevelLimit;
        var expected = ExpeditionStrengthSnapshot.Calculate(1, expectedUnit, expectedSkills, [mirror with { Level = cap }], 5, parameters, skills, equipment);
        var actual = ExpeditionStrengthSnapshot.Calculate(1, unit, [], [mirror], 5, parameters, skills, equipment, true, 80, synonyms, progression);
        Assert.Equal(expected, actual);
        Assert.Equal(1, unit.Level);
        Assert.Equal(1, mirror.Level);
        Assert.True(actual.Strength > ExpeditionStrengthSnapshot.Calculate(1, unit, [], [mirror], 5, parameters, skills, equipment).Strength);
    }

    private sealed class CatalogEnvironment : IHostEnvironment
    {
        public string EnvironmentName {get;set;} = "Testing";
        public string ApplicationName {get;set;} = "LostFlag.Server";
        public string ContentRootPath {get;set;} = Path.Combine(
            System.Environment.GetEnvironmentVariable("LOSTFLAG_TEST_REPOSITORY_PATH")!,"src","LostFlag.Server");
        public IFileProvider ContentRootFileProvider {get;set;} = new NullFileProvider();
    }
}
