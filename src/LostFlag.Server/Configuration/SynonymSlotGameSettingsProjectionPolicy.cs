using System.Globalization;
using System.Text.Json.Nodes;

namespace LostFlag.Server.Configuration;

/// <summary>
/// Publishes the three <c>game_settings</c> keys the synonym slot screens read before they let
/// the player unlock, level up or reroll a slot.
/// </summary>
/// <remarks>
/// <para>
/// The client's synonym slot helper asks for each item id separately and then looks the returned
/// id up in the player's inventory to render the "you hold N" counter and to grey out the button,
/// so all three keys have to be present — omitting one leaves that button permanently disabled
/// even though the server would accept the request.
/// </para>
/// <para>
/// The recovered Master snapshot carries the costs (<c>slots.unlock_cost</c>,
/// <c>slot_levels.cost</c>, <c>slots.reroll_cost</c>) but not the item they are paid in, because
/// the official title keeps that pairing in the server-side settings array rather than in a Master
/// table. The two ids below are the only 二つ名 items in the 1285-row Master items table, and their
/// official descriptions name the operation they belong to.
/// </para>
/// </remarks>
public static class SynonymSlotGameSettingsProjectionPolicy
{
    /// <summary>誉の器 — Master/items describes it as opening a 二つ名 slot.</summary>
    public const int SlotUnlockItemId = 21000001;

    /// <summary>誉の験 — Master/items describes it as strengthening a 二つ名 slot.</summary>
    public const int SlotLevelUpItemId = 21000002;

    /// <summary>
    /// Reroll is charged in the same item as a level up. This is the one inference in this
    /// fixture: Master/items has exactly two 二つ名 items across all 1285 rows, so there is no
    /// third candidate for the reroll currency.
    /// </summary>
    public const int SlotRerollItemId = SlotLevelUpItemId;

    /// <summary>
    /// The first id of the block this fixture claims. Every server projection writes into the one
    /// shared <c>game_settings</c> array, and the client keys that array by id — two settings
    /// sharing an id means one of them silently replaces the other on the device. 9601-9611 is
    /// already the Koi-Koi block, so this fixture starts a fresh block at 9701.
    /// </summary>
    public const int FirstSettingId = 9701;

    public static JsonArray BuildGameSettings() =>
        new(
            BuildSetting(id: FirstSettingId, keyCategory: "synonym_slot_unlock_item_id", value: SlotUnlockItemId),
            BuildSetting(id: FirstSettingId + 1, keyCategory: "synonym_slot_level_up_item_id", value: SlotLevelUpItemId),
            BuildSetting(id: FirstSettingId + 2, keyCategory: "synonym_slot_reroll_item_id", value: SlotRerollItemId));

    private static JsonObject BuildSetting(int id, string keyCategory, int value) =>
        new()
        {
            ["id"] = id.ToString(CultureInfo.InvariantCulture),
            ["key_category"] = keyCategory,
            ["key_id"] = "0",
            ["value"] = value.ToString(CultureInfo.InvariantCulture)
        };
}
