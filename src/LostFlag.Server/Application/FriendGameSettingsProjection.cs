using System.Globalization;
using System.Text.Json.Nodes;
using LostFlag.Server.Configuration;
using LostFlag.Server.Storage;

namespace LostFlag.Server.Application;

internal static class FriendGameSettingsProjection
{
    // Native setting keys with explicitly local operating values, not recovered Master values.
    public static JsonArray Build(FriendSocialLimits limits, FriendNiceRules niceRules) => new(
        Setting(7001, "max_friend_num_total_value", limits.MaxFriends),
        Setting(7002, "max_friend_requested_num", limits.MaxIncomingRequests),
        Setting(7003, "max_friend_black_list_num", limits.MaxBlacklisted),
        // Client reader: FriendGoodButton.GoodSend; server enforces DailyTargetLimit in PostgresFriendSocialStore.Nice.
        Setting(7004, "max_nice_sent_num", niceRules.DailyTargetLimit),
        // HomeController hides the friend/mercenary entry when IsFriendBegan reads an absent or zero date.
        Setting(7005, "friend_start_date", FeatureStartDateGameSettingsProjectionPolicy.AlwaysOpenUnixSeconds),
        // GuestUnitReceiveRewardPanel passes this limit to ThousandSeparator.
        // Missing settings default to zero, rendering every positive count as "0+".
        Setting(7006, "mercenary_reward_display_max_count", MercenaryRewardPolicy.ClaimBatchSize));

    private static JsonObject Setting(int id, string key, int value) => new()
    {
        ["id"] = id.ToString(CultureInfo.InvariantCulture),
        ["key_category"] = key,
        ["key_id"] = "0",
        ["value"] = value.ToString(CultureInfo.InvariantCulture)
    };
}
