using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class HomeReleasedStageIdsTests
{
    [Fact]
    public void ReleasedStageIdsMatchUserStagesInAscendingOrder()
    {
        var userStages = new JsonArray(
            new JsonObject { ["stage_id"] = "110110101" },
            new JsonObject { ["stage_id"] = "110110102" });

        var released = StartupFlowService.BuildReleasedStageIds(userStages);

        Assert.Equal(
            ["110110101", "110110102"],
            released.Select(node => node!.GetValue<string>()));
    }

    [Fact]
    public void EmptyUserStagesProduceAnEmptyArray()
    {
        var released = StartupFlowService.BuildReleasedStageIds(new JsonArray());

        Assert.NotNull(released);
        Assert.Empty(released);
    }

    [Fact]
    public void UnorderedDuplicateUserStagesProduceDistinctAscendingIds()
    {
        var userStages = new JsonArray(
            new JsonObject { ["stage_id"] = "110110102" },
            new JsonObject { ["stage_id"] = "110110101" },
            new JsonObject { ["stage_id"] = "110110102" });

        var released = StartupFlowService.BuildReleasedStageIds(userStages);

        Assert.Equal(
            ["110110101", "110110102"],
            released.Select(node => node!.GetValue<string>()));
    }
}
