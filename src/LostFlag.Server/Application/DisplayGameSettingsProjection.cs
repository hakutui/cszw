using System.Globalization;
using System.Text.Json.Nodes;

namespace LostFlag.Server.Application;

internal static class DisplayGameSettingsProjection
{
    // Local presentation capacities for native HUD formatting, not Master or reward limits.
    public static JsonArray Build() => new(
        Setting(9001, "max_view_num_amount"),
        Setting(9002, "max_view_num_ordinary_coin"),
        Setting(9003, "max_view_num_stamina"),
        Setting(9004, "max_view_num_skill_point"),
        Setting(9005, "max_view_num_strength"));

    private static JsonObject Setting(int id, string key) => new()
    {
        ["id"] = id.ToString(CultureInfo.InvariantCulture),
        ["key_category"] = key,
        ["key_id"] = "0",
        ["value"] = int.MaxValue.ToString(CultureInfo.InvariantCulture)
    };
}
