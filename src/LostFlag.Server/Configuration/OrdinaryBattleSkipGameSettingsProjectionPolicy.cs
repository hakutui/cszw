using System.Globalization;
using System.Text.Json.Nodes;

namespace LostFlag.Server.Configuration;

/// <summary>
/// Local compatibility settings that keep the native ordinary-battle skip
/// control playable. The original numeric skip limit was not recovered, so
/// this v1 rule publishes a conservative local limit rather than presenting it
/// as original-server configuration.
/// </summary>
public static class OrdinaryBattleSkipGameSettingsProjectionPolicy
{
    public const string LocalRuleRevision = "lostflag-ordinary-battle-skip-local/v1";

    public const int SkipTicketItemId = 30000006;

    public const int LimitSkipNum = 10;

    public static JsonArray BuildGameSettings() =>
        new(
            BuildSetting(
                id: 5001,
                keyCategory: "skip_ticket_item_id",
                value: SkipTicketItemId),
            BuildSetting(
                id: 5002,
                keyCategory: "limit_skip_num",
                value: LimitSkipNum));

    private static JsonObject BuildSetting(
        int id,
        string keyCategory,
        int value) =>
        new()
        {
            ["id"] = id.ToString(CultureInfo.InvariantCulture),
            ["key_category"] = keyCategory,
            ["key_id"] = "0",
            ["value"] = value.ToString(CultureInfo.InvariantCulture)
        };
}
