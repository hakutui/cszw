using System.Globalization;
using System.Text.Json.Nodes;

namespace LostFlag.Server.Configuration;

/// <summary>
/// Local native battle settings. The original-server values for the estimated
/// rows were not recovered; those rows are local defaults rather than claimed
/// original configuration.
/// </summary>
public static class NativeBattleGameSettingsProjectionPolicy
{
    public const string LocalRuleRevision = "lostflag-native-battle-game-settings-local/v2";

    public const int SkillGageChargeSpeedMilliseconds = 6000;
    public const int WeaknessAttributeAddDamageUpBasisPoints = 15000;
    public const int WeaknessAttributeTakenDamageDownBasisPoints = 5000;
    // Extension ceiling, not the initial gauge size (native battle starts at 10).
    // Native effect 36 clamps currentMax + bonus against this setting; publishing
    // 10 suppresses every increase, including Hakuoro's +5. The original-server
    // ceiling was not recovered: 100 is a local compatibility limit that allows
    // character/mirror bonuses to stack, rather than a claim of original balance.
    public const int MaxNumSkillGage = 100;
    // Shared native raid / total-war editor reads this independently of the board.
    public const int KaleidoscopeInitialMaxCost = 30;
    public const int BossKillerSkillWaitTimeSeconds = 1;
    public const int BattleSeLimit = 10;
    public const int LoseUseStaminaIdNormal = 1;
    public const int LoseUseStaminaIdCampaign = 2;
    public const int LoseUseStaminaValue = 0;
    public const int StaminaAutoRecoveryIntervalSeconds = 180;
    public const int StaminaAutoRecoveryValue = 1;
    public const long MaxViewValue = int.MaxValue;
    // Local display policy: native UpdateStageScore truncates in groups of four digits.
    // A missing value reads as zero and makes Substring's length negative even for score "0".
    public const int MaxViewDigitsTotalWarScore = 4;
    // Local compatibility limits; original-server values were not recovered.
    // InitTotalWarBoss parses a string of this many nines as Int64: 0 throws
    // FormatException, and more than 18 digits overflows.
    public const int TotalWarMaxViewNumParameter = 18;
    public const int TotalWarLimitDamageMaxDigit = 18;
    // Native preview subtracts one and renders the last selectable level as 999+.
    public const int MaxNumSwitchTotalWarBossLevel = 1_000;
    // Native SetUsedSkillGaugeValueText clamps the stored counter to this value.
    public const int MaxNumTotalWarUsedSkillGage = 9_999;
    // User-approved local rule: 1% per consumed gauge point. Native damage
    // multiplies the integrated rate by the kaleidoscope rate, then divides
    // by 10000 squared. Publish the matching threshold as well: an empty
    // rate list throws when native LimitSkill asks for its last element.
    public const int TotalWarLimitRate = 100;

    public static IReadOnlyList<string> PublishedKeyCategories { get; } =
        new[]
        {
            "skill_gage_charge_speed",
            "weakness_attribute_add_damage_up",
            "weakness_attribute_taken_damage_down",
            "max_num_skill_gage",
            "boss_killer_skill_wait_time",
            "battle_se_limit",
            "lose_use_stamina",
            "stamina_auto_recovery_interval",
            "stamina_auto_recovery_value",
            "max_view_num_item",
            "max_view_num_event_point",
            "max_view_num_minigame_point",
            "max_view_num_raid_battle_ticket",
            "max_view_num_rescue_point",
            "max_view_num_total_rescue_count",
            "max_view_num_totalwar_bosslevel",
            "max_view_num_treasure_prizeconfirm",
            "max_view_num_treasure_reward",
            "max_view_num_another_point",
            "max_view_nice_got_num",
            "max_view_digits_totalwar_score",
            "raid_battle_possible_level",
            "totalwar_max_view_num_parameter",
            "totalwar_limit_damage_max_digit",
            "max_num_switch_totalwar_bosslevel",
            "max_num_totalwar_used_skill_gage",
            "totalwar_limit_rate_threshold",
            "totalwar_limit_rate",
            "raid_kaleidoscope_max_cost",
            "raid_piece_sale_amount",
            "totalwar_piece_sale_amount"
        };

