using System.Globalization;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class SpecializedGameplayTotalWarRewardProjectionTests
{
    [Fact]
    public void HakuExperienceBonusIsReportedPerDeckAlongsideBaseExperience()
    {
        var result = SpecializedGameplayFlowService.ProjectTotalWarCommitRewards(
            new (int, int, int, JsonArray)[] { (42, 1, 50, new()), (42, 1, 50, new()), (43, 2, 70, new()) },
            new Dictionary<int, int> { [1] = 100 });
        var details = result.Details.OfType<JsonObject>().ToDictionary(row => Text(row, "deck_id"));
        Assert.Equal("100", Text(details["1"], "unit_exp"));
        Assert.Equal("100", Text(details["1"], "boost_unit_exp"));
        Assert.Equal("70", Text(details["2"], "unit_exp"));
        Assert.Equal("0", Text(details["2"], "boost_unit_exp"));
    }

    [Fact]
    public void SkipRewardsAggregateStagesDeckExperienceAndPieceGeneratorAmounts()
    {
        var batches = new (int StageId, int DeckId, int UnitExp, JsonArray Rewards)[]
        {
            (42, 1, 50, new JsonArray(Item(1031, 94, 3, 1), Item(11012, 501014, 1))),
            (43, 2, 70, new JsonArray(Item(1031, 94, 5), Item(11012, 201011, 1))),
            (42, 1, 50, new JsonArray(Item(1031, 94, 4, 2), Item(11012, 501014, 1))),
            (43, 2, 70, new JsonArray(Item(1031, 94, 5), Item(1031, 94, 2, rewardType: 1)))
        };

        var result = SpecializedGameplayFlowService.ProjectTotalWarCommitRewards(batches);
        var stageRows = result.ByStage.OfType<JsonObject>().ToDictionary(row => Text(row, "stage_id"));
        Assert.Equal(2, stageRows.Count);
        var stage42 = stageRows["42"]["rewards"]!.AsArray();
        var stage43 = stageRows["43"]["rewards"]!.AsArray();
        Assert.Equal("7", Text(FindItem(stage42, 1031, 94), "any_num"));
        Assert.Equal("3", Text(FindItem(stage42, 1031, 94), "added_num"));
        Assert.Equal("10", Text(FindItem(stage43, 1031, 94), "any_num"));
        Assert.Equal("17", Text(FindItem(result.Rewards, 1031, 94), "any_num"));
        Assert.Equal("2", Text(FindItem(result.Rewards, 1031, 94, 1), "any_num"));
        var pieces = result.Rewards.OfType<JsonObject>().Where(row => Text(row, "any_type") == "11012").ToArray();
        Assert.Equal(2, pieces.Length);
        Assert.Equal("2", Text(FindItem(result.Rewards, 11012, 501014), "any_num"));
        Assert.Equal("1", Text(FindItem(result.Rewards, 11012, 201011), "any_num"));
        Assert.All(result.Rewards.OfType<JsonObject>(), row => Assert.Equal(5, row.Count));

        var nativeDeckExperience = result.Details.OfType<JsonObject>().ToDictionary(
            row => int.Parse(Text(row, "deck_id"), CultureInfo.InvariantCulture),
            row => int.Parse(Text(row, "unit_exp"), CultureInfo.InvariantCulture));
        Assert.Equal(100, nativeDeckExperience[1]);
        Assert.Equal(140, nativeDeckExperience[2]);
        Assert.Equal("3", Text(batches[0].Rewards[0]!.AsObject(), "any_num"));
        Assert.NotSame(result.Rewards[0], stage42[0]);
    }

    [Fact]
    public void ADeckUsedByMoreThanOneStageStillHasOneNativeExperienceDictionaryEntry()
    {
        var result = SpecializedGameplayFlowService.ProjectTotalWarCommitRewards(
            new (int, int, int, JsonArray)[] { (42, 1, 50, new()), (43, 1, 70, new()) });
        Assert.Equal(2, result.ByStage.Count);
        var detail = Assert.Single(result.Details.OfType<JsonObject>());
        Assert.Equal("1", Text(detail, "deck_id"));
        Assert.Equal("120", Text(detail, "unit_exp"));
        Assert.Empty(result.Rewards);
    }

    private static JsonObject Item(int type, long id, long count, long added = 0, int rewardType = 0) => new()
    {
        ["any_type"] = type.ToString(CultureInfo.InvariantCulture),
        ["any_id"] = id.ToString(CultureInfo.InvariantCulture),
        ["any_num"] = count.ToString(CultureInfo.InvariantCulture),
        ["added_num"] = added.ToString(CultureInfo.InvariantCulture),
        ["reward_type"] = rewardType.ToString(CultureInfo.InvariantCulture)
    };

    private static JsonObject FindItem(JsonArray items, int type, long id, int rewardType = 0) =>
        Assert.Single(items.OfType<JsonObject>(), row =>
            Text(row, "any_type") == type.ToString(CultureInfo.InvariantCulture) &&
            Text(row, "any_id") == id.ToString(CultureInfo.InvariantCulture) &&
            Text(row, "reward_type") == rewardType.ToString(CultureInfo.InvariantCulture));

    private static string Text(JsonObject row, string name) => row[name]!.GetValue<string>();
}
