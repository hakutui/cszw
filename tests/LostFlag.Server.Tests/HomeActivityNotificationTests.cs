using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class HomeActivityNotificationTests
{
    [Fact]
    public void NativeActivityTypesCarryCountsAndExplicitZeros()
    {
        var rows = NotificationProtocolProjection.BuildActivities(2, 3, 1,
            new Dictionary<int, int> { [102] = 0, [101] = 4 });
        Assert.Equal(new[] { "50", "60", "80", "90" }, rows.Select(row => row!["type"]!.ToString()));
        Assert.Equal(new[] { "2", "3", "4", "1" }, rows.Select(row => row!["data"]![0]!["count"]!.ToString()));
        Assert.Equal("101", rows[2]!["data"]![0]!["category"]!.ToString());
        Assert.Equal("0", rows[2]!["data"]![1]!["count"]!.ToString());
        Assert.All(NotificationProtocolProjection.BuildActivities(0, 0, 0, new Dictionary<int, int>()),
            row => Assert.Equal("0", row!["data"]![0]!["count"]!.ToString()));
    }

    [Theory]
    [InlineData("/api/user/home", true)]
    [InlineData("/api0000/user/preload", true)]
    [InlineData("/api0000/friend/friend_approval", true)]
    [InlineData("/api/mercenary/receive", true)]
    [InlineData("/api0000/ruin/exploration_get_reward", true)]
    [InlineData("/api/rescue/commit_rescue_result", true)]
    [InlineData("/api/quest/battle_start", false)]
    [InlineData("/api0000/user/login", false)]
    [InlineData(null, false)]
    public void RefreshesAuthenticatedActivityRoutes(string? path, bool expected) =>
        Assert.Equal(expected, HomeActivityNotificationService.ShouldRefresh(path));

    [Theory]
    [InlineData("0")]
    [InlineData("1")]
    public void RescueListPreservesTheNativeAvatarAndPromotionFields(string promotion)
    {
        var source = new JsonArray(new JsonObject
        {
            ["user_id"] = "123", ["user_name"] = "Requester", ["user_rank"] = "30",
            ["favorite_unit_id"] = "201", ["is_view_promotion"] = promotion
        });
        var info = Assert.Single(RescueFlowService.RequestUserInfos(source))!;
        Assert.Equal("201", info["favorite_unit_id"]!.ToString());
        Assert.Equal(promotion, info["is_view_promotion"]!.ToString());
        Assert.Equal("201", source[0]!["favorite_unit_id"]!.ToString());
    }
}
