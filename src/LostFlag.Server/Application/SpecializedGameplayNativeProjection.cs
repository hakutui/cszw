using System.Globalization;
using System.Numerics;
using System.Text.Json.Nodes;
using LostFlag.Server.Protocol;
using LostFlag.Server.Configuration;
using LostFlag.Server.Storage;
using Npgsql;

namespace LostFlag.Server.Application;

internal sealed partial class SpecializedGameplayFlowService
{
    internal static BigInteger ParseScore(JsonNode? node)
    {
        if (node is not JsonObject score || score.Count != 3)
            throw Error("invalid_totalwar_score", "封灭战分数需要三个分段。");
        var value = BigInteger.Zero;
        foreach (var key in new[] { "chunk_36_25", "chunk_24_13", "chunk_12_1" })
        {
            var chunk = LongNumber(score, key);
            if (chunk is < 0 or > 999999999999)
                throw Error("invalid_totalwar_score", "封灭战分数分段超出范围。");
            value = value * 1_000_000_000_000 + chunk;
        }
        return value;
    }

    internal static JsonObject ScoreJson(BigInteger value)
    {
        var chunks = SplitScore(value.ToString(CultureInfo.InvariantCulture));
        return new JsonObject
        {
            ["chunk_36_25"] = decimal.Parse(chunks[0], CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture),
            ["chunk_24_13"] = decimal.Parse(chunks[1], CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture),
            ["chunk_12_1"] = decimal.Parse(chunks[2], CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture)
        };
    }

