using System.Globalization;
using System.Text.Json.Nodes;
using LostFlag.Server.Storage;
using Npgsql;

namespace LostFlag.Server.Application;

internal sealed partial class SpecializedGameplayFlowService
{
    internal static JsonArray ProjectRaidRankingDecks(JsonArray snapshot)
    {
        // Old clears froze the shared equipment names. Translate only the raid
        // response; saved history and Total War retain their own contracts.
        var decks = snapshot.DeepClone().AsArray();
        foreach (var position in decks.OfType<JsonObject>()
            .SelectMany(deck => deck["positions"]!.AsArray()).OfType<JsonObject>())
        {
            // The native ranking window dereferences the mercenary wrapper
            // before checking mercenary_info. An empty wrapper selects the
            // position's own unit; a null wrapper crashes before that fallback.
            position["mercenary"] ??= new JsonObject();
        }
        foreach (var equipment in decks.OfType<JsonObject>()
            .SelectMany(deck => deck["positions"]!.AsArray()).OfType<JsonObject>()
            .SelectMany(position => position["equipments"]!.AsArray()).OfType<JsonObject>())
        {
            equipment["equipment_level"] ??= equipment["level"]?.DeepClone();
            equipment["equipment_extended_count"] ??= equipment["extended_count"]?.DeepClone();
            equipment.Remove("level");
            equipment.Remove("extended_count");
        }
        return decks;
    }

