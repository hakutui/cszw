using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using LostFlag.Server.Configuration;
using LostFlag.Server.Storage;
using Npgsql;

namespace LostFlag.Server.Application;

internal sealed partial class SpecializedGameplayFlowService
{
    private const string RaidSnapshotRevision = "raid-native/rewards-v2";

    private async Task<JsonObject> RaidStartAsync(NpgsqlConnection c, NpgsqlTransaction t, long user,
        JsonObject body, DateTimeOffset now, CancellationToken ct)
    {
        var raidId = Number(body, "raid_id");
        var level = Number(body, "raid_level");
        RequirePublishedId("raid", raidId, now);
        await RecoverExpiredRaidAsync(c, t, user, now, ct);
        await EnsureKaleidoscopeNotAssessedAsync(c, t, user, "raid", raidId, ct);
        var deckId = RaidStartDeckId(body);
        var groupId = RaidStartGroupId(body);
        var phaseNo = Number(body, "phase_no");
        var running = await ReadRaidBattleRowAsync(c, t, user, ct);
        if (running is not null)
        {
            if (running.RaidId != raidId || running.RaidLevel != level || running.PhaseNo != phaseNo || running.Status != 20)
                throw Error("raid_battle_running", "请先完成当前调伏战。");
            var runningSnapshot = await ReadRaidSnapshotAsync(c, t, running.BattleId, ct);
            if (runningSnapshot["deck_group_id"] is not null && Number(runningSnapshot, "deck_group_id") != groupId)
                throw Error("specialized_battle_conflict", "本次调伏战不能切换连队。");
            ValidateRaidGuestUse(body, running.Deck.AsArray(), deckId);
            await AddRaidAttemptAsync(c, t, user, running, deckId, now, ct);
            return new JsonObject { ["user_raid_boss_battle"] = await ReadRaidBattleAsync(c, t, user, raidId, ct) };
        }
        if (phaseNo != 1) throw Error("invalid_raid_phase", "新的调伏战必须从第一阶段开始。");
        var challenge = raidCatalog.Resolve(raidId, level);
        var deck = await NormalizeRaidDecksAsync(c, t, user, body["decks"], now, ct);
        RequireBattleDeck(deck, deckId);
        ValidateRaidGuestUse(body, deck, deckId);
        var snapshot = FreezeRaidRewards(challenge);
        await EnsurePieceCapacityAsync(c, t, user, "raid", raidId,
            Math.Max(1, snapshot["phases"]!.AsArray().Sum(p => p!["pieces"]!.AsArray().Count)), ct);
        await FreezeRaidLevelClearRewardsAsync(c, t, user, raidId, level, snapshot, ct);
        snapshot["contribution_bonus_by_deck"] = await FreezeRaidContributionAsync(c, t, user, raidId, deck, now, ct);
        snapshot["deck_group_id"] = groupId;
        snapshot["ranking_decks"] = await CaptureRankingDecksAsync(c, t, user, "raid", deck, ct);
        var hp = LongNumber(RaidSnapshotPhase(snapshot, phaseNo), "hp");
        var battleId = Guid.NewGuid();
        await ExecuteAsync(c, t, """
            INSERT INTO player_raid_boss_battles
                (battle_id,user_id,raid_id,raid_level,level_zone_id,current_phase_no,max_phase_no,status,
                 remaining_boss_hp,temporary_decks_json,sorted_out_decks_info_json,drop_info_json,
                 revision,result_json,started_at,updated_at)
            VALUES(@battle,@user,@raid,@level,@zone,1,@max,10,@hp,@deck,'[]'::jsonb,'[]'::jsonb,
                   @revision,@result,@now,@now);
            """, ct, ("battle", battleId), ("user", user), ("raid", raidId), ("level", level),
            ("zone", challenge.Zone.Id), ("max", challenge.Zone.MaxPhaseNo), ("hp", hp),
            ("deck", deck), ("revision", RaidSnapshotRevision), ("result", snapshot), ("now", now));
        await AddRaidAttemptAsync(c, t, user, new(battleId, raidId, level, phaseNo, deck, hp, 20), deckId, now, ct);
        return new JsonObject { ["user_raid_boss_battle"] = await ReadRaidBattleAsync(c, t, user, raidId, ct) };
    }

    private static int RaidStartDeckId(JsonObject body)
    {
        // The 7.4.0 client selects a deck through a nested group/id reference.
        // Retain the earlier flat request without accepting conflicting identities.
        int deckId;
        if (body.ContainsKey("deck"))
        {
            var deck = body["deck"] as JsonObject
                ?? throw Error("invalid_specialized_body", "调伏战编队引用格式不正确。");
            SpecializedDeckPolicy.ValidateIdentity(SpecializedDeckMode.Raid, Number(deck, "deck_group_id"));
            deckId = Number(deck, "deck_id");
            if (body.ContainsKey("deck_id") && Number(body, "deck_id") != deckId)
                throw Error("specialized_battle_conflict", "调伏战编队引用不一致。");
        }
        else deckId = Number(body, "deck_id");
        if (body.ContainsKey("deck_group_id"))
            SpecializedDeckPolicy.ValidateIdentity(SpecializedDeckMode.Raid, Number(body, "deck_group_id"));
        if (deckId is < 1 or > SpecializedDeckPolicy.MaxDecks)
            throw Error("invalid_specialized_deck", "调伏战编队编号不正确。");
        return deckId;
    }

