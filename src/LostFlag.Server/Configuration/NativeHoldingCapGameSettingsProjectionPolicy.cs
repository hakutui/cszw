using System.Globalization;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;

namespace LostFlag.Server.Configuration;

/// <summary>
/// Local holding-cap defaults. The original-server values were not recovered.
/// A missing key reads as 0 on the client, which zeroes the shop purchasable count.
/// </summary>
public static class NativeHoldingCapGameSettingsProjectionPolicy
{
    public const string LocalRuleRevision = "lostflag-native-holding-cap-game-settings-local/v1";
    public const long MaxNumAmount = 99_999_999;
    public const long MaxNumOrdinaryCoin = 999_999_999;
    public const long MaxNumPointCurrency = 99_999_999;
    public const long MaxNumStackableItem = 9_999_999;
    public const int MaxNumSpecializedPiece = 3000;
    // User-approved local compatibility cap; the original server cap was not recovered.
    public const long MaxNumRaidBattleTicket = 9_999;
    public const long MaxNumTreasure = 9_999;
    public const long MaxNumEquipment = 3_000;
    public const long MaxNumReinforcement = 99_999;
    public const long MaxNumEquipmentInWarehouse = 9_999;
    public const long WarehouseNum = 1;
    public const long MaxNumPresent = 9_999;
    public const long PresentBoxFreeSlotWarningThreshold = 100;
    public const long UnitExchangeItemNum = 1;
    public static int DailyResetTimeSeconds => GameBusinessCalendar.DailyResetTimeSeconds;
    public const int DailyResetTimeSettingId = 3100;
    public const string DailyResetTimeKeyCategory = "daily_reset_time";
    public const long MaxViewValue = int.MaxValue;

    public static IReadOnlyList<string> PublishedKeyCategories { get; } = new[]
    {
        "max_num_amount", "max_num_ordinary_coin", "max_num_skill_point", "max_num_conquest_point",
        "max_num_event_point", "max_num_another_point", "max_num_gacha_reduction_point", "max_num_item",
        "max_num_raid_battle_ticket", "max_minigame_point", "max_num_raid_point", "max_num_raid_piece",
        "max_num_totalwar_point", "max_num_totalwar_piece", "max_num_rescue_point", "max_num_treasure",
        "max_num_dust", "max_num_equipment", "max_num_reinforcement", "max_num_present",
        "presentbox_free_slot_warning_threshold", "unit_exchange_item_num",
        "max_view_num_conquest_point", "max_num_view_gacha_reduction_point", "max_view_num_ornament",
        "max_view_num_equipment", "max_view_num_raid_point", "max_view_num_raid_piece", "max_view_num_dust",
        "max_view_num_ruin_point", "max_view_num_treasure", "max_view_num_totalwar_point", "max_view_totalwar_piece"
    };

