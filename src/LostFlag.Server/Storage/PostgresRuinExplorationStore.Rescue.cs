using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Protocol;
using Npgsql;

namespace LostFlag.Server.Storage;

internal sealed partial class PostgresRuinExplorationStore
{
    // The caller holds both players' ordered asset locks and the rescue-request
    // lock. These methods deliberately reuse the native ruin award/run logic
    // inside that same transaction, never a second session or transaction.
    internal async Task<JsonObject> CaptureRescueTargetAsync(NpgsqlConnection c, NpgsqlTransaction t,
        long user, int ruin, int level, DateTimeOffset protocolNow, CancellationToken ct)
    {
        var now = RuinExplorationClock.FromProtocol(protocolNow);
        var definition = catalog.Resolve(ruin, level);
        if (now >= RuinExplorationClock.PermanentEnd)
            throw Error("rescue_target_unavailable", "这个遗迹当前不可申请采配。");
        var cleared = Convert.ToInt32(await ScalarAsync(c, t,
            "SELECT COALESCE(MAX(max_level),0) FROM player_ruin_progress WHERE user_id=@u AND ruin_id=@r;",
            ct, ("u", user), ("r", ruin)), CultureInfo.InvariantCulture);
        if (cleared >= level)
            throw Error("rescue_target_already_cleared", "这个关卡已经通关，不能发布采配委托。");
        var previous = await ReadBattleAsync(c, t, user, ct);
        if (previous?.Ruin == ruin && previous is ({ Result: null } or { Result: 1, Explored: false }))
            throw Error("rescue_request_in_progress", "请先完成当前遗迹战斗和探索交接，再申请采配。");
        return new JsonObject
        {
            ["definition"] = JsonSerializer.SerializeToNode(definition),
            ["first_rewards_by_level"] = JsonSerializer.SerializeToNode(Enumerable.Range(1, level)
                .ToDictionary(candidate => candidate, candidate => catalog.Resolve(ruin, candidate).FirstRewards))
        };
    }

    internal static MercenaryBattleSelection? RescueGuest(JsonObject deck, long requester)
    {
        var guests = deck["positions"]!.AsArray().OfType<JsonObject>()
            .Where(position => position["mercenary"] is JsonObject).ToArray();
        if (guests.Length > 1) throw GameplayMercenarySelection.Invalid();
        if (guests.Length == 0) return null;
        var position = guests[0];
        var guest = position["mercenary"]!.AsObject();
        var selection = new MercenaryBattleSelection(N(position["pos"]), N(guest["mercenary_info"]!["unit_id"]),
            N(guest["user_id"]), N(guest["mercenary_id"]), N(guest["auth_id"]));
        if (selection.OwnerUserId == requester || selection.OwnerUserId <= 0 || selection.AuthId <= 0 ||
            selection.MercenaryId is < 1 or > 3 || selection.Position is < 1 or > 9)
            throw GameplayMercenarySelection.Invalid();
        return selection;
    }

    internal static PlayerDeckRecord RescueOwnDeck(JsonObject deck)
    {
        var positions = new JsonArray(deck["positions"]!.AsArray().OfType<JsonObject>()
            .Where(position => position["mercenary"] is null).Select(position => (JsonNode)new JsonObject
            {
                ["pos"] = N(position["pos"]), ["unit_id"] = N(position["unit_id"]),
                ["mercenary"] = null,
                ["equipments"] = new JsonArray(position["equipments"]!.AsArray().OfType<JsonObject>()
                    .Select(gear => (JsonNode)new JsonObject { ["slot"] = N(gear["slot"]), ["auth_id"] = N(gear["auth_id"]) }).ToArray())
            }).ToArray());
        return PostgresRuinBattleSnapshotLoader.ParseDeck(positions);
    }

    internal static JsonObject BuildRescueBattleSnapshot(JsonObject requester, JsonObject deck)
    {
        var frozen = requester["ruin_info"]?.DeepClone().AsObject()
            ?? throw Error("rescue_target_unavailable", "这个委托没有遗迹资料，请重新申请。");
        var own = RescueOwnDeck(deck);
        var guest = RescueGuest(deck, N(requester["request_user_info"]!["user_id"]));
        if (guest is not null && (own.Positions.Count > PermanentExpeditionPolicy.MaxParticipants ||
            own.Positions.Any(position => position.Pos == guest.Position || position.UnitId == guest.UnitId)))
            throw GameplayMercenarySelection.Invalid();
        var templates = requester["ruin_running_units"]!.AsArray().OfType<JsonObject>()
            .ToDictionary(unit => N(unit["unit_id"]));
        var running = new JsonArray();
        var skillPick = false;
        foreach (var position in own.Positions)
        {
            if (!templates.TryGetValue(position.UnitId, out var template))
                throw Error("rescue_borrowed_unit_unavailable", "遗迹编队只能使用申请者快照中的角色。");
            var unit = template.DeepClone().AsObject();
            skillPick |= unit["additional_reward_slot"]?.GetValue<bool>() == true;
            unit.Remove("additional_reward_slot");
            unit["pos"] = Text(position.Pos);
            unit["equipments"] = new JsonArray(position.Equipments.Select(gear => (JsonNode)new JsonObject
                { ["slot"] = Text(gear.Slot), ["auth_id"] = Text(gear.AuthId) }).ToArray());
            running.Add(unit);
        }
        var definition = frozen["definition"]!.Deserialize<RuinExplorationDefinition>()!;
        definition = RuinExplorationBonusPolicy.Freeze(definition, own.Positions.Select(position => position.UnitId))
            with { SkillPickCount = skillPick ? 1 : 0 };
        frozen["definition"] = JsonSerializer.SerializeToNode(definition);
        frozen["units"] = running;
        return frozen;
    }