    private static int RaidStartGroupId(JsonObject body)
    {
        var nested = body["deck"] as JsonObject;
        var group = nested is not null ? Number(nested, "deck_group_id")
            : body["deck_group_id"] is not null ? Number(body, "deck_group_id") : 1;
        SpecializedDeckPolicy.ValidateIdentity(SpecializedDeckMode.Raid, group);
        if (body["deck_group_id"] is not null && Number(body, "deck_group_id") != group)
            throw Error("specialized_battle_conflict", "调伏战连队引用不一致。");
        return group;
    }

    private async Task<JsonObject> RaidFinishAsync(NpgsqlConnection c, NpgsqlTransaction t, long user,
        JsonObject body, DateTimeOffset now, CancellationToken ct)
    {
        var battle = await ReadRaidBattleRowAsync(c, t, user, ct)
            ?? throw Error("raid_battle_missing", "没有待结算的调伏战。");
        if (battle.Status != 10) throw Error("raid_battle_not_started", "调伏战当前阶段尚未开战或已结算。");
        ValidateIdentity(body, "raid_id", battle.RaidId);
        ValidateIdentity(body, "raid_level", battle.RaidLevel);
        ValidateIdentity(body, "phase_no", battle.PhaseNo);
        var boss = body["boss_info"] as JsonObject
            ?? throw Error("invalid_raid_result", "调伏战结算缺少首领状态。");
        var hp = LongNumber(boss, "hp");
        var berserk = Number(boss, "berserk_level");
        var gauge = LongNumber(boss, "berserk_gauge");
        var skill = LongNumber(boss, "skill_power");
        if (hp < 0 || hp > battle.RemainingHp || berserk < 0 || gauge < 0 || skill < 0)
            throw Error("invalid_raid_result", "调伏战首领状态不正确。");
        var snapshot = await ReadRaidSnapshotAsync(c, t, battle.BattleId, ct);
        var won = hp == 0;
        var phase = RaidSnapshotPhase(snapshot, battle.PhaseNo);
        if (won)
        {
            var attempts = await ReadRaidAttemptsAsync(c, t, battle.BattleId, ct);
            var attempt = attempts.OfType<JsonObject>().Single(a => Number(a, "is_committed") == 0);
            phase["cleared_deck_id"] = attempt["deck_id"]!.DeepClone();
            ApplyRaidSkillReward(battle.RaidId, battle.RaidLevel, phase,
                battle.Deck.AsArray().OfType<JsonObject>().Single(d => Number(d, "deck_id") == Number(attempt, "deck_id")));
        }
        var last = battle.PhaseNo == snapshot["phases"]!.AsArray().Count;
        var nextPhase = won && !last ? battle.PhaseNo + 1 : battle.PhaseNo;
        await ExecuteAsync(c, t, """
            UPDATE player_raid_boss_battles SET status=20,remaining_boss_hp=@hp,
                berserk_level=@berserk,berserk_gauge=@gauge,remaining_boss_skill_power=@skill,
                current_phase_no=@phase,result_json=@result,drop_info_json=@drops,updated_at=@now,
                sorted_out_decks_info_json=(SELECT jsonb_agg(
                    CASE WHEN (r->>'is_committed')='0' THEN r || '{"is_committed":"1"}'::jsonb ELSE r END)
                    FROM jsonb_array_elements(sorted_out_decks_info_json) r)
            WHERE battle_id=@battle AND completed_at IS NULL;
            """, ct, ("hp", won && !last ? LongNumber(RaidSnapshotPhase(snapshot, nextPhase), "hp") : hp),
            ("berserk", won ? 0 : berserk), ("gauge", won ? 0L : gauge), ("skill", won ? 0L : skill),
            ("phase", nextPhase), ("result", snapshot), ("drops", RaidPendingDrops(snapshot)),
            ("now", now), ("battle", battle.BattleId));
        return await RaidSettlementResponseAsync(c, t, user, battle, snapshot, won && last,
            won && last, now, ct);
    }

    private async Task<JsonObject> RaidRetireAsync(NpgsqlConnection c, NpgsqlTransaction t, long user,
        JsonObject body, DateTimeOffset now, CancellationToken ct)
    {
        var battle = await ReadRaidBattleRowAsync(c, t, user, ct)
            ?? throw Error("raid_battle_missing", "没有待停止的调伏战。");
        ValidateIdentity(body, "raid_id", battle.RaidId);
        var useTicket = Number(body, "is_use_ticket");
        if (useTicket is not (0 or 1)) throw Error("invalid_raid_retire", "调伏战撤退参数不正确。");
        // Legacy runs cannot re-award rewards already issued by the previous implementation.
        var snapshot = useTicket == 1 ? await ReadRaidSnapshotAsync(c, t, battle.BattleId, ct)
            : JsonNode.Parse((string?)await ScalarAsync(c, t,
                "SELECT result_json::text FROM player_raid_boss_battles WHERE battle_id=@battle;",
                ct, ("battle", battle.BattleId)) ?? "{}")!.AsObject();
        var response = await RaidSettlementResponseAsync(c, t, user, battle, snapshot, useTicket == 1,
            false, now, ct);
        if (useTicket == 0) snapshot["reward_discarded"] = true;
        await ExecuteAsync(c, t, """
            UPDATE player_raid_boss_battles SET status=3,outcome='retired',completed_at=@now,
                result_json=@result,updated_at=@now WHERE battle_id=@battle AND completed_at IS NULL;
            """, ct, ("battle", battle.BattleId), ("now", now), ("result", snapshot));
        response["user_raid_boss_battle"] = null;
        return response;
    }

