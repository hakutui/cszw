using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;
using LostFlag.Server.Configuration;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class NativeHoldingCapGameSettingsProjectionTests
{
    // Every game_settings id published by other server projections; the holding-cap ids must not collide with any of them.
    private static readonly HashSet<int> ExistingServerIds = new(new[] { 1, 2, 1001, 1002, 3001, 3100, 3101, 3102, 5001, 5002, 7001, 7002, 7003, 7004, 9001, 9002, 9003, 9004, 9005 }
        .Concat(Enumerable.Range(4001, 99)).Concat(Enumerable.Range(9101, 4)).Concat(Enumerable.Range(9201, 6))
        .Concat(Enumerable.Range(9301, 12)));

    private static readonly HashSet<string> ClientReaderCategories = new("""
        attribute_addition_value, battle_se_limit, beginner_time, boss_killer_skill_wait_time, coin_notification_start_date, daily_reset_time, daily_shop_restock_cost, dust_num_rarity_1, dust_num_rarity_2, dust_num_rarity_3, dust_start_date, event_limited_module_release_date, friend_start_date, friends_recommended_update_interval, gacha_reduction_point_start_date, get_skill_rank_level, help_category_type_shop, home_episodes_start_date, item_expired_notice_day, koikoi_tutorial_completed_items_assortment_group_id, limit_open_treasure_num, limit_skip_num, limit_skip_num_koikoi, limit_skip_num_raid, limit_skip_num_totalwar, lose_use_stamina, max_add_reward_effective_value, max_count_auto_word, max_count_comment, max_count_password, max_count_profile_comment, max_count_profile_speaker, max_count_user_name, max_daily_amount_minigame_point, max_friend_black_list_num, max_friend_num_total_value, max_friend_requested_num, max_minigame_point, max_nice_sent_num, max_num_amount, max_num_another_point, max_num_artifact_module, max_num_conquest_point, max_num_dust, max_num_equipment, max_num_equipment_in_warehouse, max_num_event_point, max_num_expedition_request, max_num_gacha_reduction_point, max_num_item, max_num_ordinary_coin, max_num_ornament, max_num_present, max_num_raid_battle_ticket, max_num_raid_piece, max_num_raid_point, max_num_reinforcement, max_num_rescue_point, max_num_skill_gage, max_num_skill_point, max_num_stamina, max_num_switch_totalwar_bosslevel, max_num_total_rescue_count, max_num_totalwar_piece, max_num_totalwar_point, max_num_totalwar_used_skill_gage, max_num_treasure, max_num_view_gacha_reduction_point, max_ruin_point, max_view_digits_totalwar_score, max_view_nice_got_num, max_view_num_amount, max_view_num_another_point, max_view_num_conquest_point, max_view_num_dust, max_view_num_equipment, max_view_num_event_point, max_view_num_item, max_view_num_minigame_point, max_view_num_ordinary_coin, max_view_num_ornament, max_view_num_raid_battle_ticket, max_view_num_raid_piece, max_view_num_raid_point, max_view_num_rescue_point, max_view_num_ruin_point, max_view_num_skill_point, max_view_num_stamina, max_view_num_strength, max_view_num_total_rescue_count, max_view_num_totalwar_bosslevel, max_view_num_totalwar_point, max_view_num_treasure, max_view_num_treasure_prizeconfirm, max_view_num_treasure_reward, max_view_totalwar_piece, mercenary_reward_display_max_count, min_count_auto_word, min_count_comment, min_count_password, min_count_user_name, minigame_koikoi_adjust_base_point, minigame_koikoi_consume_skip_item_num, minigame_koikoi_duelist_point_rate, minigame_koikoi_fixed_win_skip_reward_point, minigame_koikoi_init_point, minigame_koikoi_is_debt_enabled_rival, minigame_koikoi_is_debt_enabled_user, minigame_koikoi_point_rate, monthly_billing_cap, new_year_event_start_date, pickup_information_id, present_box_sort_button_lock_time, presentbox_free_slot_warning_threshold, promotion_unlock_episode_id, raid_assessment_rate, raid_battle_fix_berserk_time, raid_battle_possible_level, raid_four_digit_start_date, raid_kaleidoscope_max_cost, raid_lose_use_stamina, raid_piece_rarity_scale, raid_piece_sale_amount, raid_rank_in_bottom_rank_max_level, raid_rank_in_bottom_rank_win_count, reijou_start_date, repayment_end_time, rescue_category_start_date, rescue_point_reward_num, rescue_request_list_refresh_interval, rescue_start_date, ruin_battle_extension_time, ruin_battle_possible_level, ruin_start_date, ruins_cardkey_max_use_num, service_close_time, skill_gage_charge_speed, skip_ticket_item_id, stack_time, stamina_auto_recovery_interval, stamina_auto_recovery_value, synonym_slot_level_up_item_id, synonym_slot_reroll_item_id, synonym_slot_reroll_start_date, synonym_slot_unlock_item_id, synonym_start_date, target_age_monthly_billing_cap, ticket_exchange_shop_start_time, totalwar_assessment_rate, totalwar_limit_damage_max_digit, totalwar_limit_rate, totalwar_limit_rate_threshold, totalwar_max_view_num_parameter, totalwar_piece_sale_amount, totalwar_rank_in_bottom_rank_high_score, totalwar_rank_in_bottom_rank_total_score, treasure_check_day, treasure_start_date, tutorial_completed_items_assortment_group_id, unit_exchange_item_num, unit_rankup_item_num, unit_segment_item_id, unit_view_change_level, voice_player_start_date, warehouse_num, weakness_attribute_add_damage_up, weakness_attribute_taken_damage_down
        """.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries));

    [Fact]
    public void BuildGameSettingsHasExpectedRowsAndStringValues()
    {
        var settings = NativeHoldingCapGameSettingsProjectionPolicy.BuildGameSettings();
        Assert.Equal(33, settings.Count);
        Assert.Equal(Enumerable.Range(9401, 17).Concat(Enumerable.Range(9421, 2)).Concat(new[] { 9431, 9432, 9441 }).Concat(Enumerable.Range(9501, 11)),
            settings.Select(x => int.Parse(x!["id"]!.GetValue<string>(), CultureInfo.InvariantCulture)));
        Assert.All(settings, x => Assert.Equal("0", x!["key_id"]!.GetValue<string>()));
        AssertSetting(settings, "9401", "max_num_amount", NativeHoldingCapGameSettingsProjectionPolicy.MaxNumAmount);
        AssertSetting(settings, "9402", "max_num_ordinary_coin", NativeHoldingCapGameSettingsProjectionPolicy.MaxNumOrdinaryCoin);
        AssertSetting(settings, "9408", "max_num_item", NativeHoldingCapGameSettingsProjectionPolicy.MaxNumStackableItem);
        AssertSetting(settings, "9409", "max_num_raid_battle_ticket", 9_999);
        AssertSetting(settings, "9412", "max_num_raid_piece", 3000);
        AssertSetting(settings, "9414", "max_num_totalwar_piece", 3000);
        AssertSetting(settings, "9421", "max_num_equipment", NativeHoldingCapGameSettingsProjectionPolicy.MaxNumEquipment);
        Assert.DoesNotContain(settings, x => x!["key_category"]!.GetValue<string>() is "max_num_equipment_in_warehouse" or "warehouse_num");
        AssertSetting(settings, "9431", "max_num_present", NativeHoldingCapGameSettingsProjectionPolicy.MaxNumPresent);
        AssertSetting(settings, "9432", "presentbox_free_slot_warning_threshold", NativeHoldingCapGameSettingsProjectionPolicy.PresentBoxFreeSlotWarningThreshold);
        AssertSetting(settings, "9441", "unit_exchange_item_num", NativeHoldingCapGameSettingsProjectionPolicy.UnitExchangeItemNum);
    }

    [Fact]
    public void BuildGameSettingsHasBoundedStringFieldsAndUniqueLedgers()
    {
        var settings = NativeHoldingCapGameSettingsProjectionPolicy.BuildGameSettings();
        foreach (var setting in settings)
        {
            foreach (var field in new[] { "id", "key_category", "key_id", "value" })
                Assert.True(setting![field] is JsonValue node && node.TryGetValue<string>(out _));
            var id = int.Parse(setting!["id"]!.GetValue<string>(), CultureInfo.InvariantCulture);
            var value = long.Parse(setting["value"]!.GetValue<string>(), NumberStyles.None, CultureInfo.InvariantCulture);
            Assert.InRange(id, 9401, 9599);
            Assert.DoesNotContain(id, ExistingServerIds);
            Assert.True(id >= 9501 ? value == int.MaxValue : value > 0 && value < int.MaxValue);
            Assert.Contains(setting["key_category"]!.GetValue<string>(), ClientReaderCategories);
        }
        var ids = settings.Select(x => x!["id"]!.GetValue<string>()).ToArray();
        var triples = settings.Select(x => string.Join("\u001f", x!["id"], x["key_category"], x["key_id"])).ToArray();
        Assert.Equal(ids.Length, ids.Distinct().Count());
        Assert.Equal(triples.Length, triples.Distinct().Count());
        Assert.Equal(settings.Count, settings.Select(x => x!["key_category"]!.GetValue<string>()).Distinct().Count());
        Assert.Equal(NativeHoldingCapGameSettingsProjectionPolicy.PublishedKeyCategories,
            settings.Select(x => x!["key_category"]!.GetValue<string>()).Distinct().ToArray());
        Assert.Contains("presentbox_free_slot_warning_threshold", NativeHoldingCapGameSettingsProjectionPolicy.PublishedKeyCategories);
        Assert.Contains("max_num_view_gacha_reduction_point", NativeHoldingCapGameSettingsProjectionPolicy.PublishedKeyCategories);
        Assert.Contains("max_num_totalwar_point", NativeHoldingCapGameSettingsProjectionPolicy.PublishedKeyCategories);
        Assert.Contains("max_num_totalwar_piece", NativeHoldingCapGameSettingsProjectionPolicy.PublishedKeyCategories);
        Assert.Contains("max_view_totalwar_piece", NativeHoldingCapGameSettingsProjectionPolicy.PublishedKeyCategories);
        Assert.Contains("daily_reset_time", ClientReaderCategories);
    }

    [Fact]
    public void BuildDailyResetTimeSettingsMatchesRuinSettings()
    {
        var row = Assert.Single(NativeHoldingCapGameSettingsProjectionPolicy.BuildDailyResetTimeSettings());
        Assert.Equal("3100", row!["id"]!.GetValue<string>());
        Assert.Equal("daily_reset_time", row["key_category"]!.GetValue<string>());
        Assert.Equal("0", row["key_id"]!.GetValue<string>());
        Assert.Equal("18000", row["value"]!.GetValue<string>());
        Assert.True(JsonNode.DeepEquals(row, RuinExplorationClock.GameSettings()[0]));
        Assert.Equal("lostflag-native-holding-cap-game-settings-local/v1", NativeHoldingCapGameSettingsProjectionPolicy.LocalRuleRevision);
    }

    private static void AssertSetting(JsonArray settings, string id, string category, long value) =>
        Assert.Contains(settings, x => x!["id"]!.GetValue<string>() == id && x["key_category"]!.GetValue<string>() == category &&
            x["value"]!.GetValue<string>() == value.ToString(CultureInfo.InvariantCulture));
}

