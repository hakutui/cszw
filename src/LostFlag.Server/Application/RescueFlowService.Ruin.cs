using System.Globalization;
using System.Text.Json.Nodes;
using LostFlag.Server.Configuration;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Npgsql;

namespace LostFlag.Server.Application;

internal sealed partial class RescueFlowService
{
    private PostgresRuinExplorationStore RuinRescueStore => services?.GetService<PostgresRuinExplorationStore>()
        ?? throw Error("rescue_target_unavailable", "遗迹采配当前不可用。");

    private NativeRescueRequestSetting RequireRuinRescueTarget(int ruin, int level, int eventId)
    {
        if (!configuration.GetValue("GameplayPublication:EnableRescueRuin", false) ||
            !configuration.GetValue("Ruin:EnableExploration", false) ||
            !NativeRescueRequestSettingCatalog.Instance.TryResolvePublishedTarget(false, 3, ruin, level, out var setting, includeRuin: true) ||
            eventId != 0 && setting!.EventId != eventId)
            throw Error("rescue_target_unavailable", "这个遗迹层级尚未开放采配。");
        if (services?.GetRequiredService<RecoveredRuinExplorationCatalog>().IsDeep(ruin, level) != true)
            throw Error("rescue_target_unavailable", "只有遗迹深层可以发布采配委托。");
        return setting!;
    }

    private async Task<JsonObject> PostRuinAsync(NpgsqlConnection c, NpgsqlTransaction t, long user,
        JsonObject body, DateTimeOffset now, CancellationToken ct)
    {
        var ruin = Number(body, "target_battle_id");
        var level = Number(body, "target_battle_level");
        var setting = RequireRuinRescueTarget(ruin, level, NumberOrDefault(body, "target_event_id", 0));
        var player = await PostgresPlayerStore.ReadInTransactionAsync(c, t, user, ct);
        if (player is null || player.IntroductionCheckpoint < TutorialProgression.CompatibilityInitialCheckpoint)
            throw Error("rescue_target_locked", "请先完成新手引导，再申请遗迹采配。");
        if (Convert.ToBoolean(await ScalarAsync(c, t,
            "SELECT EXISTS(SELECT 1 FROM player_rescue_requests WHERE requester_user_id=@user " +
            "AND target_battle_category=3 AND target_battle_id=@ruin " +
            "AND (status IN (0,1,2) OR status=4 AND NOT reward_committed) AND NOT " + RescueRequestExpiry.Expired + ");",
            ct, [("user", user), ("ruin", ruin), ..RescueRequestExpiry.Parameters(now)]), CultureInfo.InvariantCulture))
            throw Error("rescue_request_in_progress", "这个关卡已有委托，请先完成或取消后再发布。");
        var snapshot = await CaptureRequesterAsync(c, t, user, ct);
        await CaptureRuinRequesterAsync(c, t, user, ruin, level, snapshot, now, ct);
        var auth = await InsertHumanRescueRequestAsync(c, t, StringValue(body["rescue_code"]), user, null,
            setting.EventId, 3, ruin, level, NumberOrDefault(body, "public_type", 1),
            NumberOrDefault(body, "rescue_battle_type", 2), snapshot, now, ct);
        var request = (await ReadRequestAsync(c, t, auth, ct))!;
        return new JsonObject
        {
            ["auth_id"] = request["auth_id"]!.DeepClone(), ["rescue_code"] = request["rescue_code"]!.DeepClone(), ["status"] = request["status"]!.DeepClone(),
            ["user_rescue_request_record"] = RequestRecord(await RequestRecordsAsync(c, t, user, compatibilityEnabled, ct, ruinRescueEnabled), request, compatibilityEnabled, ruinRescueEnabled),
            ["rescue_request"] = request, ["user_rescue_request"] = request.DeepClone()
        };
    }

