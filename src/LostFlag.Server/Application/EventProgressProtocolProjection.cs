using System.Globalization;
using System.Text.Json.Nodes;
using LostFlag.Server.Storage;

namespace LostFlag.Server.Application;

internal static class EventProgressProtocolProjection
{
    // The recovered client ignores status when materializing UserEventData.
    // PublicBeta uses 1 as its explicit local "joined/active" compatibility state.
    public const string ActiveCompatibilityStatus = "1";

    public static JsonObject BuildUserEvent(PlayerEventProgressState progress) =>
        new()
        {
            ["event_group_id"] = progress.EventGroupId.ToString(CultureInfo.InvariantCulture),
            ["status"] = ActiveCompatibilityStatus,
            ["event_point"] = progress.EventPoint.ToString(CultureInfo.InvariantCulture),
            ["total_event_point"] = progress.TotalEventPoint.ToString(CultureInfo.InvariantCulture)
        };

    public static JsonArray BuildUserEvents(IEnumerable<PlayerEventProgressState> progress) =>
        new(progress
            .OrderBy(item => item.EventGroupId)
            .Select(item => (JsonNode?)BuildUserEvent(item))
            .ToArray());

    public static JsonObject BuildExtendedRewards(BattleEventPointSettlement settlement) =>
        new()
        {
            ["event_point"] = new JsonObject
            {
                ["stage_reward"] = settlement.BaseReward.ToString(CultureInfo.InvariantCulture),
                ["time_reward"] = "0",
                ["campaign_reward"] = "0",
                ["effective_reward"] = settlement.BonusReward.ToString(CultureInfo.InvariantCulture),
                ["is_discarded"] = "0"
            }
        };
}
