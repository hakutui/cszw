using System.Globalization;
using System.Text.Json.Nodes;

namespace LostFlag.Server.Configuration;

public static class RaidSkipGameSettingsProjectionPolicy
{
    // Preserve the existing local server batch limit; this is not a recovered
    // original-server value. Native SetRaidParams reads this key and clamps the
    // selection against both ticket balances before enabling confirmation.
    public const int LimitSkipNum = 10;

    public static JsonArray BuildGameSettings() => new(new JsonObject
    {
        ["id"] = "5004",
        ["key_category"] = "limit_skip_num_raid",
        ["key_id"] = "0",
        ["value"] = LimitSkipNum.ToString(CultureInfo.InvariantCulture)
    });
}
