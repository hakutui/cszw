using System.Text.Json.Nodes;

namespace LostFlag.Server.Configuration;

/// <summary>
/// Local UI-enablement fixture for the isolated LF-P4K capture runtime.
/// These values let the native Rank page build its preview and submit its own
/// request. They are not a recovered server transaction or debit policy.
/// </summary>
public static class RankUpCaptureUiProjectionPolicy
{
    public const int CommonMaterialItemId = 2000001;

    public const int RankOnePreviewCost = 50;

    public static JsonArray BuildGameSettings() =>
        new(
            BuildSetting(
                id: 1,
                keyCategory: "unit_segment_item_id",
                keyId: 0,
                value: CommonMaterialItemId),
            BuildSetting(
                id: 2,
                keyCategory: "unit_rankup_item_num",
                keyId: 1,
                value: RankOnePreviewCost));

    private static JsonObject BuildSetting(
        int id,
        string keyCategory,
        int keyId,
        int value) =>
        new()
        {
            ["id"] = id.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["key_category"] = keyCategory,
            ["key_id"] = keyId.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["value"] = value.ToString(System.Globalization.CultureInfo.InvariantCulture)
        };
}
