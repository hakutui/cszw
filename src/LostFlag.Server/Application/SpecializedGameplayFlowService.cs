using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Numerics;
using LostFlag.Server.Configuration;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Npgsql;
using NpgsqlTypes;

namespace LostFlag.Server.Application;

/// <summary>Durable lifecycle for the native raid and total-war contracts.</summary>
internal sealed partial class SpecializedGameplayFlowService(
    IConfiguration configuration,
    RecoveredRaidCatalog raidCatalog,
    RecoveredTotalWarCatalog totalWarCatalog,
    IServiceProvider services)
{
    private readonly string connectionString = configuration.GetConnectionString("LostFlag") ?? string.Empty;
    private readonly PostgresPlayerAssetStore? assets = services.GetService<PostgresPlayerAssetStore>();
    private readonly bool enableDailyBorrowLimit =
        configuration.GetValue<bool>("Mercenary:EnableDailyBorrowLimit", true);
    // A generous recovery window for native timed battles, including pauses and
    // transient connectivity loss. Recovery grants neither score nor rewards.
    internal static readonly TimeSpan TotalWarRecoveryLifetime = TimeSpan.FromHours(2);

    public async Task<JsonObject> ExecuteAsync(FriendSession session, string route, JsonObject body,
        string? operationId, DateTimeOffset now, CancellationToken ct)
    {
        if (route is "raid_shop_list" or "raid_shop_buy_item" or "totalwar_shop_list" or "totalwar_shop_buy_item")
            return await services.GetRequiredService<SpecializedGameplayShopService>()
                .ExecuteAsync(session, route, body, operationId, now, ct);
        if (IsPieceRoute(route))
            return await ExecutePieceAsync(session, route, body, operationId, now, ct);
        if (route is not ("raid_top" or "raid_battle_start" or "raid_battle_finish" or
            "raid_battle_retire" or "raid_battle_skip" or "totalwar_top" or "totalwar_home" or
            "totalwar_battle_start" or "totalwar_battle_finish" or "totalwar_battle_return" or
            "totalwar_commit_score" or "totalwar_commit_score_skip"))
            throw Error("invalid_specialized_route", "玩法操作暂不可用。");

        if (route is "totalwar_commit_score_skip" or "raid_battle_skip" &&
            body.TryGetPropertyValue("request_id", out var requestId))
        {
            if (requestId is not JsonValue value || !value.TryGetValue<string>(out var id) ||
                !PlayerOperationIdPolicy.IsValid(id))
                throw Error("operation_id_invalid", "扫荡请求编号无效。");
            operationId = id;
        }

        await using var c = new NpgsqlConnection(connectionString);
        await c.OpenAsync(ct);
        await using var t = await c.BeginTransactionAsync(ct);
        if (route.StartsWith("totalwar_", StringComparison.Ordinal) && Publication().EnableTotalWarMonthlyCalendar ||
            route.StartsWith("raid_", StringComparison.Ordinal) && Publication().EnableRaidMonthlyCalendar)
            now = services.GetRequiredService<TimeProvider>().GetUtcNow();
        if (route.StartsWith("totalwar_", StringComparison.Ordinal) &&
            services.GetService<TotalWarJackpotService>() is { Enabled: true } lotteryLock)
        {
            var lockEvent = route == "totalwar_home" || body["totalwar_id"] is null
                ? CurrentTotalWarId(now) : Number(body, "totalwar_id");
            await lotteryLock.LockRequestAsync(c, t, lockEvent, ct);
            // Timestamp the commit after waiting for the draw lock. A request
            // queued across 14:00 belongs to the following day's qualification.
            now = services.GetRequiredService<TimeProvider>().GetUtcNow();
            if ((route == "totalwar_home" || body["totalwar_id"] is null) && CurrentTotalWarId(now) != lockEvent)
                await lotteryLock.LockRequestAsync(c, t, CurrentTotalWarId(now), ct);
        }
        await GameplayMercenarySelection.LockAsync(c, t, session.UserId,
            RequestMercenaries(route, body, session.UserId), ct);
        await PostgresExpeditionDeckStore.AuthorizeAsync(c, t, session, ct);

        var fingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(body.ToJsonString())));
        // Home consumes a monotonic notification cursor under the player lock;
        // it is not a replayable battle/economy operation.
        var mutating = route is not ("raid_top" or "totalwar_top" or "totalwar_home");
        if (mutating)
        {
            operationId = await PostgresNativeGameplayOperation.ResolveAsync(c, t, session,
                route.StartsWith("raid_", StringComparison.Ordinal) ? "raid" : "totalwar",
                route, operationId, fingerprint, now, ct);
            var claim = await PostgresPlayerOperationStore.ClaimAsync(c, t, session.UserId,
                "specialized/" + route, operationId!, fingerprint, now, ct);
            if (claim.Status == PostgresPlayerOperationClaimStatus.Replayed)
            {
                var replay = JsonNode.Parse(claim.ResponseJson!)!.AsObject();
                if (route == "raid_battle_start")
                    await ValidateRaidStartReplayAsync(c, t, session.UserId, replay, ct);
                if (route is "totalwar_commit_score" or "totalwar_commit_score_skip" && assets is not null &&
                    replay["updated_user_data"]?["user_status"] is JsonObject status)
                {
                    // Rewards remain frozen; spendable jade must reflect later exchanges,
                    // including receipts written before the currency existed.
                    var balances = await assets.ReadInTransactionAsync(c, t, session.UserId, false, ct);
                    status["gacha_reduction_point"] = balances.GachaReductionPoint.ToString(CultureInfo.InvariantCulture);
                }
                await t.CommitAsync(ct);
                BattleMechanismSnapshot.RemovePrivateState(replay);
                return replay;
            }
            if (claim.Status != PostgresPlayerOperationClaimStatus.Started)
                throw Error("specialized_operation_conflict", "此操作编号已经使用，请刷新后重试。");
        }

        if (route is "totalwar_top" or "totalwar_home" or "totalwar_battle_start" or
            "totalwar_commit_score" or "totalwar_commit_score_skip")
            await RecoverExpiredTotalWarAsync(c, t, session.UserId, now, ct);
        if (route is ("raid_battle_start" or "raid_battle_skip") &&
            !Publication().AllowsRequest(GameplayMode.Raid, now))
            throw Error("gameplay_not_published", "该玩法当前未开放。");

        var missionScoreBefore = route is "totalwar_commit_score" or "totalwar_commit_score_skip"
            ? ParseScore((await ReadTotalWarStatusAsync(c, t, session.UserId, Number(body, "totalwar_id"), ct))["total_score"])
            : BigInteger.Zero;
        var response = route switch
        {
            "raid_top" => await RaidTopAsync(c, t, session.UserId, now, ct,
                body["raid_id"] is null ? CurrentRaidId(now) : Number(body, "raid_id")),
            "raid_battle_start" => await RaidStartAsync(c, t, session.UserId, body, now, ct),
            "raid_battle_finish" => await RaidFinishAsync(c, t, session.UserId, body, now, ct),
            "raid_battle_retire" => await RaidRetireAsync(c, t, session.UserId, body, now, ct),
            "raid_battle_skip" => await RaidSkipAsync(c, t, session.UserId, body, now, ct),
            "totalwar_top" => await TotalWarTopAsync(c, t, session.UserId, now, ct,
                body["totalwar_id"] is null ? CurrentTotalWarId(now) : Number(body, "totalwar_id")),
            "totalwar_home" => await TotalWarHomeAsync(c, t, session.UserId, now, ct),
            "totalwar_battle_start" => await TotalWarStartAsync(c, t, session.UserId, body, now, ct),
            "totalwar_battle_finish" => await TotalWarFinishAsync(c, t, session.UserId, body, now, ct),
            "totalwar_battle_return" => await TotalWarRetireAsync(c, t, session.UserId, now, ct, body),
            "totalwar_commit_score" or "totalwar_commit_score_skip" =>
                await TotalWarCommitAsync(c, t, session.UserId, body, operationId!, now, ct),
            _ => throw Error("invalid_specialized_route", "玩法操作暂不可用。")
        };
        if (route == "raid_battle_start")
            await ExecuteAsync(c, t, """
                UPDATE player_raid_boss_battles
                SET result_json=result_json || jsonb_build_object('_raid_attempt_session',@session)
                WHERE user_id=@user AND completed_at IS NULL;
                """, ct, ("session", RaidSessionDigest(session)), ("user", session.UserId));
        if (route.StartsWith("raid_", StringComparison.Ordinal))
            response["achieved_max_level"] = await ReadRaidAchievedMaxLevelAsync(c, t, session.UserId,
                route == "raid_top" && body["raid_id"] is null ? CurrentRaidId(now) : Number(body, "raid_id"), ct);
        BattleMechanismSnapshot.RemovePrivateState(response);
        if (mutating)
            await RecordMissionCommitAsync(c, t, session.UserId, route, body, response, missionScoreBefore, operationId!, now, ct);
        if (mutating)
            await PostgresPlayerOperationStore.CompleteAsync(c, t, session.UserId,
                "specialized/" + route, operationId!, fingerprint, response.ToJsonString(), now, ct);
        await t.CommitAsync(ct);
        return response;
    }

    private static async Task<string> ReadRaidAchievedMaxLevelAsync(
        NpgsqlConnection c, NpgsqlTransaction t, long user, int raidId, CancellationToken ct)
    {
        var level = await ScalarAsync(c, t, """
            SELECT COALESCE(MAX(raid_level),0) FROM player_raid_boss_battles
            WHERE user_id=@user AND raid_id=@raid AND outcome='finished'
                AND status=30 AND remaining_boss_hp=0 AND completed_at IS NOT NULL;
            """, ct, ("user", user), ("raid", raidId));
        return Convert.ToInt32(level, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture);
    }

    private async Task<JsonObject> RaidTopAsync(NpgsqlConnection c, NpgsqlTransaction t, long user,
        DateTimeOffset now, CancellationToken ct, int raidId)
    {
        RequirePublishedId("raid", raidId, now, allowGrace: true);
        await RecoverExpiredRaidAsync(c, t, user, now, ct);
        var info = raidCatalog.Raid(raidId).Row.DeepClone().AsObject();
        var publication = Publication();
        if (publication.EnforceWindow && publication.EnableRaidMonthlyCalendar)
        {
            var end = RaidCalendar.Window(publication, raidId).ExchangeEnd;
            if (services.GetService<CompatibilityClock>() is { } clientClock) end = clientClock.Now + (end - now);
            info["assessment_end_time"] = ProtocolTime.Format(end);
        }
        var kaleidoscope = await ReadKaleidoscopeProjectionAsync(c, t, user, "raid", raidId, ct);
        return new JsonObject
        {
            ["raid_info"] = info,
            ["user_raid_status"] = await ReadRaidStatusAsync(c, t, user, raidId, ct),
            ["user_raid_boss_battle"] = await ReadRaidBattleAsync(c, t, user, raidId, ct),
            ["user_raid_pieces"] = kaleidoscope.Pieces,
            ["raid_jackpot_info"] = await ReadRaidJackpotInfoAsync(c, t, user, raidId, ct),
            ["unchecked_user_raid_jackpot_results"] = await ReadUncheckedJackpotResultsAsync(c, t, user, "raid", raidId, ct),
            ["raid_ranking_info"] = new JsonObject { ["is_final_process_completed"] = "0" },
            ["user_raid_kaleidoscope"] = kaleidoscope.Board
        };
    }

    private async Task<JsonObject> TotalWarTopAsync(NpgsqlConnection c, NpgsqlTransaction t, long user,
        DateTimeOffset now, CancellationToken ct, int totalWarId)
    {
        RequirePublishedId("totalwar", totalWarId, now, allowGrace: true);
        var info = await ReadTotalWarInfoAsync(c, t, user, totalWarId, ct);
        var currentPhase = Number(info, "event_phase");
        await InheritTotalWarStagesAsync(c, t, user, totalWarId, currentPhase, ct);
        var kaleidoscope = await ReadKaleidoscopeProjectionAsync(c, t, user, "totalwar", totalWarId, ct);
        if (services.GetService<TotalWarJackpotService>() is { Enabled: true } lottery)
            await lottery.DeliverAsync(c, t, user, now, ct);
        return new JsonObject
        {
            ["totalwar_info"] = info,
            ["unchecked_user_totalwar_jackpot_results"] = await ReadUncheckedJackpotResultsAsync(c, t, user, "totalwar", totalWarId, ct),
            ["user_totalwar_status"] = await ReadTotalWarStatusAsync(c, t, user, totalWarId, ct),
            ["user_totalwar_battle"] = await ReadTotalWarBattleAsync(c, t, user, ct),
            ["user_totalwar_stages"] = await ReadTotalWarStagesAsync(c, t, user, ct),
            ["user_totalwar_stage_deck_infos"] = await ReadTotalWarDeckInfosAsync(c, t, user, ct),
            ["user_totalwar_pieces"] = kaleidoscope.Pieces,
            ["user_totalwar_kaleidoscope"] = kaleidoscope.Board
        };
    }

    private GameplayPublicationOptions Publication() =>
        configuration.GetSection(GameplayPublicationOptions.SectionName).Get<GameplayPublicationOptions>()
        ?? new GameplayPublicationOptions();

    private async Task<JsonObject> TotalWarHomeAsync(NpgsqlConnection c, NpgsqlTransaction t,
        long user, DateTimeOffset now, CancellationToken ct)
    {
        var id = CurrentTotalWarId(now);
        var top = await TotalWarTopAsync(c, t, user, now, ct, id);
        var status = top["user_totalwar_status"]!.AsObject();
        var info = top["totalwar_info"]!.AsObject();
        var current = Number(info, "event_phase");
        var seen = Number(status, "checked_event_phase");
        // The native home callback removes its local notification key before
        // displaying the dialog. Closing it issues no acknowledgement API.
        info["is_event_phase_updated"] = current > 1 && seen < current ? "1" : "0";
        await ExecuteAsync(c, t, """
            INSERT INTO player_totalwar_statuses(user_id,totalwar_id,checked_event_phase,created_at,updated_at)
            VALUES(@user,@id,@phase,@now,@now)
            ON CONFLICT(user_id,totalwar_id) DO UPDATE SET checked_event_phase=EXCLUDED.checked_event_phase,updated_at=@now
            WHERE player_totalwar_statuses.checked_event_phase<EXCLUDED.checked_event_phase;
            """, ct, ("user", user), ("id", id), ("phase", current), ("now", now));
        status["checked_event_phase"] = PieceText(Math.Max(seen, current));
        return top;
    }

    private int CurrentRaidId(DateTimeOffset now) =>
        SpecializedGameplayPublicationResolver.CurrentRaidId(Publication(), now, raidCatalog.RaidIds);

    private int CurrentTotalWarId(DateTimeOffset now) =>
        SpecializedGameplayPublicationResolver.CurrentTotalWarId(Publication(), now, totalWarCatalog.ChronologicalTotalWarIds);

    private async Task<JsonObject> TotalWarStartAsync(NpgsqlConnection c, NpgsqlTransaction t, long user,
        JsonObject body, DateTimeOffset now, CancellationToken ct)
    {
        var stageId = Number(body, "stage_id"); var bossLevel = 1;
        var challenge = totalWarCatalog.Resolve(stageId, bossLevel);
        var eventPhase = body["event_phase"] is null ? challenge.Owner.EventPhase : Number(body, "event_phase");
        if (eventPhase != challenge.Owner.EventPhase) throw Error("invalid_totalwar_phase", "封灭战阶段不正确。");
        var totalWarId = body["totalwar_id"] is null ? challenge.TotalWar.Id : Number(body, "totalwar_id");
        if (totalWarId != challenge.TotalWar.Id) throw Error("invalid_totalwar_stage", "封灭战关卡不属于当前活动。");
        RequirePublishedId("totalwar", totalWarId, now);
        await RequireTotalWarPhaseAsync(c, t, totalWarId, eventPhase, ct);
        await InheritTotalWarStagesAsync(c, t, user, totalWarId, eventPhase, ct);
        await EnsureKaleidoscopeNotAssessedAsync(c, t, user, "totalwar", totalWarId, ct);
        var requestDeck = body["deck"]?.DeepClone() as JsonObject
            ?? throw Error("invalid_specialized_body", "封灭战编队格式不正确。");
        if (await ReadTotalWarBattleRowAsync(c, t, user, ct) is { } running &&
            !await RecoverEditedTotalWarStartAsync(c, t, user, running, totalWarId, eventPhase, stageId, requestDeck, now, ct))
            throw Error("totalwar_battle_running", "请先完成当前封灭战。");
        await EnsurePieceCapacityAsync(c, t, user, "totalwar", totalWarId, 1, ct);
        AttachSplitMercenary(requestDeck, body, user);
        var decks = await NormalizeBattleDecksAsync(c, t, user, new JsonArray(requestDeck), now, ct,
            allowRuinExplorationEquipment: true);
        var deck = decks[0]!.DeepClone();
        RequireBattleDeck(decks, Number(deck.AsObject(), "deck_id"));
        await EnsureTotalWarStageResourcesAsync(c, t, user, totalWarId, eventPhase, stageId, deck.AsObject(), ct);
        var ranking = new JsonObject
        {
            ["ranking_deck"] = (await CaptureRankingDecksAsync(c, t, user, "totalwar", decks, ct, totalWarId))[0]!.DeepClone()
        };
        ranking["stage_deck"] = ranking["ranking_deck"]!.DeepClone();
        ranking["stage_deck"]![BattleMechanismSnapshot.Field] = deck[BattleMechanismSnapshot.Field]?.DeepClone();
        ranking["extended_equipment_slots"] = ranking["stage_deck"]!["positions"]!.AsArray()
            .OfType<JsonObject>().Sum(p => Math.Max(0, Number(p, "equipment_slot_num") - 2));
        var battleId = Guid.NewGuid();
        if (deck["positions"]!.AsArray().OfType<JsonObject>().SingleOrDefault(p => p["mercenary"] is not null)?["mercenary"] is JsonObject guest)
            await PostgresGameplayMercenaryUses.RecordAsync(c, t, user, "totalwar", battleId, guest, now, ct);
        await ExecuteAsync(c, t, """
            INSERT INTO player_totalwar_stages(user_id,totalwar_id,event_phase,stage_id,status,created_at,updated_at)
            VALUES(@user,@totalwar,@phase,@stage,50,@now,@now)
            ON CONFLICT(user_id,totalwar_id,event_phase,stage_id) DO UPDATE SET status=50,updated_at=@now;
            INSERT INTO player_totalwar_battles
                (battle_id,user_id,totalwar_id,event_phase,stage_id,boss_level,deck_json,mercenary_json,result_json,started_at,updated_at)
            VALUES(@battle,@user,@totalwar,@phase,@stage,@level,@deck,@mercenary,@ranking,@now,@now);
            """, ct, ("battle", battleId), ("user", user), ("totalwar", totalWarId),
            ("phase", eventPhase), ("stage", stageId), ("level", bossLevel), ("deck", Jsonb(deck)),
            ("mercenary", JsonbOrNull(deck["positions"]!.AsArray().OfType<JsonObject>()
                .SingleOrDefault(p => p["mercenary"] is not null)?["mercenary"])),
            ("ranking", Jsonb(ranking)), ("now", now));
        return new JsonObject();
    }

    private async Task<JsonObject> TotalWarFinishAsync(NpgsqlConnection c, NpgsqlTransaction t, long user,
        JsonObject body, DateTimeOffset now, CancellationToken ct)
    {
        var battle = await ReadTotalWarBattleRowAsync(c, t, user, ct)
            ?? throw Error("totalwar_battle_missing", "没有待结算的封灭战。");
        if (body["stage_id"] is not null && Number(body, "stage_id") != battle.StageId)
            throw Error("totalwar_battle_conflict", "封灭战运行快照与结算请求不一致。");
        ValidateIdentity(body, "totalwar_id", battle.TotalWarId);
        ValidateIdentity(body, "event_phase", battle.EventPhase);
        var bossLevel = Number(body, "boss_level");
        if (bossLevel < 0) throw Error("invalid_totalwar_result", "封灭战首领等级不正确。");
        try { totalWarCatalog.Resolve(battle.StageId, Math.Max(1, bossLevel)); }
        catch (InvalidOperationException) { throw Error("invalid_totalwar_result", "封灭战首领等级超出关卡范围。"); }
        var detail = body["in_battle_detail"] as JsonObject
            ?? throw Error("invalid_totalwar_result", "封灭战结算缺少战场详情。");
        var remaining = Number(detail, "remaining_time_limit");
        var mvp = Number(detail, "mvp_unit_id");
        // Native effective remaining time includes skill timer stops. The master
        // stage time is the initial limit, not an upper bound on that result.
        if (remaining < 0 || mvp < 0)
            throw Error("invalid_totalwar_result", "封灭战战场详情不正确。");
        var score = ParseScore(body["score"]); var chunks = SplitScore(score.ToString(CultureInfo.InvariantCulture));
        var score36To25 = decimal.Parse(chunks[0], CultureInfo.InvariantCulture);
        var score24To13 = decimal.Parse(chunks[1], CultureInfo.InvariantCulture);
        var score12To1 = decimal.Parse(chunks[2], CultureInfo.InvariantCulture);
        var resultJson = new JsonObject { ["in_battle_detail"] = body["in_battle_detail"]?.DeepClone(), ["reward_committed"] = false };
        var frozenDeck = await ScalarAsync(c, t,
            "SELECT (result_json->'stage_deck')::text FROM player_totalwar_battles WHERE battle_id=@battle;",
            ct, ("battle", battle.BattleId));
        // Older in-flight tickets have no complete display snapshot. Capture it
        // once at finish; newly started battles always use their frozen values.
        var resultDeck = frozenDeck is string snapshot ? JsonNode.Parse(snapshot)!
            : (await CaptureRankingDecksAsync(c, t, user, "totalwar", new JsonArray(battle.Deck.DeepClone()), ct, battle.TotalWarId))[0]!;
        var stageDefinition = totalWarCatalog.Stage(battle.StageId);
        var bonusDropCount = TotalWarExtraDropCount(battle.TotalWarId, resultDeck.AsObject());
        resultJson["boost_drop_box_num"] = bonusDropCount;
        var dropBox = totalWarCatalog.DropBoxes.Single(row =>
            Number(row, "drop_box_group_id") == stageDefinition.RewardDropBoxGroupId &&
            Number(row, "level_start") <= Math.Max(1, bossLevel) && Number(row, "level_end") >= Math.Max(1, bossLevel));
        await ExecuteAsync(c, t, """
            INSERT INTO player_totalwar_stages(user_id,totalwar_id,event_phase,stage_id,status,created_at,updated_at)
            VALUES(@user,@totalwar,@phase,@stage,50,@now,@now)
            ON CONFLICT(user_id,totalwar_id,event_phase,stage_id) DO UPDATE SET status=50,updated_at=EXCLUDED.updated_at;
            INSERT INTO player_totalwar_stage_deck_infos
                (user_id,totalwar_id,event_phase,stage_id,deck_type,deck_id,deck_json,score_36_25,score_24_13,score_12_1,boss_level,remaining_time_limit,cleared_at,updated_at,drop_box_rank,drop_box_num,boost_drop_box_num)
            VALUES(@user,@totalwar,@phase,@stage,1,@deckid,@deck,@s1,@s2,@s3,@level,@remaining,@now,@now,@boxrank,@boxcount,@bonuscount)
            ON CONFLICT(user_id,totalwar_id,event_phase,stage_id,deck_type) DO UPDATE SET deck_json=EXCLUDED.deck_json,
                score_36_25=EXCLUDED.score_36_25,score_24_13=EXCLUDED.score_24_13,score_12_1=EXCLUDED.score_12_1,
                boss_level=EXCLUDED.boss_level,remaining_time_limit=EXCLUDED.remaining_time_limit,mvp_unit_id=@mvp,
                drop_box_rank=EXCLUDED.drop_box_rank,drop_box_num=EXCLUDED.drop_box_num,
                boost_drop_box_num=EXCLUDED.boost_drop_box_num,updated_at=EXCLUDED.updated_at;
            UPDATE player_totalwar_stage_deck_infos SET mvp_unit_id=@mvp WHERE user_id=@user AND totalwar_id=@totalwar AND event_phase=@phase AND stage_id=@stage AND deck_type=1;
            UPDATE player_totalwar_battles SET completed_at=@now,updated_at=@now,outcome=@outcome,boss_level=@level,score_36_25=@s1,score_24_13=@s2,score_12_1=@s3,result_json=result_json || @result
            WHERE battle_id=@battle AND completed_at IS NULL;
            """, ct, ("user", user), ("totalwar", battle.TotalWarId), ("phase", battle.EventPhase),
            ("stage", battle.StageId), ("s1", score36To25), ("s2", score24To13),
            ("s3", score12To1), ("level", Math.Max(1, bossLevel)), ("deck", Jsonb(resultDeck)), ("now", now),
            ("deckid", Number(battle.Deck.AsObject(), "deck_id")), ("remaining", remaining), ("mvp", mvp),
            ("boxrank", Number(dropBox, "rank")), ("boxcount", stageDefinition.RewardDropNum),
            ("bonuscount", bonusDropCount),
            ("outcome", "finished"), ("result", Jsonb(resultJson)), ("battle", battle.BattleId));
        return new JsonObject
        {
            ["user_totalwar_stage"] = StageJson(battle.TotalWarId, battle.EventPhase, battle.StageId, 50),
            ["user_totalwar_stage_deck_info"] = (await ReadTotalWarDeckInfosAsync(c, t, user, ct))
                .Single(r => r!["stage_id"]!.GetValue<string>() == battle.StageId.ToString(CultureInfo.InvariantCulture)
                    && r["totalwar_id"]!.GetValue<string>() == battle.TotalWarId.ToString(CultureInfo.InvariantCulture)
                    && r["deck_type"]!.GetValue<string>() == "1")!.DeepClone()
        };
    }

    private async Task<JsonObject> TotalWarRetireAsync(NpgsqlConnection c, NpgsqlTransaction t, long user,
        DateTimeOffset now, CancellationToken ct, JsonObject? body = null)
    {
        int eventId, phase, stage;
        if (body is not null && (body["totalwar_id"] is not null || body["event_phase"] is not null || body["stage_id"] is not null))
        {
            eventId = Number(body, "totalwar_id"); phase = Number(body, "event_phase"); stage = Number(body, "stage_id");
            var challenge = totalWarCatalog.Resolve(stage, 1);
            if (eventId != challenge.TotalWar.Id) throw Error("invalid_totalwar_stage", "封灭战关卡不属于当前活动。");
            if (phase != challenge.Owner.EventPhase) throw Error("invalid_totalwar_phase", "封灭战阶段不正确。");
        }
        else
        {
            // Preserve the legacy active-battle call and internal expiry recovery.
            // Never infer a completed stage from the user's global latest battle.
            var battle = await ReadTotalWarBattleRowAsync(c, t, user, ct)
                ?? throw Error("totalwar_battle_missing", "没有待停止的封灭战。");
            eventId = battle.TotalWarId; phase = battle.EventPhase; stage = battle.StageId;
        }
        var target = await ScalarAsync(c, t, """
            SELECT battle_id FROM player_totalwar_battles
            WHERE user_id=@user AND totalwar_id=@event AND event_phase=@phase AND stage_id=@stage
                AND (completed_at IS NULL OR outcome='finished')
            ORDER BY started_at DESC,battle_id DESC LIMIT 1 FOR UPDATE;
            """, ct, ("user", user), ("event", eventId), ("phase", phase), ("stage", stage));
        if (target is not Guid)
        {
            var latestOutcome = await ScalarAsync(c, t, """
                SELECT outcome FROM player_totalwar_battles
                WHERE user_id=@user AND totalwar_id=@event AND event_phase=@phase AND stage_id=@stage
                ORDER BY started_at DESC,battle_id DESC LIMIT 1;
                """, ct, ("user", user), ("event", eventId), ("phase", phase), ("stage", stage));
            var retired = await ScalarAsync(c, t, """
                SELECT status FROM player_totalwar_stages
                WHERE user_id=@user AND totalwar_id=@event AND event_phase=@phase AND stage_id=@stage;
                """, ct, ("user", user), ("event", eventId), ("phase", phase), ("stage", stage));
            if (latestOutcome is not "retired" && retired is not (50 or 90))
                throw Error("totalwar_battle_missing", "没有待停止的封灭战。");
        }
        {
            // Status 50 covers both an active battle and an unconfirmed result.
            // Retire only this stage's unpaid attempts; keep confirmed history/type 2.
            await ExecuteAsync(c, t, """
                UPDATE player_totalwar_battles SET completed_at=COALESCE(completed_at,@now),updated_at=@now,outcome='retired'
                WHERE user_id=@user AND totalwar_id=@event AND event_phase=@phase AND stage_id=@stage
                    AND (completed_at IS NULL OR (outcome='finished'
                        AND COALESCE((result_json->>'reward_committed')::boolean,false)=false));
                UPDATE player_totalwar_stages SET status=90,updated_at=@now
                WHERE user_id=@user AND totalwar_id=@event AND event_phase=@phase AND stage_id=@stage;
                DELETE FROM player_totalwar_stage_deck_infos
                WHERE user_id=@user AND totalwar_id=@event AND event_phase=@phase AND stage_id=@stage AND deck_type=1;
                """, ct, ("now", now), ("user", user), ("event", eventId), ("phase", phase), ("stage", stage));
        }
        return new JsonObject
        {
            ["user_totalwar_battle"] = await ReadTotalWarBattleAsync(c, t, user, ct),
            ["user_totalwar_stage"] = StageJson(eventId, phase, stage, 90)
        };
    }

    private async Task RecoverExpiredRaidAsync(NpgsqlConnection c, NpgsqlTransaction t,
        long user, DateTimeOffset now, CancellationToken ct)
    {
        var options = Publication();
        if (!options.EnforceWindow || !options.EnableRaidMonthlyCalendar) return;
        var battle = await ReadRaidBattleRowAsync(c, t, user, ct);
        if (battle is null || now < RaidCalendar.Window(options, battle.RaidId).ExchangeEnd) return;
        // Once its native recovery surface closes, abandon the stale practice
        // exactly like a free retirement. Never spend a ticket or grant rewards.
        await RaidRetireAsync(c, t, user, new JsonObject
            { ["raid_id"] = battle.RaidId, ["is_use_ticket"] = 0 }, now, ct);
    }

    private async Task RecoverExpiredTotalWarAsync(NpgsqlConnection c, NpgsqlTransaction t,
        long user, DateTimeOffset now, CancellationToken ct)
    {
        var started = await ScalarAsync(c, t,
            "SELECT started_at FROM player_totalwar_battles WHERE user_id=@user AND completed_at IS NULL FOR UPDATE;",
            ct, ("user", user));
        if (started is DateTime timestamp && now - new DateTimeOffset(timestamp) >= TotalWarRecoveryLifetime)
        {
            await TotalWarRetireAsync(c, t, user, now, ct);
            services.GetRequiredService<ILogger<SpecializedGameplayFlowService>>()
                .LogInformation("Recovered expired totalwar battle user={UserId} started_at={StartedAt}", user, timestamp);
        }
    }

    private async Task<JsonObject> ReadRaidStatusAsync(NpgsqlConnection c, NpgsqlTransaction t, long user, int raidId, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand("SELECT status,raid_point,total_raid_point FROM player_raid_statuses WHERE user_id=@user AND raid_id=@raid;", c, t);
        command.Parameters.AddWithValue("user", user); command.Parameters.AddWithValue("raid", raidId); await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return new JsonObject { ["raid_id"] = raidId.ToString(CultureInfo.InvariantCulture), ["status"] = "0", ["raid_point"] = "0", ["total_raid_point"] = "0" };
        return new JsonObject { ["raid_id"] = raidId.ToString(CultureInfo.InvariantCulture), ["status"] = reader.GetInt32(0).ToString(CultureInfo.InvariantCulture), ["raid_point"] = reader.GetInt64(1).ToString(CultureInfo.InvariantCulture), ["total_raid_point"] = reader.GetInt64(2).ToString(CultureInfo.InvariantCulture) };
    }
    private static async Task<JsonNode?> ReadRaidBattleAsync(NpgsqlConnection c, NpgsqlTransaction t, long user, int raidId, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand("SELECT battle_id,raid_id,raid_level,current_phase_no,max_phase_no,status,remaining_boss_hp,temporary_decks_json::text,sorted_out_decks_info_json::text,drop_info_json::text,berserk_level,berserk_gauge,remaining_boss_skill_power FROM player_raid_boss_battles WHERE user_id=@user AND raid_id=@raid ORDER BY started_at DESC LIMIT 1;", c, t); command.Parameters.AddWithValue("user", user); command.Parameters.AddWithValue("raid", raidId); await using var reader = await command.ExecuteReaderAsync(ct); if (!await reader.ReadAsync(ct)) return null;
        var dropNode = JsonNode.Parse(reader.GetString(9));
        if (dropNode is JsonArray drops) ExpeditionDrawingSelectionPolicy.FilterDisabledRaidDrops(drops);
        return new JsonObject { ["battle_id"] = reader.GetGuid(0).ToString("D"), ["raid_id"] = reader.GetInt32(1).ToString(CultureInfo.InvariantCulture), ["raid_level"] = reader.GetInt32(2).ToString(CultureInfo.InvariantCulture), ["current_phase_no"] = reader.GetInt32(3).ToString(CultureInfo.InvariantCulture), ["status"] = reader.GetInt32(5).ToString(CultureInfo.InvariantCulture), ["remaining_boss_hp"] = reader.GetInt64(6).ToString(CultureInfo.InvariantCulture), ["temporary_decks"] = JsonNode.Parse(reader.GetString(7)), ["sorted_out_decks_info"] = JsonNode.Parse(reader.GetString(8)), ["drop_info"] = dropNode is JsonArray ? dropNode : new JsonArray(), ["berserk_level"] = reader.GetInt32(10).ToString(CultureInfo.InvariantCulture), ["berserk_gauge"] = reader.GetInt64(11).ToString(CultureInfo.InvariantCulture), ["remaining_boss_skill_power"] = reader.GetInt64(12).ToString(CultureInfo.InvariantCulture) };
    }
    private static async Task<JsonObject> ReadTotalWarStatusAsync(NpgsqlConnection c, NpgsqlTransaction t, long user, int totalWarId, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand("SELECT status,checked_event_phase,total_score_36_25,total_score_24_13,total_score_12_1,total_totalwar_point,totalwar_point,total_another_point,another_point FROM player_totalwar_statuses WHERE user_id=@user AND totalwar_id=@totalwar;", c, t); command.Parameters.AddWithValue("user", user); command.Parameters.AddWithValue("totalwar", totalWarId); await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return new JsonObject { ["totalwar_id"] = totalWarId.ToString(CultureInfo.InvariantCulture), ["status"] = "0", ["checked_event_phase"] = "0", ["total_score"] = ScoreJson(0), ["total_totalwar_point"] = "0", ["totalwar_point"] = "0", ["total_another_point"] = "0", ["another_point"] = "0" };
        var score = string.Concat(reader.GetDecimal(2).ToString("000000000000", CultureInfo.InvariantCulture), reader.GetDecimal(3).ToString("000000000000", CultureInfo.InvariantCulture), reader.GetDecimal(4).ToString("000000000000", CultureInfo.InvariantCulture));
        return new JsonObject { ["totalwar_id"] = totalWarId.ToString(CultureInfo.InvariantCulture), ["status"] = reader.GetInt32(0).ToString(CultureInfo.InvariantCulture), ["checked_event_phase"] = reader.GetInt32(1).ToString(CultureInfo.InvariantCulture), ["total_score"] = ScoreJson(BigInteger.Parse(score, CultureInfo.InvariantCulture)), ["total_totalwar_point"] = reader.GetInt64(5).ToString(CultureInfo.InvariantCulture), ["totalwar_point"] = reader.GetInt64(6).ToString(CultureInfo.InvariantCulture), ["total_another_point"] = reader.GetInt64(7).ToString(CultureInfo.InvariantCulture), ["another_point"] = reader.GetInt64(8).ToString(CultureInfo.InvariantCulture) };
    }
    private static async Task<JsonNode?> ReadTotalWarBattleAsync(NpgsqlConnection c, NpgsqlTransaction t, long user, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand("SELECT battle_id,totalwar_id,event_phase,stage_id,boss_level,deck_json::text FROM player_totalwar_battles WHERE user_id=@user AND completed_at IS NULL;", c, t);
        command.Parameters.AddWithValue("user", user);
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return null;
        return new JsonObject
        {
            ["battle_id"] = reader.GetGuid(0).ToString("D"),
            ["totalwar_id"] = reader.GetInt32(1).ToString(CultureInfo.InvariantCulture),
            ["event_phase"] = reader.GetInt32(2).ToString(CultureInfo.InvariantCulture),
            ["stage_id"] = reader.GetInt32(3).ToString(CultureInfo.InvariantCulture),
            ["boss_level"] = reader.GetInt32(4).ToString(CultureInfo.InvariantCulture),
            ["decks"] = JsonNode.Parse(reader.GetString(5))
        };
    }
    private static async Task<JsonArray> ReadRowsAsync(NpgsqlConnection c, NpgsqlTransaction t, long user, string sql, string[] names, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand(sql, c, t); command.Parameters.AddWithValue("user", user); await using var reader = await command.ExecuteReaderAsync(ct); var result = new JsonArray(); while (await reader.ReadAsync(ct)) { var row = new JsonObject(); for (var i = 0; i < names.Length; i++) row[names[i]] = reader.IsDBNull(i) ? null : Convert.ToString(reader.GetValue(i), CultureInfo.InvariantCulture); result.Add(row); } return result;
    }
    private static Task<JsonArray> ReadTotalWarStagesAsync(NpgsqlConnection c, NpgsqlTransaction t, long user, CancellationToken ct) =>
        ReadRowsAsync(c, t, user, """
            SELECT s.totalwar_id,s.event_phase,s.stage_id,
                CASE WHEN EXISTS (
                    SELECT 1 FROM player_totalwar_battles b
                    WHERE b.user_id=s.user_id AND b.totalwar_id=s.totalwar_id
                        AND b.event_phase=s.event_phase AND b.stage_id=s.stage_id
                        AND (b.completed_at IS NULL OR
                            (b.outcome='finished' AND COALESCE((b.result_json->>'reward_committed')::boolean,false)=false))
                ) THEN 50
                WHEN s.status=50 AND NOT EXISTS (SELECT 1 FROM player_totalwar_stage_deck_infos d
                    WHERE d.user_id=s.user_id AND d.totalwar_id=s.totalwar_id
                        AND d.event_phase=s.event_phase AND d.stage_id=s.stage_id AND d.deck_type=1)
                    AND EXISTS (SELECT 1 FROM player_totalwar_battles b
                    WHERE b.user_id=s.user_id AND b.totalwar_id=s.totalwar_id
                        AND b.event_phase=s.event_phase AND b.stage_id=s.stage_id
                        AND b.outcome='retired') THEN 90
                ELSE s.status END AS status
            FROM player_totalwar_stages s WHERE s.user_id=@user ORDER BY s.event_phase,s.stage_id;
            """, ["totalwar_id", "event_phase", "stage_id", "status"], ct);
    private static async Task<JsonArray> ReadTotalWarDeckInfosAsync(NpgsqlConnection c, NpgsqlTransaction t, long user, CancellationToken ct)
    {
        // Native stage details require a type-1 deck whenever status is 50,
        // including a battle interrupted before its finish request. Use the
        // frozen start snapshot for display only; it is not a completed result.
        await using var command = new NpgsqlCommand("""
            SELECT totalwar_id,event_phase,stage_id,deck_type,deck_json::text,
                score_36_25,score_24_13,score_12_1,boss_level,remaining_time_limit,
                mvp_unit_id,drop_box_rank,drop_box_num,boost_drop_box_num
            FROM player_totalwar_stage_deck_infos WHERE user_id=@user
            UNION ALL
            SELECT b.totalwar_id,b.event_phase,b.stage_id,1,(b.result_json->'stage_deck')::text,
                0::numeric,0::numeric,0::numeric,b.boss_level,0,0,0,0,0
            FROM player_totalwar_battles b
            WHERE b.user_id=@user AND b.completed_at IS NULL
                AND jsonb_typeof(b.result_json->'stage_deck')='object'
                AND NOT EXISTS (
                    SELECT 1 FROM player_totalwar_stage_deck_infos d
                    WHERE d.user_id=b.user_id AND d.totalwar_id=b.totalwar_id
                        AND d.event_phase=b.event_phase AND d.stage_id=b.stage_id AND d.deck_type=1)
            ORDER BY event_phase,stage_id,deck_type;
            """, c, t);
        command.Parameters.AddWithValue("user", user);
        await using var reader = await command.ExecuteReaderAsync(ct);
        var result = new JsonArray();
        while (await reader.ReadAsync(ct))
        {
            var row = StageJson(reader.GetInt32(0), reader.GetInt32(1), reader.GetInt32(2), 20);
            row.Remove("status"); row["deck_type"] = reader.GetInt32(3).ToString(CultureInfo.InvariantCulture);
            row["deck"] = JsonNode.Parse(reader.GetString(4));
            row["score"] = new JsonObject { ["chunk_36_25"] = reader.GetDecimal(5).ToString(CultureInfo.InvariantCulture), ["chunk_24_13"] = reader.GetDecimal(6).ToString(CultureInfo.InvariantCulture), ["chunk_12_1"] = reader.GetDecimal(7).ToString(CultureInfo.InvariantCulture) };
            row["result_info"] = new JsonObject { ["boss_level"] = reader.GetInt32(8).ToString(CultureInfo.InvariantCulture), ["remaining_time_limit"] = reader.GetInt32(9).ToString(CultureInfo.InvariantCulture), ["mvp_unit_id"] = reader.GetInt32(10).ToString(CultureInfo.InvariantCulture) };
            row["reward_info"] = new JsonObject { ["drop_box_rank"] = reader.GetInt32(11).ToString(CultureInfo.InvariantCulture), ["drop_box_num"] = reader.GetInt32(12).ToString(CultureInfo.InvariantCulture), ["boost_drop_box_num"] = reader.GetInt32(13).ToString(CultureInfo.InvariantCulture) };
            result.Add(row);
        }
        return result;
    }

    private sealed record RaidBattleRow(Guid BattleId, int RaidId, int RaidLevel, int PhaseNo, JsonNode Deck, long RemainingHp, int Status);
    private sealed record TotalWarBattleRow(Guid BattleId, int TotalWarId, int EventPhase, int StageId, int BossLevel, JsonNode Deck);
    private static async Task<RaidBattleRow?> ReadRaidBattleRowAsync(NpgsqlConnection c, NpgsqlTransaction t, long user, CancellationToken ct) { await using var command = new NpgsqlCommand("SELECT battle_id,raid_id,raid_level,current_phase_no,temporary_decks_json::text,remaining_boss_hp,status FROM player_raid_boss_battles WHERE user_id=@user AND completed_at IS NULL FOR UPDATE;", c, t); command.Parameters.AddWithValue("user", user); await using var reader = await command.ExecuteReaderAsync(ct); if (!await reader.ReadAsync(ct)) return null; return new(reader.GetGuid(0), reader.GetInt32(1), reader.GetInt32(2), reader.GetInt32(3), JsonNode.Parse(reader.GetString(4))!, reader.GetInt64(5),reader.GetInt32(6)); }
    private static async Task<TotalWarBattleRow?> ReadTotalWarBattleRowAsync(NpgsqlConnection c, NpgsqlTransaction t, long user, CancellationToken ct) { await using var command = new NpgsqlCommand("SELECT battle_id,totalwar_id,event_phase,stage_id,boss_level,deck_json::text FROM player_totalwar_battles WHERE user_id=@user AND completed_at IS NULL FOR UPDATE;", c, t); command.Parameters.AddWithValue("user", user); await using var reader = await command.ExecuteReaderAsync(ct); if (!await reader.ReadAsync(ct)) return null; return new(reader.GetGuid(0), reader.GetInt32(1), reader.GetInt32(2), reader.GetInt32(3), reader.GetInt32(4), JsonNode.Parse(reader.GetString(5))!); }

    private async Task GrantAssetsAsync(NpgsqlConnection c, NpgsqlTransaction t, long user, string sourceKind, int sourceId, IReadOnlyList<PlayerAssetMutation> mutations, DateTimeOffset now, CancellationToken ct, JsonArray response, string rewardType = "0")
    {
        var drawingRewards = mutations.Where(m => m.Delta > 0 && m.AssortmentType == 2202 &&
            !ExpeditionDrawingSelectionPolicy.IsDisabled(m.AssortmentType, m.AssetId)).ToArray();
        // Independent normal/bonus rolls can award the same material. Asset
        // transactions require one mutation per identity, so combine amounts
        // before validating and granting; drawings retain individual auth IDs.
        var supported = mutations.Where(m => m.Delta > 0 && m.AssortmentType != 2202)
            .GroupBy(m => (m.AssortmentType, m.AssetId))
            .Select(group => new PlayerAssetMutation(group.Key.AssortmentType, group.Key.AssetId,
                group.Sum(m => m.Delta))).ToArray();
        if (supported.Any(m => !PlayerAssetPolicy.IsSupported(m.AssortmentType, m.AssetId)))
            throw Error("specialized_reward_unrecovered", "该玩法奖励的原生资产规则尚未恢复，结算已回滚。");
        if (supported.Length == 0 && drawingRewards.Length == 0) return;
        var operationKey = $"{sourceKind}:reward:{sourceId}:{Guid.NewGuid():N}";
        if (assets is null)
            throw Error("specialized_storage_unavailable", "玩法奖励需要 PostgreSQL 存储。");
        if (supported.Length > 0)
        {
            var result = await assets.TransactInTransactionAsync(c, t, new PlayerAssetTransactionCommand(user, operationKey, operationKey, sourceKind, sourceId, supported, "{}", now), ct);
            if (result.Status is not (PlayerAssetTransactionStatus.Completed or PlayerAssetTransactionStatus.Replayed)) throw Error("reward_transaction_failed", "玩法奖励结算失败。");
        }
        foreach (var mutation in supported) response.Add(new JsonObject { ["reward_type"] = rewardType, ["any_type"] = mutation.AssortmentType.ToString(CultureInfo.InvariantCulture), ["any_id"] = mutation.AssetId.ToString(CultureInfo.InvariantCulture), ["any_num"] = mutation.Delta.ToString(CultureInfo.InvariantCulture), ["added_num"] = "0", ["is_boost_skill_base"] = "0", ["is_hidden"] = "0" });
        var ordinal = 0;
        foreach (var drawing in drawingRewards)
        {
            if (drawing.Delta != 1) throw Error("specialized_reward_unrecovered", "绘马奖励数量不符合原生掉落规则。");
            var auth = await PostgresExpeditionStore.GrantSpecializedDrawingAsync(c, t, user,
                drawing.AssetId, operationKey, ++ordinal, now, ct);
            await ExecuteAsync(c, t, """
                INSERT INTO player_asset_ledger(user_id,source_key,source_kind,source_id,assortment_type,asset_id,delta,created_at)
                VALUES(@user,@key,@kind,@source,2202,@drawing,1,@now);
                """, ct, ("user", user), ("key", operationKey + ":drawing:" + ordinal),
                ("kind", sourceKind), ("source", sourceId), ("drawing", drawing.AssetId), ("now", now));
            response.Add(new JsonObject { ["reward_type"] = rewardType, ["any_type"] = "2202",
                ["any_id"] = auth.ToString(CultureInfo.InvariantCulture), ["any_num"] = "1",
                ["added_num"] = "0", ["is_boost_skill_base"] = "0", ["is_hidden"] = "0" });
        }
    }
    internal static async Task<long> InsertPieceAsync(NpgsqlConnection c, NpgsqlTransaction t, string table, string eventColumn, string elementColumn, string effectColumn, long user, int eventId, int elementId, int rarity, int cost, int effectId, int effectSize, int effectValue, DateTimeOffset now, CancellationToken ct, Guid? settlingBattle = null)
    {
        if (effectId <= 0) throw Error("piece_profile_not_recovered", "该碎片的原生效果规则尚未恢复，奖励结算已回滚。");
        var mode = table switch { "player_raid_pieces" => "raid", "player_totalwar_pieces" => "totalwar", _ => throw new ArgumentOutOfRangeException(nameof(table)) };
        await EnsurePieceCapacityAsync(c, t, user, mode, eventId, 1, ct, settlingBattle);
        var sql = $"INSERT INTO {table}(user_id,{eventColumn},{elementColumn},status,rarity,cost,{effectColumn},effect_size,effect_value,assessment_score,got_at,updated_at) VALUES(@user,@event,@element,1,@rarity,@cost,@effect,@size,@value,@rarity,@now,@now) RETURNING auth_id;"; await using var command = new NpgsqlCommand(sql, c, t); command.Parameters.AddWithValue("user", user); command.Parameters.AddWithValue("event", eventId); command.Parameters.AddWithValue("element", elementId); command.Parameters.AddWithValue("rarity", Math.Clamp(rarity, 1, 5)); command.Parameters.AddWithValue("cost", Math.Max(0, cost)); command.Parameters.AddWithValue("effect", effectId); command.Parameters.AddWithValue("size", Math.Max(0, effectSize)); command.Parameters.AddWithValue("value", Math.Max(0, effectValue)); command.Parameters.AddWithValue("now", now); return Convert.ToInt64(await command.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
    }
    internal static JsonObject PieceJson(long authId, int eventId, int elementId, int rarity, int cost, int effectId, int effectSize, int effectValue, string mode) => new() { ["auth_id"] = authId.ToString(CultureInfo.InvariantCulture), [mode + "_id"] = eventId.ToString(CultureInfo.InvariantCulture), [mode + "_piece_element_id"] = elementId.ToString(CultureInfo.InvariantCulture), ["status"] = "1", ["assessment_score"] = rarity.ToString(CultureInfo.InvariantCulture), ["is_locked"] = "0", ["is_in_kaleidoscope"] = "0", ["rarity"] = rarity.ToString(CultureInfo.InvariantCulture), ["cost"] = cost.ToString(CultureInfo.InvariantCulture), [mode + "_piece_effect_id"] = effectId.ToString(CultureInfo.InvariantCulture), ["effect_size"] = effectSize.ToString(CultureInfo.InvariantCulture), ["effect_value"] = effectValue.ToString(CultureInfo.InvariantCulture) };

    private static async Task EnsureEquipmentAvailableAsync(NpgsqlConnection c, NpgsqlTransaction t, long user,
        JsonNode deck, DateTimeOffset now, CancellationToken ct, bool allowRuinExplorationEquipment = false)
    {
        var ids = new List<long>();
        CollectEquipmentIds(deck, ids);
        if (ids.Count == 0) return;
        // An expedition freezes its inputs; it protects mirrors from disposal, not use in battle.
        await using var command = new NpgsqlCommand(
            $"SELECT {PostgresEquipmentUsageGuard.ExistsForAnyActiveUse(includeRuinExplorations: !allowRuinExplorationEquipment, includeExpeditions: false)};", c, t);
        command.Parameters.AddWithValue("user_id", user);
        command.Parameters.AddWithValue("auth_ids", ids.Distinct().ToArray());
        PostgresEquipmentUsageGuard.BindTime(command, now);
        if (Convert.ToBoolean(await command.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture))
            throw Error("equipment_in_use", "编队中的镜子已被其他运行占用。");
    }
    private static void CollectEquipmentIds(JsonNode? node, List<long> ids)
    {
        if (node is JsonObject obj)
        {
            foreach (var (key, value) in obj)
            {
                if (key is "auth_id" or "AuthId" && TryEquipmentId(value, out var id))
                    ids.Add(id);
                else
                    CollectEquipmentIds(value, ids);
            }
        }
        else if (node is JsonArray array)
        {
            foreach (var value in array)
                CollectEquipmentIds(value, ids);
        }
    }

    private static bool TryEquipmentId(JsonNode? node, out long id)
    {
        id = 0;
        if (node is not JsonValue scalar)
            return false;
        if (scalar.TryGetValue<int>(out var integer))
        {
            id = integer;
            return id > 0;
        }
        if (scalar.TryGetValue<long>(out id))
            return id > 0;
        if (scalar.TryGetValue<string>(out var text) && long.TryParse(
                text, NumberStyles.Integer, CultureInfo.InvariantCulture, out id))
            return id > 0;
        id = 0;
        return false;
    }
    private static JsonNode Jsonb(JsonNode node) => node.DeepClone();
    private static object JsonbOrNull(JsonNode? node) => node is null ? DBNull.Value : node.ToJsonString();
    private static int Number(JsonObject body, string key) { if (body[key] is JsonValue value && value.TryGetValue<int>(out var number)) return number; if (body[key] is JsonValue text && text.TryGetValue<string>(out var raw) && int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out number)) return number; throw Error("invalid_specialized_body", "玩法参数格式不正确。"); }
    private static bool TryNumber(JsonObject body, string key, out int number)
    {
        number = 0;
        if (body[key] is not JsonValue value) return false;
        if (value.TryGetValue<int>(out number)) return true;
        return value.TryGetValue<string>(out var raw) && int.TryParse(raw, out number);
    }
    private static string? StringValue(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : node?.ToJsonString().Trim('"');
    private static string[] SplitScore(string score) { if (!score.All(char.IsDigit) || score.Length > 36) throw Error("invalid_totalwar_score", "封灭战分数格式不正确。"); var normalized = score.PadLeft(36, '0'); return [normalized[..12], normalized.Substring(12, 12), normalized.Substring(24, 12)]; }
    private static ProtocolException Error(string code, string message) => new(code, message);
    private static async Task<object?> ScalarAsync(NpgsqlConnection c, NpgsqlTransaction t, string sql, CancellationToken ct, params (string Name, object Value)[] values) { await using var command = new NpgsqlCommand(sql, c, t); Bind(command, values); return await command.ExecuteScalarAsync(ct); }
    private static async Task ExecuteAsync(NpgsqlConnection c, NpgsqlTransaction t, string sql, CancellationToken ct, params (string Name, object Value)[] values) { await using var command = new NpgsqlCommand(sql, c, t); Bind(command, values); await command.ExecuteNonQueryAsync(ct); }
    private static void Bind(NpgsqlCommand command, params (string Name, object Value)[] values) { foreach (var (name, value) in values) { if (value is JsonNode node) command.Parameters.Add(name, NpgsqlDbType.Jsonb).Value = node.ToJsonString(); else if (value is string json && (json.StartsWith("{") || json.StartsWith("["))) command.Parameters.Add(name, NpgsqlDbType.Jsonb).Value = json; else command.Parameters.AddWithValue(name, value); } }
}