    private async Task<JsonArray> CaptureRankingDecksAsync(NpgsqlConnection c, NpgsqlTransaction t,
        long user, string mode, JsonArray decks, CancellationToken ct, int totalWarId = 0)
    {
        var player = await PostgresPlayerStore.ReadInTransactionAsync(c, t, user, ct);
        var units = player.Units.ToDictionary(unit => unit.UnitId);
        var frozenSkills = mode == "totalwar"
            ? await PostgresBattleSettlementStore.ReadUnitSkillsAsync(c, t, user, false, ct)
            : Array.Empty<PlayerUnitSkillRecord>();
        var parameters = services.GetRequiredService<NativeUnitParameterCalculator>();
        var result = new JsonArray();
        foreach (var source in decks.OfType<JsonObject>())
        {
            long strength = 0;
            long boostedStrength = 0;
            var positions = new JsonArray();
            foreach (var sourcePosition in source["positions"]!.AsArray().OfType<JsonObject>())
            {
                if (sourcePosition["mercenary"] is JsonObject guest)
                {
                    var info = guest["mercenary_info"]!.AsObject();
                    var frozenGuest = new JsonObject
                    {
                        ["pos"] = sourcePosition["pos"]!.DeepClone(), ["unit_id"] = "0",
                        [mode == "raid" ? "unit_level" : "level"] = info["level"]!.DeepClone(),
                        [mode == "raid" ? "unit_rank" : "rank"] = info["unit_rank"]!.DeepClone(),
                        [mode == "raid" ? "unit_promotion_level" : "promotion_level"] = info["promotion_level"]!.DeepClone(),
                        ["equipments"] = new JsonArray(), ["synonyms"] = info["synonyms"]!.DeepClone(),
                        ["mercenary"] = guest.DeepClone()
                    };
                    var power = LongNumber(info, "total_power");
                    strength = checked(strength + power);
                    boostedStrength = checked(boostedStrength + power);
                    if (mode == "totalwar")
                    {
                        foreach (var key in new[] { "skill_max_step", "synonym_max_hp", "synonym_attack" })
                            frozenGuest[key] = info[key]!.DeepClone();
                        if (!UnitRankEquipmentSlotPolicy.TryGetAllowedSlotCount(
                            services.GetRequiredService<AlphaPlayableUnitCatalog>(), Number(info, "unit_id"),
                            Number(info, "unit_rank"), out var slots)) throw GameplayMercenarySelection.Invalid();
                        frozenGuest["equipment_slot_num"] = PieceText(slots);
                        frozenGuest["skills"] = TotalWarSkills(info["skills"]!.AsArray());
                        var guestUnit = new PlayerUnitRecord(Number(info, "unit_id"), DateTimeOffset.UnixEpoch,
                            Number(info, "level"), 0, Number(info, "promotion_level"), Number(info, "unit_rank"),
                            Number(info, "skill_max_step"), Number(info, "is_view_promotion") == 1,
                            Number(info, "synonym_max_hp"), Number(info, "synonym_attack"));
                        if (!parameters.TryCalculate(guestUnit, out var guestStats) || guestStats is null) throw GameplayMercenarySelection.Invalid();
                        var boosts = services.GetRequiredService<TotalWarEventBoostCatalog>();
                        var gears = info["equipments"]!.DeepClone().AsArray();
                        foreach (var gear in gears.OfType<JsonObject>()) gear["skills"] = new JsonArray();
                        strength += TotalWarDisplayStrength(guestStats, info, gears, boosts, 0) - power;
                        boostedStrength += TotalWarDisplayStrength(guestStats, info, gears, boosts, totalWarId) - power;
                    }
                    positions.Add(frozenGuest);
                    continue;
                }
                var unitId = Number(sourcePosition, "unit_id");
                if (unitId == 0) continue;
                var unit = units[unitId];
                if (!parameters.TryCalculate(unit, out var stats) || stats is null)
                    throw Error("specialized_unit_parameters_unavailable", "玩法角色参数不完整。");
                if (mode != "totalwar")
                {
                    var skillLevels = Convert.ToInt64(await ScalarAsync(c, t,
                        "SELECT COALESCE(SUM(skill_level),0) FROM player_unit_skills WHERE user_id=@user AND unit_id=@unit;",
                        ct, ("user", user), ("unit", unit.UnitId)), CultureInfo.InvariantCulture);
                    strength = checked(strength + stats.NetMaxHp / 10 + stats.NetAttack + 10 * skillLevels);
                    boostedStrength = strength;
                }
                var equipments = new JsonArray();
                foreach (var sourceGear in sourcePosition["equipments"]!.AsArray().OfType<JsonObject>())
                {
                    var auth = Number(sourceGear, "auth_id");
                    if (auth == 0) continue;
                    PlayerEquipmentRecord equipment;
                    await using (var command = new NpgsqlCommand("""
                        SELECT equipment_id,status,level,exp,extended_count,got_at FROM player_equipments
                        WHERE user_id=@user AND auth_id=@auth AND sold_at IS NULL AND consumed_at IS NULL;
                        """, c, t))
                    {
                        Bind(command, ("user", user), ("auth", auth));
                        await using var reader = await command.ExecuteReaderAsync(ct);
                        if (!await reader.ReadAsync(ct)) throw Error("specialized_equipment_unavailable", "玩法镜子不存在。");
                        equipment = new(auth, reader.GetInt32(0), reader.GetInt32(1), reader.GetInt32(2),
                            reader.GetInt32(3), reader.GetInt32(4), reader.GetFieldValue<DateTimeOffset>(5));
                    }
                    var gear = services.GetRequiredService<EquipmentProtocolProjection>().Build(equipment);
                    var frozenGear = new JsonObject
                    {
                        ["slot"] = sourceGear["slot"]!.DeepClone(), ["equipment_id"] = gear["equipment_id"]!.DeepClone(),
                        ["level"] = gear["level"]!.DeepClone(), ["extended_count"] = gear["extended_count"]!.DeepClone(),
                        // Ranking responses describe ornament additions. Mirror
                        // base passives come from Master and extended_count.
                        ["skills"] = new JsonArray(), ["additional_parameters"] = gear["additional_parameters"]!.DeepClone()
                    };
                    if (mode == "totalwar")
                    {
                        frozenGear["auth_id"] = sourceGear["auth_id"]!.DeepClone();
                    }
                    equipments.Add(frozenGear);
                }
                var nativeUnit = PlayerProtocolProjection.BuildUserUnit(unit, false, frozenSkills);
                if (mode == "totalwar")
                {
                    var boosts = services.GetRequiredService<TotalWarEventBoostCatalog>();
                    strength = checked(strength + TotalWarDisplayStrength(stats, nativeUnit, equipments, boosts, 0));
                    boostedStrength = checked(boostedStrength + TotalWarDisplayStrength(stats, nativeUnit, equipments, boosts, totalWarId));
                }
                var frozenUnit = new JsonObject
                {
                    ["pos"] = sourcePosition["pos"]!.DeepClone(), ["unit_id"] = nativeUnit["unit_id"]!.DeepClone(),
                    [mode == "raid" ? "unit_level" : "level"] = nativeUnit["level"]!.DeepClone(),
                    [mode == "raid" ? "unit_rank" : "rank"] = nativeUnit["unit_rank"]!.DeepClone(),
                    [mode == "raid" ? "unit_promotion_level" : "promotion_level"] = nativeUnit["promotion_level"]!.DeepClone(),
                    ["synonyms"] = nativeUnit["synonyms"]!.DeepClone(), ["equipments"] = equipments, ["mercenary"] = null
                };
                if (mode == "totalwar")
                {
                    if (!UnitRankEquipmentSlotPolicy.TryGetAllowedSlotCount(
                        services.GetRequiredService<AlphaPlayableUnitCatalog>(), unitId, unit.UnitRank, out var slots))
                        throw Error("specialized_unit_parameters_unavailable", "玩法角色装备槽位不完整。");
                    foreach (var key in new[] { "skill_max_step", "synonym_max_hp", "synonym_attack" })
                        frozenUnit[key] = nativeUnit[key]!.DeepClone();
                    frozenUnit["equipment_slot_num"] = PieceText(slots);
                    frozenUnit["skills"] = TotalWarSkills(nativeUnit["skills"]!.AsArray());
                }
                positions.Add(frozenUnit);
            }
            var mercenary = positions.OfType<JsonObject>().SingleOrDefault(p => p["mercenary"] is not null)?["mercenary"] as JsonObject;
            result.Add(new JsonObject
            {
                ["deck_id"] = source["deck_id"]!.DeepClone(), ["positions"] = positions,
                ["auto_settings"] = source["auto_settings"]?.DeepClone(),
                ["strength"] = PieceText(strength), ["effective_boosted_strength"] = PieceText(boostedStrength),
                ["mercenary_user_info"] = mercenary is null ? null : new JsonObject
                {
                    ["user_id"] = mercenary["user_id"]!.DeepClone(), ["mercenary_id"] = mercenary["mercenary_id"]!.DeepClone(),
                    ["auth_id"] = mercenary["auth_id"]!.DeepClone(), ["pos"] = mercenary["pos"]!.DeepClone()
                },
                ["mercenary_info"] = mercenary?["mercenary_info"]?.DeepClone()
            });
        }
        return result;
    }

