using System.Globalization;
using System.Text.Json.Nodes;
using LostFlag.Server.Configuration;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;

namespace LostFlag.Server.Application;

internal static class PlayerProtocolProjection
{
    private static int ResolveIntroductionCheckpoint(PlayerRecord player) =>
        player.TutorialGachaPlayed
            ? Math.Max(
                player.IntroductionCheckpoint,
                TutorialProgress.CompatibilityPostGachaCheckpoint)
            : player.IntroductionCheckpoint;

    public static JsonObject BuildUserStatus(
        PlayerRecord player,
        DateTimeOffset compatibilityServerTime,
        BattleStaminaState? stamina = null,
        PlayerAssetBalances? assets = null,
        int? playerRank = null)
    {
        if (playerRank is not null &&
            playerRank.Value is < CompatibilityPlayerRankPolicy.MinimumRank or
                > CompatibilityPlayerRankPolicy.MaximumRank)
        {
            throw new ArgumentOutOfRangeException(nameof(playerRank));
        }

        if (player.UserRank is < 1 or > BattleGrowthCatalog.ExpectedPlayerRankCount || player.UserExp < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(player));
        }

        // Rank 1 is the production default and therefore means "use the
        // persisted player state". Rank 2 remains an explicit diagnostic
        // override for the isolated legacy EXP-item capture flow.
        var projectedRank = playerRank is null or CompatibilityPlayerRankPolicy.DefaultRank
            ? player.UserRank
            : playerRank.Value;
        var projectedExp = projectedRank == player.UserRank ? player.UserExp : 0;

        stamina ??= new BattleStaminaState(
            FirstNormalStageSettlementPolicy.MaxStamina,
            FirstNormalStageSettlementPolicy.MaxStamina,
            0);
        assets ??= PlayerAssetBalances.Empty;
        var now = compatibilityServerTime.ToString(
            ProtocolCodec.ServerTimeFormat,
            CultureInfo.InvariantCulture);

