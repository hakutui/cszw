using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class RescueBalanceProjectionTests
{
    [Fact]
    public void NativeRefreshPreservesOtherUpdatesAndClonesTheProfile()
    {
        var profile = new JsonObject { ["rescue_point"] = "100" };
        var response = new JsonObject
        {
            ["rewards"] = new JsonArray(),
            ["updated_user_data"] = new JsonObject
            {
                ["user_status"] = new JsonObject { ["user_id"] = "1" },
                ["user_rescue_status"] = new JsonObject { ["rescue_point"] = "0" }
            }
        };

        RescueFlowService.ProjectProfile(response, profile);
        profile["rescue_point"] = "50";

        Assert.Equal("100", response["user_rescue_status"]!["rescue_point"]!.GetValue<string>());
        Assert.Equal("100", response["updated_user_data"]!["user_rescue_status"]!["rescue_point"]!.GetValue<string>());
        Assert.Equal("1", response["updated_user_data"]!["user_status"]!["user_id"]!.GetValue<string>());
        Assert.Empty(response["rewards"]!.AsArray());
    }
}
