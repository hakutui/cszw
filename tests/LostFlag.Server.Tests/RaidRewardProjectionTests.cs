using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class RaidRewardProjectionTests
{
    [Fact]
    public void PieceOnlyDropsRemainVisibleWithTheirFrozenGeneratorIdsAndMultiplicity()
    {
        var phase = new JsonObject { ["generators"] = new JsonArray(100101, 100101, 100102, 100103) };
        var before = phase.ToJsonString();
        var result = SpecializedGameplayFlowService.ProjectRaidPieceRewards(phase);
        Assert.Equal(new[] { "100101", "100101", "100102", "100103" },
            result.Select(row => row!["any_id"]!.ToString()));
        Assert.All(result.OfType<JsonObject>(), row =>
        {
            Assert.Equal("50", row["reward_type"]!.ToString());
            Assert.Equal("7012", row["any_type"]!.ToString());
            Assert.Equal("1", row["any_num"]!.ToString());
            Assert.Equal("0", row["added_num"]!.ToString());
            Assert.Equal("0", row["is_boost_skill_base"]!.ToString());
            Assert.Equal("0", row["is_hidden"]!.ToString());
        });
        Assert.Equal(before, phase.ToJsonString());
    }

    [Fact]
    public void NoPieceRollsDoNotInventDisplayRewards() =>
        Assert.Empty(SpecializedGameplayFlowService.ProjectRaidPieceRewards(
            new JsonObject { ["generators"] = new JsonArray() }));

    [Fact]
    public void EqualAssetsKeepDisplayableSourcesAndSeparateSkillPointSummary()
    {
        var phase = new JsonObject { ["ordinary_coin"] = 10000, ["skill_point"] = 30 };
        var granted = new JsonArray(Item("1101", "0", "10025"), Item("3201", "0", "37"),
            Item("2201", "4000101", "3"), Item("2202", "1700000001", "1"));
        var before = granted.ToJsonString();

        var result = SpecializedGameplayFlowService.ProjectRaidPhaseRewards(phase, granted);

        Assert.Equal(5, result.Count);
        foreach (var source in granted.OfType<JsonObject>())
            Assert.Equal(long.Parse(source["any_num"]!.ToString()) -
                (source["any_type"]!.ToString() == "3201" ? 30 : 0), result.OfType<JsonObject>()
                .Where(row => row["any_type"]!.ToString() == source["any_type"]!.ToString() &&
                    row["any_id"]!.ToString() == source["any_id"]!.ToString())
                .Sum(row => long.Parse(row["any_num"]!.ToString())));
        AssertItem(result, "1101", "0", "40", "10000");
        AssertItem(result, "1101", "0", "50", "25");
        Assert.DoesNotContain(result.OfType<JsonObject>(), row =>
            row["any_type"]!.ToString() == "3201" && row["reward_type"]!.ToString() == "40");
        AssertItem(result, "3201", "0", "50", "7");
        AssertItem(result, "2201", "4000101", "50", "3");
        AssertItem(result, "2202", "1700000001", "50", "1");
        Assert.Equal(before, granted.ToJsonString());
        Assert.All(result.OfType<JsonObject>(), row => Assert.Equal("0", row["added_num"]!.ToString()));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(12)]
    public void SkillPointOnlyCompletionDoesNotTriggerAnEmptyNativeClaimWindow(int phases)
    {
        var phase = new JsonObject { ["ordinary_coin"] = 0, ["skill_point"] = 40 };
        var granted = new JsonArray(Item("3201", "0", "40"));
        var before = granted.ToJsonString();
        for (var index = 0; index < phases; index++)
            Assert.Empty(SpecializedGameplayFlowService.ProjectRaidPhaseRewards(phase, granted));
        Assert.Equal(before, granted.ToJsonString());
    }

    [Fact]
    public void ZeroCompletionAmountsLeaveOnlyDropsAndDoNotInventSkillBonuses()
    {
        var result = SpecializedGameplayFlowService.ProjectRaidPhaseRewards(
            new JsonObject { ["ordinary_coin"] = 0, ["skill_point"] = 0 },
            new JsonArray(Item("3201", "0", "5")));
        AssertItem(result, "3201", "0", "50", "5");
        Assert.Single(result);
    }

    private static JsonObject Item(string type, string id, string count) => new()
    {
        ["reward_type"] = "50", ["any_type"] = type, ["any_id"] = id, ["any_num"] = count,
        ["added_num"] = "0", ["is_boost_skill_base"] = "0", ["is_hidden"] = "0"
    };

    private static void AssertItem(JsonArray items, string type, string id, string category, string count)
    {
        var row = Assert.Single(items.OfType<JsonObject>(), row => row["any_type"]!.ToString() == type &&
            row["any_id"]!.ToString() == id && row["reward_type"]!.ToString() == category);
        Assert.Equal(count, row["any_num"]!.ToString());
    }
}
