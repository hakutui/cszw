using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;
using LostFlag.Server.Configuration;
using LostFlag.Server.Protocol;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class NativeBattleGameSettingsProjectionTests
{
    private static readonly HashSet<int> ExistingServerIds = new(new[] { 1, 2, 1001, 1002, 3001, 5001, 5002, 7001, 7002, 7003, 7004, 9001, 9002, 9003, 9004, 9005 }
        .Concat(Enumerable.Range(3100, 3)).Concat(Enumerable.Range(4001, 99)).Concat(Enumerable.Range(9401, 17))
        .Concat(Enumerable.Range(9421, 4)).Concat(new[] { 9431, 9432, 9441 }).Concat(Enumerable.Range(9501, 11)));

    private static readonly HashSet<string> ClientReaderCategories = new("""
        attribute_addition_value, battle_se_limit, boss_killer_skill_wait_time, coin_notification_start_date, daily_reset_time, daily_shop_restock_cost, dust_num_rarity_2, friends_recommended_update_interval, get_skill_rank_level, help_category_type_shop, item_expired_notice_day, koikoi_tutorial_completed_items_assortment_group_id, limit_open_treasure_num, limit_skip_num, limit_skip_num_koikoi, limit_skip_num_raid, limit_skip_num_totalwar, lose_use_stamina, max_count_comment, max_count_profile_comment, max_count_profile_speaker, max_count_user_name, max_daily_amount_minigame_point, max_friend_black_list_num, max_friend_num_total_value, max_friend_requested_num, max_nice_sent_num, max_num_amount, max_num_another_point, max_num_dust, max_num_equipment, max_num_equipment_in_warehouse, max_num_ordinary_coin, max_num_present, max_num_raid_battle_ticket, max_num_raid_piece, max_num_rescue_point, max_num_skill_gage, max_num_switch_totalwar_bosslevel, max_num_totalwar_used_skill_gage, max_view_digits_totalwar_score, max_view_nice_got_num, max_view_num_amount, max_view_num_another_point, max_view_num_event_point, max_view_num_item, max_view_num_minigame_point, max_view_num_ordinary_coin, max_view_num_raid_battle_ticket, max_view_num_rescue_point, max_view_num_skill_point, max_view_num_stamina, max_view_num_strength, max_view_num_total_rescue_count, max_view_num_totalwar_bosslevel, max_view_num_treasure_prizeconfirm, max_view_num_treasure_reward, mercenary_reward_display_max_count, min_count_comment, min_count_user_name, minigame_koikoi_adjust_base_point, minigame_koikoi_consume_skip_item_num, minigame_koikoi_duelist_point_rate, minigame_koikoi_fixed_win_skip_reward_point, minigame_koikoi_init_point, minigame_koikoi_is_debt_enabled_rival, minigame_koikoi_is_debt_enabled_user, monthly_billing_cap, pickup_information_id, present_box_sort_button_lock_time, presentbox_free_slot_warning_threshold, promotion_unlock_episode_id, raid_assessment_rate, raid_battle_fix_berserk_time, raid_battle_possible_level, raid_kaleidoscope_max_cost, raid_piece_rarity_scale, raid_piece_sale_amount, rescue_request_list_refresh_interval, ruin_battle_extension_time, ruin_battle_possible_level, ruins_cardkey_max_use_num, skill_gage_charge_speed, skip_ticket_item_id, stack_time, stamina_auto_recovery_interval, stamina_auto_recovery_value, target_age_monthly_billing_cap, totalwar_limit_damage_max_digit, totalwar_limit_rate, totalwar_limit_rate_threshold, totalwar_max_view_num_parameter, totalwar_piece_sale_amount, treasure_check_day, unit_exchange_item_num, unit_rankup_item_num, unit_view_change_level, warehouse_num, weakness_attribute_add_damage_up, weakness_attribute_taken_damage_down
        """.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries));

    [Fact]
    public void BuildGameSettingsHasExpectedRowsAndP0Values()
    {
        var settings = NativeBattleGameSettingsProjectionPolicy.BuildGameSettings();
        Assert.Equal(43, settings.Count);
        Assert.Equal(Enumerable.Range(9101, 4).Concat(Enumerable.Range(9201, 6)).Concat(Enumerable.Range(9301, 33)),
            settings.Select(x => int.Parse(x!["id"]!.GetValue<string>(), CultureInfo.InvariantCulture)));
        AssertSetting(settings, "9101", "skill_gage_charge_speed", "0", NativeBattleGameSettingsProjectionPolicy.SkillGageChargeSpeedMilliseconds.ToString(CultureInfo.InvariantCulture));
        AssertSetting(settings, "9102", "weakness_attribute_add_damage_up", "0", NativeBattleGameSettingsProjectionPolicy.WeaknessAttributeAddDamageUpBasisPoints.ToString(CultureInfo.InvariantCulture));
        AssertSetting(settings, "9103", "weakness_attribute_taken_damage_down", "0", NativeBattleGameSettingsProjectionPolicy.WeaknessAttributeTakenDamageDownBasisPoints.ToString(CultureInfo.InvariantCulture));
        AssertSetting(settings, "9104", "max_num_skill_gage", "0", NativeBattleGameSettingsProjectionPolicy.MaxNumSkillGage.ToString(CultureInfo.InvariantCulture));
    }

    [Theory]
    [InlineData(1, 100, 10)]
    [InlineData(2, 300, 30)]
    [InlineData(3, 1000, 100)]
    [InlineData(4, 3000, 300)]
    [InlineData(5, 10000, 1000)]
    public void NativePieceDisposalPreviewsMatchExistingSettlement(int rarity, int raidValue, int totalWarValue)
    {
        var settings = NativeBattleGameSettingsProjectionPolicy.BuildGameSettings();
        foreach (var (mode, expected) in new[] { ("raid", raidValue), ("totalwar", totalWarValue) })
        {
            var row = Assert.Single(settings, setting =>
                setting!["key_category"]!.ToString() == mode + "_piece_sale_amount"
                && setting["key_id"]!.ToString() == rarity.ToString(CultureInfo.InvariantCulture));
            Assert.Equal(expected.ToString(CultureInfo.InvariantCulture), row!["value"]!.ToString());
            Assert.Equal(expected, mode == "raid"
                ? LostFlag.Server.Application.SpecializedGameplayFlowService.RaidPieceSaleValue(rarity)
                : LostFlag.Server.Application.SpecializedGameplayFlowService.TotalWarPieceSaleValue(rarity));
        }
    }

    [Theory]
    [InlineData(0, 3, true)]
    [InlineData(0, 30, true)]
    [InlineData(0, 31, false)]
    [InlineData(8, 38, true)]
    [InlineData(12, 42, true)]
    [InlineData(20, 50, true)]
    [InlineData(20, 51, false)]
    public void SharedNativeDecorationEditorReceivesThirtyAndAddsCombinationCapacity(
        int combinationCapacity, int proposedCost, bool expectedAllowed)
    {
        var row = Assert.Single(NativeBattleGameSettingsProjectionPolicy.BuildGameSettings(),
            setting => setting!["key_category"]!.GetValue<string>() == "raid_kaleidoscope_max_cost"
                && setting["key_id"]!.GetValue<string>() == "0");
        Assert.Equal("30", row!["value"]!.GetValue<string>());
        var initialCapacity = int.Parse(row["value"]!.GetValue<string>(), CultureInfo.InvariantCulture);
        // RaidPieceEditWindow uses the shared setting plus GetAddMaxCost(selected).
        Assert.Equal(expectedAllowed, proposedCost <= initialCapacity + combinationCapacity);
    }

    [Theory]
    [InlineData(1, 10, 0, 10)] // No bonus: the native initial maximum stays ten.
    [InlineData(1, 10, 5, 15)] // Ordinary Hakuoro, owned or borrowed.
    [InlineData(1, 15, 5, 20)] // Another character's +5 must still stack.
    [InlineData(1, 20, 3, 23)] // Mirror bonus after character bonuses.
    [InlineData(1, 99, 5, 100)] // Keep a finite local extension ceiling.
    [InlineData(1, 100, 5, 100)]
    [InlineData(2, 100, 5, 150)] // Native enemy gauges use tenths.
    [InlineData(2, 150, 5, 200)]
    [InlineData(2, 990, 5, 1000)]
    [InlineData(2, 1000, 5, 1000)]
    public void PublishedGaugeCeilingAllowsNativeMaximumIncreases(
        int team, int currentMaximum, int effectValue, int expectedMaximum)
    {
        var setting = Assert.Single(NativeBattleGameSettingsProjectionPolicy.BuildGameSettings(),
            row => row!["key_category"]!.GetValue<string>() == "max_num_skill_gage"
                && row["key_id"]!.GetValue<string>() == "0");
        Assert.Equal("9104", setting!["id"]!.GetValue<string>());
        // Local compatibility policy; this is deliberately independent of the
        // production constant so changing it back to the broken 10 fails here.
        Assert.Equal("100", setting["value"]!.GetValue<string>());
        var configuredCeiling = int.Parse(setting["value"]!.GetValue<string>(), CultureInfo.InvariantCulture);
        // Recovered 7.4.0 callback at 0x233b044: max(setting, 10), enemy x10,
        // cap only the addition, then call addExMaxCost only for a positive delta.
        var ceiling = Math.Max(configuredCeiling, 10) * (team == 2 ? 10 : 1);
        var addition = effectValue * (team == 2 ? 10 : 1);
        if (currentMaximum + addition > ceiling)
            addition = ceiling - currentMaximum;
        var resultingMaximum = currentMaximum + Math.Max(addition, 0);
        Assert.Equal(expectedMaximum, resultingMaximum);
    }

    [Fact]
    public void BuildGameSettingsHasStaminaCapsAndStringBoundaries()
    {
        var settings = NativeBattleGameSettingsProjectionPolicy.BuildGameSettings();
        var stamina = settings.Where(x => x!["key_category"]!.GetValue<string>() == "lose_use_stamina").ToArray();
        Assert.Equal(2, stamina.Length);
        Assert.All(stamina, x => Assert.Equal(NativeBattleGameSettingsProjectionPolicy.LoseUseStaminaValue.ToString(CultureInfo.InvariantCulture), x!["value"]!.GetValue<string>()));
        Assert.Equal(new[] { "1", "2" }, stamina.Select(x => x!["key_id"]!.GetValue<string>()).OrderBy(x => x));
        foreach (var setting in settings)
        {
            foreach (var field in new[] { "id", "key_category", "key_id", "value" })
                Assert.True(setting![field] is JsonValue value && value.TryGetValue<string>(out _));
            Assert.True(long.Parse(setting!["value"]!.GetValue<string>(), NumberStyles.None, CultureInfo.InvariantCulture) >= 0);
            Assert.True(int.Parse(setting["key_id"]!.GetValue<string>(), NumberStyles.None, CultureInfo.InvariantCulture) >= 0);
        }
        Assert.All(settings.Where(x => x!["key_category"]!.GetValue<string>().StartsWith("max_view_num_", StringComparison.Ordinal)
                || x["key_category"]!.GetValue<string>() == "max_view_nice_got_num"),
            x => Assert.Equal(int.MaxValue.ToString(CultureInfo.InvariantCulture), x!["value"]!.GetValue<string>()));
    }

    [Theory]
    [InlineData("0", "0")]
    [InlineData("9999", "9999")]
    [InlineData("10000", "1")]
    [InlineData("99999999", "9999")]
    [InlineData("100000000", "1")]
    [InlineData("999999999999999999999999999", "999")]
    public void PublishedScoreDigitsKeepNativeStageScoreSubstringValid(string score, string expectedPrefix)
    {
        var row = Assert.Single(NativeBattleGameSettingsProjectionPolicy.BuildGameSettings(),
            setting => setting!["key_category"]!.GetValue<string>() == "max_view_digits_totalwar_score"
                && setting["key_id"]!.GetValue<string>() == "0");
        var digits = int.Parse(row!["value"]!.GetValue<string>(), CultureInfo.InvariantCulture);
        // Recovered native algorithm at 0x22663f8: ceil((length - digits) / 4),
        // discard that many four-digit units, then call Substring with the remainder.
        var discardedDigits = 4 * Math.Max(0, (int)Math.Ceiling((score.Length - digits) / 4.0));
        Assert.Equal(expectedPrefix, score.Substring(0, score.Length - discardedDigits));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(17)]
    public void PublishedRaidIncrementsResolveRealLevelZonesForNewAndProgressedPlayers(int raid)
    {
        using var factory = new LostFlagFactory();
        var catalog = factory.Services.GetRequiredService<LostFlag.Server.Storage.RecoveredRaidCatalog>();
        var zones = catalog.LevelZones.Where(row => row["raid_id"]!.GetValue<string>() == raid.ToString()).ToArray();
        var settings = NativeBattleGameSettingsProjectionPolicy.BuildGameSettings()
            .Where(row => row!["key_category"]!.GetValue<string>() == "raid_battle_possible_level")
            .ToDictionary(row => int.Parse(row!["key_id"]!.GetValue<string>()),
                row => int.Parse(row!["value"]!.GetValue<string>()));
        Assert.Equal(new[] { 0, 1, 2, 3 }, settings.Keys.OrderBy(id => id));
        Assert.Equal(new[] { 0, 1, 10, 50 }, Enumerable.Range(0, 4).Select(type => settings[type]));
        var maxLevel = zones.Max(zone => int.Parse(zone["level_end"]!.GetValue<string>()));
        foreach (var clearLevel in new[] { 0, 1, 2, 10, 50, 100, maxLevel - 1, maxLevel })
        {
            // Native GetExistLevel reverses Range(clearLevel, addLevel + 1), then
            // UpdateStageList stamps only candidate index 0 as cleared, before filtering.
            var candidates = Enumerable.Range(0, 4).Select(type => new
            {
                Level = Enumerable.Range(clearLevel, settings[type] + 1).Reverse()
                    .FirstOrDefault(level => zones.Any(zone =>
                        int.Parse(zone["level_start"]!.GetValue<string>()) <= level
                        && level <= int.Parse(zone["level_end"]!.GetValue<string>()))),
                IsClear = type == 0
            }).DistinctBy(candidate => candidate.Level).Where(candidate => candidate.Level > 0).ToArray();
            var expectedLevels = new[] { clearLevel, Math.Min(clearLevel + 1, maxLevel),
                Math.Min(clearLevel + 10, maxLevel), Math.Min(clearLevel + 50, maxLevel) }
                .Where(level => level > 0).Distinct().ToArray();
            Assert.Equal(expectedLevels, candidates.Select(candidate => candidate.Level));
            Assert.All(candidates, candidate =>
            {
                Assert.Equal(candidate.Level == clearLevel, candidate.IsClear);
                Assert.Equal(candidate.Level, catalog.Resolve(raid, candidate.Level).Level);
            });
            Assert.Equal(clearLevel > 0 ? 1 : 0, candidates.Count(candidate => candidate.IsClear));
        }
    }

    [Fact]
    public void BuildGameSettingsHasUniqueNonCollidingIdsAndTriples()
    {
        var settings = NativeBattleGameSettingsProjectionPolicy.BuildGameSettings();
        var ids = settings.Select(x => int.Parse(x!["id"]!.GetValue<string>(), CultureInfo.InvariantCulture)).ToArray();
        Assert.Equal(ids.Length, ids.Distinct().Count());
        Assert.All(ids, id => Assert.InRange(id, 9101, 9399));
        Assert.DoesNotContain(ids, ExistingServerIds.Contains);
        var triples = settings.Select(x => string.Join("\\u001f", x!["id"], x["key_category"], x["key_id"]));
        Assert.Equal(triples.Count(), triples.Distinct().Count());
    }

    [Fact]
    public void BuildGameSettingsMatchesTheReaderAndCategoryLedgers()
    {
        var categories = NativeBattleGameSettingsProjectionPolicy.BuildGameSettings()
            .Select(x => x!["key_category"]!.GetValue<string>()).ToArray();
        Assert.All(categories, category => Assert.Contains(category, ClientReaderCategories));
        Assert.Equal(NativeBattleGameSettingsProjectionPolicy.PublishedKeyCategories, categories.Distinct().ToArray());
    }

    private static void AssertSetting(JsonArray settings, string id, string category, string keyId, string value) =>
        Assert.Contains(settings, x => x!["id"]!.GetValue<string>() == id &&
            x["key_category"]!.GetValue<string>() == category &&
            x["key_id"]!.GetValue<string>() == keyId && x["value"]!.GetValue<string>() == value);
}

