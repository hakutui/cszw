using System.Globalization;
using System.Text.Json.Nodes;

namespace LostFlag.Server.Configuration;

/// <summary>Native client settings. Multipliers and skip reward restore archived
/// game rules, not a recovered official settings dump. Rates are direct integer
/// multipliers indexed by difficulty (1..3).</summary>
public static class KoikoiGameSettingsProjectionPolicy
{
    public const string LocalRuleRevision = "lostflag-koikoi-native-economy/v2";
    public const int InitPoint = 30;
    public const int VictoryBonusPoint = 30;
    public const int IsDebtEnabledUser = 0;
    // Preserve the player's zero floor; let the opponent carry a negative score
    // so the full winning hand and victory bonus survive settlement. This is
    // the compatible setting inferred from archived net-win and 90-point rules.
    public const int IsDebtEnabledRival = 1;
    public const long MaxDailyAmountMinigamePoint = 3_000;
    public const int ConsumeSkipItemNum = 1;
    public const int FixedWinSkipRewardPoint = 100;
    public const int LimitSkipNum = 10;
    public const int TutorialCompletedItemsAssortmentGroupId = 50001;

    public static int GetPointRate(int difficulty, bool isDuelist) => (difficulty, isDuelist) switch
    {
        (1, false) => 1, (2, false) => 5, (3, false) => 10,
        (1, true) => 5, (2, true) => 10, (3, true) => 25,
        _ => throw new ArgumentOutOfRangeException(nameof(difficulty))
    };

    public static IReadOnlyList<string> PublishedKeyCategories { get; } = new[]
    {
        "minigame_koikoi_init_point", "minigame_koikoi_adjust_base_point",
        "minigame_koikoi_point_rate", "minigame_koikoi_duelist_point_rate",
        "minigame_koikoi_is_debt_enabled_user", "minigame_koikoi_is_debt_enabled_rival",
        "max_daily_amount_minigame_point", "minigame_koikoi_consume_skip_item_num",
        "minigame_koikoi_fixed_win_skip_reward_point", "limit_skip_num_koikoi",
        "koikoi_tutorial_completed_items_assortment_group_id"
    };

    public static JsonArray BuildGameSettings()
    {
        var settings = new JsonArray(
            BuildSetting(9601, "minigame_koikoi_init_point", InitPoint),
            BuildSetting(9602, "minigame_koikoi_adjust_base_point", VictoryBonusPoint),
            BuildSetting(9605, "minigame_koikoi_is_debt_enabled_user", IsDebtEnabledUser),
            BuildSetting(9606, "minigame_koikoi_is_debt_enabled_rival", IsDebtEnabledRival),
            BuildSetting(9607, "max_daily_amount_minigame_point", MaxDailyAmountMinigamePoint),
            BuildSetting(9608, "minigame_koikoi_consume_skip_item_num", ConsumeSkipItemNum),
            BuildSetting(9609, "minigame_koikoi_fixed_win_skip_reward_point", FixedWinSkipRewardPoint),
            BuildSetting(9610, "limit_skip_num_koikoi", LimitSkipNum),
            BuildSetting(9611, "koikoi_tutorial_completed_items_assortment_group_id", TutorialCompletedItemsAssortmentGroupId));
        for (var difficulty = 1; difficulty <= 3; difficulty++)
        {
            settings.Add(BuildSetting(9611 + difficulty, "minigame_koikoi_point_rate", GetPointRate(difficulty, false), difficulty));
            settings.Add(BuildSetting(9614 + difficulty, "minigame_koikoi_duelist_point_rate", GetPointRate(difficulty, true), difficulty));
        }
        // Simulated match skip reads difficulty 1..3; fixed skip uses one ticket.
        settings.Add(BuildSetting(9618, "minigame_koikoi_consume_skip_item_num", ConsumeSkipItemNum, 1));
        settings.Add(BuildSetting(9619, "max_daily_amount_minigame_point", MaxDailyAmountMinigamePoint, 1));
        settings.Add(BuildSetting(9620, "minigame_koikoi_consume_skip_item_num", ConsumeSkipItemNum, 2));
        settings.Add(BuildSetting(9621, "minigame_koikoi_consume_skip_item_num", ConsumeSkipItemNum, 3));
        return settings;
    }

    private static JsonObject BuildSetting(int id, string keyCategory, long value, int keyId = 0) => new()
    {
        ["id"] = id.ToString(CultureInfo.InvariantCulture),
        ["key_category"] = keyCategory,
        ["key_id"] = keyId.ToString(CultureInfo.InvariantCulture),
        ["value"] = value.ToString(CultureInfo.InvariantCulture)
    };
}