    internal async Task<JsonObject> StartRescueAsync(NpgsqlConnection c, NpgsqlTransaction t,
        long requester, long auth, Guid ticket, JsonObject snapshot, JsonObject deck,
        int prologueUnit, DateTimeOffset protocolNow, CancellationToken ct)
    {
        var now = RuinExplorationClock.FromProtocol(protocolNow);
        var frozen = BuildRescueBattleSnapshot(snapshot, deck);
        var definition = frozen["definition"]!.Deserialize<RuinExplorationDefinition>()!;
        var own = RescueOwnDeck(deck);
        var selection = RescueGuest(deck, requester);
        var previous = await ReadBattleAsync(c, t, requester, ct);
        if (previous?.Ruin == definition.RuinId && previous is ({ Result: null } or { Result: 1, Explored: false }))
            throw Error("rescue_request_in_progress", "申请者有尚未完成的遗迹战斗或探索交接，请稍后再试。");
        var cleared = Convert.ToInt32(await ScalarAsync(c, t,
            "SELECT COALESCE(MAX(max_level),0) FROM player_ruin_progress WHERE user_id=@u AND ruin_id=@r;",
            ct, ("u", requester), ("r", definition.RuinId)), CultureInfo.InvariantCulture);
        if (cleared >= definition.Level)
            throw Error("rescue_target_already_cleared", "申请者已通关这个遗迹层级，请取消此委托。");
        await PostgresDeckOwnershipValidator.ValidateAsync(c, t, requester, [own], units, ct,
            verifiedGuests: selection is null ? null : new Dictionary<int,int> { [own.DeckId] = selection.UnitId });
        JsonObject? guest = null;
        if (selection is not null)
        {
            // Revalidate current support ownership/visibility, but keep the same
            // server-captured training snapshot that the helper's client received.
            try
            {
                await GameplayMercenarySelection.FreezeAsync(c, t, requester, selection, units, parameters, skills, ct);
            }
            catch (ProtocolException exception) when (exception.Code == "invalid_battle_start_mercenary" &&
                exception.DiagnosticRule == "guest_snapshot_missing")
            {
                throw new ProtocolException("rescue_mercenary_unavailable",
                    "所选助战已变更或不可用，请打开助战列表重新选择后再出战。") { DiagnosticRule = exception.DiagnosticRule };
            }
            guest = deck["positions"]!.AsArray().OfType<JsonObject>()
                .Single(position => position["mercenary"] is JsonObject)["mercenary"]!.DeepClone().AsObject();
        }
        var opening = selection is null ? own : own with
            { Positions = own.Positions.Append(new PlayerDeckPositionRecord(selection.Position, selection.UnitId, [])).ToArray() };
        if (prologueUnit == 0) prologueUnit = opening.Positions[0].UnitId;
        if (!opening.Positions.Any(position => position.UnitId == prologueUnit))
            throw Error("ruin_prologue_unit", "开场角色必须在当前编队中。");
        var response = prologues.Build(opening, prologueUnit, definition);
        frozen["rescue_auth_id"] = auth;
        frozen["mercenary"] = guest?.DeepClone();
        frozen["previous_run_id"] = (await ReadRunsAsync(c, t, requester, ct))
            .SingleOrDefault(run => run.Ruin == definition.RuinId && !run.Stopped)?.Id.ToString() ?? "";
        await SqlAsync(c, t,
            "INSERT INTO player_ruin_battles(ticket_id,user_id,session_id,ruin_id,ruin_level,revision,started_at," +
            "start_request,start_response,snapshot) VALUES(@id,@u,@session,@r,@level,@revision,@now,@request,@response::jsonb,@snapshot::jsonb);", ct,
            ("id", ticket), ("u", requester), ("session", RescueSession(auth)), ("r", definition.RuinId),
            ("level", definition.Level), ("revision", RuinExplorationClock.Revision), ("now", now),
            ("request", "rescue:" + auth), ("response", response.ToJsonString()), ("snapshot", frozen.ToJsonString()));
        if (guest is not null)
        {
            try
            {
                await PostgresGameplayMercenaryUses.RecordAsync(
                    c, t, requester, "ruin", ticket, guest, now, ct, enableDailyBorrowLimit);
            }
            catch (ProtocolException exception) when (exception.Code == "ruin_mercenary_used")
            {
                throw new ProtocolException("rescue_mercenary_cooldown",
                    "所选助战正在战斗中或仍在通关后2小时冷却中，请打开助战列表选择其他支援。");
            }
        }
        return response;
    }