    private async Task CaptureRuinRequesterAsync(NpgsqlConnection c, NpgsqlTransaction t, long user,
        int ruin, int level, JsonObject snapshot, DateTimeOffset now, CancellationToken ct)
    {
        snapshot["ruin_info"] = await RuinRescueStore.CaptureRescueTargetAsync(c, t, user, ruin, level, now, ct);
        var player = await PostgresPlayerStore.ReadInTransactionAsync(c, t, user, ct)
            ?? throw Error("rescue_requester_missing", "申请者不存在。");
        snapshot["ruin_running_units"] = services!.GetRequiredService<PostgresRuinBattleSnapshotLoader>()
            .CaptureRescueUnits(player, await ReadRuinRescueSkillsAsync(c, t, user, ct));
        var balances = await services!.GetRequiredService<PostgresPlayerAssetStore>()
            .ReadInTransactionAsync(c, t, user, false, ct);
        var inventory = await PostgresRuinInventoryStore.ReadInTransactionAsync(c, t, user, ct);
        snapshot["artifact_modules"] = RuinInventoryProtocolProjection.BuildUserArtifactModules(balances, inventory);
        // Start from this ruin's saved configuration; edits stay inside the commission.
        var specialized = await PostgresSpecializedDeckStore.ReadInTransactionAsync(c, t, user, ct);
        var group = specialized.RuinDecks.SingleOrDefault(group => group.GroupId == ruin);
        if (group is not null) snapshot["decks"] = ProjectRescueDecks(DeckFlowService.BuildUserDecks(group.Decks), snapshot);
    }

    private static async Task<IReadOnlyList<PlayerUnitSkillRecord>> ReadRuinRescueSkillsAsync(
        NpgsqlConnection c, NpgsqlTransaction t, long user, CancellationToken ct)
    {
        var skills = new List<PlayerUnitSkillRecord>();
        await using var command = new NpgsqlCommand("SELECT unit_id,learning_type,skill_slot,skill_id,skill_level " +
            "FROM player_unit_skills WHERE user_id=@user;", c, t);
        command.Parameters.AddWithValue("user", user);
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) skills.Add(new(reader.GetInt32(0), reader.GetInt32(1),
            reader.GetInt32(2), reader.GetInt32(3), reader.GetInt32(4)));
        return skills;
    }

    private static async Task<long[]> ReadRuinRescueGuestOwnersAsync(NpgsqlConnection c, NpgsqlTransaction t,
        RequestRow request, JsonObject body, CancellationToken ct)
    {
        if (await ScalarAsync(c, t, "SELECT target_battle_category FROM player_rescue_requests WHERE auth_id=@auth;",
            ct, ("auth", request.AuthId)) is not int category || category != 3) return [];
        var snapshot = await ReadRequesterSnapshotAsync(c, t, request.AuthId, ct);
        JsonObject? selection;
        if (request.Status == 1 && body.ContainsKey("mercenary")) selection = body["mercenary"] as JsonObject;
        else
        {
            var state = await ReadAcceptorSnapshotAsync(c, t, request.AuthId, ct);
            selection = state["decks"]!.AsArray().OfType<JsonObject>()
                .Where(deck => Number(deck, "deck_id") == NumberOrDefault(body, "deck_id", 1))
                .SelectMany(deck => deck["positions"]!.AsArray().OfType<JsonObject>())
                .Select(position => position["mercenary"] as JsonObject).SingleOrDefault(guest => guest is not null);
        }
        if (selection is null) return [];
        return RuinRescueGuestOwners(snapshot, selection);
    }

    internal static long[] RuinRescueGuestOwners(JsonObject snapshot, JsonObject selection)
    {
        if (!TryLong(selection["auth_id"], out var auth) || !TryLong(selection["mercenary_id"], out var slot)) return [];
        // Match ApplyRescueMercenary's numeric protocol semantics, including
        // legal numeric strings with leading zeroes, before acquiring locks.
        var allowed = snapshot["mercenaries"]!.AsArray().OfType<JsonObject>().SingleOrDefault(guest =>
            TryLong(guest["auth_id"], out var guestAuth) && guestAuth == auth &&
            TryLong(guest["mercenary_id"], out var guestSlot) && guestSlot == slot);
        return allowed is null ? [] : [LongNumber(allowed, "user_id")];
    }
}
