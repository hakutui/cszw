using LostFlag.Server.Application;
using LostFlag.Server.Storage;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class FriendGameSettingsProjectionTests
{
    [Fact]
    public void PublishesNativeKeysFromTheSameInjectedLocalLimits()
    {
        var settings = FriendGameSettingsProjection.Build(new(7, 3, 4, 5, 2), new(9, 11));
        Assert.Equal(new[] { "max_friend_num_total_value", "max_friend_requested_num", "max_friend_black_list_num", "max_nice_sent_num", "friend_start_date", "mercenary_reward_display_max_count" },
            settings.Select(setting => setting!["key_category"]!.GetValue<string>()));
        Assert.Equal(new[] { "7", "4", "5", "9", "1", "1000" }, settings.Select(setting => setting!["value"]!.GetValue<string>()));
        Assert.All(settings, setting => Assert.Equal("0", setting!["key_id"]!.GetValue<string>()));
        Assert.Equal(6, settings.Select(setting => setting!["id"]!.GetValue<string>()).Distinct().Count());
        Assert.Contains(settings, setting => setting!["id"]!.GetValue<string>() == "7004");
        Assert.Contains(settings, setting => setting!["id"]!.GetValue<string>() == "7005" &&
            setting["key_category"]!.GetValue<string>() == "friend_start_date" &&
            setting["value"]!.GetValue<string>() == "1");
        Assert.Equal("friend-social-limits-local/v1", FriendSocialLimits.Revision);
    }
}