    private async Task<JsonObject> RaidSkipAsync(NpgsqlConnection c, NpgsqlTransaction t, long user,
        JsonObject body, DateTimeOffset now, CancellationToken ct)
    {
        var id = Number(body, "raid_id");
        var level = Number(body, "raid_level");
        var count = Number(body, "skip_num");
        var deckId = RaidStartDeckId(body);
        var groupId = RaidStartGroupId(body);
        RequirePublishedId("raid", id, now);
        await RecoverExpiredRaidAsync(c, t, user, now, ct);
        await EnsureKaleidoscopeNotAssessedAsync(c, t, user, "raid", id, ct);
        // Publish the same local limit that the native raid skip window reads.
        if (count is < 1 or > RaidSkipGameSettingsProjectionPolicy.LimitSkipNum)
            throw Error("invalid_raid_skip_num", "调伏战扫荡次数不正确。");
        if (await ReadRaidBattleRowAsync(c, t, user, ct) is not null)
            throw Error("raid_battle_running", "请先完成当前调伏战。");
        await EnsurePieceCapacityAsync(c, t, user, "raid", id, 1, ct);
        var cleared = await ScalarAsync(c, t, """
            SELECT EXISTS(SELECT 1 FROM player_raid_boss_battles
                WHERE user_id=@user AND raid_id=@raid AND raid_level>=@level AND outcome='finished'
                    AND status=30 AND remaining_boss_hp=0 AND completed_at IS NOT NULL);
            """, ct, ("user", user), ("raid", id), ("level", level));
        if (cleared is not true) throw Error("raid_skip_not_cleared", "请先突破该等级的全部战局。");
        var saved = await PostgresSpecializedDeckStore.ReadInTransactionAsync(c, t, user, ct);
        // Native skip has no group field. Preserve its legacy group-one default;
        // explicit callers may select a group without inferring it from saves.
        var savedDecks = DeckFlowService.BuildUserDecks(saved.RaidGroups.Single(g => g.GroupId == groupId).Decks);
        if (GameplayMercenarySelection.Split(body, user) is not null)
        {
            var guestDeckId = Number(body, "mercenary_deck_id");
            var guestDeck = savedDecks.OfType<JsonObject>().SingleOrDefault(d => Number(d, "deck_id") == guestDeckId)
                ?? throw GameplayMercenarySelection.Invalid();
            AttachSplitMercenary(guestDeck, body, user);
        }
        else if (body["mercenary_deck_id"] is not null && Number(body, "mercenary_deck_id") != 0)
            throw GameplayMercenarySelection.Invalid();
        var decks = await NormalizeRaidDecksAsync(c, t, user, savedDecks, now, ct);
        RequireBattleDeck(decks, deckId);
        var challenge = raidCatalog.Resolve(id, level);
        var before = await ReadRaidPlayerProjectionAsync(c, t, user, now, ct);
        var rewards = new JsonArray(); var pieces = new JsonArray();
        var totals = EmptyRaidReward(); var point = 0L; var basePoint = 0L;
        var contribution = await FreezeRaidContributionAsync(c, t, user, id, decks, now, ct);
        for (var index = 0; index < count; index++)
        {
            var snapshot = FreezeRaidRewards(challenge);
            await FreezeRaidLevelClearRewardsAsync(c, t, user, id, level, snapshot, ct);
            snapshot["contribution_bonus_by_deck"] = contribution.DeepClone();
            snapshot["deck_group_id"] = groupId;
            snapshot["ranking_decks"] = await CaptureRankingDecksAsync(c, t, user, "raid", decks, ct);
            foreach (var phase in snapshot["phases"]!.AsArray().OfType<JsonObject>())
            {
                phase["cleared_deck_id"] = deckId.ToString(CultureInfo.InvariantCulture);
                ApplyRaidSkillReward(id, level, phase,
                    decks.OfType<JsonObject>().Single(d => Number(d, "deck_id") == deckId));
            }
            var battleId = Guid.NewGuid();
            await ExecuteAsync(c, t, """
                INSERT INTO player_raid_boss_battles(battle_id,user_id,raid_id,raid_level,level_zone_id,
                    current_phase_no,max_phase_no,status,remaining_boss_hp,temporary_decks_json,
                    revision,result_json,started_at,updated_at)
                VALUES(@battle,@user,@raid,@level,@zone,@max,@max,20,0,@decks,@revision,@result,@now,@now);
                """, ct, ("battle", battleId), ("user", user), ("raid", id), ("level", level),
                ("zone", challenge.Zone.Id), ("max", challenge.Zone.MaxPhaseNo), ("decks", decks),
                ("revision", RaidSnapshotRevision), ("result", snapshot), ("now", now));
            var battle = new RaidBattleRow(battleId, id, level, challenge.Zone.MaxPhaseNo, decks, 0, 20);
            if (index == 0)
                foreach (var guest in decks.OfType<JsonObject>().SelectMany(d => d["positions"]!.AsArray())
                    .OfType<JsonObject>().Select(p => p["mercenary"]).OfType<JsonObject>())
                    await PostgresGameplayMercenaryUses.RecordAsync(c, t, user, "raid", battleId, guest, now, ct,
                        enableDailyBorrowLimit);
            var settlement = await ClaimRaidRewardsAsync(c, t, user, battle, snapshot, true, now, ct, useSkipTicket: true);
            // Native skip gives every saved formation the full cleared-phase
            // base EXP. Phase winners still own all existing bonus entitlements;
            // do not run player growth again for the remaining formations.
            await ApplyRaidSkipRemainingUnitExperienceAsync(c, t, user, decks, deckId,
                checked((int)LongNumber(settlement.Reward, "unit_exp")), ct);
            point = checked(point + settlement.Point);
            basePoint = checked(basePoint + settlement.BasePoint);
            foreach (var row in settlement.Rewards) rewards.Add(row!.DeepClone());
            foreach (var row in settlement.Pieces) pieces.Add(row!.DeepClone());
            foreach (var key in new[] { "user_exp", "unit_exp", "ordinary_coin", "skill_point" })
                totals[key] = checked(LongNumber(totals, key) + LongNumber(settlement.Reward, key)).ToString(CultureInfo.InvariantCulture);
        }
        var after = await ReadRaidPlayerProjectionAsync(c, t, user, now, ct,
            [challenge.Raid.BattleTicketItemId, OrdinaryBattleSkipGameSettingsProjectionPolicy.SkipTicketItemId]);
        return RaidResponse(before, after, totals, rewards, pieces, point, basePoint,
            await ReadRaidBattleAsync(c, t, user, id, ct), await ReadRaidStatusAsync(c, t, user, id, ct));
    }