        // The client renders the refill timer as
        // stamina_full_recovery_time minus the response header's server_time.
        // Emitting the configured compatibility origin for both recovery
        // timestamps made that difference negative — the origin is frozen while
        // the header advances with real time — and the native UI clamps the
        // resulting overflow to 99:59:59. Deriving them from the same
        // compatibility clock the header uses keeps the countdown truthful.
        var lastRecovery = compatibilityServerTime.AddSeconds(
            -stamina.RecoveryElapsedSeconds);
        var secondsUntilFull = StaminaNaturalRecoveryPolicy.SecondsUntilFull(
            stamina.CurrentStamina,
            stamina.MaxStamina,
            stamina.RecoveryElapsedSeconds);
        var fullRecovery = compatibilityServerTime.AddSeconds(secondsUntilFull);
        return new JsonObject
        {
            ["user_name"] = player.UserName,
            ["user_comment"] = player.UserComment,
            // The native UserStatus parser treats birthday as a protocol date
            // even when the account has no birthday configured.
            ["birthday"] = now,
            ["favorite_unit_id"] = player.FavoriteUnitId.ToString(
                CultureInfo.InvariantCulture),
            ["is_favorite_unit_promotion"] = player.IsFavoriteUnitPromotion ? "1" : "0",
            ["rank"] = projectedRank.ToString(CultureInfo.InvariantCulture),
            ["exp"] = projectedExp.ToString(CultureInfo.InvariantCulture),
            ["skill_point"] = assets.SkillPoints.ToString(CultureInfo.InvariantCulture),
            ["ordinary_coin"] = assets.OrdinaryCoin.ToString(CultureInfo.InvariantCulture),
            ["dust"] = assets.Dust.ToString(CultureInfo.InvariantCulture),
            ["reijou"] = "0",
            ["gacha_reduction_point"] = assets.GachaReductionPoint.ToString(CultureInfo.InvariantCulture),
            ["conquest_palyable_condition_id"] = "0",
            ["total_medal_num"] = "0",
            // Expeditions reward conquest points on every completion, so this can no
            // longer be a constant — the result screen would show "+300" while the
            // header counter stayed at zero forever.
            ["conquest_point"] = assets.ConquestPoint.ToString(CultureInfo.InvariantCulture),
            ["max_stamina"] = stamina.MaxStamina.ToString(CultureInfo.InvariantCulture),
            ["stamina"] = stamina.CurrentStamina.ToString(CultureInfo.InvariantCulture),
            ["stamina_last_recovery_time"] = lastRecovery.ToString(
                ProtocolCodec.ServerTimeFormat,
                CultureInfo.InvariantCulture),
            ["stamina_full_recovery_time"] = fullRecovery.ToString(
                ProtocolCodec.ServerTimeFormat,
                CultureInfo.InvariantCulture),
            ["game_phase"] = TutorialProgression.ResolveGamePhase(
                    ResolveIntroductionCheckpoint(player))
                .ToString(CultureInfo.InvariantCulture)
        };
    }

    public static JsonObject BuildUserTutorial(PlayerRecord player)
    {
        var checkedFunctionIds = new JsonArray();
        foreach (var functionId in player.CheckedFunctionIds.Order())
        {
            checkedFunctionIds.Add(
                (JsonNode?)functionId.ToString(CultureInfo.InvariantCulture));
        }

        return new JsonObject
        {
            ["introduction_checkpoint"] = ResolveIntroductionCheckpoint(player).ToString(
                CultureInfo.InvariantCulture),
            ["introduction_gacha_units"] = new JsonArray(),
            ["checked_function_ids"] = checkedFunctionIds
        };
    }

    public static JsonArray BuildUserUnits(
        PlayerRecord player,
        bool includeStarterCompatibilitySkills = false,
        IReadOnlyList<PlayerUnitSkillRecord>? skillOverrides = null)
    {
        var units = new JsonArray();
        foreach (var unit in player.Units.OrderBy(entry => entry.UnitId))
        {
            units.Add(BuildUserUnit(
                unit,
                includeStarterCompatibilitySkills,
                skillOverrides));
        }

        return units;
    }

    public static JsonObject BuildUserUnit(
        PlayerUnitRecord unit,
        bool includeStarterCompatibilitySkills = false,
        IReadOnlyList<PlayerUnitSkillRecord>? skillOverrides = null) =>
        new()
        {
            ["got_date"] = unit.GotAt.ToString(
                ProtocolCodec.ServerTimeFormat,
                CultureInfo.InvariantCulture),
            ["unit_id"] = unit.UnitId.ToString(CultureInfo.InvariantCulture),
            ["entry_status"] = "0",
            ["level"] = unit.Level.ToString(CultureInfo.InvariantCulture),
            ["exp"] = unit.Exp.ToString(CultureInfo.InvariantCulture),
            ["promotion_level"] = unit.PromotionLevel.ToString(
                CultureInfo.InvariantCulture),
            ["unit_rank"] = unit.UnitRank.ToString(CultureInfo.InvariantCulture),
            ["skills"] = BuildUnitSkills(
                unit.UnitId,
                includeStarterCompatibilitySkills,
                skillOverrides),
            ["skill_max_step"] = unit.SkillMaxStep.ToString(
                CultureInfo.InvariantCulture),
            ["is_view_promotion"] = unit.IsViewPromotion ? "1" : "0",
            ["synonyms"] = BuildUnitSynonymSlots(unit.SynonymSlots),
            ["synonym_max_hp"] = unit.SynonymMaxHp.ToString(
                CultureInfo.InvariantCulture),
            ["synonym_attack"] = unit.SynonymAttack.ToString(
                CultureInfo.InvariantCulture)
        };

    /// <summary>
    /// Projects the unit's unlocked synonym slots as the client's
    /// <c>UserUnitSynonymResponseData</c> rows.
    /// </summary>
    /// <remarks>
    /// The array stays empty — never absent — for a unit with no unlocked slot, which is what the
    /// client has always received here and what its list binding expects. <c>synonym_id</c> 0 means
    /// the slot is open but carries no synonym; the slot still contributes its parameters, because
    /// those come from the slot level rather than from whatever is equipped.
    /// </remarks>
    private static JsonArray BuildUnitSynonymSlots(IReadOnlyList<PlayerUnitSynonymSlot>? slots)
    {
        var synonyms = new JsonArray();
        if (slots is null)
        {
            return synonyms;
        }

        foreach (var slot in slots.OrderBy(entry => entry.Slot))
        {
            synonyms.Add(new JsonObject
            {
                ["slot"] = slot.Slot.ToString(CultureInfo.InvariantCulture),
                ["level"] = slot.Level.ToString(CultureInfo.InvariantCulture),
                ["max_hp"] = slot.MaxHp.ToString(CultureInfo.InvariantCulture),
                ["attack"] = slot.Attack.ToString(CultureInfo.InvariantCulture),
                ["synonym_id"] = slot.SynonymId.ToString(CultureInfo.InvariantCulture)
            });
        }

        return synonyms;
    }

    public static JsonObject BuildUserDepositAmount(PlayerAssetBalances assets) =>
        new()
        {
            ["charge_coin"] = assets.PaidCoin.ToString(CultureInfo.InvariantCulture),
            ["free_coin"] = assets.FreeCoin.ToString(CultureInfo.InvariantCulture),
            ["month_charged"] = "0",
            ["last_charged_month"] = "0"
        };

    public static JsonArray BuildUserItems(
        PlayerRecord player,
        PlayerAssetBalances assets,
        IEnumerable<long>? changedItemIds = null) =>
        BuildUserItems(assets, changedItemIds, player);

    public static JsonArray BuildUserItems(
        PlayerAssetBalances assets,
        IEnumerable<long>? changedItemIds = null,
        PlayerRecord? player = null)
    {
        var itemAmounts = new Dictionary<long, long>();
        // The native client merges by ID; omitted exhausted stacks retain their old count.
        foreach (var itemId in changedItemIds ?? [])
            itemAmounts.TryAdd(itemId, 0);
        foreach (var item in assets.Items.Where(item => item.Amount > 0))
        {
            itemAmounts[item.ItemId] = checked(
                itemAmounts.GetValueOrDefault(item.ItemId) + item.Amount);
        }

        foreach (var itemId in HomeCustomizationOptions.FilterVerifiedBackgroundItemIds(
                     player?.HomeBackgroundEntitlementItemIds ?? [])
                     .Concat(HomeCustomizationOptions.FilterVerifiedBgmItemIds(
                         player?.HomeBgmEntitlementItemIds ?? []))
                     .Distinct()
                     .Order())
        {
            itemAmounts[itemId] = Math.Max(1, itemAmounts.GetValueOrDefault(itemId));
        }

        var items = new JsonArray();
        foreach (var item in itemAmounts.OrderBy(item => item.Key))
        {
            items.Add(
                new JsonObject
                {
                    ["item_id"] = item.Key.ToString(CultureInfo.InvariantCulture),
                    ["item_num"] = item.Value.ToString(CultureInfo.InvariantCulture)
                });
        }

        // A legacy BGM current-selection read-through is not an ownership grant.
        // Keep it out of user_items even while user_home_setting temporarily
        // carries the known client-resolvable ID.

        return items;
    }

    public static JsonArray BuildHomeCustomizationUserItems(PlayerRecord player) =>
        BuildUserItems(player, PlayerAssetBalances.Empty);

    public static JsonObject BuildUserHomeSetting(PlayerRecord player) =>
        new()
        {
            ["background_id"] = HomeCustomizationOptions
                .ResolveClientBackgroundSelectionItemId(
                    player.HomeBackgroundId,
                    player.HomeBackgroundEntitlementItemIds)
                .ToString(CultureInfo.InvariantCulture),
            ["bgm_id"] = HomeCustomizationOptions.ResolveClientBgmSelectionItemId(
                    player.HomeBgmId,
                    player.HomeBgmEntitlementItemIds,
                    player.AllowLegacyHomeBgmSelectionReadThrough)
                .ToString(CultureInfo.InvariantCulture)
        };

    private static JsonArray BuildUnitSkills(
        int unitId,
        bool includeStarterCompatibilitySkills,
        IReadOnlyList<PlayerUnitSkillRecord>? skillOverrides)
    {
        var skills = new JsonArray();
        var resolvedSkills = new Dictionary<int, PlayerUnitSkillRecord>();
        if (includeStarterCompatibilitySkills &&
            CompatibilityPlayerDefaults.StarterUnitSkills.TryGetValue(
                unitId,
                out var starterSkills))
        {
            foreach (var skill in starterSkills)
            {
                resolvedSkills[skill.Slot] = new PlayerUnitSkillRecord(
                    unitId,
                    LearningType: 0,
                    skill.Slot,
                    skill.SkillId,
                    skill.SkillLevel);
            }
        }

        foreach (var skill in skillOverrides ?? [])
        {
            if (skill.UnitId == unitId)
            {
                resolvedSkills[skill.SkillSlot] = skill;
            }
        }

        foreach (var skill in resolvedSkills.Values.OrderBy(entry => entry.SkillSlot))
        {
            skills.Add(
                new JsonObject
                {
                    ["slot"] = skill.SkillSlot.ToString(CultureInfo.InvariantCulture),
                    ["skill_id"] = skill.SkillId.ToString(CultureInfo.InvariantCulture),
                    ["skill_level"] = skill.SkillLevel.ToString(CultureInfo.InvariantCulture)
                });
        }

        return skills;
    }
}
