using LostFlag.Server.Application;
using LostFlag.Server.Storage;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class StarterSkillMaxStepTests
{
    [Fact]
    public void StarterSkillMaxStepIsContractLevelZeroBaseline()
    {
        Assert.Equal(2, CompatibilityPlayerDefaults.StarterSkillMaxStep);
    }

    [Fact]
    public void StarterUnitsUseTheStarterSkillMaxStepAndPromotionLevel()
    {
        var units = CompatibilityPlayerDefaults.CreateStarterUnits(DateTimeOffset.UtcNow);

        Assert.Equal(2, units.Count);
        Assert.All(units, unit =>
        {
            Assert.Equal(CompatibilityPlayerDefaults.StarterSkillMaxStep, unit.SkillMaxStep);
            Assert.Equal(CompatibilityPlayerDefaults.StarterPromotionLevel, unit.PromotionLevel);
        });
    }

    [Fact]
    public void PromotionCatalogMatchesStarterBaselineAndLevelFiveSwitch()
    {
        var playable = AlphaPlayableUnitCatalog.LoadFromContentRoot(ServerContentRoot);
        var catalog = UnitPromotionCatalog.LoadFromContentRoot(ServerContentRoot, playable);

        Assert.All(catalog.Units, unit =>
        {
            Assert.Equal(CompatibilityPlayerDefaults.StarterSkillMaxStep, unit.BaselineSkillMaxStep);
            Assert.All(unit.Transitions, transition =>
                Assert.Equal(
                    transition.AfterPromotionLevel < SkillMaxStepThreeSwitchLevel ? 2 : 3,
                    transition.SkillMaxStep));
        });
    }

    [Fact]
    public void NewUnitInsertSourcesUseTheStarterParameter()
    {
        var gacha = File.ReadAllText(Path.Combine(
            FindProjectRoot(), "src", "LostFlag.Server", "Storage", "PostgresNormalGachaAlphaStore.cs"));
        var reward = File.ReadAllText(Path.Combine(
            FindProjectRoot(), "src", "LostFlag.Server", "Storage", "PostgresLaunchEventStoryRewardStore.cs"));

        Assert.DoesNotMatch(@"\b1,\s*3,\s*FALSE\b", gacha);
        Assert.DoesNotMatch(@"\b1,\s*3,\s*FALSE\b", reward);
        Assert.Contains("@skill_max_step", gacha, StringComparison.Ordinal);
        Assert.Contains("@skill_max_step", reward, StringComparison.Ordinal);
    }

    private const int SkillMaxStepThreeSwitchLevel = 5;

    private static string ServerContentRoot =>
        Path.Combine(FindProjectRoot(), "src", "LostFlag.Server");

    private static string FindProjectRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory);
             directory is not null;
             directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "LostFlag.sln")) ||
                Directory.Exists(Path.Combine(directory.FullName, "src", "LostFlag.Server")))
            {
                return directory.FullName;
            }
        }

        throw new DirectoryNotFoundException("Could not locate the Lost Flag project root.");
    }
}