    private async Task ApplyRaidSkipRemainingUnitExperienceAsync(NpgsqlConnection c, NpgsqlTransaction t,
        long user, JsonArray decks, int creditedDeckId, int baseExperience, CancellationToken ct)
    {
        if (baseExperience == 0) return;
        var recipients = decks.OfType<JsonObject>().Where(d => Number(d, "deck_id") != creditedDeckId)
            .SelectMany(d => d["positions"]!.AsArray().OfType<JsonObject>())
            .Where(p => p["mercenary"] is null or JsonObject { Count: 0 })
            .Select(p => ParseDeckInt(p["unit_id"])).Where(id => id > 0).Distinct().ToArray();
        if (recipients.Length == 0) return;
        var player = await PostgresPlayerStore.ReadInTransactionAsync(c, t, user, ct);
        var owned = player.Units.ToDictionary(unit => unit.UnitId);
        var catalog = services.GetRequiredService<BattleGrowthCatalog>();
        foreach (var unitId in recipients)
        {
            var change = BattleGrowthPolicy.ApplyUnitGrowth(owned[unitId], baseExperience,
                player.UserRank, catalog);
            await ExecuteAsync(c, t,
                "UPDATE player_units SET level=@level,exp=@exp WHERE user_id=@user AND unit_id=@unit;",
                ct, ("user", user), ("unit", unitId), ("level", change.After.Level), ("exp", change.After.Exp));
        }
    }

    private JsonObject FreezeRaidRewards(RaidChallenge challenge)
    {
        var phases = new JsonArray();
        foreach (var phase in challenge.Phases)
        {
            var drops = raidCatalog.RollDrops(challenge.Raid.Id, challenge.Level, phase.PhaseNo,
                RandomNumberGenerator.GetInt32);
            var dropAssets = new JsonArray(drops.Assets.Select(m => (JsonNode)new JsonObject
                { ["type"] = m.AssortmentType, ["id"] = m.AssetId, ["num"] = m.Delta }).ToArray());
            var phaseSnapshot = new JsonObject
            {
                ["phase_no"] = phase.PhaseNo, ["hp"] = RaidBossHealthPolicy.Calculate(challenge, phase, raidCatalog),
                ["user_exp"] = phase.RewardUserExp, ["unit_exp"] = phase.RewardUnitExp,
                ["ordinary_coin"] = phase.RewardOrdinaryCoin, ["skill_point"] = phase.RewardSkillPoint,
                ["event_point"] = phase.RewardEventPoint, ["assets"] = dropAssets,
                ["generators"] = new JsonArray(drops.PieceGeneratorIds.Select(i => (JsonNode)JsonValue.Create(i)!).ToArray()),
                ["pieces"] = new JsonArray()
            };
            FreezeRaidPieces(phaseSnapshot);
            phases.Add(phaseSnapshot);
        }
        var all = challenge.Zone.AllPhaseAchieveReward;
        if (all.NumMin != all.NumMax)
            throw Error("raid_all_phase_reward_unrecovered", "调伏战全战局奖励数量规则尚未恢复。");
        return new JsonObject
        {
            ["revision"] = RaidSnapshotRevision, ["reward_committed"] = false,
            ["ticket_item_id"] = challenge.Raid.BattleTicketItemId, ["event_group_id"] = challenge.Raid.EventGroupId,
            ["phases"] = phases, ["all_phase_reward"] = new JsonObject
                { ["type"] = all.AssortmentType, ["id"] = all.AssetId, ["num"] = all.NumMin }
        };
    }