    private static long LongNumber(JsonObject body, string key)
    {
        if (body[key] is JsonValue value)
        {
            if (value.TryGetValue<long>(out var number)) return number;
            if (value.TryGetValue<int>(out var integer)) return integer;
            if (value.TryGetValue<string>(out var text) &&
                long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out number)) return number;
        }
        throw Error("invalid_specialized_body", "玩法参数格式不正确。");
    }

    private static void ValidateIdentity(JsonObject body, string key, int expected)
    {
        if (Number(body, key) != expected)
            throw Error("specialized_battle_conflict", "玩法请求与当前运行不一致。");
    }

    private static JsonObject StageJson(int eventId, int phase, int stage, int status) => new()
    {
        ["totalwar_id"] = eventId.ToString(CultureInfo.InvariantCulture),
        ["event_phase"] = phase.ToString(CultureInfo.InvariantCulture),
        ["stage_id"] = stage.ToString(CultureInfo.InvariantCulture),
        ["status"] = status.ToString(CultureInfo.InvariantCulture)
    };

    private static JsonObject RaidReward(RaidPhase phase, bool won) => new()
    {
        ["user_exp"] = "0", ["unit_exp"] = "0",
        ["ordinary_coin"] = (won ? phase.RewardOrdinaryCoin : 0).ToString(CultureInfo.InvariantCulture),
        ["skill_point"] = (won ? phase.RewardSkillPoint : 0).ToString(CultureInfo.InvariantCulture),
        ["boost_user_exp"] = "0", ["boost_unit_exp"] = "0",
        ["boost_ordinary_coin"] = "0", ["boost_skill_point"] = "0"
    };

    private static JsonObject RaidJackpotInfo() => new()
    {
        ["next_lottery_count"] = "0", ["current_condition_value"] = "0",
        ["current_progress"] = "0", ["fixed_step"] = "0",
        ["is_applied_next_lottery"] = "0", ["is_final_lottery_completed"] = "0",
        ["lottery_time_o_clock"] = "0", ["achieved_step_infos"] = new JsonArray()
    };

    private JsonObject TotalWarInfo() => new()
    {
        ["event_phase"] = "1",
        ["ranking_info"] = new JsonObject { ["is_final_process_completed"] = "0" },
        ["jackpot_info"] = new JsonObject
        {
            ["alliance_score"] = ScoreJson(0), ["fixed_step"] = "0", ["is_applied_next_lottery"] = "0",
            ["is_final_lottery_completed"] = "0", ["lottery_time_o_clock"] = "0",
            ["next_lottery_count"] = "0", ["current_condition_value"] = ScoreJson(0), ["current_progress"] = ScoreJson(0)
        },
        ["next_event_phase_condition"] = PhaseCondition(2), ["current_event_phase_condition"] = PhaseCondition(1)
    };

    private async Task<JsonObject> ReadRaidJackpotInfoAsync(
        NpgsqlConnection c, NpgsqlTransaction t, long user, int raidId, CancellationToken ct)
    {
        var setting = raidCatalog.Jackpot(raidId);
        if (setting is null)
        {
            // Raid 1 predates jackpot. The 7.4.0 client constructs an active
            // zero model even from null and then loads a nonexistent raid-1
            // rewards banner. Its completed branch hides these controls and
            // returns before loading that banner; this is display-only.
            var unavailable = RaidJackpotInfo();
            unavailable["is_final_lottery_completed"] = "1";
            return unavailable;
        }
        var status = await ReadJackpotGlobalAsync(c, t, "raid", raidId, ct);
        status["lottery_time_o_clock"] = setting["lottery_time_o_clock"]!.DeepClone();
        return status;
    }

    private async Task<JsonObject> ReadTotalWarInfoAsync(
        NpgsqlConnection c, NpgsqlTransaction t, long user, int totalWarId, CancellationToken ct)
    {
        var info = TotalWarInfo();
        var global = await ReadGlobalScoreAsync(c, t, totalWarId, ct);
        info["event_phase"] = global.Phase.ToString(CultureInfo.InvariantCulture);
        var jackpot = await ReadJackpotGlobalAsync(c, t, "totalwar", totalWarId, ct);
        jackpot["alliance_score"] = ScoreJson(global.Score);
        jackpot["current_condition_value"] = ScoreJson(BigInteger.Parse(jackpot["current_condition_value"]!.GetValue<string>(), CultureInfo.InvariantCulture));
        jackpot["current_progress"] = ScoreJson(BigInteger.Parse(jackpot["current_progress"]!.GetValue<string>(), CultureInfo.InvariantCulture));
        jackpot["lottery_time_o_clock"] = totalWarCatalog.Jackpot(totalWarId)["lottery_time_o_clock"]!.DeepClone();
        jackpot.Remove("achieved_step_infos");
        info["jackpot_info"] = jackpot;
        if (services.GetService<TotalWarJackpotService>() is { Enabled: true } lottery)
        {
            var now = services.GetRequiredService<TimeProvider>().GetUtcNow();
            if (await lottery.InfoAsync(c, t, user, totalWarId, global.Score, now, ct) is { } active)
                info["jackpot_info"] = active;
        }
        info["current_event_phase_condition"] = PhaseCondition(global.Phase, totalWarId);
        info["next_event_phase_condition"] = PhaseCondition(Math.Min(3, global.Phase + 1), totalWarId);
        return info;
    }

    private static async Task<JsonObject> ReadJackpotGlobalAsync(
        NpgsqlConnection c, NpgsqlTransaction t, string mode, int eventId, CancellationToken ct)
    {
        await ExecuteAsync(c, t, $"""
            INSERT INTO specialized_jackpot_global_status(mode,event_id,fixed_step,achieved_step_infos_json,updated_at)
            SELECT @mode,@event,COALESCE(MAX(step),0),
                COALESCE(jsonb_agg(jsonb_build_object('step',step::text,
                    'achieved_time',(EXTRACT(EPOCH FROM achieved_at)::bigint)::text) ORDER BY step),'[]'::jsonb),NOW()
            FROM (SELECT step,MIN(achieved_at) AS achieved_at FROM player_{mode}_jackpots
                WHERE {mode}_id=@event GROUP BY step) AS observed
            ON CONFLICT(mode,event_id) DO UPDATE SET
                fixed_step=GREATEST(specialized_jackpot_global_status.fixed_step,EXCLUDED.fixed_step),
                achieved_step_infos_json=EXCLUDED.achieved_step_infos_json,updated_at=NOW()
            WHERE EXCLUDED.fixed_step > specialized_jackpot_global_status.fixed_step;
            """, ct, ("mode", mode), ("event", eventId));
        await using var command = new NpgsqlCommand("""
            SELECT next_lottery_count,current_condition_value::text,current_progress::text,fixed_step,
                   is_applied_next_lottery,is_final_lottery_completed,achieved_step_infos_json::text
            FROM specialized_jackpot_global_status WHERE mode=@mode AND event_id=@event;
            """, c, t);
        Bind(command, ("mode", mode), ("event", eventId));
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
            return RaidJackpotInfo();
        return new JsonObject { ["next_lottery_count"] = reader.GetInt32(0).ToString(CultureInfo.InvariantCulture),
            ["current_condition_value"] = reader.GetString(1),
            ["current_progress"] = reader.GetString(2),
            ["fixed_step"] = reader.GetInt32(3).ToString(CultureInfo.InvariantCulture),
            ["is_applied_next_lottery"] = reader.GetBoolean(4) ? "1" : "0",
            ["is_final_lottery_completed"] = reader.GetBoolean(5) ? "1" : "0",
            ["lottery_time_o_clock"] = "0",
            ["achieved_step_infos"] = JsonNode.Parse(reader.GetString(6)) };
    }

    private int CurrentTotalWarPhase(int totalWarId) =>
        Publication().ForTotalWarPeriod(totalWarId).TotalWarPhase(
            services.GetService<TimeProvider>()?.GetUtcNow() ?? DateTimeOffset.UtcNow);

    private async Task<(BigInteger Score, int Phase)> ReadGlobalScoreAsync(
        NpgsqlConnection c, NpgsqlTransaction t, int totalWarId, CancellationToken ct)
    {
        var phase = CurrentTotalWarPhase(totalWarId);
        var publication = Publication();
        if (publication.UsesTotalWarScorePhases) phase = 1;
        await using (var read = new NpgsqlCommand(
                         "SELECT alliance_score::text,event_phase FROM specialized_totalwar_global_status WHERE totalwar_id=@event;", c, t))
        {
            read.Parameters.AddWithValue("event", totalWarId);
            await using var existing = await read.ExecuteReaderAsync(ct);
            if (await existing.ReadAsync(ct))
            {
                var score = BigInteger.Parse(existing.GetString(0), CultureInfo.InvariantCulture);
                var storedPhase = existing.GetInt32(1);
                await existing.CloseAsync();
                if (publication.UsesTotalWarScorePhases)
                    return (score, publication.TotalWarScorePhase(score, storedPhase, totalWarId));
                if (storedPhase != phase)
                    await ExecuteAsync(c, t, """
                        UPDATE specialized_totalwar_global_status SET event_phase=@phase,updated_at=NOW()
                        WHERE totalwar_id=@event AND event_phase<>@phase;
                        """, ct, ("event", totalWarId), ("phase", phase));
                return (score, phase);
            }
        }
        // Only the first request for a period backfills its global total.
        // Ordinary reads never lock this shared row or reaggregate all players.
        await ExecuteAsync(c, t, """
            INSERT INTO specialized_totalwar_global_status(totalwar_id,alliance_score,event_phase,updated_at)
            SELECT @event,COALESCE((SELECT SUM(total_score_36_25 * 1000000000000000000000000 +
                total_score_24_13 * 1000000000000 + total_score_12_1)
                FROM player_totalwar_statuses WHERE totalwar_id=@event),0),@phase,NOW()
            WHERE NOT EXISTS(SELECT 1 FROM specialized_totalwar_global_status WHERE totalwar_id=@event)
            ON CONFLICT(totalwar_id) DO NOTHING;
            """, ct, ("event", totalWarId), ("phase", phase));
        await using var command = new NpgsqlCommand(
            "SELECT alliance_score::text,event_phase FROM specialized_totalwar_global_status WHERE totalwar_id=@event;", c, t);
        command.Parameters.AddWithValue("event", totalWarId);
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return (BigInteger.Zero, 1);
        var initialScore = BigInteger.Parse(reader.GetString(0), CultureInfo.InvariantCulture);
        var initialPhase = reader.GetInt32(1);
        return (initialScore, publication.UsesTotalWarScorePhases
            ? publication.TotalWarScorePhase(initialScore, initialPhase, totalWarId) : initialPhase);
    }

    private async Task RequireTotalWarPhaseAsync(NpgsqlConnection c, NpgsqlTransaction t,
        int eventId, int requestedPhase, CancellationToken ct)
    {
        var global = await ReadGlobalScoreAsync(c, t, eventId, ct);
        if (requestedPhase != global.Phase)
        {
            var publication = Publication().ForTotalWarPeriod(eventId);
            if (publication.UsesTotalWarScorePhases && requestedPhase > global.Phase && requestedPhase is 2 or 3)
            {
                var remaining = BigInteger.Max(BigInteger.Zero, publication.TotalWarPhaseScore(requestedPhase, eventId) - global.Score);
                throw Error("totalwar_phase_not_open", $"封灭战第{requestedPhase}阶段将在全服累计战功达标后开放，尚差{remaining.ToString(CultureInfo.InvariantCulture)} PT。");
            }
            if (requestedPhase > global.Phase && requestedPhase is 2 or 3 && publication.EnforceWindow)
            {
                var opens = publication.TotalWarPhaseStartsAt(requestedPhase).ToOffset(TimeSpan.FromHours(8));
                throw Error("totalwar_phase_not_open", $"封灭战第{requestedPhase}阶段将于北京时间{opens:MM月dd日 HH:mm}开放。");
            }
            throw Error("totalwar_phase_not_open", "此封灭战阶段尚未开放，请刷新活动状态。");
        }
    }

    private async Task<JsonObject> JackpotResultCheckedAsync(NpgsqlConnection c, NpgsqlTransaction t,
        long user, string mode, int eventId, JsonObject body, DateTimeOffset now, CancellationToken ct)
    {
        var key = mode == "raid" ? "raid_id" : "totalwar_id";
        ValidateIdentity(body, key, eventId);
        var steps = JackpotSteps(body);
        foreach (var step in steps)
            if (await ScalarAsync(c, t, $"SELECT EXISTS(SELECT 1 FROM player_{mode}_jackpots WHERE user_id=@user AND {mode}_id=@event AND step=@step);", ct,
                ("user", user), ("event", eventId), ("step", step)) is not true)
                throw Error("specialized_jackpot_result_missing", "大奖结果不存在，请刷新后重试。");
        var checkedSteps = new JsonArray();
        foreach (var step in steps)
        {
            await ExecuteAsync(c, t, $"UPDATE player_{mode}_jackpots SET checked_at=COALESCE(checked_at,@now) WHERE user_id=@user AND {mode}_id=@event AND step=@step;", ct,
                ("user", user), ("event", eventId), ("step", step), ("now", now));
            checkedSteps.Add(step.ToString(CultureInfo.InvariantCulture));
        }
        var remaining = await ReadUncheckedJackpotResultsAsync(c, t, user, mode, eventId, ct);
        return new JsonObject { [mode + "_id"] = eventId.ToString(CultureInfo.InvariantCulture), ["checked_steps"] = checkedSteps,
            ["unchecked_user_" + mode + "_jackpot_results"] = remaining };
    }

    internal static int[] JackpotSteps(JsonObject body)
    {
        if (body["steps"] is not JsonArray steps || steps.Count is < 1 or > 1000)
            throw Error("invalid_specialized_jackpot_steps", "大奖结果步骤格式不正确。");
        var result = new int[steps.Count];
        for (var i = 0; i < steps.Count; i++)
        {
            var step = LongNumber(new JsonObject { ["value"] = steps[i]?.DeepClone() }, "value");
            if (step < 1 || step > int.MaxValue) throw Error("invalid_specialized_jackpot_steps", "大奖结果步骤不正确。");
            result[i] = (int)step;
        }
        if (result.Distinct().Count() != result.Length)
            throw Error("invalid_specialized_jackpot_steps", "大奖结果步骤不能重复。");
        return result;
    }

    private static async Task<JsonArray> ReadUncheckedJackpotResultsAsync(NpgsqlConnection c, NpgsqlTransaction t,
        long user, string mode, int eventId, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand($"""
            SELECT step,result_type,COALESCE(friend_user_id,0),COALESCE(friend_user_name,''),is_deleted_friend
            FROM player_{mode}_jackpots WHERE user_id=@user AND {mode}_id=@event AND checked_at IS NULL ORDER BY step;
            """, c, t);
        Bind(command, ("user", user), ("event", eventId));
        await using var reader = await command.ExecuteReaderAsync(ct);
        var results = new JsonArray();
        while (await reader.ReadAsync(ct))
            results.Add(new JsonObject { [mode + "_id"] = eventId.ToString(CultureInfo.InvariantCulture),
                ["step"] = reader.GetInt32(0).ToString(CultureInfo.InvariantCulture),
                ["result_type"] = reader.GetInt32(1).ToString(CultureInfo.InvariantCulture),
                ["friend_user_id"] = reader.GetInt64(2).ToString(CultureInfo.InvariantCulture),
                ["friend_user_name"] = reader.GetString(3), ["is_deleted_friend"] = reader.GetBoolean(4) ? "1" : "0" });
        return results;
    }

    private JsonObject PhaseCondition(int phase, int totalWarId = 0)
    {
        var publication = configuration.GetSection(GameplayPublicationOptions.SectionName).Get<GameplayPublicationOptions>()
            ?? new GameplayPublicationOptions();
        var now = services.GetService<TimeProvider>()?.GetUtcNow() ?? DateTimeOffset.UtcNow;
        var start = publication.UsesTotalWarScorePhases
            ? (totalWarId > 0 ? publication.ForTotalWarPeriod(totalWarId) : publication).EndsAtUtc
            : totalWarId > 0 ? publication.ForTotalWarPeriod(totalWarId).TotalWarPhaseStartsAt(phase)
            : publication.TotalWarPhaseStartsAt(phase);
        if (publication.EnableTotalWarMonthlyCalendar && services.GetService<CompatibilityClock>() is { } clientClock)
            start = clientClock.Now + (start - now);
        return new JsonObject
        {
            ["event_phase"] = phase.ToString(CultureInfo.InvariantCulture),
            ["condition_value"] = ScoreJson(publication.UsesTotalWarScorePhases ? publication.TotalWarPhaseScore(phase, totalWarId) : 0),
            // TotalWarTopController parses this field with the native protocol
            // timestamp format (yyyy-MM-dd HH:mm:ss), rather than Unix seconds.
            // Returning epoch seconds makes the phase screen throw FormatException
            // before it can render the stage list.
            ["condition_time"] = publication.EnforceWindow
                ? ProtocolTime.Format(start) : "0"
        };
    }

    private static async Task GrantEventPointsAsync(NpgsqlConnection c, NpgsqlTransaction t,
        long user, int group, long point, string sourceKey, DateTimeOffset now, CancellationToken ct)
    {
        if (point <= 0) return;
        await ExecuteAsync(c, t, """
            INSERT INTO player_event_progress(user_id,event_group_id,event_point,total_event_point,updated_at)
            VALUES(@user,@group,@point,@point,@now)
            ON CONFLICT(user_id,event_group_id) DO UPDATE SET
                event_point=player_event_progress.event_point+EXCLUDED.event_point,
                total_event_point=player_event_progress.total_event_point+EXCLUDED.total_event_point,updated_at=@now;
            INSERT INTO player_asset_ledger(user_id,source_key,source_kind,source_id,assortment_type,asset_id,delta,created_at)
            VALUES(@user,@key,'specialized-event',@group,@type,@group,@point,@now);
            """, ct, ("user", user), ("group", group), ("point", point), ("now", now),
            ("key", sourceKey), ("type", group is 70 or 73 or 76 or 79 or 82 ? 1032 : 1031));
    }

    private async Task<JsonObject> TotalWarCommitAsync(NpgsqlConnection c, NpgsqlTransaction t,
        long user, JsonObject body, string operationId, DateTimeOffset now, CancellationToken ct)
    {
        var id = Number(body, "totalwar_id"); var phase = Number(body, "event_phase");
        RequirePublishedId("totalwar", id, now, allowGrace: body["skip_num"] is null);
        // A global phase may advance while another player is fighting. Only an
        // unpaid frozen result permits confirmation of that earlier phase;
        // fresh starts, skips and retained paid formations keep the current gate.
        var globalBefore = await ReadGlobalScoreAsync(c, t, id, ct);
        var settlingPrevious = Publication().UsesTotalWarScorePhases && body["skip_num"] is null &&
            phase >= 1 && phase < globalBefore.Phase && await ScalarAsync(c, t, """
                SELECT EXISTS(SELECT 1 FROM player_totalwar_battles
                WHERE user_id=@user AND totalwar_id=@event AND event_phase=@phase AND outcome='finished'
                AND COALESCE((result_json->>'reward_committed')::boolean,false)=false);
                """, ct, ("user", user), ("event", id), ("phase", phase)) is true;
        if (!settlingPrevious) await RequireTotalWarPhaseAsync(c, t, id, phase, ct);
        await InheritTotalWarStagesAsync(c, t, user, id, phase, ct);
        await EnsureKaleidoscopeNotAssessedAsync(c, t, user, "totalwar", id, ct);
        var definition = totalWarCatalog.Phases(id).SingleOrDefault(p => p.EventPhase == phase)
            ?? throw Error("invalid_totalwar_phase", "封灭战阶段不正确。");
        var skip = body["skip_num"] is not null;
        var count = skip ? Number(body, "skip_num") : 1;
        if (count is < 1 or > TotalWarSkipGameSettingsProjectionPolicy.LimitSkipNum)
            throw Error("invalid_totalwar_skip_count", "封灭战扫荡次数不正确。");
        if (await ScalarAsync(c, t, "SELECT battle_id FROM player_totalwar_battles WHERE user_id=@user AND completed_at IS NULL;", ct, ("user", user)) is Guid)
            throw Error("totalwar_battle_running", "请先完成当前封灭战。");
        await EnsurePieceCapacityAsync(c, t, user, "totalwar", id, 1, ct);
        var pending = new List<(Guid Id, int Stage, int Level, JsonObject Deck, BigInteger Score, int BonusDrops, int ExtraSlots)>();
        await using (var cmd = new NpgsqlCommand("""
            SELECT DISTINCT ON(stage_id) battle_id,stage_id,boss_level,deck_json::text,
                score_36_25,score_24_13,score_12_1,
                (result_json->>'boost_drop_box_num')::int,
                COALESCE((result_json->>'extended_equipment_slots')::int,0) FROM player_totalwar_battles
            WHERE user_id=@user AND totalwar_id=@event AND event_phase=@phase AND outcome='finished'
                AND COALESCE((result_json->>'reward_committed')::boolean,false)=false
            ORDER BY stage_id,started_at DESC,battle_id;
            """, c, t))
        {
            cmd.Parameters.AddWithValue("user", user); cmd.Parameters.AddWithValue("event", id); cmd.Parameters.AddWithValue("phase", phase);
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                var deck = JsonNode.Parse(reader.GetString(3))!.AsObject();
                pending.Add((reader.GetGuid(0), reader.GetInt32(1), reader.GetInt32(2), deck,
                    (BigInteger)reader.GetDecimal(4) * BigInteger.Pow(10, 24) +
                    (BigInteger)reader.GetDecimal(5) * BigInteger.Pow(10, 12) + (BigInteger)reader.GetDecimal(6),
                    reader.IsDBNull(7) ? TotalWarExtraDropCount(id, deck) : reader.GetInt32(7), reader.GetInt32(8)));
            }
        }
        if (skip)
        {
            if (pending.Count > 0) throw Error("totalwar_uncommitted_result", "请先确定当前战果后再扫荡。");
            pending = await ReadBestTotalWarCommitAsync(c, t, user, id, phase, ct);
        }
        var newBattleIds = pending.Select(row => row.Id).ToArray();
        // Each paid confirmation settles the complete currently engaged formation,
        // including already-confirmed fields retained while a different field was
        // fought. Keep new tickets separate so their snapshots cannot rewrite history.
        var retainedEngagement = !skip && pending.Count == 0;
        if (!skip)
        {
            var retained = await ReadEngagedTotalWarResultsAsync(c, t, user, id, phase, ct);
            var newStages = pending.Select(row => row.Stage).ToHashSet();
            pending.AddRange(retained.Where(row => !newStages.Contains(row.Stage)));
        }
        var eligibleStages = skip
            ? totalWarCatalog.Phases(id).Where(p => p.EventPhase <= phase).SelectMany(p => p.StageIds).ToHashSet()
            : definition.StageIds.ToHashSet();
        // Native confirmation allows any completed subset after its missing-stage dialog.
        if (pending.Count == 0 || pending.Any(row => !eligibleStages.Contains(row.Stage)))
            throw Error("totalwar_stages_incomplete", "请先完成当前阶段的战场后再确定战果。");
        // Native skip pages retain the last confirmed formation (deck_type 2).
        // The owner chose that formation for stamina, unit EXP and contribution effects; score/drop/ranking still
        // use the best committed result. Read its durable roster, not live edits.
        var growthDecks = skip
            ? await ReadLastTotalWarGrowthDecksAsync(c, t, user, id, phase, ct)
            : pending.Select(row => (row.Stage, row.Deck, row.ExtraSlots)).ToList();
        if (growthDecks.Count == 0 || growthDecks.Any(row => !eligibleStages.Contains(row.Stage)))
            throw Error("totalwar_stages_incomplete", "请先完成当前阶段的战场后再确定战果。");
        var cost = TotalWarSettlementPolicy.ScoreCommitCost(id, definition.ScoreCommitCost);
        cost = BattleStartMechanismPolicy.StaminaCost(cost, growthDecks.SelectMany(row =>
            row.Deck["positions"]!.AsArray().OfType<JsonObject>()).Select(position =>
            ParseDeckInt(position["mercenary"]?["mercenary_info"]?["unit_id"] ?? position["unit_id"])));
        var stamina = await SpendStaminaAsync(c, t, user, checked(cost * count), now, ct);
        var rewardBatches = new List<(int StageId, int DeckId, int UnitExp, JsonArray Rewards)>();
        var pieces = new JsonArray(); var userExp = 0; var boostUserExp = 0;
        var boostUnitExpByDeck = new Dictionary<int, int>();
        var growthBatches = new List<(int StageId, int DeckId, int UnitExp, JsonArray Rewards)>();
        for (var repetition = 0; repetition < count; repetition++)
        {
            foreach (var row in pending)
            {
                var stage = totalWarCatalog.Stage(row.Stage);
                var plan = totalWarCatalog.RollDrops(row.Stage, row.Level, RecoveredTotalWarCatalog.NormalDropType,
                    max => System.Security.Cryptography.RandomNumberGenerator.GetInt32(max),
                    totalWarCatalog.PickCount(row.Stage) + (BattleMechanismSnapshot.Read(row.Deck)?.AdditionalRewardSlot == true ? 1 : 0));
                var special = totalWarCatalog.RollDrops(row.Stage, row.Level, RecoveredTotalWarCatalog.SpecialDropType,
                    max => System.Security.Cryptography.RandomNumberGenerator.GetInt32(max), row.BonusDrops);
                var stageRewards = new JsonArray();
                await GrantAssetsAsync(c, t, user, "totalwar", row.Stage, plan.Assets.Concat(special.Assets).ToArray(), now, ct, stageRewards);
                foreach (var generator in plan.PieceGeneratorIds.Concat(special.PieceGeneratorIds))
                {
                    var grant = totalWarCatalog.CreatePiece(generator, max => Random.Shared.Next(max), configuration.GetValue("GameplayPublication:UseCompatiblePieceProfiles", true) ? raidCatalog : null);
                    var auth = await InsertPieceAsync(c, t, "player_totalwar_pieces", "totalwar_id", "totalwar_piece_element_id",
                        "totalwar_piece_effect_id", user, id, grant.ElementId, grant.Rarity, grant.Cost, grant.EffectId,
                        grant.EffectSize, grant.EffectValue, now, ct);
                    stageRewards.Add(new JsonObject { ["any_type"] = "11012", ["any_id"] = grant.GeneratorId.ToString(CultureInfo.InvariantCulture),
                        ["any_num"] = "1", ["added_num"] = "0", ["reward_type"] = "0" });
                    pieces.Add(PieceJson(auth, id, grant.ElementId, grant.Rarity, grant.Cost, grant.EffectId,
                        grant.EffectSize, grant.EffectValue, "totalwar"));
                }
                var growth = await ApplySpecializedGrowthAsync(c, t, user, row.Deck,
                    stage.RewardUserExp, skip ? 0 : stage.RewardUnitExp, stamina, now, ct);
                stamina = growth.Stamina;
                boostUserExp = checked(boostUserExp + (growth.Growth?.BoostUserExperience ?? 0));
                var deckId = Number(row.Deck, "deck_id");
                boostUnitExpByDeck[deckId] = checked(boostUnitExpByDeck.GetValueOrDefault(deckId) +
                    (growth.Growth?.BoostUnitExperience ?? 0));
                userExp = checked(userExp + stage.RewardUserExp);
                rewardBatches.Add((row.Stage, Number(row.Deck, "deck_id"), stage.RewardUnitExp, stageRewards));
            }
            if (skip)
            foreach (var row in growthDecks)
            {
                var stage = totalWarCatalog.Stage(row.Stage);
                var growth = await ApplySpecializedGrowthAsync(c, t, user, row.Deck,
                    0, stage.RewardUnitExp, stamina, now, ct);
                stamina = growth.Stamina;
                var deckId = Number(row.Deck, "deck_id");
                boostUnitExpByDeck[deckId] = checked(boostUnitExpByDeck.GetValueOrDefault(deckId) +
                    (growth.Growth?.BoostUnitExperience ?? 0));
                growthBatches.Add((row.Stage, deckId, stage.RewardUnitExp, new JsonArray()));
            }
        }
        await GrantAssetsAsync(c, t, user, "totalwar", id,
            new[] { new PlayerAssetMutation(3201, 0, checked(definition.RewardSkillPoint * count)) }, now, ct, new JsonArray());
        // First two periods: recovered
        // phase rewards are zero and otherwise cannot fund contribution shops.
        var pointPerCommit = id is 1 or 2 && definition.RewardEventPoint == 0 ? 100 : definition.RewardEventPoint;
        var basePoint = checked(pointPerCommit * count);
        var contributionBoost = await ReadTotalWarContributionBoostAsync(c, t, user, id, growthDecks.Count,
            growthDecks.Sum(row => row.ExtraSlots), growthDecks.Select(row => row.Deck), ct);
        var point = TotalWarEventBoostCatalog.ApplyContribution(basePoint, contributionBoost);
        await GrantEventPointsAsync(c, t, user, totalWarCatalog.TotalWar(id).EventGroupId, point,
            "totalwar-commit:" + Guid.NewGuid().ToString("N"), now, ct);
        if (!skip)
        {
            // The native commit callback rebuilds its experience pages from
            // deck_type 2 (the committed, pre-growth roster), not type 1.
            await ExecuteAsync(c, t, """
                DELETE FROM player_totalwar_stage_deck_infos
                WHERE user_id=@user AND totalwar_id=@event AND event_phase=@phase
                    AND deck_type=2 AND NOT(stage_id=ANY(@stages));
                INSERT INTO player_totalwar_stage_deck_infos
                    (user_id,totalwar_id,event_phase,stage_id,deck_type,deck_id,deck_json,
                     score_36_25,score_24_13,score_12_1,boss_level,remaining_time_limit,
                     mvp_unit_id,cleared_at,updated_at,drop_box_rank,drop_box_num,boost_drop_box_num)
                SELECT user_id,totalwar_id,event_phase,stage_id,2,deck_id,deck_json,
                     score_36_25,score_24_13,score_12_1,boss_level,remaining_time_limit,
                     mvp_unit_id,cleared_at,GREATEST(updated_at,@now),drop_box_rank,drop_box_num,boost_drop_box_num
                FROM player_totalwar_stage_deck_infos
                WHERE user_id=@user AND totalwar_id=@event AND event_phase=@phase
                    AND deck_type=1 AND stage_id=ANY(@stages)
                ON CONFLICT(user_id,totalwar_id,event_phase,stage_id,deck_type) DO UPDATE SET
                    deck_id=EXCLUDED.deck_id,deck_json=EXCLUDED.deck_json,
                    score_36_25=EXCLUDED.score_36_25,score_24_13=EXCLUDED.score_24_13,
                    score_12_1=EXCLUDED.score_12_1,boss_level=EXCLUDED.boss_level,
                    remaining_time_limit=EXCLUDED.remaining_time_limit,mvp_unit_id=EXCLUDED.mvp_unit_id,
                    cleared_at=EXCLUDED.cleared_at,updated_at=EXCLUDED.updated_at,
                    drop_box_rank=EXCLUDED.drop_box_rank,drop_box_num=EXCLUDED.drop_box_num,
                    boost_drop_box_num=EXCLUDED.boost_drop_box_num;
                """, ct, ("user", user), ("event", id), ("phase", phase),
                ("stages", pending.Select(row => row.Stage).ToArray()), ("now", now));
            foreach (var battleId in newBattleIds)
                await PostgresGameplayMercenaryUses.SettleAsync(c, t, user, "totalwar", battleId, now, ct);
            var snapshot = new JsonArray(pending.Select(row => (JsonNode)new JsonObject
            {
                ["battle_id"] = row.Id.ToString(), ["stage_id"] = row.Stage, ["boss_level"] = row.Level,
                ["deck"] = row.Deck.DeepClone(), ["score"] = ScoreJson(row.Score),
                ["boost_drop_box_num"] = row.BonusDrops, ["extended_equipment_slots"] = row.ExtraSlots
            }).ToArray());
            var commit = new JsonObject { ["reward_committed"] = true, ["commit_id"] = Guid.NewGuid().ToString(), ["commit_snapshot"] = snapshot };
            foreach (var row in snapshot.OfType<JsonObject>())
            {
                var rankingJson = await ScalarAsync(c, t,
                    "SELECT (result_json->'ranking_deck')::text FROM player_totalwar_battles WHERE battle_id=@battle;",
                    ct, ("battle", Guid.Parse(row["battle_id"]!.GetValue<string>())));
                row["ranking_deck"] = rankingJson is string json ? JsonNode.Parse(json) : null;
            }
            if (retainedEngagement)
                await SaveRetainedTotalWarCommitAsync(c, t, user, id, phase, operationId, snapshot, now, ct);
            await ExecuteAsync(c, t, """
                UPDATE player_totalwar_battles SET result_json=result_json || @commit
                WHERE user_id=@user AND totalwar_id=@event AND event_phase=@phase AND outcome='finished'
                    AND COALESCE((result_json->>'reward_committed')::boolean,false)=false;
                UPDATE player_totalwar_stages SET status=50,updated_at=@now
                WHERE user_id=@user AND totalwar_id=@event AND event_phase=@phase AND stage_id=ANY(@stages);
                """, ct, ("user", user), ("event", id), ("phase", phase), ("now", now), ("commit", commit),
                ("stages", pending.Select(row => row.Stage).ToArray()));
        }
        var status = await ReadTotalWarStatusAsync(c, t, user, id, ct);
        var committedScore = pending.Aggregate(BigInteger.Zero, (sum, row) => sum + row.Score) * count;
        var totalScore = ParseScore(status["total_score"]) + committedScore;
        if (totalScore >= BigInteger.Pow(10, 36))
            throw Error("totalwar_score_overflow", "封灭战累计分数超出原生协议范围。");
        var global = await ReadGlobalScoreAsync(c, t, id, ct);
        if (global.Score + committedScore >= BigInteger.Pow(10, 36))
            throw Error("totalwar_score_overflow", "封灭战全体累计分数超出原生协议范围。");
        await using (var addScore = new NpgsqlCommand("""
            UPDATE specialized_totalwar_global_status SET alliance_score=alliance_score+CAST(@score AS numeric),
                event_phase=CASE WHEN @score_phases THEN GREATEST(event_phase,
                    CASE WHEN alliance_score+CAST(@score AS numeric)>=CAST(@third AS numeric) THEN 3
                         WHEN alliance_score+CAST(@score AS numeric)>=CAST(@second AS numeric) THEN 2 ELSE 1 END)
                    ELSE event_phase END,
                updated_at=@now WHERE totalwar_id=@event
                AND alliance_score+CAST(@score AS numeric)<1000000000000000000000000000000000000;
            """, c, t))
        {
            addScore.Parameters.AddWithValue("score", committedScore.ToString(CultureInfo.InvariantCulture));
            addScore.Parameters.AddWithValue("now", now);
            addScore.Parameters.AddWithValue("event", id);
            var publication = Publication();
            addScore.Parameters.AddWithValue("score_phases", publication.UsesTotalWarScorePhases);
            addScore.Parameters.AddWithValue("second", publication.TotalWarPhaseScore(2, id).ToString(CultureInfo.InvariantCulture));
            addScore.Parameters.AddWithValue("third", publication.TotalWarPhaseScore(3, id).ToString(CultureInfo.InvariantCulture));
            if (await addScore.ExecuteNonQueryAsync(ct) != 1)
                throw Error("totalwar_score_overflow", "封灭战全体累计分数超出原生协议范围。");
        }
        if (services.GetService<TotalWarJackpotService>() is { Enabled: true } lottery)
            await lottery.QualifyAsync(c, t, user, id, now, ct);
        var totalChunks = SplitScore(totalScore.ToString(CultureInfo.InvariantCulture));
        await ExecuteAsync(c, t, """
            INSERT INTO player_totalwar_statuses(user_id,totalwar_id,status,checked_event_phase,
                total_score_36_25,total_score_24_13,total_score_12_1,created_at,updated_at)
            VALUES(@user,@event,1,@phase,@s1,@s2,@s3,@now,@now)
            ON CONFLICT(user_id,totalwar_id) DO UPDATE SET status=GREATEST(player_totalwar_statuses.status,1),checked_event_phase=GREATEST(player_totalwar_statuses.checked_event_phase,@phase),
                total_score_36_25=@s1,total_score_24_13=@s2,total_score_12_1=@s3,updated_at=@now;
            """, ct, ("user", user), ("event", id), ("phase", phase), ("now", now),
            ("s1", decimal.Parse(totalChunks[0], CultureInfo.InvariantCulture)),
            ("s2", decimal.Parse(totalChunks[1], CultureInfo.InvariantCulture)),
            ("s3", decimal.Parse(totalChunks[2], CultureInfo.InvariantCulture)));
        var player = await PostgresPlayerStore.ReadInTransactionAsync(c, t, user, ct);
        var skills = await PostgresBattleSettlementStore.ReadUnitSkillsAsync(c, t, user, false, ct);
        var balances = assets is null ? PlayerAssetBalances.Empty :
            await assets.ReadInTransactionAsync(c, t, user, false, ct);
        var projection = ProjectTotalWarCommitRewards(rewardBatches, boostUnitExpByDeck);
        // Native skip/detail pages require one ordered group per current stage.
        // Historical drops remain in flat rewards without relabeling their stage.
        if (skip)
        {
            var displayGroups = new JsonArray();
            foreach (var stage in definition.StageIds)
            {
                JsonNode? existingGroup = null;
                foreach (var group in projection.ByStage)
                    if (group is JsonObject stageGroup && Number(stageGroup, "stage_id") == stage)
                    {
                        existingGroup = stageGroup.DeepClone();
                        break;
                    }
                displayGroups.Add(existingGroup ?? new JsonObject
                {
                    ["stage_id"] = stage.ToString(CultureInfo.InvariantCulture),
                    ["rewards"] = new JsonArray()
                });
            }
            projection.ByStage = displayGroups;
        }
        var growthDetails = skip
            ? ProjectTotalWarCommitRewards(growthBatches, boostUnitExpByDeck).Details
            : projection.Details;
        var response = new JsonObject
        {
            ["reward"] = new JsonObject { ["user_exp"] = userExp.ToString(CultureInfo.InvariantCulture), ["boost_user_exp"] = boostUserExp.ToString(CultureInfo.InvariantCulture),
                ["skill_point"] = (definition.RewardSkillPoint * count).ToString(CultureInfo.InvariantCulture), ["boost_skill_point"] = "0" },
            ["rewards"] = projection.Rewards, ["extends_rewards"] = new JsonObject
            {
                ["base_reward"] = basePoint.ToString(CultureInfo.InvariantCulture),
                // Native ResultEventPointData sums base_reward + effective_reward.
                ["effective_reward"] = (point - basePoint).ToString(CultureInfo.InvariantCulture)
            },
            ["reward_details"] = growthDetails, ["rewards_by_stage_id"] = projection.ByStage,
            ["user_totalwar_stage_deck_infos"] = await ReadTotalWarDeckInfosAsync(c, t, user, ct),
            ["updated_user_data"] = new JsonObject
            {
                ["user_status"] = PlayerProtocolProjection.BuildUserStatus(player, now, stamina, balances),
                ["user_units"] = PlayerProtocolProjection.BuildUserUnits(player, false, skills),
                ["user_totalwar_pieces"] = pieces,
                ["user_totalwar_status"] = await ReadTotalWarStatusAsync(c, t, user, id, ct),
                ["user_totalwar_stages"] = await ReadTotalWarStagesAsync(c, t, user, ct)
            }
        };
        response["user_events"] = await SpecializedGameplayShopService.ReadEventProgressAsync(
            c, t, user, totalWarCatalog.TotalWar(id).EventGroupId, ct);
        if (skip)
        {
            response.Remove("user_totalwar_stage_deck_infos");
            // Keep an internal durable receipt for the exact roster used by the
            // skip. Do not reconstruct it later from a newer confirmed deck.
            var participantIds = growthDecks.SelectMany(row => row.Deck["positions"]!.AsArray().OfType<JsonObject>())
                .Where(position => position["mercenary"] is null or JsonObject { Count: 0 })
                .Select(position => Number(position, "unit_id")).Where(unit => unit > 0).Distinct().Order().ToArray();
            var receipt = new JsonObject
            {
                ["count"] = count, ["totalwar_id"] = id,
                ["units"] = new JsonArray(participantIds.Select(unit => (JsonNode?)JsonValue.Create(unit)).ToArray())
            };
            var fingerprint = JsonSemanticFingerprint.Compute(receipt);
            var claim = await PostgresPlayerOperationStore.ClaimAsync(c, t, user,
                "specialized/totalwar_skip_participation", operationId, fingerprint, now, ct);
            if (claim.Status != PostgresPlayerOperationClaimStatus.Started)
                throw Error("specialized_operation_conflict", "封灭战扫荡参战回执已存在。");
            await PostgresPlayerOperationStore.CompleteAsync(c, t, user,
                "specialized/totalwar_skip_participation", operationId, fingerprint, receipt.ToJsonString(), now, ct);
        }
        else
        {
            // Common data is consumed before CommitScoreDoneAction. Keep its
            // status-50 cache until it has selected the participated decks;
            // the next top request returns the durable engagement status.
            response["updated_user_data"]!.AsObject().Remove("user_totalwar_stages");
        }
        return response;
    }

    internal static (JsonArray Rewards, JsonArray ByStage, JsonArray Details) ProjectTotalWarCommitRewards(
        IReadOnlyList<(int StageId, int DeckId, int UnitExp, JsonArray Rewards)> batches,
        IReadOnlyDictionary<int, int>? boostUnitExpByDeck = null)
    {
        var byStage = new JsonArray(batches.GroupBy(batch => batch.StageId).Select(group => (JsonNode)new JsonObject
        {
            ["stage_id"] = group.Key.ToString(CultureInfo.InvariantCulture),
            ["rewards"] = AggregateTotalWarRewardItems(group.SelectMany(batch => batch.Rewards))
        }).ToArray());
        // Native ParseRewardDetailData inserts deck_id -> unit_exp with Dictionary.Add.
        var details = new JsonArray(batches.GroupBy(batch => batch.DeckId).Select(group => (JsonNode)new JsonObject
        {
            ["stage_id"] = group.First().StageId.ToString(CultureInfo.InvariantCulture),
            ["deck_id"] = group.Key.ToString(CultureInfo.InvariantCulture),
            ["unit_exp"] = group.Sum(batch => batch.UnitExp).ToString(CultureInfo.InvariantCulture),
            ["boost_unit_exp"] = (boostUnitExpByDeck?.GetValueOrDefault(group.Key) ?? 0).ToString(CultureInfo.InvariantCulture)
        }).ToArray());
        return (AggregateTotalWarRewardItems(batches.SelectMany(batch => batch.Rewards)), byStage, details);
    }

    private static JsonArray AggregateTotalWarRewardItems(IEnumerable<JsonNode?> items) => new(
        items.Select(item => item!.AsObject())
            .GroupBy(item => (Type: Number(item, "any_type"), Id: LongNumber(item, "any_id"),
                RewardType: Number(item, "reward_type")))
            .Select(group => (JsonNode)new JsonObject
            {
                ["any_type"] = group.Key.Type.ToString(CultureInfo.InvariantCulture),
                ["any_id"] = group.Key.Id.ToString(CultureInfo.InvariantCulture),
                ["any_num"] = group.Sum(item => LongNumber(item, "any_num")).ToString(CultureInfo.InvariantCulture),
                ["added_num"] = group.Sum(item => LongNumber(item, "added_num")).ToString(CultureInfo.InvariantCulture),
                ["reward_type"] = group.Key.RewardType.ToString(CultureInfo.InvariantCulture)
            }).ToArray());

    private static async Task<List<(int Stage, JsonObject Deck, int ExtraSlots)>> ReadLastTotalWarGrowthDecksAsync(
        NpgsqlConnection c, NpgsqlTransaction t, long user, int id, int phase, CancellationToken ct)
    {
        var snapshot = await ScalarAsync(c, t, """
            SELECT snapshot::text FROM (
                SELECT b.* FROM generate_series(1,@phase) p(phase)
                CROSS JOIN LATERAL (
                    SELECT result_json->'commit_snapshot' snapshot,completed_at,started_at,battle_id::text identity
                    FROM player_totalwar_battles
                    WHERE user_id=@user AND totalwar_id=@event AND event_phase=p.phase
                        AND outcome='finished' AND result_json ? 'commit_snapshot'
                    ORDER BY completed_at DESC,started_at DESC,battle_id::text DESC LIMIT 1
                ) b
                UNION ALL
                SELECT o.* FROM generate_series(1,@phase) p(phase)
                CROSS JOIN LATERAL (
                    SELECT response_json::jsonb->'snapshot',completed_at,created_at,operation_id
                    FROM player_operations WHERE user_id=@user AND route='specialized/totalwar_retained_commit'
                        AND state='completed' AND (response_json::jsonb->>'totalwar_id')::int=@event
                        AND (response_json::jsonb->>'event_phase')::int=p.phase
                    ORDER BY completed_at DESC,created_at DESC,operation_id DESC LIMIT 1
                ) o
            ) commits ORDER BY completed_at DESC,started_at DESC,identity DESC LIMIT 1;
            """, ct, ("user", user), ("event", id), ("phase", phase));
        return snapshot is string json
            ? JsonNode.Parse(json)!.AsArray().OfType<JsonObject>()
                .Select(row => (Number(row, "stage_id"), row["deck"]!.AsObject(),
                    row["extended_equipment_slots"] is null ? 0 : Number(row, "extended_equipment_slots"))).ToList()
            : [];
    }

    private async Task<List<(Guid Id, int Stage, int Level, JsonObject Deck, BigInteger Score, int BonusDrops, int ExtraSlots)>> ReadBestTotalWarCommitAsync(
        NpgsqlConnection c, NpgsqlTransaction t, long user, int id, int phase, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand("""
            SELECT snapshot::text FROM (
                SELECT b.* FROM generate_series(1,@phase) p(phase)
                CROSS JOIN LATERAL (
                    SELECT result_json->'commit_snapshot' snapshot,
                        totalwar_commit_snapshot_score(result_json->'commit_snapshot') score,
                        0 kind,result_json->>'commit_id' identity
                    FROM player_totalwar_battles b
                    WHERE b.user_id=@user AND b.totalwar_id=@id AND b.event_phase=p.phase
                        AND b.outcome='finished' AND b.result_json ? 'commit_snapshot'
                        AND NOT EXISTS (
                            SELECT 1 FROM player_totalwar_battles newer
                            WHERE newer.user_id=b.user_id AND newer.totalwar_id=b.totalwar_id
                                AND newer.event_phase<=@phase AND newer.outcome='finished'
                                AND newer.result_json ? 'commit_snapshot'
                                AND COALESCE(newer.result_json->>'commit_id','')=COALESCE(b.result_json->>'commit_id','')
                                AND (newer.result_json->>'commit_id') IS NOT DISTINCT FROM (b.result_json->>'commit_id')
                                AND newer.started_at>b.started_at)
                    ORDER BY totalwar_commit_snapshot_score(result_json->'commit_snapshot') DESC,
                        result_json->>'commit_id' ASC NULLS LAST,started_at DESC LIMIT 1
                ) b
                UNION ALL
                SELECT o.* FROM generate_series(1,@phase) p(phase)
                CROSS JOIN LATERAL (
                    SELECT response_json::jsonb->'snapshot',
                        totalwar_commit_snapshot_score(response_json::jsonb->'snapshot'),1,operation_id
                    FROM player_operations WHERE user_id=@user AND route='specialized/totalwar_retained_commit'
                        AND state='completed' AND (response_json::jsonb->>'totalwar_id')::int=@id
                        AND (response_json::jsonb->>'event_phase')::int=p.phase
                    ORDER BY totalwar_commit_snapshot_score(response_json::jsonb->'snapshot') DESC,operation_id LIMIT 1
                ) o
            ) candidates ORDER BY score DESC,kind,identity ASC NULLS LAST LIMIT 1;
            """, c, t);
        cmd.Parameters.AddWithValue("user", user); cmd.Parameters.AddWithValue("id", id); cmd.Parameters.AddWithValue("phase", phase);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        var best = new List<(Guid Id, int Stage, int Level, JsonObject Deck, BigInteger Score, int BonusDrops, int ExtraSlots)>();
        BigInteger bestScore = -1;
        while (await reader.ReadAsync(ct))
        {
            var rows = JsonNode.Parse(reader.GetString(0))!.AsArray().OfType<JsonObject>().Select(row =>
                (Id: Guid.Parse(row["battle_id"]!.GetValue<string>()), Stage: Number(row, "stage_id"),
                Level: Number(row, "boss_level"), Deck: row["deck"]!.AsObject(), Score: ParseScore(row["score"]),
                // Legacy snapshots still freeze unit identities. Recover only
                // effects supported by that snapshot, never today's roster.
                BonusDrops: row["boost_drop_box_num"] is null ? TotalWarExtraDropCount(id, row["deck"]!.AsObject()) : Number(row, "boost_drop_box_num"),
                ExtraSlots: row["extended_equipment_slots"] is null ? 0 : Number(row, "extended_equipment_slots"))).ToList();
            var score = rows.Aggregate(BigInteger.Zero, (sum, row) => sum + row.Score);
            if (score > bestScore) { best = rows; bestScore = score; }
        }
        return best;
    }
}