public sealed class NativeHoldingCapGameSettingsIntegrationTests(LostFlagFactory factory) : IClassFixture<LostFlagFactory>
{
    [Fact]
    public async Task PreloadPublishesHoldingCapsAndFallbackDailyReset()
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api0000");
        var preload = await protocol.PostEncryptedAsync("/api0000/user/preload", session.CryptoKey, new JsonObject(), session.UserId, session.AccessToken, session.SessionId);
        Assert.Equal(HttpStatusCode.OK, preload.StatusCode);
        var settings = protocol.DecryptResponseBody(preload, session.CryptoKey)["game_settings"]!.AsArray().Select(x => x!.AsObject()).ToArray();
        Assert.Single(settings, x => x["key_category"]!.GetValue<string>() == "max_num_ordinary_coin" && x["value"]!.GetValue<string>() == "999999999");
        Assert.Single(settings, x => x["key_category"]!.GetValue<string>() == "max_num_item");
        Assert.Single(settings, x => x["key_category"]!.GetValue<string>() == "max_num_raid_battle_ticket"
            && x["key_id"]!.GetValue<string>() == "0" && x["value"]!.GetValue<string>() == "9999");
        Assert.Single(settings, x => x["key_category"]!.GetValue<string>() == "max_num_present");
        Assert.Single(settings, x => x["key_category"]!.GetValue<string>() == "presentbox_free_slot_warning_threshold");
        Assert.Single(settings, x => x["key_category"]!.GetValue<string>() == "max_view_totalwar_piece");
        Assert.Single(settings, x => x["key_category"]!.GetValue<string>() == "daily_reset_time" && x["value"]!.GetValue<string>() == "18000");
        Assert.Single(settings, x => x["id"]!.GetValue<string>() == "9001");
        Assert.Single(settings, x => x["id"]!.GetValue<string>() == "9101");
    }

    private static async Task<SessionCredentials> EstablishSessionAsync(ProtocolTestClient protocol, string prefix)
    {
        var uuid = $"holding-cap-{Guid.NewGuid():N}";
        var auth = await protocol.PostEncryptedAsync($"{prefix}/user/auth", ProtocolCrypto.FixedKey, new JsonObject { ["uuid"] = uuid });
        Assert.Equal(HttpStatusCode.OK, auth.StatusCode);
        var authBody = protocol.DecryptResponseBody(auth, ProtocolCrypto.FixedKey);
        var userId = authBody["user_id"]!.GetValue<string>();
        var cryptoKey = authBody["crypto_key"]!.GetValue<string>();
        var accessToken = auth.Envelope["header"]!.AsObject()["access_token"]!.GetValue<string>();
        var create = await protocol.PostEncryptedAsync($"{prefix}/user/create", ProtocolCrypto.FixedKey, new JsonObject { ["uuid"] = uuid }, userId, accessToken);
        Assert.Equal(HttpStatusCode.OK, create.StatusCode);
        var login = await protocol.PostEncryptedAsync($"{prefix}/user/login", cryptoKey, new JsonObject { ["uuid"] = uuid }, userId, accessToken);
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        var loginBody = protocol.DecryptResponseBody(login, cryptoKey);
        return new SessionCredentials(userId, cryptoKey, login.Envelope["header"]!.AsObject()["access_token"]!.GetValue<string>(), loginBody["user_login"]!.AsObject()["session_id"]!.GetValue<string>(), uuid);
    }

    private sealed record SessionCredentials(string UserId, string CryptoKey, string AccessToken, string SessionId, string DeviceUuid);
}