    // Reproduce the native high-score deck's CalculateStrength path. It sets
    // event effects on the frozen unit, but does not load the current player's
    // kaleidoscope into another player's historical ranking deck.
    internal static long TotalWarDisplayStrength(NativeUnitParameters stats, JsonObject unit,
        JsonArray equipments, TotalWarEventBoostCatalog boosts, int totalWarId)
    {
        var unitId = Number(unit, "unit_id");
        var definitions = UnitSkillLevelUpCatalog.EmbeddedDefault.Units.SelectMany(u => u.Skills)
            .GroupBy(s => s.SkillId).ToDictionary(g => g.Key, g => g.First().MasterType);
        long active = 0, passive = 0, equipmentHp = 0, equipmentAttack = 0, ornamentSkills = 0;
        foreach (var skill in unit["skills"]!.AsArray().OfType<JsonObject>())
        {
            var type = definitions.GetValueOrDefault(Number(skill, "skill_id"));
            if (type == 1) active = Number(skill, "skill_level");
            else if (type == 2) passive += Number(skill, "skill_level");
        }
        foreach (var gear in equipments.OfType<JsonObject>())
        {
            var id = Number(gear, "equipment_id");
            var extra = gear["additional_parameters"]!.AsObject();
            float Display(int type, string key)
            {
                float original = LongNumber(extra, key), value = original;
                foreach (var effect in boosts.For(totalWarId, 20, id, type))
                    value += original * (effect.Value / 10000f - 1f);
                return value;
            }
            equipmentHp += checked((long)MathF.Floor(Display(50, "max_hp") * .1f));
            equipmentAttack += checked((long)MathF.Floor(Display(40, "attack")));
            ornamentSkills += gear["skills"]!.AsArray().OfType<JsonObject>().Sum(s => LongNumber(s, "level"));
        }
        var hp = boosts.ApplyStat(totalWarId, 10, unitId, 50, stats.NetMaxHp, false);
        var attack = boosts.ApplyStat(totalWarId, 10, unitId, 40, stats.NetAttack, false);
        return checked(hp / 10 + attack + equipmentHp + equipmentAttack + 10 * (active + passive + ornamentSkills));
    }

    // UserTotalWarSkillResponseData uses id/level, unlike the common unit and
    // equipment projections' skill_id/skill_level fields.
    private static JsonArray TotalWarSkills(JsonArray skills) => new(skills.OfType<JsonObject>()
        .Select(skill => (JsonNode)new JsonObject
        {
            ["slot"] = skill["slot"]!.DeepClone(),
            ["id"] = skill["skill_id"]!.DeepClone(),
            ["level"] = skill["skill_level"]!.DeepClone()
        }).ToArray());
}
