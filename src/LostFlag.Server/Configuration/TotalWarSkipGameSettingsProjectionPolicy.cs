using System.Text.Json.Nodes;

namespace LostFlag.Server.Configuration;

public static class TotalWarSkipGameSettingsProjectionPolicy
{
    // Match the ten-run limit shown by the native total-war skip window.
    public const int LimitSkipNum = 10;

    public static JsonArray BuildGameSettings() => new(new JsonObject
    {
        ["id"] = "5003",
        ["key_category"] = "limit_skip_num_totalwar",
        ["key_id"] = "0",
        ["value"] = LimitSkipNum.ToString(System.Globalization.CultureInfo.InvariantCulture)
    });
}