    private async Task FreezeRaidLevelClearRewardsAsync(NpgsqlConnection c, NpgsqlTransaction t, long user,
        int raidId, int level, JsonObject snapshot, CancellationToken ct)
    {
        var paid = new HashSet<int>();
        var highest = Convert.ToInt32(await ScalarAsync(c, t, """
            SELECT COALESCE((SELECT raid_level FROM player_raid_boss_battles
                WHERE user_id=@user AND raid_id=@raid AND outcome='finished' AND status=30
                    AND remaining_boss_hp=0 AND completed_at IS NOT NULL
                ORDER BY raid_level DESC LIMIT 1),0);
            """, ct, ("user", user), ("raid", raidId)), CultureInfo.InvariantCulture);
        await using (var command = new NpgsqlCommand("""
            SELECT raid_level FROM player_raid_level_clear_claims
            WHERE user_id=@user AND raid_id=@raid;
            """, c, t))
        {
            command.Parameters.AddWithValue("user", user); command.Parameters.AddWithValue("raid", raidId);
            await using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                paid.Add(reader.GetInt32(0));
            }
        }
        var plan = new JsonArray();
        for (var candidate = 1; candidate <= Math.Max(level, highest); candidate++)
        {
            if (paid.Contains(candidate)) continue;
            var all = raidCatalog.Resolve(raidId, candidate).Zone.AllPhaseAchieveReward;
            if (all.NumMin != all.NumMax)
                throw Error("raid_all_phase_reward_unrecovered", "调伏战制霸奖励数量规则尚未恢复。");
            plan.Add(new JsonObject { ["level"] = candidate, ["type"] = all.AssortmentType,
                ["id"] = all.AssetId, ["num"] = all.NumMin });
        }
        snapshot["level_clear_rewards"] = plan;
    }

    private async Task<long> ClaimRaidLevelClearRewardsAsync(NpgsqlConnection c, NpgsqlTransaction t, long user,
        RaidBattleRow battle, JsonObject snapshot, DateTimeOffset now, CancellationToken ct, JsonArray rewards)
    {
        // Pending pre-upgrade battles keep their frozen current-level amount.
        if (snapshot["level_clear_rewards"] is null)
            await FreezeRaidLevelClearRewardsAsync(c, t, user, battle.RaidId, battle.RaidLevel, snapshot, ct);
        var claimed = new JsonArray();
        var points = 0L;
        foreach (var entry in snapshot["level_clear_rewards"]!.AsArray().OfType<JsonObject>())
        {
            var level = Number(entry, "level");
            var all = level == battle.RaidLevel ? snapshot["all_phase_reward"]!.AsObject() : entry;
            if (Number(all, "type") == 1031 && LongNumber(all, "id") == Number(snapshot, "event_group_id"))
                points = checked(points + LongNumber(all, "num"));
            else await GrantAssetsAsync(c, t, user, "raid-all-phase", battle.RaidId,
                [new(Number(all, "type"), LongNumber(all, "id"), LongNumber(all, "num"))], now, ct, rewards, rewardType: "40");
            claimed.Add(level);
        }
        snapshot["claimed_level_clear_levels"] = claimed;
        return points;
    }

    private async Task<JsonArray> NormalizeRaidDecksAsync(NpgsqlConnection c, NpgsqlTransaction t,
        long user, JsonNode? node, DateTimeOffset now, CancellationToken ct)
    {
        var input = node?.DeepClone() as JsonArray ?? throw Error("invalid_specialized_body", "调伏战编队格式不正确。");
        foreach (var deck in input.OfType<JsonObject>())
        {
            deck["ruin_id"] = deck["ruin_id"] is null ? 0 : ParseIntNode(deck["ruin_id"]);
            foreach (var position in deck["positions"]?.AsArray().OfType<JsonObject>() ?? [])
            {
                if (position["mercenary"] is null) position.Remove("mercenary");
                foreach (var equipment in position["equipments"]?.AsArray().OfType<JsonObject>() ?? [])
                {
                    equipment["slot"] = ParseIntNode(equipment["slot"]);
                    equipment["auth_id"] = ParseIntNode(equipment["auth_id"]);
                }
                position["pos"] = ParseIntNode(position["pos"]);
                position["unit_id"] = ParseIntNode(position["unit_id"]);
            }
            deck["deck_id"] = ParseIntNode(deck["deck_id"]);
            if (deck["auto_settings"] is JsonObject settings)
            {
                if (settings["deck_id"] is not null && ParseIntNode(settings["deck_id"]) != Number(deck, "deck_id") ||
                    settings["ruin_id"] is not null && ParseIntNode(settings["ruin_id"]) != 0 ||
                    settings["deck_group_id"] is not null && ParseIntNode(settings["deck_group_id"]) is not (0 or 1 or 2))
                    throw Error("invalid_specialized_body", "调伏战自动设置与编队不一致。");
                settings.Remove("deck_id"); settings.Remove("ruin_id"); settings.Remove("deck_group_id");
                settings["auto_loop_start"] = ParseIntNode(settings["auto_loop_start"]);
                settings["auto_loop_end"] = ParseIntNode(settings["auto_loop_end"]);
                settings["auto_timeline_skip_setting"] = ParseIntNode(settings["auto_timeline_skip_setting"]);
                foreach (var entry in settings["auto_timeline"]?.AsArray().OfType<JsonObject>() ?? [])
                {
                    entry["id"] = ParseIntNode(entry["id"]); entry["pos"] = ParseIntNode(entry["pos"]);
                    entry["auto_setting"] = ParseIntNode(entry["auto_setting"]);
                }
            }
        }
        // Passive exploration freezes its mirrors for disposal, as in Total War;
        // it does not prevent the same owned mirrors from entering a raid.
        return await NormalizeBattleDecksAsync(c, t, user, input, now, ct,
            allowRaidRuinExplorationEquipment: true);
    }

    private static int ParseIntNode(JsonNode? node) => node switch
    {
        JsonValue value when value.TryGetValue<int>(out var number) => number,
        JsonValue value when value.TryGetValue<long>(out var longNumber) => checked((int)longNumber),
        JsonValue value when value.TryGetValue<string>(out var text) && int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) => parsed,
        _ => throw Error("invalid_specialized_body", "调伏战编队格式不正确。")
    };

    private void FreezeRaidPieces(JsonObject phase)
    {
        var pieces = phase["pieces"]!.AsArray();
        foreach (var generator in phase["generators"]!.AsArray())
        {
            var grant = raidCatalog.CreatePiece(generator!.GetValue<int>(), RandomNumberGenerator.GetInt32,
                configuration.GetValue("GameplayPublication:UseCompatiblePieceProfiles", true));
            pieces.Add(PieceJson(0, grant.RaidId, grant.ElementId, grant.Rarity, grant.Cost,
                grant.EffectId, grant.EffectSize, grant.EffectValue, "raid"));
        }
    }

    private static JsonObject RaidSnapshotPhase(JsonObject snapshot, int phase) =>
        snapshot["phases"]!.AsArray().OfType<JsonObject>().Single(p => Number(p, "phase_no") == phase);

    private static async Task<JsonObject> ReadRaidSnapshotAsync(NpgsqlConnection c, NpgsqlTransaction t,
        Guid battle, CancellationToken ct)
    {
        var json = (string?)await ScalarAsync(c, t,
            "SELECT result_json::text FROM player_raid_boss_battles WHERE battle_id=@battle;", ct, ("battle", battle));
        var snapshot = JsonNode.Parse(json ?? "{}")!.AsObject();
        if (StringValue(snapshot["revision"]) is not ("raid-native/rewards-v1" or RaidSnapshotRevision) || snapshot["reward_committed"]?.GetValue<bool>() != false)
            throw Error("raid_snapshot_unavailable", "调伏战奖励快照不可用，请无消耗撤退后重新挑战。");
        return snapshot;
    }

    private static async Task<JsonArray> ReadRaidAttemptsAsync(NpgsqlConnection c, NpgsqlTransaction t,
        Guid battle, CancellationToken ct) => JsonNode.Parse((string?)await ScalarAsync(c, t,
            "SELECT sorted_out_decks_info_json::text FROM player_raid_boss_battles WHERE battle_id=@battle;",
            ct, ("battle", battle)) ?? "[]")!.AsArray();

    private static JsonArray RaidPendingDrops(JsonObject snapshot)
    {
        var drops = new JsonArray();
        foreach (var phase in snapshot["phases"]!.AsArray().OfType<JsonObject>().Where(p => p["cleared_deck_id"] is not null))
        {
            foreach (var (asset, index) in phase["assets"]!.AsArray().OfType<JsonObject>().Select((row, index) => (row, index)))
                drops.Add(new JsonObject { ["reward_type"] = Number(asset, "type").ToString(CultureInfo.InvariantCulture),
                    ["reward_id"] = LongNumber(asset, "id").ToString(CultureInfo.InvariantCulture),
                    ["reward_num"] = LongNumber(asset, "num").ToString(CultureInfo.InvariantCulture),
                    ["is_effective"] = "1", ["is_add_skill"] = phase["skill_asset_start"] is not null && index >= Number(phase, "skill_asset_start") ? "1" : "0" });
            foreach (var (generator, index) in phase["generators"]!.AsArray().Select((row, index) => (row, index)))
                drops.Add(new JsonObject { ["reward_type"] = "7012", ["reward_id"] = generator!.ToString(),
                    ["reward_num"] = "1", ["is_effective"] = "1", ["is_add_skill"] = phase["skill_generator_start"] is not null && index >= Number(phase, "skill_generator_start") ? "1" : "0" });
        }
        return ExpeditionDrawingSelectionPolicy.FilterDisabledRaidDrops(drops);
    }

    private async Task<JsonObject> RaidSettlementResponseAsync(NpgsqlConnection c, NpgsqlTransaction t, long user,
        RaidBattleRow battle, JsonObject snapshot, bool claim, bool fullClear, DateTimeOffset now, CancellationToken ct)
    {
        var before = await ReadRaidPlayerProjectionAsync(c, t, user, now, ct);
        var settlement = claim ? await ClaimRaidRewardsAsync(c, t, user, battle, snapshot, fullClear, now, ct)
            : new RaidSettlement(EmptyRaidReward(), new JsonArray(), new JsonArray(), 0, 0);
        var after = await ReadRaidPlayerProjectionAsync(c, t, user, now, ct,
            claim ? [LongNumber(snapshot, "ticket_item_id")] : null);
        return RaidResponse(before, after, settlement.Reward, settlement.Rewards, settlement.Pieces, settlement.Point, settlement.BasePoint,
            await ReadRaidBattleAsync(c, t, user, battle.RaidId, ct), await ReadRaidStatusAsync(c, t, user, battle.RaidId, ct));
    }

    private async Task<RaidSettlement> ClaimRaidRewardsAsync(NpgsqlConnection c, NpgsqlTransaction t, long user,
        RaidBattleRow battle, JsonObject snapshot, bool fullClear, DateTimeOffset now, CancellationToken ct,
        bool useSkipTicket = false)
    {
        var cleared = snapshot["phases"]!.AsArray().OfType<JsonObject>().Where(p => p["cleared_deck_id"] is not null).ToArray();
        if (cleared.Length == 0 || snapshot["reward_committed"]?.GetValue<bool>() != false)
            throw Error("raid_reward_unavailable", "没有可确定的调伏战战果。");
        await EnsurePieceCapacityAsync(c, t, user, "raid", battle.RaidId,
            cleared.Sum(p => p["pieces"]!.AsArray().Count), ct, battle.BattleId);
        var cost = new List<PlayerAssetMutation> { new(FirstNormalStageSettlementPolicy.ItemAssortmentType,
            LongNumber(snapshot, "ticket_item_id"), -1) };
        if (useSkipTicket) cost.Add(new(FirstNormalStageSettlementPolicy.ItemAssortmentType,
            OrdinaryBattleSkipGameSettingsProjectionPolicy.SkipTicketItemId, -1));
        var key = "raid-commit:" + battle.BattleId.ToString("N");
        var spend = await (assets ?? throw Error("specialized_storage_unavailable", "玩法奖励需要 PostgreSQL 存储。"))
            .TransactInTransactionAsync(c, t, new(user, key, key, "raid-ticket", battle.RaidId, cost, "{}", now), ct);
        if (spend.Status != PlayerAssetTransactionStatus.Completed)
            throw Error("raid_ticket_not_enough", "调伏战祓玉串或扫荡券不足。");
        var rewards = new JsonArray(); var pieces = new JsonArray();
        var reward = EmptyRaidReward(); var point = 0L; var basePoint = 0L;
        var stamina = await SpendStaminaAsync(c, t, user, 0, now, ct);
        foreach (var phase in cleared)
        {
            var deck = battle.Deck.AsArray().OfType<JsonObject>().Single(d => Number(d, "deck_id") == Number(phase, "cleared_deck_id"));
            var bonusCoin = checked(LongNumber(phase, "ordinary_coin") *
                (BattleMechanismSnapshot.Read(deck)?.CoinBasisPoints ?? 0) / 10_000);
            var mutations = phase["assets"]!.AsArray().OfType<JsonObject>()
                .Select(a => new PlayerAssetMutation(Number(a, "type"), LongNumber(a, "id"), LongNumber(a, "num"))).ToList();
            mutations.Add(new(1101, 0, LongNumber(phase, "ordinary_coin")));
            mutations.Add(new(3201, 0, LongNumber(phase, "skill_point")));
            // Native independent rolls can repeat a stackable asset. The ledger
            // requires one mutation per key; drawings remain individual instances.
            var posting = mutations.Where(m => m.AssortmentType != 2202)
                .GroupBy(m => (m.AssortmentType, m.AssetId))
                .Select(group => new PlayerAssetMutation(group.Key.AssortmentType,
                    group.Key.AssetId, group.Sum(m => m.Delta)))
                .Concat(mutations.Where(m => m.AssortmentType == 2202)).ToArray();
            var phaseRewards = new JsonArray();
            await GrantAssetsAsync(c, t, user, "raid", battle.RaidId, posting, now, ct, phaseRewards, rewardType: "50");
            foreach (var row in ProjectRaidPhaseRewards(phase, phaseRewards)) rewards.Add(row!.DeepClone());
            if (bonusCoin > 0)
            {
                var bonusRewards = new JsonArray();
                await GrantAssetsAsync(c, t, user, BattleStartMechanismPolicy.CoinBonusSource, battle.RaidId,
                    [new(1101, 0, bonusCoin)], now, ct, bonusRewards, rewardType: "70");
                foreach (var row in bonusRewards.OfType<JsonObject>())
                {
                    rewards.Add(row.DeepClone());
                }
            }
            foreach (var piece in phase["pieces"]!.AsArray().OfType<JsonObject>())
            {
                var auth = await InsertPieceAsync(c, t, "player_raid_pieces", "raid_id", "raid_piece_element_id",
                    "raid_piece_effect_id", user, battle.RaidId, Number(piece, "raid_piece_element_id"),
                    Number(piece, "rarity"), Number(piece, "cost"), Number(piece, "raid_piece_effect_id"),
                    Number(piece, "effect_size"), Number(piece, "effect_value"), now, ct, battle.BattleId);
                var granted = piece.DeepClone().AsObject(); granted["auth_id"] = auth.ToString(CultureInfo.InvariantCulture);
                pieces.Add(granted);
            }
            foreach (var row in ProjectRaidPieceRewards(phase)) rewards.Add(row!.DeepClone());
            var growth = await ApplySpecializedGrowthAsync(c, t, user, deck, Number(phase, "user_exp"),
                Number(phase, "unit_exp"), stamina, now, ct);
            stamina = growth.Stamina;
            reward["boost_user_exp"] = checked(LongNumber(reward, "boost_user_exp") +
                (growth.Growth?.BoostUserExperience ?? 0)).ToString(CultureInfo.InvariantCulture);
            reward["boost_unit_exp"] = checked(LongNumber(reward, "boost_unit_exp") +
                (growth.Growth?.BoostUnitExperience ?? 0)).ToString(CultureInfo.InvariantCulture);
            reward["boost_ordinary_coin"] = checked(LongNumber(reward, "boost_ordinary_coin") + bonusCoin)
                .ToString(CultureInfo.InvariantCulture);
            var phaseBase = LongNumber(phase, "event_point");
            var bonus = snapshot["contribution_bonus_by_deck"]?[Number(phase, "cleared_deck_id").ToString(CultureInfo.InvariantCulture)]?.GetValue<long>() ?? 0;
            basePoint = checked(basePoint + phaseBase);
            point = checked(point + RaidContributionCatalog.Apply(phaseBase, bonus));
            foreach (var field in new[] { "user_exp", "unit_exp", "ordinary_coin", "skill_point" })
                reward[field] = checked(LongNumber(reward, field) + LongNumber(phase, field)).ToString(CultureInfo.InvariantCulture);
        }
        if (fullClear)
        {
            var firstClearPoints = await ClaimRaidLevelClearRewardsAsync(c, t, user, battle, snapshot, now, ct, rewards);
            basePoint = checked(basePoint + firstClearPoints);
            point = checked(point + firstClearPoints);
        }
        await GrantEventPointsAsync(c, t, user, Number(snapshot, "event_group_id"), point, key + ":point", now, ct);
        snapshot["reward_committed"] = true;
        await PostgresGameplayMercenaryUses.SettleAsync(c, t, user, "raid", battle.BattleId, now, ct);
        await ExecuteAsync(c, t, """
            UPDATE player_raid_boss_battles SET result_json=@result,drop_info_json=@drops,updated_at=@now,
                status=@status,completed_at=@now,outcome=@outcome WHERE battle_id=@battle AND completed_at IS NULL;
            """, ct, ("result", snapshot), ("drops", RaidPendingDrops(snapshot)), ("now", now),
            ("status", fullClear ? 30 : 3), ("outcome", fullClear ? "finished" : "retired"), ("battle", battle.BattleId));
        return new(reward, rewards, pieces, point, basePoint);
    }

    internal static JsonArray ProjectRaidPieceRewards(JsonObject phase) => new(
        phase["generators"]!.AsArray().Select(generator => (JsonNode)new JsonObject
        {
            // Native result icons use the frozen generator, not the awarded
            // piece auth_id. Inventory rows alone are not displayed as rewards.
            ["reward_type"] = "50", ["any_type"] = "7012",
            ["any_id"] = generator!.ToString(), ["any_num"] = "1",
            ["added_num"] = "0", ["is_boost_skill_base"] = "0", ["is_hidden"] = "0"
        }).ToArray());

    internal static JsonArray ProjectRaidPhaseRewards(JsonObject phase, JsonArray granted)
    {
        var result = new JsonArray();
        foreach (var row in granted.OfType<JsonObject>())
        {
            // Ledger posting merges equal assets. Native labels describe their
            // source, so split base completion amounts from rolled drops here.
            var complete = LongNumber(row, "any_id") != 0 ? 0 : Number(row, "any_type") switch
            {
                1101 => LongNumber(phase, "ordinary_coin"),
                3201 => LongNumber(phase, "skill_point"),
                _ => 0
            };
            // Native completion windows cannot convert skill points to an item.
            // They are already shown in reward.skill_point; keep subtracting the
            // base amount so only actual rolled excess remains a drop.
            if (complete > 0 && Number(row, "any_type") != 3201)
            {
                var item = row.DeepClone().AsObject();
                item["reward_type"] = "40";
                item["any_num"] = PieceText(complete);
                result.Add(item);
            }
            var drop = LongNumber(row, "any_num") - complete;
            if (drop > 0)
            {
                var item = row.DeepClone().AsObject();
                item["reward_type"] = "50";
                item["any_num"] = PieceText(drop);
                result.Add(item);
            }
        }
        return result;
    }

    private async Task<JsonObject> ReadRaidPlayerProjectionAsync(NpgsqlConnection c, NpgsqlTransaction t,
        long user, DateTimeOffset now, CancellationToken ct, IEnumerable<long>? changedItemIds = null)
    {
        var stamina = await SpendStaminaAsync(c, t, user, 0, now, ct);
        var player = await PostgresPlayerStore.ReadInTransactionAsync(c, t, user, ct);
        var balances = await (assets ?? throw Error("specialized_storage_unavailable", "玩法奖励需要 PostgreSQL 存储。"))
            .ReadInTransactionAsync(c, t, user, false, ct);
        var skills = await PostgresBattleSettlementStore.ReadUnitSkillsAsync(c, t, user, false, ct);
        return new JsonObject { ["status"] = PlayerProtocolProjection.BuildUserStatus(player, now, stamina, balances),
            ["units"] = PlayerProtocolProjection.BuildUserUnits(player, false, skills),
            ["items"] = PlayerProtocolProjection.BuildUserItems(player, balances, changedItemIds) };
    }

    private static JsonObject EmptyRaidReward() => new()
    {
        ["user_exp"] = "0", ["unit_exp"] = "0", ["ordinary_coin"] = "0", ["skill_point"] = "0",
        ["boost_user_exp"] = "0", ["boost_unit_exp"] = "0", ["boost_ordinary_coin"] = "0", ["boost_skill_point"] = "0"
    };

    private static JsonObject RaidResponse(JsonObject before, JsonObject after, JsonObject reward, JsonArray rewards,
        JsonArray pieces, long point, long basePoint, JsonNode? battle, JsonObject status) => new()
    {
        ["before_user_status"] = before["status"]!.DeepClone(), ["user_status"] = after["status"]!.DeepClone(),
        ["before_user_units"] = before["units"]!.DeepClone(), ["user_units"] = after["units"]!.DeepClone(),
        ["user_items"] = after["items"]!.DeepClone(), ["reward"] = reward, ["rewards"] = rewards,
        ["extends_rewards"] = new JsonObject { ["event_point"] = new JsonObject
            { ["base_reward"] = basePoint.ToString(CultureInfo.InvariantCulture), ["effective_reward"] = (point - basePoint).ToString(CultureInfo.InvariantCulture) } },
        ["user_raid_pieces"] = pieces, ["user_raid_boss_battle"] = battle, ["user_raid_status"] = status
    };

    private sealed record RaidSettlement(JsonObject Reward, JsonArray Rewards, JsonArray Pieces, long Point, long BasePoint);
}
