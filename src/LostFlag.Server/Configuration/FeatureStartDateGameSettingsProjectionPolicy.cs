using System.Globalization;
using System.Text.Json.Nodes;

namespace LostFlag.Server.Configuration;

/// <summary>
/// Publishes the <c>*_start_date</c> feature gates the client reads through
/// <c>TimeConversionHelper.IsBegan</c>.
/// </summary>
/// <remarks>
/// <para>
/// The client gate is not a boolean. <c>IsBegan(string startDateKey, int settingKeyId = -1)</c>
/// disassembles to:
/// </para>
/// <code>
/// v = GameSettings.Get(startDateKey, settingKeyId == -1 ? 0 : settingKeyId);
/// if (v == 0) return false;                                  // 0x23BF138  cbz w0
/// return DateTimeOffset.FromUnixTimeSeconds(v)
///        .DateTime.AddHours(9) &lt;= SystemData.NowServerJapanTime;
/// </code>
/// <para>
/// <c>GameSettings.Get</c> returns 0 for a key the server never published, so an absent key and a
/// key published as <c>0</c> are indistinguishable — both leave the feature closed. That is why
/// <see cref="AlwaysOpenUnixSeconds"/> is 1 and not 0.
/// </para>
/// <para>
/// The value is deliberately not tied to the compatibility clock. That clock tracks the midpoint of
/// whichever event window is active and therefore jumps between eras as events rotate; pinning a
/// gate to it would reopen the same crash the next time the window moves. One second past the Unix
/// epoch is earlier than every era the compatibility clock can land on, so the gate stays open
/// without anything to keep in sync.
/// </para>
/// <para>
/// A gate left absent reads back as 0 and keeps that entry point hidden. Publish only modes
/// explicitly enabled within the real-time gameplay window; the compatibility event clock
/// deliberately does not determine publication.
/// </para>
/// </remarks>
public static class FeatureStartDateGameSettingsProjectionPolicy
{
    /// <summary>
    /// Unix seconds published for a gate that should read as permanently open. Must stay non-zero:
    /// <c>IsBegan</c> treats 0 as "not published" and closes the feature.
    /// </summary>
    public const int AlwaysOpenUnixSeconds = 1;

    /// <summary>
    /// The first id of the block this fixture claims. Every projection writes into the one shared
    /// <c>game_settings</c> array and the client keys that array by id, so two settings sharing an
    /// id means one silently replaces the other on the device. 9701-9703 is the synonym slot block,
    /// so this fixture starts a fresh block at 9801.
    /// </summary>
    public const int FirstSettingId = 9801;

    /// <summary>
    /// Gate read by <c>TimeConversionHelper.IsDustBegan</c>. The equipment sell screen branches on
    /// it in <c>EquipmentViewListManager.SellDecideButton</c>: open instantiates
    /// <c>_sellDustWindowPrefab</c> (InspectorData+0x98), closed instantiates
    /// <c>_sellWindowPrefab</c> (+0x90). The official build only ever ships the former, so the
    /// closed branch instantiates a null prefab and the client drops to the fatal "return to title"
    /// dialog. Publishing this key restores the official path.
    /// </summary>
    private const string DustStartDateKey = "dust_start_date";

    public static JsonArray BuildGameSettings(
        GameplayPublicationOptions? publication = null,
        DateTimeOffset nowUtc = default,
        bool ruinStoreAvailable = false,
        bool tubeJadeAvailable = false)
    {
        // CharacterDetailsBasicInfoPage hides the voice button when this key is absent.
        // Playback eligibility remains controlled by the owned unit's contract/rank.
        var settings = new JsonArray(
            BuildSetting(FirstSettingId, DustStartDateKey, AlwaysOpenUnixSeconds),
            BuildSetting(FirstSettingId + 7, "voice_player_start_date", AlwaysOpenUnixSeconds),
            // The expedition shop hides the letter balance and substitutes the point icon
            // for letter prices until TimeConversionHelper.IsReijouBegan reads this gate.
            BuildSetting(FirstSettingId + 8, "reijou_start_date", AlwaysOpenUnixSeconds));
        if (publication?.IsPublished(GameplayMode.Ruin, nowUtc) == true && ruinStoreAvailable)
        {
            settings.Add(BuildSetting(FirstSettingId + 1, "ruin_start_date", AlwaysOpenUnixSeconds));
            // InventoryController.Start uses this separate gate for both the
            // treasure tab and its list request, even when treasure stock exists.
            settings.Add(BuildSetting(FirstSettingId + 4, "treasure_start_date", AlwaysOpenUnixSeconds));
            settings.Add(BuildSetting(FirstSettingId + 5, "synonym_start_date", AlwaysOpenUnixSeconds));
            settings.Add(BuildSetting(FirstSettingId + 6, "synonym_slot_reroll_start_date", AlwaysOpenUnixSeconds));
        }
        if (publication?.IsPublished(GameplayMode.Rescue, nowUtc) == true)
        {
            settings.Add(BuildSetting(FirstSettingId + 2, "rescue_start_date", AlwaysOpenUnixSeconds));
            settings.Add(BuildSetting(FirstSettingId + 3, "rescue_category_start_date", AlwaysOpenUnixSeconds));
            // IsRuinRescueBegan passes category 3 to GameSettings.Get; the legacy
            // category-zero row does not open the native ruin request button.
            if (publication.EnableRescueRuin && ruinStoreAvailable &&
                publication.IsPublished(GameplayMode.Ruin, nowUtc))
                settings.Add(BuildSetting(FirstSettingId + 10, "rescue_category_start_date",
                    AlwaysOpenUnixSeconds, 3));
        }
        // The native shop toggle has a separate gate from the Master category dates.
        // The caller resolves the real activation time and account scope first.
        if (tubeJadeAvailable)
            settings.Add(BuildSetting(FirstSettingId + 9, "gacha_reduction_point_start_date", AlwaysOpenUnixSeconds));
        return settings;
    }

    private static JsonObject BuildSetting(int id, string keyCategory, int value, int keyId = 0) => new()
    {
        ["id"] = id.ToString(CultureInfo.InvariantCulture),
        ["key_category"] = keyCategory,
        ["key_id"] = keyId.ToString(CultureInfo.InvariantCulture),
        ["value"] = value.ToString(CultureInfo.InvariantCulture)
    };
}