public sealed class NativeBattleGameSettingsIntegrationTests(LostFlagFactory factory) : IClassFixture<LostFlagFactory>
{
    [Theory]
    [InlineData("/api", false, 220, 100000001L, "0")]
    [InlineData("/api0000", true, 220, 0L, "0")]
    [InlineData("/api0000", true, 220, 100000002L, "0")]
    [InlineData("/api", true, 219, 100000001L, "0")]
    [InlineData("/api", true, 220, 100000001L, "1")]
    [InlineData("/api0000", true, 220, 100000001L, "1")]
    public async Task NumericBattleGateRequiresEnabledMatchingUserAndVersion(
        string prefix, bool enabled, int clientVersion, long allowedUserId, string expected)
    {
        Assert.False(new LostFlagOptions().NumericBattleCompatibilityEnabled);
        using var root = new LostFlagFactory();
        using var candidate = root.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("LostFlag:NumericBattleCompatibilityEnabled", enabled.ToString());
            builder.UseSetting("LostFlag:NumericBattleCompatibilityUserId", allowedUserId.ToString(CultureInfo.InvariantCulture));
        });
        using var client = candidate.CreateClient();
        var protocol = new ProtocolTestClient(client, clientVersion: clientVersion);
        var session = await EstablishSessionAsync(protocol, prefix);
        Assert.Equal("100000001", session.UserId);
        var preload = await protocol.PostEncryptedAsync($"{prefix}/user/preload", session.CryptoKey,
            new JsonObject(), session.UserId, session.AccessToken, session.SessionId);
        Assert.Equal(HttpStatusCode.OK, preload.StatusCode);
        var settings = protocol.DecryptResponseBody(preload, session.CryptoKey)["game_settings"]!.AsArray();
        var gate = Assert.Single(settings, row => row!["key_category"]!.GetValue<string>() == "lostflag_numeric_battle_v1");
        Assert.Equal(expected, gate!["value"]!.GetValue<string>());
        Assert.Equal(settings.Count, settings.Select(row => row!["id"]!.GetValue<string>()).Distinct().Count());
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task PreloadPublishesNativeBattleSettingsAndPreservesDisplaySettings(string prefix)
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);
        var preload = await protocol.PostEncryptedAsync($"{prefix}/user/preload", session.CryptoKey,
            new JsonObject(), session.UserId, session.AccessToken, session.SessionId);
        Assert.Equal(HttpStatusCode.OK, preload.StatusCode);
        var settings = protocol.DecryptResponseBody(preload, session.CryptoKey)["game_settings"]!.AsArray()
            .Select(x => x!.AsObject()).ToArray();
        Assert.Single(settings, x => x["key_category"]!.GetValue<string>() == "skill_gage_charge_speed" && x["value"]!.GetValue<string>() == NativeBattleGameSettingsProjectionPolicy.SkillGageChargeSpeedMilliseconds.ToString(CultureInfo.InvariantCulture));
        Assert.Single(settings, x => x["key_category"]!.GetValue<string>() == "weakness_attribute_add_damage_up" && x["value"]!.GetValue<string>() == NativeBattleGameSettingsProjectionPolicy.WeaknessAttributeAddDamageUpBasisPoints.ToString(CultureInfo.InvariantCulture));
        Assert.Single(settings, x => x["key_category"]!.GetValue<string>() == "weakness_attribute_taken_damage_down" && x["value"]!.GetValue<string>() == NativeBattleGameSettingsProjectionPolicy.WeaknessAttributeTakenDamageDownBasisPoints.ToString(CultureInfo.InvariantCulture));
        var maximumGauge = Assert.Single(settings, x => x["key_category"]!.GetValue<string>() == "max_num_skill_gage"
            && x["key_id"]!.GetValue<string>() == "0");
        Assert.Equal("9104", maximumGauge["id"]!.GetValue<string>());
        Assert.Equal("100", maximumGauge["value"]!.GetValue<string>());
        var decorationCapacity = Assert.Single(settings, x =>
            x["key_category"]!.GetValue<string>() == "raid_kaleidoscope_max_cost"
            && x["key_id"]!.GetValue<string>() == "0");
        Assert.Equal("30", decorationCapacity["value"]!.GetValue<string>());
        Assert.Single(settings, x => x["id"]!.GetValue<string>() == "9001" && x["key_category"]!.GetValue<string>() == "max_view_num_amount");
        Assert.Single(settings, x => x["key_category"]!.GetValue<string>() == "max_view_digits_totalwar_score"
            && x["key_id"]!.GetValue<string>() == "0" && x["value"]!.GetValue<string>() == "4");
        foreach (var category in new[] { "totalwar_max_view_num_parameter", "totalwar_limit_damage_max_digit",
                     "max_num_switch_totalwar_bosslevel", "max_num_totalwar_used_skill_gage",
                     "totalwar_limit_rate_threshold", "totalwar_limit_rate" })
        {
            var setting = Assert.Single(settings, x => x["key_category"]!.GetValue<string>() == category
                && x["key_id"]!.GetValue<string>() == "0");
            Assert.True(long.Parse(setting["value"]!.GetValue<string>(), CultureInfo.InvariantCulture) > 0);
        }
        Assert.Equal(settings.Length, settings.Select(x => x["id"]!.GetValue<string>()).Distinct().Count());
    }

    private static async Task<SessionCredentials> EstablishSessionAsync(ProtocolTestClient protocol, string prefix)
    {
        var uuid = $"battle-gs-{Guid.NewGuid():N}";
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
        return new SessionCredentials(userId, cryptoKey, login.Envelope["header"]!.AsObject()["access_token"]!.GetValue<string>(),
            loginBody["user_login"]!.AsObject()["session_id"]!.GetValue<string>(), uuid);
    }

    private sealed record SessionCredentials(
        string UserId,
        string CryptoKey,
        string AccessToken,
        string SessionId,
        string DeviceUuid);
}