    public static JsonArray BuildGameSettings() => new(
        // Client reader: ShopHelper.GetMaxValue any_type 1000/1001/1002; confirmed denominator.
        BuildSetting(9401, "max_num_amount", 0, MaxNumAmount),
        // Client reader: ShopHelper.GetMaxValue 1101; sell guard; confirmed.
        BuildSetting(9402, "max_num_ordinary_coin", 0, MaxNumOrdinaryCoin),
        // Client reader: ShopHelper.GetMaxValue 3201; confirmed.
        BuildSetting(9403, "max_num_skill_point", 0, MaxNumPointCurrency),
        // Client reader: ShopHelper.GetMaxValue 5000 / GetCostMaxValue; confirmed.
        BuildSetting(9404, "max_num_conquest_point", 0, MaxNumPointCurrency),
        // Client reader: ShopHelper.GetMaxValue 1030; confirmed.
        BuildSetting(9405, "max_num_event_point", 0, MaxNumPointCurrency),
        // Client reader: ShopHelper.GetMaxValue 1033; confirmed.
        BuildSetting(9406, "max_num_another_point", 0, MaxNumPointCurrency),
        // Client reader: ShopHelper.GetMaxValue 1050; confirmed.
        BuildSetting(9407, "max_num_gacha_reduction_point", 0, MaxNumPointCurrency),
        // Client reader: ShopHelper.GetMaxValue 2201/101/102/2601/2602; confirmed.
        BuildSetting(9408, "max_num_item", 0, MaxNumStackableItem),
        // Client reader: ShopHelper.GetMaxValue 2201 raid ticket; confirmed.
        BuildSetting(9409, "max_num_raid_battle_ticket", 0, MaxNumRaidBattleTicket),
        // Client reader: ShopHelper.GetMaxValue 6000; module not open, denominator only.
        BuildSetting(9410, "max_minigame_point", 0, MaxNumPointCurrency),
        // Client reader: ShopHelper.GetMaxValue 7001; module not open, denominator only.
        BuildSetting(9411, "max_num_raid_point", 0, MaxNumPointCurrency),
        // Client reader: ShopHelper.GetMaxValue 7011/7012; module not open, denominator only.
        BuildSetting(9412, "max_num_raid_piece", 0, MaxNumSpecializedPiece),
        // Client reader: ShopHelper.GetMaxValue 11001; module not open, denominator only.
        BuildSetting(9413, "max_num_totalwar_point", 0, MaxNumPointCurrency),
        // Client reader: ShopHelper.GetMaxValue 11011/11012; module not open, denominator only.
        BuildSetting(9414, "max_num_totalwar_piece", 0, MaxNumSpecializedPiece),
        // Client reader: ShopHelper.GetCostMaxValue; module not open, denominator only.
        BuildSetting(9415, "max_num_rescue_point", 0, MaxNumPointCurrency),
        // Client reader: ShopHelper.GetMaxValue 10201; denominator only.
        BuildSetting(9416, "max_num_treasure", 0, MaxNumTreasure),
        // Client reader: ShopHelper.GetMaxValue 9000; dust guard; dust is always 0 server-side.
        BuildSetting(9417, "max_num_dust", 0, MaxNumPointCurrency),
        // Client reader: EquipmentListBase and WarehouseInOutConfirmWindow; local display/guard value.
        BuildSetting(9421, "max_num_equipment", 0, MaxNumEquipment),
        // Client reader: ShopHelper.GetMaxValue 2501; local.
        BuildSetting(9422, "max_num_reinforcement", 0, MaxNumReinforcement),
        // Client reader: GachaMainController.CheckPresentBoxCapacity; local display value.
        BuildSetting(9431, "max_num_present", 0, MaxNumPresent),
        // Client reader: GachaMainController.CheckPresentBoxCapacity; local.
        BuildSetting(9432, "presentbox_free_slot_warning_threshold", 0, PresentBoxFreeSlotWarningThreshold),
        // Client reader: LoginBonusUtil.UpdateLoginBonusGetEffectNode; same value as segment amount.
        BuildSetting(9441, "unit_exchange_item_num", 0, UnitExchangeItemNum),
        // Client reader: display cap.
        BuildSetting(9501, "max_view_num_conquest_point", 0, MaxViewValue),
        // Client reader: display cap; literal is max_num_view_....
        BuildSetting(9502, "max_num_view_gacha_reduction_point", 0, MaxViewValue),
        // Client reader: display cap.
        BuildSetting(9503, "max_view_num_ornament", 0, MaxViewValue),
        // Client reader: display cap.
        BuildSetting(9504, "max_view_num_equipment", 0, MaxViewValue),
        // Client reader: display cap.
        BuildSetting(9505, "max_view_num_raid_point", 0, MaxViewValue),
        // Client reader: display cap.
        BuildSetting(9506, "max_view_num_raid_piece", 0, MaxViewValue),
        // Client reader: display cap.
        BuildSetting(9507, "max_view_num_dust", 0, MaxViewValue),
        // Client reader: display cap.
        BuildSetting(9508, "max_view_num_ruin_point", 0, MaxViewValue),
        // Client reader: display cap.
        BuildSetting(9509, "max_view_num_treasure", 0, MaxViewValue),
        // Client reader: display cap.
        BuildSetting(9510, "max_view_num_totalwar_point", 0, MaxViewValue),
        // Client reader: display cap; literal has no num_.
        BuildSetting(9511, "max_view_totalwar_piece", 0, MaxViewValue));

    public static JsonArray BuildDailyResetTimeSettings() => new(
        // Client reader: shop reset text, mission badge dateline, and home dateline; mirrors JST 05:00.
        BuildSetting(DailyResetTimeSettingId, DailyResetTimeKeyCategory, 0, DailyResetTimeSeconds));

    private static JsonObject BuildSetting(int id, string keyCategory, int keyId, long value) => new()
    {
        ["id"] = id.ToString(CultureInfo.InvariantCulture),
        ["key_category"] = keyCategory,
        ["key_id"] = keyId.ToString(CultureInfo.InvariantCulture),
        ["value"] = value.ToString(CultureInfo.InvariantCulture)
    };
}
