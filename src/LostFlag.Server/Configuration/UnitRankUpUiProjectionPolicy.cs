using System.Globalization;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;

namespace LostFlag.Server.Configuration;

/// <summary>
/// Public local-compatibility settings consumed by the native Rank/awakening
/// page. Values share the immutable server rule revision and are not presented
/// as recovered original-server dynamic configuration.
/// </summary>
public static class UnitRankUpUiProjectionPolicy
{
    public static JsonArray BuildGameSettings()
    {
        var settings = new JsonArray
        {
            BuildSetting(
                id: 4001,
                keyCategory: "unit_segment_item_id",
                keyId: 0,
                value: UnitRankUpCatalog.CommonMaterialItemId)
        };
        var id = 4002;
        foreach (var cost in UnitRankUpCatalog.GetLocalCostSchedule().OrderBy(entry => entry.Key))
        {
            settings.Add(
                BuildSetting(
                    id++,
                    keyCategory: "unit_rankup_item_num",
                    keyId: cost.Key,
                    value: cost.Value));
        }

        return settings;
    }

    private static JsonObject BuildSetting(
        int id,
        string keyCategory,
        int keyId,
        int value) =>
        new()
        {
            ["id"] = id.ToString(CultureInfo.InvariantCulture),
            ["key_category"] = keyCategory,
            ["key_id"] = keyId.ToString(CultureInfo.InvariantCulture),
            ["value"] = value.ToString(CultureInfo.InvariantCulture)
        };
}