    public static JsonArray BuildGameSettings() =>
        new(
            // Client reader: BattleStatus_Battle.OnEnter; confirmed.
            BuildSetting(9101, "skill_gage_charge_speed", 0, SkillGageChargeSpeedMilliseconds),
            // Client reader: DamageManager.Awake/CalcAttributeCompatibility; confirmed.
            BuildSetting(9102, "weakness_attribute_add_damage_up", 0, WeaknessAttributeAddDamageUpBasisPoints),
            // Client reader: DamageManager.Awake/CalcAttributeCompatibility; confirmed.
            BuildSetting(9103, "weakness_attribute_taken_damage_down", 0, WeaknessAttributeTakenDamageDownBasisPoints),
            // Client reader: ActiveSkillEffectSeed callback b__56 at 0x233b044; extension ceiling.
            BuildSetting(9104, "max_num_skill_gage", 0, MaxNumSkillGage),
            // Client reader: CharacterUnit.WaitForLaunchSkillCoroutine.MoveNext; estimated.
            BuildSetting(9201, "boss_killer_skill_wait_time", 0, BossKillerSkillWaitTimeSeconds),
            // Client reader: SoundPlayer.checkBattleSELimit; estimated.
            BuildSetting(9202, "battle_se_limit", 0, BattleSeLimit),
            // Client reader: GameSettings.LOSE_USE_STAMINA_ID_NORMAL; estimated.
            BuildSetting(9203, "lose_use_stamina", LoseUseStaminaIdNormal, LoseUseStaminaValue),
            // Client reader: GameSettings.LOSE_USE_STAMINA_ID_CAMPAIGN; estimated.
            BuildSetting(9204, "lose_use_stamina", LoseUseStaminaIdCampaign, LoseUseStaminaValue),
            // Client reader: SystemData.UpdateStaminaData; estimated.
            BuildSetting(9205, "stamina_auto_recovery_interval", 0, StaminaAutoRecoveryIntervalSeconds),
            // Client reader: SystemData.UpdateStaminaData; estimated.
            BuildSetting(9206, "stamina_auto_recovery_value", 0, StaminaAutoRecoveryValue),
            // Client reader: display cap; display cap.
            BuildSetting(9301, "max_view_num_item", 0, MaxViewValue),
            // Client reader: display cap; display cap.
            BuildSetting(9302, "max_view_num_event_point", 0, MaxViewValue),
            // Client reader: display cap; display cap.
            BuildSetting(9303, "max_view_num_minigame_point", 0, MaxViewValue),
            // Client reader: display cap; display cap.
            BuildSetting(9304, "max_view_num_raid_battle_ticket", 0, MaxViewValue),
            // Client reader: display cap; display cap.
            BuildSetting(9305, "max_view_num_rescue_point", 0, MaxViewValue),
            // Client reader: display cap; display cap.
            BuildSetting(9306, "max_view_num_total_rescue_count", 0, MaxViewValue),
            // Client reader: display cap; display cap.
            BuildSetting(9307, "max_view_num_totalwar_bosslevel", 0, MaxViewValue),
            // Client reader: display cap; display cap.
            BuildSetting(9308, "max_view_num_treasure_prizeconfirm", 0, MaxViewValue),
            // Client reader: display cap; display cap.
            BuildSetting(9309, "max_view_num_treasure_reward", 0, MaxViewValue),
            // Client reader: display cap; display cap.
            BuildSetting(9310, "max_view_num_another_point", 0, MaxViewValue),
            // Client reader: display cap; display cap.
            BuildSetting(9311, "max_view_nice_got_num", 0, MaxViewValue),
            // Client reader: TotalWarStageSelectController.UpdateStageScore; confirmed.
            BuildSetting(9312, "max_view_digits_totalwar_score", 0, MaxViewDigitsTotalWarScore),
            // Native panel index 0 is the cleared level; indices 1..3 are challenges.
            // Keep the zero increment first so the next level is never stamped cleared.
            BuildSetting(9313, "raid_battle_possible_level", 0, 0),
            BuildSetting(9314, "raid_battle_possible_level", 1, 1),
            BuildSetting(9315, "raid_battle_possible_level", 2, 10),
            BuildSetting(9316, "totalwar_max_view_num_parameter", 0, TotalWarMaxViewNumParameter),
            BuildSetting(9317, "totalwar_limit_damage_max_digit", 0, TotalWarLimitDamageMaxDigit),
            BuildSetting(9318, "max_num_switch_totalwar_bosslevel", 0, MaxNumSwitchTotalWarBossLevel),
            BuildSetting(9319, "max_num_totalwar_used_skill_gage", 0, MaxNumTotalWarUsedSkillGage),
            BuildSetting(9320, "totalwar_limit_rate_threshold", 0, MaxNumTotalWarUsedSkillGage),
            BuildSetting(9321, "totalwar_limit_rate", 0, TotalWarLimitRate),
            BuildSetting(9322, "raid_battle_possible_level", 3, 50),
            // GameSettings.RAID_KALEIDSCOPE_MAX_COST is shared by both editors.
            BuildSetting(9323, "raid_kaleidoscope_max_cost", 0, KaleidoscopeInitialMaxCost),
            // Native manual disposal and sublimation previews index these by rarity.
            // Match the existing local server settlement values; not original balance.
            BuildSetting(9324, "raid_piece_sale_amount", 1, 100),
            BuildSetting(9325, "raid_piece_sale_amount", 2, 300),
            BuildSetting(9326, "raid_piece_sale_amount", 3, 1000),
            BuildSetting(9327, "raid_piece_sale_amount", 4, 3000),
            BuildSetting(9328, "raid_piece_sale_amount", 5, 10000),
            BuildSetting(9329, "totalwar_piece_sale_amount", 1, 10),
            BuildSetting(9330, "totalwar_piece_sale_amount", 2, 30),
            BuildSetting(9331, "totalwar_piece_sale_amount", 3, 100),
            BuildSetting(9332, "totalwar_piece_sale_amount", 4, 300),
            BuildSetting(9333, "totalwar_piece_sale_amount", 5, 1000));

    private static JsonObject BuildSetting(int id, string keyCategory, int keyId, long value) =>
        new()
        {
            ["id"] = id.ToString(CultureInfo.InvariantCulture),
            ["key_category"] = keyCategory,
            ["key_id"] = keyId.ToString(CultureInfo.InvariantCulture),
            ["value"] = value.ToString(CultureInfo.InvariantCulture)
        };
}
