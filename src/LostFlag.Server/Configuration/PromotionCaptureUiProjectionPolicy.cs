using System.Globalization;
using System.Text.Json.Nodes;

namespace LostFlag.Server.Configuration;

/// <summary>
/// Promotion UI settings shared by the capture and enabled progression runtimes.
/// The native client refuses to open the Promotion page until the episode in
/// this GameSettings row is complete. E01 is the only published, completed
/// local episode; this projection is not a recovered official unlock value.
/// </summary>
public static class PromotionCaptureUiProjectionPolicy
{
    public const int LocalUnlockEpisodeId = 10010001;

    public static JsonArray BuildGameSettings() =>
        new(
            new JsonObject
            {
                ["id"] = "1",
                ["key_category"] = "promotion_unlock_episode_id",
                ["key_id"] = "0",
                ["value"] = LocalUnlockEpisodeId.ToString(CultureInfo.InvariantCulture)
            },
            // Native ViewPromotionMaxOf selects rows whose key_id is at most the
            // unit's promotion level. No matching row leaves the second artwork locked.
            new JsonObject
            {
                ["id"] = "4006",
                ["key_category"] = "unit_view_change_level",
                ["key_id"] = "5",
                ["value"] = "1"
            });
}
