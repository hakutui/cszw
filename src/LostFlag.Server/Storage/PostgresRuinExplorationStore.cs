using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Protocol;
using Npgsql;

namespace LostFlag.Server.Storage;

internal sealed partial class PostgresRuinExplorationStore(
    IConfiguration configuration,
    RecoveredRuinExplorationCatalog catalog,
    RuinPrologueCatalog prologues,
    PostgresRuinBattleSnapshotLoader snapshotLoader,
    PostgresPlayerAssetStore assets,
    PostgresRuinInventoryMutationStore inventoryMutations,
    AlphaPlayableUnitCatalog units, NativeUnitParameterCalculator parameters, UnitSkillLevelUpCatalog skills)
{
    private readonly string connectionString = configuration.GetConnectionString("LostFlag")
        ?? throw new InvalidOperationException("ConnectionStrings:LostFlag is required.");
    private readonly bool enableDailyBorrowLimit =
        configuration.GetValue<bool>("Mercenary:EnableDailyBorrowLimit", true);
    private sealed record Battle(Guid Id, int Ruin, int Level, DateTimeOffset Started,
        int? Result, string Request, JsonObject Snapshot, string StartResponse, string? FinishResponse, bool Explored, string Session);
    private sealed record Run(int Ruin, int Level, int Zone, Guid Id, Guid Ticket,
        DateTimeOffset Started, DateTimeOffset End, DateTimeOffset RewardAt, long Claimed,
        bool Stopped, JsonObject Deck, RuinExplorationDefinition Definition);

    public async Task<JsonObject> ExecuteAsync(FriendSession session, string route, JsonObject body,
        string? operationId, DateTimeOffset now, CancellationToken ct)
    {
        var rescueNow = now;
        now = RuinExplorationClock.FromProtocol(now);
        body = ValidateBody(session, route, body);
        await using var c = new NpgsqlConnection(connectionString);
        await c.OpenAsync(ct);
        await using var t = await c.BeginTransactionAsync(ct);
        var selection = route == "battle_start" && body["deck"] is JsonArray positions
            ? GameplayMercenarySelection.Reconcile(body, positions, session.UserId) : null;
        await GameplayMercenarySelection.LockAsync(c, t, session.UserId, selection is null ? [] : [selection], ct);
        await PostgresExpeditionDeckStore.AuthorizeAsync(c, t, session, ct);
        await ExpireBattleAsync(c, t, session, route is "top" or "battle_start", now, ct);
        var fingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(body.ToJsonString())));
        if (operationId is not null && route != "top")
        {
            var claim = await PostgresPlayerOperationStore.ClaimAsync(c, t, session.UserId,
                "ruin/" + route, operationId, fingerprint, now, ct);
            if (claim.Status == PostgresPlayerOperationClaimStatus.Replayed)
            {
                var replay = await ReplayAsync(c, t, session, route, operationId, claim.ResponseJson!, ct);
                await t.CommitAsync(ct);
                return replay;
            }
            if (claim.Status != PostgresPlayerOperationClaimStatus.Started)
                throw Error("ruin_operation_conflict", "此操作编号已经使用，请刷新后重试。");
        }
        var response = route switch
        {
            "top" => await TopAsync(c, t, session.UserId, now, rescueNow, ct),
            "battle_start" => await StartBattleAsync(c, t, session, body, now, rescueNow, ct),
            "battle_finish" => await FinishBattleAsync(c, t, session, body, now, ct),
            "exploration_start" => await StartExplorationAsync(c, t, session.UserId, body, now, ct),
            "exploration_finish" => await ClaimAsync(c, t, session.UserId, Number(body, "ruin_id"), now, ct),
            "exploration_get_reward" => await ClaimAsync(c, t, session.UserId, null, now, ct),
            "use_item" => await UseItemsAsync(c, t, session.UserId, body, now, ct),
            _ => throw Error("invalid_ruin_route", "遗迹操作暂不可用。")
        };
        if (operationId is not null && route != "top")
        {
            // Internal receipts bind native result-only requests to the ticket they settled.
            // Never expose this envelope on the native wire.
            var receipt = route is "battle_start" or "battle_finish"
                ? new JsonObject
                {
                    ["ruin_battle_ticket"] = (await ReadBattleAsync(c, t, session.UserId, ct))!.Id.ToString(),
                    ["response"] = response.DeepClone()
                } : response;
            await PostgresPlayerOperationStore.CompleteAsync(c, t, session.UserId, "ruin/" + route,
                operationId, fingerprint, receipt.ToJsonString(), now, ct);
        }
        await t.CommitAsync(ct);
        return response;
    }

    private static async Task ExpireBattleAsync(NpgsqlConnection c, NpgsqlTransaction t,
        FriendSession session, bool releasePreviousSession, DateTimeOffset now, CancellationToken ct)
    {
        // Abandoned battles release their snapshot without granting rewards or advancing progress.
        await SqlAsync(c, t, """
            UPDATE player_ruin_battles
            SET result_type=0,completed_at=@now,
                finish_response='{"reward_event_point":"0","first_achieve_rewards":[],"is_first_clear":"0"}'::jsonb
            WHERE user_id=@u AND completed_at IS NULL AND NOT(snapshot ? 'rescue_auth_id')
                AND (started_at<=@deadline OR (@release AND session_id<>@session));
            """, ct, ("u", session.UserId), ("now", now),
            ("release", releasePreviousSession), ("session", session.SessionId),
            ("deadline", now - ActiveBattleTicketStore.TicketLifetime));
    }

    private static async Task<JsonObject> ReplayAsync(NpgsqlConnection c, NpgsqlTransaction t,
        FriendSession session, string route, string operationId, string json, CancellationToken ct)
    {
        var receipt = JsonNode.Parse(json)!.AsObject();
        if (route is not ("battle_start" or "battle_finish")) return receipt;
        var battle = await ReadBattleAsync(c, t, session.UserId, ct);
        var response = receipt["response"] as JsonObject ?? receipt;
        var expected = route == "battle_start" ? battle?.StartResponse : battle?.FinishResponse;
        var valid = battle is not null && expected is not null &&
            (route == "battle_start" ? battle.Result is null && battle.Session == session.SessionId : battle.Result is not null) &&
            JsonNode.DeepEquals(response, JsonNode.Parse(expected));
        if (valid && receipt["ruin_battle_ticket"] is JsonValue ticket)
            valid = ticket.GetValue<string>() == battle!.Id.ToString();
        else if (valid)
        {
            // Pre-upgrade receipts have no ticket envelope. Match their persisted timestamp
            // to this battle as well as its response; never replay a different latest battle.
            await using var query = Command(c, t, """
                SELECT 1 FROM player_operations o JOIN player_ruin_battles b
                    ON b.user_id=o.user_id AND b.ticket_id=@ticket
                WHERE o.user_id=@u AND o.route=@route AND o.operation_id=@operation
                    AND o.created_at=CASE WHEN @start THEN b.started_at ELSE b.completed_at END
                    AND NOT EXISTS (SELECT 1 FROM player_ruin_battles other
                        WHERE other.user_id=o.user_id AND other.ticket_id<>b.ticket_id
                            AND o.created_at=CASE WHEN @start THEN other.started_at ELSE other.completed_at END
                            AND o.response_json::jsonb=CASE WHEN @start THEN other.start_response ELSE other.finish_response END);
                """, ("ticket", battle!.Id), ("u", session.UserId), ("route", "ruin/" + route),
                ("operation", operationId), ("start", route == "battle_start"));
            valid = await query.ExecuteScalarAsync(ct) is not null;
        }
        if (!valid) throw Error("ruin_operation_conflict", "此操作编号属于已结束的遗迹战斗，请刷新后重试。");
        return response;
    }

    private async Task<JsonObject> StartBattleAsync(NpgsqlConnection c, NpgsqlTransaction t,
        FriendSession session, JsonObject body, DateTimeOffset now, DateTimeOffset rescueNow, CancellationToken ct)
    {
        var ruin = Number(body, "ruin_id");
        var level = Number(body, "ruin_level");
        if (await ScalarAsync(c, t, "SELECT EXISTS(SELECT 1 FROM player_rescue_requests WHERE requester_user_id=@u " +
            "AND target_battle_category=3 AND target_battle_id=@r " +
            "AND (status IN (0,1,2) OR status=4 AND NOT reward_committed) AND NOT " + RescueRequestExpiry.Expired + ");",
            ct, [("u", session.UserId), ("r", ruin), ..RescueRequestExpiry.Parameters(rescueNow)]) is true)
            throw Error("rescue_request_in_progress", "这个关卡已有委托，请先完成或取消后再发布。");
        RuinExplorationDefinition definition;
        try { definition = catalog.Resolve(ruin, level); }
        catch (ArgumentOutOfRangeException) { throw Error("ruin_level_unavailable", "此遗迹或层级尚未开放。"); }
        catch (InvalidOperationException) { throw Error("ruin_level_unavailable", "此遗迹层级的数据尚未开放。"); }
        if (now >= RuinExplorationClock.PermanentEnd)
            throw Error("ruin_closed", "此遗迹尚未开放。");
        foreach (var key in new[] { "rescue_info" })
            if (body[key] is not null) throw Error("ruin_support_unavailable", "遗迹协作尚未开放，请使用自己的编队。");
        var request = body.ToJsonString();
        var previous = await ReadBattleAsync(c, t, session.UserId, ct);
        if (previous is { Result: null })
        {
            if (previous.Request == request) return JsonNode.Parse(previous.StartResponse)!.AsObject();
            throw Error("ruin_battle_running", "请先完成或退出当前遗迹战斗。");
        }
        var positions = body["deck"]!.DeepClone().AsArray();
        GameplayMercenarySelection.Attach(positions, body, session.UserId);
        var selection = GameplayMercenarySelection.Nested(positions, session.UserId).SingleOrDefault();
        foreach (var p in positions.OfType<JsonObject>()) p["mercenary"] = null;
        var deck = PostgresRuinBattleSnapshotLoader.ParseDeck(positions);
        if (selection is not null && deck.Positions.Any(p => p.UnitId == selection.UnitId)) throw GameplayMercenarySelection.Invalid();
        if (selection is not null && (deck.Positions.Count > PermanentExpeditionPolicy.MaxParticipants ||
            deck.Positions.Any(p => p.Pos == selection.Position))) throw GameplayMercenarySelection.Invalid();
        var prologue = Number(body, "prologue_unit_id");
        if (!deck.Positions.Any(p => p.UnitId == prologue) && selection?.UnitId != prologue)
            throw Error("ruin_prologue_unit", "开场角色必须在当前编队中。");
        var guest = selection is null ? null : await GameplayMercenarySelection.FreezeAsync(
            c, t, session.UserId, selection, units, parameters, skills, ct);
        var frozen = await snapshotLoader.LoadAsync(c, t, session.UserId, deck, ct,
            // FreezeAsync has verified this identity against the owner's support.
            // Its protocol projection uses strings, not incoming request integers.
            selection?.UnitId);
        var battleId = Guid.NewGuid();
        if (guest is not null)
        {
            frozen["mercenary"] = guest;
            await PostgresGameplayMercenaryUses.RecordAsync(c, t, session.UserId, "ruin", battleId, guest, now, ct,
                enableDailyBorrowLimit);
        }
        definition = RuinExplorationBonusPolicy.Freeze(definition, deck.Positions.Select(position => position.UnitId));
        definition = definition with { SkillPickCount = frozen["additional_reward_slot"]?.GetValue<bool>() == true ? 1 : 0 };
        frozen["definition"] = JsonSerializer.SerializeToNode(definition);
        frozen["first_rewards_by_level"] = JsonSerializer.SerializeToNode(Enumerable.Range(1, level)
            .ToDictionary(candidate => candidate, candidate => candidate == level
                ? definition.FirstRewards : catalog.Resolve(ruin, candidate).FirstRewards));
        frozen["request_deck"] = body["deck"]!.DeepClone();
        var openingDeck = selection is null ? deck : deck with
        { Positions = deck.Positions.Append(new PlayerDeckPositionRecord(selection.Position, selection.UnitId, [])).ToArray() };
        var response = prologues.Build(openingDeck, prologue, definition);
        await SqlAsync(c, t,
            "INSERT INTO player_ruin_battles(ticket_id,user_id,session_id,ruin_id,ruin_level,revision,started_at," +
            "start_request,start_response,snapshot) VALUES(@id,@u,@session,@r,@level,@revision,@now,@request,@response::jsonb,@snapshot::jsonb);", ct,
            ("id", battleId), ("u", session.UserId), ("session", session.SessionId), ("r", ruin),
            ("level", level), ("revision", RuinExplorationClock.Revision), ("now", now),
            ("request", request), ("response", response.ToJsonString()), ("snapshot", frozen.ToJsonString()));
        return response;
    }

    private async Task<JsonObject> FinishBattleAsync(NpgsqlConnection c, NpgsqlTransaction t,
        FriendSession session, JsonObject body, DateTimeOffset now, CancellationToken ct, Battle? selectedBattle = null)
    {
        var user = session.UserId;
        var result = Number(body, "battle_result_type");
        if (result is < 0 or > 4) throw Error("invalid_ruin_result", "遗迹战斗结果格式不正确。");
        if (body["rescue_info"] is not null) throw Error("ruin_support_unavailable", "遗迹协作尚未开放。");
        var battle = selectedBattle ?? await ReadBattleAsync(c, t, user, ct)
            ?? throw Error("ruin_battle_missing", "没有待结算的遗迹战斗，请重新进入。");
        if (battle.Result is not null)
        {
            if (battle.Result != result) throw Error("ruin_result_conflict", "此战斗已经结算，不能更改结果。");
            return JsonNode.Parse(battle.FinishResponse!)!.AsObject();
        }
        if (battle.Session != session.SessionId)
            throw Error("ruin_battle_session", "此战斗属于上次登录，请重新进入遗迹后开战。");
        if (now < battle.Started) throw Error("ruin_clock", "遗迹时钟尚未同步，请稍后重试。");
        var definition = battle.Snapshot["definition"]!.Deserialize<RuinExplorationDefinition>()!;
        // A victory clears every layer through the challenged one. Older receipts paid only
        // their own layer; newer receipts record every paid layer so neither is paid twice.
        var rewardedLevels = result == 1
            ? await ReadFirstRewardedLevelsAsync(c, t, user, battle.Ruin, ct) : [];
        var firstRewardLevels = result == 1
            ? Enumerable.Range(1, battle.Level).Where(level => !rewardedLevels.Contains(level)).ToArray() : [];
        var first = firstRewardLevels.Length > 0;
        var frozenRewards = battle.Snapshot["first_rewards_by_level"]?.Deserialize<Dictionary<int, PlayerAssetMutation[]>>();
        var grants = firstRewardLevels
            .SelectMany(level => frozenRewards is not null ? frozenRewards[level] :
                level == battle.Level ? definition.FirstRewards : catalog.Resolve(battle.Ruin, level).FirstRewards)
            .GroupBy(grant => (grant.AssortmentType, grant.AssetId))
            .Select(group => new PlayerAssetMutation(group.Key.AssortmentType, group.Key.AssetId,
                checked(group.Sum(grant => grant.Delta)))).ToArray();
        if (result == 1)
            await SqlAsync(c, t,
                "INSERT INTO player_ruin_progress(user_id,ruin_id,max_level) VALUES(@u,@r,@level) " +
                "ON CONFLICT(user_id,ruin_id) DO UPDATE SET max_level=GREATEST(player_ruin_progress.max_level,EXCLUDED.max_level);",
                ct, ("u", user), ("r", battle.Ruin), ("level", battle.Level));
        var rewards = RewardRows(battle.Ruin, grants, 10);
        var response = new JsonObject
        {
            ["reward_event_point"] = "0", ["first_achieve_rewards"] = rewards,
            ["is_first_clear"] = first ? "1" : "0"
        };
        response["user_ruin_status"] = await StatusAsync(c, t, user, ct);
        var awardedPoints = grants.Where(g => g.AssortmentType == 10000).Sum(g => g.Delta);
        foreach (var key in new[] { "ruin_point", "total_ruin_point" })
            response["user_ruin_status"]![key] = Text(checked(long.Parse(response["user_ruin_status"]![key]!.GetValue<string>(),
                CultureInfo.InvariantCulture) + awardedPoints));
        await GrantAsync(c, t, user, $"ruin-first:{battle.Id:N}", battle.Ruin, grants, response, now, ct);
        if (result == 1) await PostgresGameplayMercenaryUses.SettleAsync(c, t, user, "ruin", battle.Id, now, ct);
        foreach (var (key, value) in await InventoryAsync(c, t, user, now, ct))
            response[key] = value?.DeepClone();
        PostgresRuinInventoryMutationStore.ApplyModuleRewardFlags(response, response);
        await SqlAsync(c, t, "UPDATE player_ruin_battles SET result_type=@result,completed_at=@now," +
            "snapshot=jsonb_set(snapshot,'{first_reward_levels}',@levels::jsonb)," +
            "finish_response=@response::jsonb WHERE ticket_id=@id;", ct,
            ("result", result), ("now", now), ("levels", JsonSerializer.Serialize(firstRewardLevels)),
            ("response", response.ToJsonString()), ("id", battle.Id));
        return response;
    }

    private static async Task<HashSet<int>> ReadFirstRewardedLevelsAsync(NpgsqlConnection c, NpgsqlTransaction t,
        long user, int ruin, CancellationToken ct)
    {
        var levels = new HashSet<int>();
        await using var query = Command(c, t, """
            SELECT ruin_level FROM player_ruin_first_reward_claims
            WHERE user_id=@u AND ruin_id=@r;
            """, ("u", user), ("r", ruin));
        await using var reader = await query.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) levels.Add(reader.GetInt32(0));
        return levels;
    }

    private async Task<JsonObject> StartExplorationAsync(NpgsqlConnection c, NpgsqlTransaction t,
        long user, JsonObject body, DateTimeOffset now, CancellationToken ct, Battle? selectedBattle = null)
    {
        if (body["is_update"] is not JsonValue flag || !flag.TryGetValue<bool>(out var update))
            throw Error("invalid_ruin_start", "探索开始参数不正确。");
        var battle = selectedBattle ?? await ReadBattleAsync(c, t, user, ct);
        if (battle is not { Result: 1 }) throw Error("ruin_victory_required", "请先通关遗迹，再开始探索。");
        var runs = await ReadRunsAsync(c, t, user, ct);
        var old = runs.SingleOrDefault(r => r.Ruin == battle.Ruin);
        if (old is { Stopped: false } && old.Ticket == battle.Id)
        {
            // A native request has no operation ID. If the first response was lost,
            // replay current common inventory without drawing the old rewards again.
            var retry = new JsonObject { ["running_user_ruins"] = Running(runs) };
            foreach (var (key, value) in await InventoryAsync(c, t, user, now, ct))
                retry[key] = value?.DeepClone();
            return retry;
        }
        // Native same/lower-level clears send is_update=0 to keep the existing
        // exploration. Acknowledge this battle without resetting its reward cursor.
        if (old is { Stopped: false } && !update && battle.Level <= old.Level)
        {
            if (!battle.Explored)
                await SqlAsync(c, t, "UPDATE player_ruin_battles SET exploration_started_at=@now WHERE ticket_id=@id;", ct,
                    ("now", now), ("id", battle.Id));
            return new JsonObject { ["running_user_ruins"] = Running(runs) };
        }
        if (battle.Explored) throw Error("ruin_battle_consumed", "此战斗已用于探索，请重新挑战后再开始。");
        JsonObject? response = null;
        if (old is { Stopped: false })
        {
            if (!update) throw Error("ruin_already_running", "此遗迹正在探索，请确认更新编队。");
            if (RuinExplorationClock.Stacks(old.RewardAt, now, old.Definition.MaxStack) > 0)
                // The native higher-layer flow sends update directly and cannot
                // claim first. Settle only this old run under the existing lock and
                // transaction, retaining its rules, limits and cycle history.
                response = await ClaimAsync(c, t, user, old.Ruin, now, ct);
        }
        var definition = battle.Snapshot["definition"]!.Deserialize<RuinExplorationDefinition>()!;
        if (now < battle.Started || now >= RuinExplorationClock.PermanentEnd)
            throw Error("ruin_clock", "遗迹时钟尚未同步，请重新进入。");
        var deck = new JsonObject { ["units"] = battle.Snapshot["units"]!.DeepClone() };
        await SqlAsync(c, t,
            "INSERT INTO player_ruin_explorations(user_id,ruin_id,run_id,source_ticket_id,ruin_level,zone_id,revision," +
            "started_at,end_at,reward_at,deck_json,reward_json) VALUES(@u,@r,@run,@ticket,@level,@zone,@revision,@now,@end,@now,@deck::jsonb,@reward::jsonb) " +
            "ON CONFLICT(user_id,ruin_id) DO UPDATE SET run_id=EXCLUDED.run_id,source_ticket_id=EXCLUDED.source_ticket_id," +
            "ruin_level=EXCLUDED.ruin_level,zone_id=EXCLUDED.zone_id,revision=EXCLUDED.revision,started_at=EXCLUDED.started_at," +
            "end_at=EXCLUDED.end_at,reward_at=EXCLUDED.reward_at,claimed_cycles=0,stopped_at=NULL," +
            "deck_json=EXCLUDED.deck_json,reward_json=EXCLUDED.reward_json;", ct,
            ("u", user), ("r", battle.Ruin), ("run", Guid.NewGuid()), ("ticket", battle.Id),
            ("level", battle.Level), ("zone", definition.ZoneId), ("revision", RuinExplorationClock.Revision),
            ("now", now), ("end", RuinExplorationClock.PermanentEnd), ("deck", deck.ToJsonString()),
            ("reward", JsonSerializer.Serialize(definition)));
        await SqlAsync(c, t, "UPDATE player_ruin_battles SET exploration_started_at=@now WHERE ticket_id=@id;", ct,
            ("now", now), ("id", battle.Id));
        response ??= new JsonObject();
        response["running_user_ruins"] = Running(await ReadRunsAsync(c, t, user, ct));
        return response;
    }

    private async Task<JsonObject> ClaimAsync(NpgsqlConnection c, NpgsqlTransaction t, long user,
        int? stopRuin, DateTimeOffset now, CancellationToken ct)
    {
        var runs = await ReadRunsAsync(c, t, user, ct);
        if (stopRuin is not null && !runs.Any(r => r.Ruin == stopRuin))
            throw Error("ruin_exploration_missing", "此遗迹没有正在进行的探索。");
        var rewards = new JsonArray();
        var drops = new JsonArray();
        var all = new List<PlayerAssetMutation>();
        foreach (var run in runs.Where(r => !r.Stopped && (stopRuin is null || r.Ruin == stopRuin)))
        {
            if (now < run.RewardAt) throw Error("ruin_clock", "遗迹时钟尚未同步，请稍后重试。");
            var effectiveNow = now < run.End ? now : run.End;
            var cycles = RuinExplorationClock.Stacks(run.RewardAt, effectiveNow, run.Definition.MaxStack);
            if (cycles > 0)
            {
                await SqlAsync(c, t, """
                    INSERT INTO player_ruin_reward_cycle_history(cycle_id,user_id,ruin_id,run_id,cycles,claimed_at,ruin_level)
                    VALUES(@id,@u,@ruin,@run,@cycles,@now,@level);
                    """, ct, ("id", Guid.NewGuid()), ("u", user), ("ruin", run.Ruin),
                    ("run", run.Id), ("cycles", cycles), ("now", now), ("level", run.Level));
                var grants = RecoveredRuinExplorationCatalog.Roll(run.Definition, cycles);
                all.AddRange(grants);
                AppendRewards(run, cycles, grants, rewards, drops);
            }
            // Cursor and grants share this transaction. Zero-stack reads do not reset time.
            if (cycles > 0 || stopRuin is not null || now >= run.End)
                await SqlAsync(c, t, "UPDATE player_ruin_explorations SET reward_at=@cursor,claimed_cycles=claimed_cycles+@cycles," +
                    "stopped_at=CASE WHEN @stop THEN @now ELSE NULL END WHERE user_id=@u AND ruin_id=@r;", ct,
                    ("cursor", cycles > 0 ? effectiveNow : run.RewardAt), ("cycles", cycles),
                    ("stop", stopRuin is not null || now >= run.End), ("now", now), ("u", user), ("r", run.Ruin));
        }
        var response = new JsonObject
        {
            ["rewards"] = rewards, ["drops"] = drops, ["reward_event_points"] = new JsonArray(),
            ["is_reward_expired"] = "0", ["running_user_ruins"] = Running(await ReadRunsAsync(c, t, user, ct))
        };
        if (stopRuin is null) response["finished_ruin_ids"] = new JsonArray(runs.Where(r => !r.Stopped && now >= r.End)
            .Select(r => (JsonNode?)JsonValue.Create(Text(r.Ruin))).ToArray());
        await GrantAsync(c, t, user, $"ruin-claim:{Guid.NewGuid():N}", stopRuin ?? 0, all, response, now, ct);
        foreach (var (key, value) in await InventoryAsync(c, t, user, now, ct))
            response[key] = value?.DeepClone();
        PostgresRuinInventoryMutationStore.ApplyModuleRewardFlags(response, response);
        return response;
    }

    private async Task<JsonObject> UseItemsAsync(NpgsqlConnection c, NpgsqlTransaction t, long user,
        JsonObject body, DateTimeOffset now, CancellationToken ct)
    {
        var ruin = Number(body, "ruin_id");
        var runs = await ReadRunsAsync(c, t, user, ct);
        var run = runs.SingleOrDefault(r => r.Ruin == ruin && !r.Stopped)
            ?? throw Error("ruin_exploration_missing", "请先开始此遗迹的探索，再使用钥匙。");
        if (now < run.Started || now >= run.End)
            throw Error("ruin_closed", "此遗迹探索已结束，请重新挑战。");
        var items = body["item_infos"]!.AsArray();
        var costs = items.Select(row => new PlayerAssetMutation(2201,
            RuinAdditionalRewardPolicy.Number(row!["item_id"]), -RuinAdditionalRewardPolicy.Number(row["use_num"]))).ToArray();
        var cycles = checked((int)-costs.Sum(row => row.Delta));
        var rewards = new JsonArray();
        var drops = new JsonArray();
        var response = new JsonObject
        {
            ["rewards"] = rewards, ["drops"] = drops, ["reward_event_points"] = new JsonArray(),
            ["finished_ruin_ids"] = new JsonArray(), ["is_reward_expired"] = "0",
            ["running_user_ruins"] = Running(runs)
        };
        // A key grants an additional reward immediately; it does not consume timed stacks
        // or move reward_at. Charge before the draw, inside this same transaction.
        var key = $"ruin-item:{Guid.NewGuid():N}";
        var spent = await assets.TransactInTransactionAsync(c, t,
            new(user, key + ":cost", key, "ruin", ruin, costs, response.ToJsonString(), now), ct);
        if (spent.Status == PlayerAssetTransactionStatus.InsufficientBalance)
            throw Error("inventory_insufficient", "遗迹钥匙数量不足。");
        if (spent.Status != PlayerAssetTransactionStatus.Completed)
            throw Error("ruin_asset_limit", "遗迹钥匙扣除失败，请重新进入。");
        var grants = new List<PlayerAssetMutation>();
        for (var remaining = cycles; remaining > 0;)
        {
            var batch = Math.Min(remaining, run.Definition.MaxStack);
            var rolled = RecoveredRuinExplorationCatalog.Roll(run.Definition, batch);
            grants.AddRange(rolled);
            remaining -= batch;
        }
        var combined = grants.GroupBy(row => (row.AssortmentType, row.AssetId))
            .Select(group => new PlayerAssetMutation(group.Key.AssortmentType, group.Key.AssetId, group.Sum(row => row.Delta))).ToArray();
        AppendRewards(run, cycles, combined, rewards, drops);
        await GrantAsync(c, t, user, key + ":reward", ruin, combined, response, now, ct);
        await SqlAsync(c, t, """
            INSERT INTO player_ruin_reward_cycle_history(cycle_id,user_id,ruin_id,run_id,cycles,claimed_at,ruin_level)
            VALUES(@id,@u,@r,@run,@cycles,@now,@level);
            UPDATE player_ruin_explorations SET claimed_cycles=claimed_cycles+@cycles WHERE user_id=@u AND ruin_id=@r;
            """, ct, ("id", Guid.NewGuid()), ("u", user), ("r", ruin), ("run", run.Id), ("cycles", cycles), ("now", now), ("level", run.Level));
        foreach (var (name, value) in await InventoryAsync(c, t, user, now, ct))
            response[name] = value?.DeepClone();
        PostgresRuinInventoryMutationStore.ApplyModuleRewardFlags(response, response);
        response["user_items"] = PlayerProtocolProjection.BuildUserItems(
            await assets.ReadInTransactionAsync(c, t, user, false, ct), costs.Select(row => row.AssetId));
        return response;
    }

    private static void AppendRewards(Run run, int cycles, IReadOnlyList<PlayerAssetMutation> grants,
        JsonArray rewards, JsonArray drops)
    {
        var fixedGrants = run.Definition.FixedRewards.Select(g => g with { Delta = checked(g.Delta * cycles) }).ToArray();
        foreach (var row in RewardRows(run.Ruin, fixedGrants)) rewards.Add(row!.DeepClone());
        var fixedAmounts = fixedGrants.GroupBy(g => (g.AssortmentType, g.AssetId))
            .ToDictionary(g => g.Key, g => g.Sum(x => x.Delta));
        var rolled = grants.Select(g => g with { Delta = g.Delta - fixedAmounts.GetValueOrDefault((g.AssortmentType, g.AssetId)) })
            .Where(g => g.Delta > 0).ToArray();
        foreach (var row in RewardRows(run.Ruin, rolled)) drops.Add(row!.DeepClone());
    }

    private async Task GrantAsync(NpgsqlConnection c, NpgsqlTransaction t, long user, string key, int ruin,
        IReadOnlyList<PlayerAssetMutation> grants, JsonObject response, DateTimeOffset now, CancellationToken ct)
    {
        var combined = RuinSynonymRewardPolicy.WithSlotUnlockItems(grants)
            .GroupBy(g => (g.AssortmentType, g.AssetId))
            .Select(g => new PlayerAssetMutation(g.Key.AssortmentType, g.Key.AssetId, checked(g.Sum(x => x.Delta)))).ToArray();
        // The shared service caps one statement's distinct mutations at20; all chunks remain one DB transaction.
        var index = 0;
        foreach (var chunk in combined.Chunk(20))
        {
            var part = key + ":" + index++;
            PlayerAssetTransactionResult result;
            try
            {
                result = await assets.TransactInTransactionAsync(c, t,
                    new(user, part, part, "ruin", ruin, chunk, response.ToJsonString(), now), ct);
            }
            catch (OverflowException)
            {
                throw Error("ruin_asset_limit", "遗迹奖励超过库存上限，请整理后重试。");
            }
            if (result.Status != PlayerAssetTransactionStatus.Completed)
                throw Error("ruin_asset_limit", "遗迹奖励超过库存上限，请整理后重试。");
        }
        // Counts live in player_asset_balances; these rows only carry the state a balance cannot,
        // and got_at records the first time the player ever saw the asset.
        await PostgresRuinInventoryStore.RecordGrantsAsync(c, t, user, combined, now, ct);
    }

    /// <summary>
    /// Builds the three common inventory fields for ruin-sourced assets. Call this after
    /// <see cref="GrantAsync"/> so a claim response shows what the player just picked up.
    /// </summary>
    private async Task<JsonObject> InventoryAsync(NpgsqlConnection c, NpgsqlTransaction t, long user,
        DateTimeOffset now, CancellationToken ct)
    {
        var changes = await inventoryMutations.ReconcileModulesInTransactionAsync(c, t, user, now, ct);
        var balance = await assets.ReadInTransactionAsync(c, t, user, false, ct);
        var state = await PostgresRuinInventoryStore.ReadInTransactionAsync(c, t, user, ct);
        return new JsonObject
        {
            ["user_synonyms"] = RuinInventoryProtocolProjection.BuildUserSynonyms(balance, state, now),
            ["user_items"] = PlayerProtocolProjection.BuildUserItems(balance),
            ["user_treasures"] = RuinInventoryProtocolProjection.BuildUserTreasures(balance),
            ["user_artifact_modules"] = RuinInventoryProtocolProjection.BuildUserArtifactModules(balance, state),
            ["user_ruin_status"] = await PostgresRuinInventoryStore.BuildStatusAsync(c, t, user, balance, ct),
            ["auto_upgrade_info"] = changes["auto_upgrade_info"]!.DeepClone(),
            ["auto_sold_info"] = changes["auto_sold_info"]!.DeepClone()
        };
    }

    private async Task<JsonObject> TopAsync(NpgsqlConnection c, NpgsqlTransaction t, long user,
        DateTimeOffset now, DateTimeOffset rescueNow, CancellationToken ct)
    {
        var battle = await ReadBattleAsync(c, t, user, ct);
        var pending = battle is { Result: 1, Explored: false };
        // This native field also controls cleared/reward-obtained presentation. It must
        // report actual victories; open challenge levels are independent of this history.
        var levels = new JsonArray();
        await using (var query = Command(c, t, "SELECT ruin_id,max_level FROM player_ruin_progress WHERE user_id=@u ORDER BY ruin_id;", ("u", user)))
        await using (var reader = await query.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct)) levels.Add(new JsonObject
            { ["ruin_id"] = Text(reader.GetInt32(0)), ["ruin_level"] = Text(reader.GetInt32(1)) });
        var response = new JsonObject
        {
            ["ruins"] = new JsonArray(catalog.Ruins
                .Select(r =>
                {
                    r["period_start_time"] = RuinExplorationClock.PublishedStart;
                    r["period_end_time"] = RuinExplorationClock.PublishedEnd;
                    return (JsonNode?)r;
                }).ToArray()),
            ["user_ruin_status"] = await StatusAsync(c, t, user, ct),
            ["running_user_ruins"] = Running(await ReadRunsAsync(c, t, user, ct)),
            ["max_user_ruin_levels"] = levels,
            ["is_battle_finished"] = pending ? "1" : "0",
            ["battle_finished_ruin_id"] = pending ? Text(battle!.Ruin) : "0",
            ["battle_finished_ruin_level"] = pending ? Text(battle!.Level) : "0",
            ["battle_finished_deck"] = pending ? battle!.Snapshot["units"]!.DeepClone() : new JsonArray(),
            ["finished_ruin_ids"] = new JsonArray(),
            ["user_rescue_requests"] = (await RescueFlowService.RequestListAsync(c, t, user,
                configuration.GetValue("GameplayPublication:EnableRescueCompatibility", false), rescueNow, ct,
                configuration.GetValue("GameplayPublication:EnableRescueRuin", false) && configuration.GetValue("Ruin:EnableExploration", false)))["user_rescue_requests"]!.DeepClone()
        };
        foreach (var (key, value) in await InventoryAsync(c, t, user, now, ct))
            response[key] = value?.DeepClone();
        return response;
    }

    private async Task<JsonObject> StatusAsync(NpgsqlConnection c, NpgsqlTransaction t, long user, CancellationToken ct)
    {
        var balance = await assets.ReadInTransactionAsync(c, t, user, false, ct);
        return await PostgresRuinInventoryStore.BuildStatusAsync(c, t, user, balance, ct);
    }

    private static JsonArray Running(IReadOnlyList<Run> runs) => new(runs.Where(r => !r.Stopped).Select(r => (JsonNode?)new JsonObject
    {
        ["ruin_id"] = Text(r.Ruin), ["ruin_level"] = Text(r.Level), ["ruin_exploration_level_zone_id"] = Text(r.Zone),
        ["stack_num"] = "0", ["deck_info"] = r.Deck.DeepClone(),
        ["start_time"] = RuinExplorationClock.Format(r.Started), ["end_time"] = RuinExplorationClock.Format(r.End),
        ["last_get_reward_date"] = RuinExplorationClock.Format(r.RewardAt)
    }).ToArray());

    private static JsonArray RewardRows(int ruin, IReadOnlyList<PlayerAssetMutation> grants, int rewardType = 50) => new(grants.Select(g => (JsonNode?)new JsonObject
    {
        ["reward_type"] = Text(rewardType), ["ruin_id"] = Text(ruin), ["uq"] = "0",
        ["any_type"] = Text(g.AssortmentType), ["any_id"] = Text(g.AssetId), ["any_num"] = Text(g.Delta),
        ["added_num"] = Text(g.Delta), ["posted_num"] = "0", ["discarded_num"] = "0",
        ["is_activated_now"] = "0", ["is_level_max"] = "0", ["is_hidden"] = "0"
    }).ToArray());

    private static async Task<Battle?> ReadBattleAsync(NpgsqlConnection c, NpgsqlTransaction t, long user, CancellationToken ct)
    {
        await using var query = Command(c, t, "SELECT ticket_id,ruin_id,ruin_level,started_at,result_type,start_request,snapshot::text," +
            "start_response::text,finish_response::text,exploration_started_at IS NOT NULL,session_id FROM player_ruin_battles " +
            "WHERE user_id=@u AND NOT(snapshot ? 'rescue_auth_id') ORDER BY battle_sequence DESC LIMIT 1;", ("u", user));
        await using var r = await query.ExecuteReaderAsync(ct);
        return await r.ReadAsync(ct) ? new(r.GetGuid(0), r.GetInt32(1), r.GetInt32(2), r.GetFieldValue<DateTimeOffset>(3),
            r.IsDBNull(4) ? null : r.GetInt32(4), r.GetString(5), JsonNode.Parse(r.GetString(6))!.AsObject(),
            r.GetString(7), r.IsDBNull(8) ? null : r.GetString(8), r.GetBoolean(9), r.GetString(10)) : null;
    }

    private static async Task<IReadOnlyList<Run>> ReadRunsAsync(NpgsqlConnection c, NpgsqlTransaction t, long user, CancellationToken ct)
    {
        await using var query = Command(c, t, "SELECT ruin_id,ruin_level,zone_id,run_id,source_ticket_id,started_at,end_at,reward_at," +
            "claimed_cycles,stopped_at IS NOT NULL,deck_json::text,reward_json::text FROM player_ruin_explorations WHERE user_id=@u ORDER BY ruin_id;", ("u", user));
        await using var r = await query.ExecuteReaderAsync(ct);
        var runs = new List<Run>();
        while (await r.ReadAsync(ct))
        {
            var deck = JsonNode.Parse(r.GetString(10))!.AsObject();
            var definition = JsonSerializer.Deserialize<RuinExplorationDefinition>(r.GetString(11))!;
            // Older runs lack the bonus field but retain the exact winning own-unit
            // snapshot. Restore from that deck, never the player's newly edited team.
            if (definition.BonusPickCount is null)
                definition = RuinExplorationBonusPolicy.Freeze(definition, deck["units"]!.AsArray()
                    .Select(unit => int.Parse(unit!["unit_id"]!.ToString(), CultureInfo.InvariantCulture)));
            runs.Add(new(r.GetInt32(0), r.GetInt32(1), r.GetInt32(2), r.GetGuid(3), r.GetGuid(4),
                r.GetFieldValue<DateTimeOffset>(5), r.GetFieldValue<DateTimeOffset>(6), r.GetFieldValue<DateTimeOffset>(7),
                r.GetInt64(8), r.GetBoolean(9), deck, definition));
        }
        return runs;
    }

    private static NpgsqlCommand Command(NpgsqlConnection c, NpgsqlTransaction t, string sql, params (string Name, object Value)[] values)
    {
        var command = new NpgsqlCommand(sql, c, t);
        foreach (var (name, value) in values) command.Parameters.AddWithValue(name, value);
        return command;
    }
    private static async Task SqlAsync(NpgsqlConnection c, NpgsqlTransaction t, string sql, CancellationToken ct, params (string Name, object Value)[] values)
    { await using var cmd = Command(c, t, sql, values); await cmd.ExecuteNonQueryAsync(ct); }
    private static async Task<object?> ScalarAsync(NpgsqlConnection c, NpgsqlTransaction t, string sql, CancellationToken ct, params (string Name, object Value)[] values)
    { await using var cmd = Command(c, t, sql, values); return await cmd.ExecuteScalarAsync(ct); }
    private static string Text(long value) => value.ToString(CultureInfo.InvariantCulture);
    private static int Number(JsonObject body, string key) => body[key] is JsonValue v && v.TryGetValue<int>(out var n) ? n
        : throw Error("invalid_ruin_request", "遗迹参数格式不正确，请重新进入。");
    private static ProtocolException Error(string code, string message) => new(code, message);

    private static JsonObject ValidateBody(FriendSession session, string route, JsonObject request)
    {
        var body = request.DeepClone().AsObject();
        if (body.TryGetPropertyValue("user_id", out var user) && user?.ToString() != Text(session.UserId) ||
            body.TryGetPropertyValue("uuid", out var uuid) && uuid?.ToString() != session.DeviceUuid)
            throw Error("unauthorized", "遗迹请求与当前登录账号不一致。");
        body.Remove("user_id");
        body.Remove("uuid");
        string[] required = route switch
        {
            "top" or "exploration_get_reward" => [],
            "battle_start" => ["ruin_id", "ruin_level", "prologue_unit_id", "deck"],
            "battle_finish" => ["battle_result_type"],
            "exploration_start" => ["is_update"],
            "exploration_finish" => ["ruin_id"],
            "use_item" => ["ruin_id", "item_infos"],
            _ => throw Error("invalid_ruin_route", "遗迹操作暂不可用。")
        };
        var optional = route == "battle_start" ? new[] { "mercenary_info", "mercenary_use_info", "rescue_info" }
            : route == "battle_finish" ? new[] { "rescue_info" } : [];
        if (required.Any(k => !body.ContainsKey(k)) || body.Any(p => !required.Contains(p.Key) && !optional.Contains(p.Key)))
            throw Error("invalid_ruin_request", "遗迹参数格式不正确，请重新进入。");
        if (route == "use_item")
        {
            var ruin = RuinAdditionalRewardPolicy.Number(body["ruin_id"]);
            body["ruin_id"] = ruin;
            body["item_infos"] = RuinAdditionalRewardPolicy.Normalize(ruin, body["item_infos"]);
        }
        if (route == "exploration_start")
        {
            if (body["is_update"] is not JsonValue flag)
                throw Error("invalid_ruin_start", "探索开始参数不正确。");
            if (flag.TryGetValue<int>(out var update) && update is 0 or 1)
                body["is_update"] = update == 1;
            else if (!flag.TryGetValue<bool>(out _))
                throw Error("invalid_ruin_start", "探索开始参数不正确。");
        }
        // Stable field order, common identity is already checked and must not change an operation's replay key.
        return new JsonObject(body.OrderBy(p => p.Key, StringComparer.Ordinal)
            .Select(p => KeyValuePair.Create(p.Key, p.Value?.DeepClone())));
    }
}
