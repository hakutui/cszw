using LostFlag.Server.Storage;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class RecoveredEventPointCatalogTests
{
    [Fact]
    public void LoadKeepsAll63BaseStagePointRules()
    {
        var catalog = RecoveredEventPointCatalog.Load(FindCatalogPath());

        Assert.Equal(63, catalog.Rules.Count);
        Assert.Equal([15, 22, 26, 22, 26], new[]
        {
            Require(catalog, 5001101).BaseEventPoint,
            Require(catalog, 5002101).BaseEventPoint,
            Require(catalog, 5003101).BaseEventPoint,
            Require(catalog, 5004101).BaseEventPoint,
            Require(catalog, 5005101).BaseEventPoint
        });
        Assert.Equal([15, 9, 15, 9, 15], catalog.Rules
            .GroupBy(rule => rule.EventGroupId)
            .OrderBy(group => group.Key)
            .Select(group => group.Count()));
        var first = Require(catalog, 5001101);
        Assert.Equal(42, first.RewardUserExperience);
        Assert.Equal(1000, first.FirstClearRewardUserExperience);
        Assert.Equal(40, first.RewardUnitExperience);
        Assert.Equal(10, first.RewardSkillPoint);
        var fourth = Require(catalog, 5001104);
        Assert.Equal(20, fourth.BaseEventPoint);
        Assert.Equal(58, fourth.RewardUserExperience);
        Assert.Equal(1000, fourth.FirstClearRewardUserExperience);
        Assert.Equal(52, fourth.RewardUnitExperience);
        Assert.Equal(10, fourth.RewardSkillPoint);
        var fifth = Require(catalog, 5001105);
        Assert.Equal(20, fifth.BaseEventPoint);
        Assert.Equal(63, fifth.RewardUserExperience);
        Assert.Equal(1000, fifth.FirstClearRewardUserExperience);
        Assert.Equal(56, fifth.RewardUnitExperience);
        Assert.Equal(10, fifth.RewardSkillPoint);
        var last = Require(catalog, 5005115);
        Assert.Equal(126, last.RewardUserExperience);
        Assert.Equal(126, last.RewardUnitExperience);
        Assert.Equal(10, last.RewardSkillPoint);
    }

    private static RecoveredEventPointRule Require(
        RecoveredEventPointCatalog catalog,
        int stageId)
    {
        Assert.True(catalog.TryGetStage(stageId, out var rule));
        return Assert.IsType<RecoveredEventPointRule>(rule);
    }

    private static string FindCatalogPath()
    {
        foreach (var startingDirectory in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            for (var directory = new DirectoryInfo(startingDirectory); directory is not null; directory = directory.Parent)
            {
                foreach (var candidate in new[]
                         {
                             Path.Combine(directory.FullName, "Content", RecoveredEventPointCatalog.FileName),
                             Path.Combine(directory.FullName, "src", "LostFlag.Server", "Content", RecoveredEventPointCatalog.FileName)
                         })
                {
                    if (File.Exists(candidate))
                    {
                        return candidate;
                    }
                }
            }
        }

        throw new FileNotFoundException($"Could not find {RecoveredEventPointCatalog.FileName}.");
    }
}