    internal async Task<JsonObject> ReadRescueOpeningAsync(NpgsqlConnection c, NpgsqlTransaction t,
        long requester, long auth, CancellationToken ct)
    {
        var battle = await ReadRescueBattleAsync(c, t, requester, auth, ct);
        if (battle is null || battle.Result is not null ||
            battle.Snapshot["rescue_auth_id"]?.ToString() != auth.ToString(CultureInfo.InvariantCulture))
            throw Error("rescue_battle_not_active", "没有对应的遗迹代打战斗，请刷新委托状态。");
        return JsonNode.Parse(battle.StartResponse)!.AsObject();
    }

    internal async Task FinishRescueAsync(NpgsqlConnection c, NpgsqlTransaction t, long requester,
        long auth, int result, DateTimeOffset protocolNow, CancellationToken ct)
    {
        var now = RuinExplorationClock.FromProtocol(protocolNow);
        var battle = await ReadRescueBattleAsync(c, t, requester, auth, ct);
        if (battle is null || battle.Snapshot["rescue_auth_id"]?.ToString() != auth.ToString(CultureInfo.InvariantCulture))
            throw Error("rescue_battle_not_active", "没有对应的遗迹代打战斗，请刷新委托状态。");
        if (result == 1)
        {
            var old = (await ReadRunsAsync(c, t, requester, ct)).SingleOrDefault(run => run.Ruin == battle.Ruin && !run.Stopped);
            if ((old?.Id.ToString() ?? "") != battle.Snapshot["previous_run_id"]!.ToString())
                throw Error("rescue_request_changed", "申请者已更改此遗迹探索，请先取消委托后重新申请。");
        }
        await FinishBattleAsync(c, t, new FriendSession(requester, "", RescueSession(auth), ""),
            new JsonObject { ["battle_result_type"] = result }, now, ct, battle);
        if (result == 1)
        {
            var completed = battle with { Result = 1 };
            await StartExplorationAsync(c, t, requester, new JsonObject { ["is_update"] = true }, now, ct, completed);
        }
    }

    internal static async Task ReleaseRescueAsync(NpgsqlConnection c, NpgsqlTransaction t, long auth,
        DateTimeOffset protocolNow, CancellationToken ct) => await SqlAsync(c, t,
        "UPDATE player_ruin_battles SET result_type=0,completed_at=@now,finish_response='{}'::jsonb " +
        "WHERE snapshot->>'rescue_auth_id'=@auth AND completed_at IS NULL;", ct,
        ("auth", auth.ToString(CultureInfo.InvariantCulture)), ("now", RuinExplorationClock.FromProtocol(protocolNow)));

    private static async Task<Battle?> ReadRescueBattleAsync(NpgsqlConnection c, NpgsqlTransaction t,
        long user, long auth, CancellationToken ct)
    {
        await using var query = Command(c, t, "SELECT b.ticket_id,b.ruin_id,b.ruin_level,b.started_at,b.result_type,b.start_request,b.snapshot::text," +
            "b.start_response::text,b.finish_response::text,b.exploration_started_at IS NOT NULL,b.session_id FROM player_ruin_battles b " +
            "JOIN player_rescue_requests r ON r.battle_id=b.ticket_id AND r.auth_id=@auth " +
            "WHERE b.user_id=@u AND b.snapshot->>'rescue_auth_id'=@auth_text;",
            ("u", user), ("auth", auth), ("auth_text", auth.ToString(CultureInfo.InvariantCulture)));
        await using var reader = await query.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? new(reader.GetGuid(0), reader.GetInt32(1), reader.GetInt32(2), reader.GetFieldValue<DateTimeOffset>(3),
            reader.IsDBNull(4) ? null : reader.GetInt32(4), reader.GetString(5), JsonNode.Parse(reader.GetString(6))!.AsObject(),
            reader.GetString(7), reader.IsDBNull(8) ? null : reader.GetString(8), reader.GetBoolean(9), reader.GetString(10)) : null;
    }

    private static string RescueSession(long auth) => "rescue:" + auth.ToString(CultureInfo.InvariantCulture);
    private static int N(JsonNode? node) => int.Parse(node!.ToString(), CultureInfo.InvariantCulture);
}
