using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LostFlag.Server.Configuration;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Npgsql;
using NpgsqlTypes;

namespace LostFlag.Server.Application;

/// <summary>Durable requester/acceptor state machine for rescue and 采配代行.</summary>
internal sealed partial class RescueFlowService(IConfiguration configuration, EquipmentProtocolProjection? equipmentProjection = null,
    RecoveredRaidCatalog? raidCatalog = null, IServiceProvider? services = null)
{
    private readonly string connectionString = configuration.GetConnectionString("LostFlag") ?? string.Empty;
    private readonly bool postgresEnabled = string.Equals(configuration["Storage:Provider"], "Postgres", StringComparison.OrdinalIgnoreCase);
    private bool ruinRescueEnabled => configuration.GetValue("GameplayPublication:EnableRescueRuin", false) && configuration.GetValue("Ruin:EnableExploration", false);
    private readonly bool compatibilityEnabled = configuration.GetValue("GameplayPublication:EnableRescueCompatibility", false);

    public async Task<JsonObject> ExecuteAsync(FriendSession session, string route, JsonObject body,
        string? operationId, DateTimeOffset now, CancellationToken ct, bool supportsRuinRescue = false)
    {
        if (route == "post_request")
            RequireRuinRescueClient(supportsRuinRescue, NumberOrDefault(body, "target_battle_category", 0));
        if (!postgresEnabled)
            return ExecuteInMemory(route, body);
        var readOnly = route is "request_list" or "acceptable_request_list" or "search_request" or
            "accepted_request_detail" or "mercenary_list_for_accept" or "request_result_list" or
            "requested_request_detail";
        await using var c = new NpgsqlConnection(connectionString);
        await c.OpenAsync(ct);
        await using var t = await c.BeginTransactionAsync(ct);
        // Gate persisted identities before claims/replays or other request side effects.
        // A client can know an auth/code without having discovered it in its list.
        if (!supportsRuinRescue && route == "accept" &&
            await FindRequestAsync(c, t, body, false, ct) is { } requested)
            RequireRuinRescueClient(false, await ReadSupportedBattleCategoryAsync(c, t, requested.AuthId, ct));
        if (!supportsRuinRescue && route == "sos" && body["auth_ids"] is JsonArray ids)
        {
            var authIds = ids.Where(item => TryLong(item, out _)).Select(item => { TryLong(item, out var id); return id; }).ToArray();
            if (Convert.ToBoolean(await ScalarAsync(c, t,
                    "SELECT EXISTS(SELECT 1 FROM player_rescue_requests WHERE auth_id=ANY(@auth_ids) AND target_battle_category=3);",
                    ct, ("auth_ids", authIds)), CultureInfo.InvariantCulture))
                RequireRuinRescueClient(false, 3);
        }
        // A victory also delivers to its real publisher. Resolve from server state,
        // then lock both players in the same order before taking request locks.
        var finishing = route is "battle_finish" or "battle_finish_ongoing";
        var coordinating = finishing || route is "battle_start" or "cancel_accept" or "battle_retire" or "mercenary_list_for_accept";
        var candidate = coordinating ? await ResolveAcceptedAsync(c, t, session.UserId, body, now, ct, false, false) : null;
        IEnumerable<long> assetUsers = candidate is not null && candidate.AcceptedUserId == session.UserId && !IsNpcRequester(candidate.RequesterUserId)
            ? new[] { session.UserId, candidate.RequesterUserId }.Distinct().Order()
            : new[] { session.UserId }.AsEnumerable();
        if (route == "battle_start" && candidate is not null && candidate.AcceptedUserId == session.UserId)
            assetUsers = assetUsers.Concat(await ReadRuinRescueGuestOwnersAsync(c, t, candidate, body, ct)).Distinct().Order();
        if (route == "mercenary_list_for_accept" && candidate is not null && candidate.AcceptedUserId == session.UserId)
            assetUsers = assetUsers.Concat(await ReadRuinRescueDirectoryOwnersAsync(c, t, candidate, ct)).Distinct().Order();
        var lockedAssetUsers = assetUsers.ToHashSet();
        foreach (var assetUser in lockedAssetUsers.Order())
            await PostgresPlayerAssetLock.AcquireAsync(c, t, assetUser, ct);
        if (NpcEnabled)
        {
            await ReleaseExpiredNpcAsync(c, t, session.UserId, now, ct);
            if (route is "acceptable_request_list" or "search_request") await EnsureNpcBatchAsync(c, t, now, ct);
        }
        var fingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(body.ToJsonString())));
        if (!readOnly)
        {
            // A native finish may be retried after a network timeout. Bind its
            // durable cursor to this helper's exact commission and attempt. The
            // session cursor and every later mutation still invalidate it.
            string? confirmationScope = null;
            if (route == "battle_finish" && candidate?.AcceptedUserId == session.UserId)
            {
                var battle = await ScalarAsync(c, t, "SELECT battle_id FROM player_rescue_requests WHERE auth_id=@auth;",
                    ct, ("auth", candidate.AuthId));
                if (battle is Guid ticket)
                {
                    confirmationScope = candidate.AuthId.ToString(CultureInfo.InvariantCulture) + ":" + ticket.ToString("D");
                    if (operationId is null)
                        await PostgresNativeGameplayOperation.BindLegacyRescueFinishAsync(c,t,session,candidate.AuthId,ticket,fingerprint,now,ct);
                }
            }
            operationId = await PostgresNativeGameplayOperation.ResolveAsync(c, t, session,
                "rescue", route, operationId, fingerprint, now, ct, confirmationScope);
            var claim = await PostgresPlayerOperationStore.ClaimAsync(c, t, session.UserId, "rescue/" + route, operationId!, fingerprint, now, ct);
            if (claim.Status == PostgresPlayerOperationClaimStatus.Replayed)
            {
                var replay = JsonNode.Parse(claim.ResponseJson!)!.AsObject();
                if ((route is "post_request" or "accept" or "battle_start") && TryLong(replay["auth_id"], out var replayAuth) &&
                    await ReadRequestRecordAsync(c, t, replayAuth, false, ct) is { } replayed &&
                    replayed.IsExpired(now))
                    throw ExpiredRequest();
                if (NpcEnabled) await ProjectNpcUiAsync(c, t, session.UserId, replay, now, ct);
                if (route == "commit_rescue_result")
                    ProjectProfile(replay, await ReadProfileAsync(c, t, session.UserId, ct));
                await NormalizeLegacyRescueCodesAsync(c, t, replay, ct);
                await t.CommitAsync(ct);
                NormalizeLegacyRescueTimes(replay);
                NormalizeLegacyEquipmentParameters(replay);
                NormalizeRescueDeckAutoSettings(replay);
                if (route == "battle_start") EnsureBattleStartPrologues(replay, NumberOrDefault(body, "deck_id", 1), NumberOrDefault(body, "prologue_unit_id", 0), services?.GetService<AlphaPlayableUnitCatalog>());
                return replay;
            }
            if (claim.Status != PostgresPlayerOperationClaimStatus.Started) throw Error("rescue_operation_conflict", "此救援操作编号已经使用，请刷新后重试。");
        }
        if (coordinating)
        {
            var locked = await ResolveAcceptedAsync(c, t, session.UserId, body, now, ct);
            if (locked?.AuthId != candidate?.AuthId || locked?.RequesterUserId != candidate?.RequesterUserId ||
                locked?.AcceptedUserId != candidate?.AcceptedUserId)
                throw Error("rescue_request_changed", "救援状态已变更，请刷新后重试。");
            if (route == "battle_start" && locked is not null && locked.AcceptedUserId == session.UserId &&
                (await ReadRuinRescueGuestOwnersAsync(c, t, locked, body, ct)).Any(owner => !lockedAssetUsers.Contains(owner)))
                throw Error("rescue_request_changed", "助战编队已变更，请刷新后重试。");
            if (route == "mercenary_list_for_accept" && locked is not null && locked.AcceptedUserId == session.UserId &&
                (await ReadRuinRescueDirectoryOwnersAsync(c, t, locked, ct)).Any(owner => !lockedAssetUsers.Contains(owner)))
                throw Error("rescue_request_changed", "助战目录已变更，请刷新后重试。");
        }
        var result = route switch
        {
            "request_list" => await RequestListAsync(c, t, session.UserId, compatibilityEnabled, now, ct, ruinRescueEnabled && supportsRuinRescue),
            "acceptable_request_list" => await AcceptableListAsync(c, t, session.UserId, body, compatibilityEnabled, now, ct, supportsRuinRescue),
            "search_request" => await SearchAsync(c, t, session.UserId, body, now, ct, supportsRuinRescue),
            "post_request" => await PostAsync(c, t, session.UserId, body, now, ct),
            "sos" => await SosAsync(c, t, session.UserId, body, now, ct, supportsRuinRescue),
            "accept" => await AcceptAsync(c, t, session.UserId, body, now, ct, supportsRuinRescue),
            "accepted_request_detail" => await DetailAsync(c, t, session.UserId, body, now, ct),
            "requested_request_detail" => await RequestedDetailAsync(c, t, session.UserId, body, now, ct),
            "mercenary_list_for_accept" => await MercenaryListAsync(c, t, session.UserId, body, now, ct),
            "request_result_list" => await ResultListAsync(c, t, session.UserId, body, compatibilityEnabled, ct, ruinRescueEnabled),
            "cancel_request" => await CancelAsync(c, t, session.UserId, body, requester: true, now, compatibilityEnabled, ct, ruinRescueEnabled),
            "cancel_accept" => await CancelAsync(c, t, session.UserId, body, requester: false, now, compatibilityEnabled, ct, ruinRescueEnabled),
            "battle_start" => await BattleStartAsync(c, t, session.UserId, body, now, ct),
            "battle_finish" => await BattleFinishAsync(c, t, session.UserId, body, now, ct),
            "battle_start_ongoing" => await BattleStartOngoingAsync(c, t, session.UserId, body, now, ct),
            "battle_finish_ongoing" => await BattleFinishOngoingAsync(c, t, session.UserId, body, now, ct),
            "battle_retire" => await BattleRetireAsync(c, t, session.UserId, body, now, ct),
            "commit_rescue_result" => await CommitAsync(c, t, session.UserId, body, now, ct),
            "save_decks" => await SaveDecksAsync(c, t, session.UserId, body, now, ct),
            "save_raid_kaleidoscope" => await SaveRaidKaleidoscopeAsync(c, t, session.UserId, body, now, ct),
            _ => throw Error("invalid_rescue_route", "救援操作暂不可用。")
        };
        if (NpcEnabled) await ProjectNpcUiAsync(c, t, session.UserId, result, now, ct);
        else if (route is "acceptable_request_list" or "search_request" or "commit_rescue_result")
            result["human_rescue_board"] = new JsonObject
            {
                ["daily_limit"] = DailyRewardLimit,
                ["daily_remaining"] = await RescueRewardRemainingAsync(c, t, session.UserId, npc: false, now, ct)
            };
        if (route == "commit_rescue_result")
            ProjectProfile(result, result["user_rescue_status"]!.AsObject());
        NormalizeLegacyEquipmentParameters(result);
        NormalizeRescueDeckAutoSettings(result);
        if (!readOnly)
            await PostgresPlayerOperationStore.CompleteAsync(c, t, session.UserId, "rescue/" + route, operationId!, fingerprint, result.ToJsonString(), now, ct);
        await t.CommitAsync(ct);
        return result;
    }

    /// <summary>
    /// Projects the persisted requester list and the one accepted request that
    /// the native preload cache uses to restore an interrupted rescue battle.
    /// This is read-only and intentionally keeps exploration/artifact fields
    /// empty until their native settlement contract is recovered.
    /// </summary>
    internal async Task<JsonObject> BuildStartupProjectionAsync(long user, CancellationToken ct)
    {
        if (!postgresEnabled)
            return new JsonObject
            {
                ["user_rescue_requests"] = new JsonArray(),
                ["suspended_rescue_accept_info"] = null
            };

        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        var now = (services?.GetService<TimeProvider>() ?? TimeProvider.System).GetUtcNow();
        if (NpcEnabled)
        {
            await PostgresPlayerAssetLock.AcquireAsync(connection, transaction, user, ct);
            await ReleaseExpiredNpcAsync(connection, transaction, user, now, ct);
        }
        var list = await RequestListAsync(connection, transaction, user, compatibilityEnabled, now, ct, ruinRescueEnabled);
        var current = await FindCurrentAcceptedAsync(connection, transaction, user, now, ct);
        JsonObject? suspended = null;
        if (current is not null)
        {
            var detail = await DetailResponseAsync(connection, transaction, current, ct);
            // Native UserRescueAcceptStatusResponseData extends the full request
            // and overwrites its identity from these two accepted-request fields.
            // Omitting either restores a zero identity after login.
            var status = detail["rescue_request"]!.DeepClone().AsObject();
            status["request_user_id"] = current.RequesterUserId.ToString(CultureInfo.InvariantCulture);
            status["request_auth_id"] = current.AuthId.ToString(CultureInfo.InvariantCulture);
            status["deck_info"] = new JsonObject { ["decks"] = detail["decks"]!.DeepClone() };
            suspended = new JsonObject
            {
                ["request_user_info"] = detail["request_user_info"]?.DeepClone(),
                ["user_rescue_accept_status"] = status,
                ["request_info"] = detail["request_info"]?.DeepClone(),
                ["request_user_units"] = detail["request_user_units"]?.DeepClone() ?? new JsonArray(),
                ["request_user_equipments"] = detail["request_user_equipments"]?.DeepClone() ?? new JsonArray(),
                ["request_user_raid_pieces"] = detail["request_user_raid_pieces"]?.DeepClone() ?? new JsonArray(),
                ["request_user_artifact_modules"] = detail["request_user_artifact_modules"]?.DeepClone() ?? new JsonArray(),
                ["decks"] = detail["decks"]?.DeepClone() ?? new JsonArray()
            };
        }
        if (suspended is not null)
        {
            NormalizeLegacyEquipmentParameters(suspended);
            NormalizeRescueDeckAutoSettings(suspended);
        }
        if (NpcEnabled && suspended is not null)
            await ProjectNpcUiAsync(connection, transaction, user, suspended, now, ct);
        await transaction.CommitAsync(ct);
        return new JsonObject
        {
            ["user_rescue_requests"] = list["user_rescue_requests"]?.DeepClone() ?? new JsonArray(),
            ["suspended_rescue_accept_info"] = suspended
        };
    }

    private static JsonObject ExecuteInMemory(string route, JsonObject body) => route switch
    {
        "request_list" when body.Count == 0 => new JsonObject { ["user_rescue_request_records"] = new JsonArray(), ["rescue_requests"] = new JsonArray(), ["user_rescue_requests"] = new JsonArray() },
        "request_list" => throw Error("invalid_rescue_request_list_body", "The rescue request list body must be empty."),
        "acceptable_request_list" => InMemoryAcceptable(body),
        "search_request" => InMemorySearch(body),
        "accepted_request_detail" => throw Error("rescue_accepted_request_detail_not_captured", "Accepted rescue detail semantics are not recovered locally."),
        "mercenary_list_for_accept" when body.Count == 0 => new JsonObject { ["mercenaries"] = new JsonArray() },
        "mercenary_list_for_accept" => throw Error("invalid_rescue_mercenary_list_body", "The rescue mercenary list request body must be empty."),
        "request_result_list" => InMemoryResultList(body),
        "requested_request_detail" => InMemoryRequestedDetail(body),
        "cancel_accept" when body.Count == 0 => new JsonObject(),
        "cancel_accept" => throw Error("invalid_rescue_cancel_accept_body", "The rescue cancel-accept body must be empty."),
        _ => throw Error("rescue_storage_unavailable", "救援持久化流程需要 PostgreSQL 存储。")
    };

    private static JsonObject InMemoryAcceptable(JsonObject body)
    {
        RequireAcceptableBody(body);
        return new JsonObject { ["rescue_requests"] = new JsonArray(), ["request_user_infos"] = new JsonArray() };
    }

    private static JsonObject InMemorySearch(JsonObject body)
    {
        if (body.Count != 1 || body["rescue_code"] is not JsonValue value || !value.TryGetValue<string>(out var code) || string.IsNullOrWhiteSpace(code))
            throw Error("invalid_rescue_search_request_body", "The rescue search request must contain one non-empty rescue_code.");
        return new JsonObject { ["rescue_requests"] = new JsonArray(), ["request_user_infos"] = new JsonArray() };
    }

    private static JsonObject InMemoryResultList(JsonObject body)
    {
        if (body["auth_id"] is not JsonValue value || !(value.TryGetValue<int>(out var id) && id >= 0 || value.TryGetValue<string>(out var raw) && int.TryParse(raw, out id) && id >= 0))
            throw Error("invalid_rescue_request_result_list_body", "The rescue result request must contain a non-negative auth_id.");
        return new JsonObject { ["is_deleted_result"] = "0", ["rescue_results"] = new JsonArray(), ["accept_user_infos"] = new JsonArray(), ["user_friend_info"] = RescueFriendInfo(), ["user_rescue_request_records"] = new JsonArray(), ["rescue_requests"] = new JsonArray(), ["user_rescue_requests"] = new JsonArray() };
    }

    private static JsonObject InMemoryRequestedDetail(JsonObject body)
    {
        if (body["auth_ids"] is not JsonArray ids || ids.Any(item => !TryLong(item, out _)))
            throw Error("invalid_requested_request_detail_body", "The requested rescue detail must contain a non-negative auth_ids array.");
        return new JsonObject { ["rescue_requests"] = new JsonArray() };
    }

    internal static async Task<JsonObject> RequestListAsync(NpgsqlConnection c, NpgsqlTransaction t, long user,
        bool includeCompatibility, DateTimeOffset now, CancellationToken ct, bool includeRuin = false)
    {
        // Native order panels render every returned row. Canceled requests remain
        // in the separate attempt history, but are no longer current orders.
        var rows = await QueryRequestsAsync(c, t, "requester_user_id=@user AND status<>5 AND (@include_ruin OR target_battle_category<>3) AND NOT " + RescueRequestExpiry.Expired,
            [("user", user), ("include_ruin", includeRuin), ..RescueRequestExpiry.Parameters(now)], ct);
        return new JsonObject { ["user_rescue_request_records"] = await RequestRecordsAsync(c, t, user, includeCompatibility, ct, includeRuin), ["rescue_requests"] = rows, ["user_rescue_requests"] = rows.DeepClone() };
    }

    private static async Task<JsonArray> RequestRecordsAsync(NpgsqlConnection c, NpgsqlTransaction t, long user,
        bool includeCompatibility, CancellationToken ct, bool includeRuin = false)
    {
        var records = new SortedDictionary<int, (long Count, DateTimeOffset Last)>();
        await using var command = new NpgsqlCommand(
            "SELECT target_event_id,target_battle_category,target_battle_id,target_battle_level,request_count,last_created_at " +
            "FROM player_rescue_request_stats WHERE requester_user_id=@user;", c, t);
        command.Parameters.AddWithValue("user", user);
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            foreach (var setting in NativeRescueRequestSettingCatalog.Instance.PublishedSettings(includeCompatibility, includeRuin).Where(setting =>
                         setting.Matches(reader.GetInt32(0), reader.GetInt32(1), reader.GetInt32(2), reader.GetInt32(3))))
            {
                var count = reader.GetInt64(4);
                var last = reader.GetFieldValue<DateTimeOffset>(5);
                if (records.TryGetValue(setting.Id, out var previous))
                {
                    count = checked(count + previous.Count);
                    if (previous.Last > last) last = previous.Last;
                }
                records[setting.Id] = (count, last);
            }
        }
        return new JsonArray(records.Select(record => (JsonNode)new JsonObject
        {
            ["rescue_request_setting_id"] = record.Key.ToString(CultureInfo.InvariantCulture),
            ["requested_count"] = record.Value.Count.ToString(CultureInfo.InvariantCulture),
            ["last_requested_time"] = ProtocolTime.Format(record.Value.Last)
        }).ToArray());
    }

    private static JsonNode? RequestRecord(JsonArray records, JsonObject request, bool includeCompatibility, bool includeRuin = false) =>
        records.FirstOrDefault(record => NativeRescueRequestSettingCatalog.Instance.TryGetPublished(includeCompatibility, Number(record!.AsObject(), "rescue_request_setting_id"), out var setting, includeRuin) &&
            setting!.Matches(Number(request, "target_event_id"), Number(request, "target_battle_category"),
                Number(request, "target_battle_id"), Number(request, "target_battle_level")))?.DeepClone();

    private async Task<JsonObject> AcceptableListAsync(NpgsqlConnection c, NpgsqlTransaction t, long user,
        JsonObject body, bool includeCompatibility, DateTimeOffset now, CancellationToken ct, bool supportsRuinRescue)
    {
        RequireAcceptableBody(body);
        var eventId = Number(body, "target_event_id"); var category = Number(body, "target_battle_category");
        var includeRuin = ruinRescueEnabled && supportsRuinRescue;
        if (category == 3 && !includeRuin)
            return new JsonObject { ["rescue_requests"] = new JsonArray(), ["request_user_infos"] = new JsonArray() };
        if (category == 3)
            eventId = NativeRescueRequestSettingCatalog.Instance.ResolveRuinDiscoveryEventId(eventId);
        var filter = body["filter_condition"]!.AsObject();
        var settingIds = filter["rescue_request_setting_ids"]!.AsArray().Select(item => item!.GetValue<int>()).ToArray();
        if (settingIds.Length > NativeRescueRequestSettingCatalog.Instance.PublishedSettings(includeCompatibility, includeRuin).Count())
            throw Error("invalid_rescue_acceptable_request_list_body", "救援目标筛选参数不正确。");
        var settings = settingIds.Distinct().Select(id => NativeRescueRequestSettingCatalog.Instance.TryGetPublished(includeCompatibility, id, out var row, includeRuin)
            ? row! : throw Error("invalid_rescue_acceptable_request_list_body", "救援目标筛选编号无效。")).ToArray();
        settings = settings.Where(row => row.EventId == eventId && row.BattleCategory == category).ToArray();
        var activeTargets = await ActiveCompatibilityBattleIdsAsync(ct);
        var publicTypes = filter["public_types"]!.AsArray().Select(item => item!.GetValue<int>()).Distinct().ToArray();
        // Native197 Setting.FilterApiRequestJsonData forces [2] for ruin battle
        // type4, regardless of the public filter. Treat that legacy default as
        // all visible ruin commissions; VisibleRequestPredicate still requires
        // friendship for private requests and excludes blocked relationships.
        if (category == 3 && publicTypes.SequenceEqual(new[] { 2 })) publicTypes = [1, 2];
        // The default board selects the current ordinary event. Native list
        // items render and open each row's own category/target, so include the
        // published ruins here without requiring an event switch or a code.
        var boardRuins = NativeRescueRequestSettingCatalog.Instance.PublishedSettings(includeCompatibility, includeRuin)
            .Where(row => includeRuin && row.BattleCategory == 3 &&
                services!.GetRequiredService<RecoveredRuinExplorationCatalog>().IsDeep(row.BattleId, row.LevelMin) &&
                services!.GetRequiredService<RecoveredRuinExplorationCatalog>().IsDeep(row.BattleId, row.LevelMax)).ToArray();
        var rows = await QueryRequestsAsync(c, t,
            "(requester_user_id<>@user OR npc_user_id IS NOT NULL) AND " + NpcAvailablePredicate + " AND ((target_event_id=@event AND target_battle_category=@category " +
            "AND (@category<>3 OR EXISTS (SELECT 1 FROM unnest(@ruin_events,@ruin_battles,@ruin_mins,@ruin_maxes) " +
            "AS ruin(event,battle,min_level,max_level) WHERE target_event_id=ruin.event AND target_battle_id=ruin.battle " +
            "AND target_battle_level BETWEEN ruin.min_level AND ruin.max_level)) " +
            "AND (CASE WHEN public_type=0 THEN 1 ELSE public_type END)=ANY(@public_types) " +
            "AND (@no_setting_filter OR EXISTS (SELECT 1 FROM unnest(@setting_battles,@setting_mins,@setting_maxes) " +
            "AS setting(battle,min_level,max_level) WHERE target_battle_id=setting.battle " +
            "AND (@category=1 OR target_battle_level BETWEEN setting.min_level AND setting.max_level)))) " +
            "OR (@board_ruins AND target_battle_category=3 AND public_type IN (0,1,2) " +
            "AND EXISTS (SELECT 1 FROM unnest(@ruin_events,@ruin_battles,@ruin_mins,@ruin_maxes) " +
            "AS ruin(event,battle,min_level,max_level) WHERE target_event_id=ruin.event AND target_battle_id=ruin.battle " +
            "AND target_battle_level BETWEEN ruin.min_level AND ruin.max_level))) AND NOT " + RescueRequestExpiry.Expired +
            " AND " + VisibleRequestPredicate + CompatibilityVisibilityPredicate,
            [("user", user), ("event", eventId), ("category", category), ("public_types", publicTypes),
                ("board_ruins", includeRuin && category == 1), ("ruin_events", boardRuins.Select(row => row.EventId).ToArray()),
                ("ruin_battles", boardRuins.Select(row => row.BattleId).ToArray()), ("ruin_mins", boardRuins.Select(row => row.LevelMin).ToArray()),
                ("ruin_maxes", boardRuins.Select(row => row.LevelMax).ToArray()),
                ("no_setting_filter", settingIds.Length == 0), ("setting_battles", settings.Select(row => row.BattleId).ToArray()),
                ("setting_mins", settings.Select(row => row.LevelMin).ToArray()), ("setting_maxes", settings.Select(row => row.LevelMax).ToArray()),
                ("local_battles", CompatibilityBattleIds), ("active_local_battles", activeTargets),
                ("npc_enabled", NpcEnabled), ("npc_now", now), ..RescueRequestExpiry.Parameters(now)], ct);
        return new JsonObject { ["rescue_requests"] = rows, ["request_user_infos"] = RequestUserInfos(rows) };
    }

    private async Task<JsonObject> SearchAsync(NpgsqlConnection c, NpgsqlTransaction t, long user, JsonObject body, DateTimeOffset now, CancellationToken ct, bool supportsRuinRescue)
    {
        if (body.Count != 1 || body["rescue_code"] is not JsonValue value || !value.TryGetValue<string>(out var code) || string.IsNullOrWhiteSpace(code)) throw Error("invalid_rescue_search_request_body", "The rescue search request must contain one non-empty rescue_code.");
        var rows = await QueryRequestsAsync(c, t, "(rescue_code=@code OR native_rescue_code=@code) AND (@include_ruin OR target_battle_category<>3) AND " + NpcAvailablePredicate + " AND (requester_user_id<>@user OR npc_user_id IS NOT NULL) AND NOT " + RescueRequestExpiry.Expired + " AND " + VisibleRequestPredicate + CompatibilityVisibilityPredicate,
            [("code", code.Trim()), ("include_ruin", ruinRescueEnabled && supportsRuinRescue), ("user", user), ("local_battles", CompatibilityBattleIds),
                ("active_local_battles", await ActiveCompatibilityBattleIdsAsync(ct)), ("npc_enabled", NpcEnabled), ("npc_now", now), ..RescueRequestExpiry.Parameters(now)], ct);
        rows = new JsonArray(rows.OfType<JsonObject>().Where(row => Number(row, "target_battle_category") != 3 ||
            services!.GetRequiredService<RecoveredRuinExplorationCatalog>().IsDeep(
                Number(row, "target_battle_id"), Number(row, "target_battle_level")))
            .Select(row => row.DeepClone()).ToArray());
        return new JsonObject { ["rescue_requests"] = rows, ["request_user_infos"] = RequestUserInfos(rows) };
    }

    private async Task<JsonObject> PostAsync(NpgsqlConnection c, NpgsqlTransaction t, long user, JsonObject body, DateTimeOffset now, CancellationToken ct)
    {
        var category = NumberOrDefault(body, "target_battle_category", 0); var battleId = NumberOrDefault(body, "target_battle_id", 0); var level = NumberOrDefault(body, "target_battle_level", 1); var eventId = NumberOrDefault(body, "target_event_id", 0); var publicType = NumberOrDefault(body, "public_type", 1); var rescueType = NumberOrDefault(body, "rescue_battle_type", 2);
        if (category <= 0 || battleId <= 0 || level < 0 || category != 1 && level == 0 || eventId < 0 || publicType is not (0 or 1 or 2) || rescueType is < 0 or > 2)
            throw Error("invalid_rescue_post_request_body", "救援目标不正确。");
        RequireSupportedBattleCategory(category);
        if (category == 3) return await PostRuinAsync(c, t, user, body, now, ct);
        if (category != 1)
            throw Error("rescue_target_unavailable", "只能发布当前普通活动尚未通关的极难关卡。");
        if (category == 1)
        {
            if (!NativeRescueRequestSettingCatalog.Instance.TryResolvePublishedTarget(compatibilityEnabled,
                    category, battleId, level, out var setting))
                throw Error("rescue_target_not_recovered", "该普通活动关卡没有匹配的采配目标目录。");
            if (eventId != 0 && setting!.EventId != eventId)
                throw Error("rescue_target_unavailable", "这个活动采配目标尚未开放。");
            eventId = setting!.EventId;
        }
        var deployment = await RequireRequesterTargetAsync(c, t, user, eventId, battleId, ct);
        {
            var requester = await PostgresPlayerStore.ReadInTransactionAsync(c, t, user, ct);
            if (requester is null || requester.IntroductionCheckpoint < TutorialProgression.CompatibilityInitialCheckpoint)
                throw Error("rescue_target_locked", "请先完成新手引导，再发布活动采配委托。");
            // Ordinary stage identity has no level; use one canonical value for
            // request history and the once-per-stage helper reward ledger.
            level = 0;
            if (Convert.ToBoolean(await ScalarAsync(c, t,
                    "SELECT EXISTS(SELECT 1 FROM requester_rescue_entitlements WHERE requester_user_id=@user AND deployment_id=@deployment " +
                    "AND target_battle_category=1 AND target_battle_id=@battle AND target_battle_level=0) OR " +
                    "EXISTS(SELECT 1 FROM player_rescue_requests WHERE requester_user_id=@user AND requester_deployment_id=@deployment " +
                    "AND target_battle_category=1 AND target_battle_id=@battle AND status=3);", ct,
                    ("user", user), ("deployment", deployment), ("battle", battleId)), CultureInfo.InvariantCulture))
                throw Error("rescue_request_already_succeeded", "这个活动期间的关卡委托已经成功，不能再次发布。");
            if (Convert.ToBoolean(await ScalarAsync(c, t,
                    "SELECT EXISTS(SELECT 1 FROM player_rescue_requests WHERE requester_user_id=@user " +
                    "AND target_battle_category=1 AND target_battle_id=@battle AND status IN (0,1,2) AND NOT " + RescueRequestExpiry.Expired + ");",
                    ct, [("user", user), ("battle", battleId), ..RescueRequestExpiry.Parameters(now)]), CultureInfo.InvariantCulture))
                throw Error("rescue_request_in_progress", "这个关卡已有委托，请先完成或取消后再发布。");
        }
        var snapshot = await CaptureRequesterAsync(c, t, user, ct);
        if (category == 2) await CaptureRaidAsync(c, t, user, battleId, level, snapshot, ct);
        var authId = await InsertHumanRescueRequestAsync(c, t, StringValue(body["rescue_code"]), user, deployment,
            eventId, category, battleId, level, publicType, rescueType, snapshot, now, ct);
        var request = (await ReadRequestAsync(c, t, authId, ct))!;
        return new JsonObject { ["auth_id"] = request["auth_id"]!.DeepClone(), ["rescue_code"] = request["rescue_code"]!.DeepClone(), ["status"] = request["status"]!.DeepClone(),
            ["user_rescue_request_record"] = RequestRecord(await RequestRecordsAsync(c, t, user, compatibilityEnabled, ct, ruinRescueEnabled), request, compatibilityEnabled, ruinRescueEnabled),
            ["rescue_request"] = request, ["user_rescue_request"] = request.DeepClone() };
    }

    private static async Task<long> InsertHumanRescueRequestAsync(NpgsqlConnection c, NpgsqlTransaction t, string? suppliedCode,
        long user, Guid? deployment, int eventId, int category, int battleId, int level, int publicType, int rescueType,
        JsonObject snapshot, DateTimeOffset now, CancellationToken ct)
    {
        suppliedCode = suppliedCode?.Trim();
        if (string.IsNullOrWhiteSpace(suppliedCode)) suppliedCode = null;
        if (suppliedCode?.Length > 64) throw Error("invalid_rescue_post_request_body", "救援码过长。");
        object? authId = null;
        for (var attempt = 0; attempt < 16 && authId is null; attempt++)
        {
            var code = suppliedCode ?? GenerateNativeRescueCode();
            // Compatible originals reserve the same unique namespace as aliases.
            // Legacy/custom originals stay searchable without changing their identity.
            var nativeCode = IsNativeRescueCode(code) ? code : GenerateNativeRescueCode();
            await using (var command = new NpgsqlCommand("INSERT INTO player_rescue_requests(rescue_code,native_rescue_code,requester_user_id,requester_deployment_id,target_event_id,target_battle_category,target_battle_id,target_battle_level,public_type,rescue_battle_type,status,requester_snapshot,created_at,updated_at) VALUES(@code,@native_code,@user,@deployment,@event,@category,@battle,@level,@public,@type,0,@snapshot,@now,@now) ON CONFLICT DO NOTHING RETURNING auth_id;", c, t))
            {
                Bind(command, [("code", code), ("native_code", nativeCode), ("user", user), ("event", eventId),
                    ("category", category), ("battle", battleId), ("level", level), ("public", publicType),
                    ("type", rescueType), ("snapshot", Jsonb(snapshot)), ("now", now)]);
                command.Parameters.Add("deployment", NpgsqlDbType.Uuid).Value = deployment.HasValue ? (object)deployment.Value : DBNull.Value;
                authId = await command.ExecuteScalarAsync(ct);
            }
            if (authId is null && suppliedCode is not null && (IsNativeRescueCode(suppliedCode) || Convert.ToBoolean(await ScalarAsync(c, t,
                    "SELECT EXISTS(SELECT 1 FROM player_rescue_requests WHERE rescue_code=@code);", ct, ("code", suppliedCode)), CultureInfo.InvariantCulture)))
                throw Error("rescue_code_unavailable", "这个救援码已被使用，请更换后重试。");
        }
        if (authId is null) throw Error("rescue_code_unavailable", "救援码暂时无法分配，请稍后重试。");
        return Convert.ToInt64(authId, CultureInfo.InvariantCulture);
    }

    private async Task<JsonObject> SosAsync(NpgsqlConnection c, NpgsqlTransaction t, long user, JsonObject body, DateTimeOffset now, CancellationToken ct, bool supportsRuinRescue)
    {
        if (body.Count != 1 || body["auth_ids"] is not JsonArray ids || ids.Count is 0 or > 100 ||
            ids.Any(item => !TryLong(item, out var id) || id <= 0))
            throw Error("invalid_rescue_sos_body", "重新发布救援需要有效的请求编号列表。");
        var reset = new DateTimeOffset(GameBusinessCalendar.GetBusinessDate(now).ToDateTime(TimeOnly.MinValue),
            ProtocolTime.JapanOffset).Add(GameBusinessCalendar.DailyResetOffset).ToUniversalTime();
        if (Convert.ToBoolean(await ScalarAsync(c, t,
                "SELECT EXISTS(SELECT 1 FROM player_operations WHERE user_id=@user AND route='rescue/sos' " +
                "AND state='completed' AND created_at>=@reset AND created_at<@next_reset);", ct,
                ("user", user), ("reset", reset), ("next_reset", reset.AddDays(1))), CultureInfo.InvariantCulture))
            throw Error("rescue_sos_daily_limit", "今天已经重新发布过救援，请在每日重置后再试。");
        var authIds = ids.Select(item => { TryLong(item, out var id); return id; }).Distinct().Order().ToArray();
        foreach (var authId in authIds)
        {
            var row = await ReadRequestRecordAsync(c, t, authId, true, ct) ?? throw Error("rescue_request_missing", "救援请求不存在。");
            if (row.RequesterUserId != user) throw Error("rescue_not_owner", "无权重新发布该救援请求。");
            if (row.IsExpired(now)) throw ExpiredRequest();
            if (row.Status != 0) throw Error("rescue_request_unavailable", "该救援请求当前不能重新发布。");
            var createdToday = (bool)(await ScalarAsync(c, t,
                "SELECT created_at >= @reset FROM player_rescue_requests WHERE auth_id=@auth;", ct, ("auth", authId), ("reset", reset))
                ?? throw Error("rescue_request_missing", "救援请求不存在。"));
            if (createdToday)
                throw Error("rescue_sos_not_available_yet", "请在发出请求的翌日午前5点后重新呼援。");
            var snapshot = await CaptureRequesterAsync(c, t, user, ct);
            var target = (await ReadRequestAsync(c, t, authId, ct))!;
            RequireRuinRescueClient(supportsRuinRescue, Number(target, "target_battle_category"));
            RequireSupportedBattleCategory(Number(target, "target_battle_category"));
            await RequireCompatibilityRequestAsync(target, ct);
            if (Number(target, "target_battle_category") == 3)
                await CaptureRuinRequesterAsync(c, t, user, Number(target, "target_battle_id"),
                    Number(target, "target_battle_level"), snapshot, now, ct);
            if (Number(target, "target_battle_category") == 2)
                await CaptureRaidAsync(c, t, user, Number(target, "target_battle_id"), Number(target, "target_battle_level"), snapshot, ct);
            await ExecuteAsync(c, t,
                "UPDATE player_rescue_requests SET requester_snapshot=@snapshot || jsonb_build_object('sos_count'," +
                "COALESCE((requester_snapshot->>'sos_count')::integer,0)+1,'last_sos_time',@sos_time::text),updated_at=@now WHERE auth_id=@auth;",
                ct, ("snapshot", Jsonb(snapshot)), ("sos_time", ProtocolTime.Format(now)), ("now", now), ("auth", authId));
        }
        return await RequestListAsync(c, t, user, compatibilityEnabled, now, ct, ruinRescueEnabled);
    }

    private async Task<JsonObject> AcceptAsync(NpgsqlConnection c, NpgsqlTransaction t, long user, JsonObject body, DateTimeOffset now, CancellationToken ct, bool supportsRuinRescue)
    {
        var row = await FindRequestAsync(c, t, body, forUpdate: true, ct) ?? throw Error("rescue_request_missing", "救援请求不存在或已结束。");
        RequireRuinRescueClient(supportsRuinRescue, await ReadSupportedBattleCategoryAsync(c, t, row.AuthId, ct));
        if (IsNpcRequester(row.RequesterUserId))
        {
            await PrepareNpcAcceptAsync(c, t, row.AuthId, now, ct);
            row = (await FindRequestAsync(c, t, body, forUpdate: true, ct))!;
        }
        if (row.RequesterUserId == user) throw Error("rescue_self_accept", "不能接受自己的救援请求。");
        if (row.IsExpired(now)) throw ExpiredRequest();
        if (row.Status != 0) throw Error("rescue_request_unavailable", "救援请求已被其他玩家接受。");
        await ReadSupportedBattleCategoryAsync(c, t, row.AuthId, ct);
        await RequireCompatibilityRequestAsync((await ReadRequestAsync(c, t, row.AuthId, ct))!, ct);
        await RequireVisibleAsync(c, t, row, user, ct);
        if (await FindCurrentAcceptedAsync(c, t, user, now, ct) is not null)
            throw Error("rescue_accept_in_progress", "请先完成或取消当前接受的救援请求。");
        var requesterSnapshot = await ReadRequesterSnapshotAsync(c, t, row.AuthId, ct);
        var state = new JsonObject { ["decks"] = requesterSnapshot["decks"]!.DeepClone(),
            ["kaleidoscope"] = requesterSnapshot["kaleidoscope"]?.DeepClone(), ["committed_infos"] = new JsonArray() };
        await ExecuteAsync(c, t, "UPDATE player_rescue_requests SET status=1,accepted_user_id=@user,accepted_at=@now,acceptor_snapshot=@snapshot,updated_at=@now WHERE auth_id=@auth;", ct, ("user", user), ("now", now), ("snapshot", Jsonb(state)), ("auth", row.AuthId));
        return await DetailResponseAsync(c, t, row, ct);
    }

    private static async Task<JsonObject> DetailAsync(NpgsqlConnection c, NpgsqlTransaction t, long user, JsonObject body, DateTimeOffset now, CancellationToken ct)
    {
        var row = await FindRequestAsync(c, t, body, false, ct);
        if (row is null || row.AcceptedUserId != user) throw Error("rescue_accepted_request_detail_not_captured", "救援详情不存在。");
        if (row.IsExpired(now)) throw ExpiredRequest();
        return await DetailResponseAsync(c, t, row, ct);
    }

    private async Task<JsonObject> MercenaryListAsync(NpgsqlConnection c, NpgsqlTransaction t, long user, JsonObject body, DateTimeOffset now, CancellationToken ct)
    {
        if (body.Count != 0) throw Error("invalid_rescue_mercenary_list_body", "The rescue mercenary list request body must be empty.");
        var row = await FindCurrentAcceptedAsync(c, t, user, now, ct);
        if (row is null || row.AcceptedUserId != user || row.RewardCommitted || row.Status is not (1 or 2 or 4))
            return new JsonObject { ["mercenaries"] = new JsonArray() };
        var snapshot = await ReadRequesterSnapshotAsync(c, t, row.AuthId, ct);
        if (row.Status == 4 && snapshot["ruin_info"] is not JsonObject)
            return new JsonObject { ["mercenaries"] = new JsonArray() };
        if (row.Status is 1 or 4 && snapshot["ruin_info"] is JsonObject)
            await RefreshRuinRescueMercenariesAsync(c, t, row, snapshot, now, ct);
        return new JsonObject { ["mercenaries"] = snapshot["mercenaries"]?.DeepClone() ?? new JsonArray() };
    }

    private async Task<JsonObject> SaveRaidKaleidoscopeAsync(NpgsqlConnection c, NpgsqlTransaction t, long user, JsonObject body, DateTimeOffset now, CancellationToken ct)
    {
        if (body["piece_auth_ids"] is not JsonArray ids || ids.Any(item => !TryLong(item, out var id) || id <= 0))
            throw Error("invalid_rescue_kaleidoscope_body", "The rescue kaleidoscope request must contain piece_auth_ids.");
        var row = await ResolveAcceptedAsync(c, t, user, body, now, ct) ?? throw Error("rescue_request_missing", "没有正在接受的代行请求。");
        if (row.AcceptedUserId != user || row.Status != 1) throw Error("rescue_kaleidoscope_unavailable", "当前代行镜阵不可更改。");
        var selected = ids.Select(item => { TryLong(item, out var id); return id; }).Distinct().ToArray();
        var snapshot = await ReadRequesterSnapshotAsync(c, t, row.AuthId, ct);
        var pieces = snapshot["raid_pieces"] as JsonArray ?? new JsonArray();
        var owned = pieces.OfType<JsonObject>().ToDictionary(piece => LongNumber(piece, "auth_id"));
        if (selected.Length != ids.Count || selected.Any(id => !owned.ContainsKey(id)))
            throw Error("rescue_kaleidoscope_piece_unavailable", "代行镜阵只能使用请求者快照中的结晶，且不能重复装备。");
        if (snapshot["raid_info"] is not JsonObject raid) throw Error("rescue_raid_snapshot_unavailable", "该请求没有调伏战快照，请重新发布。");
        var info = ProjectRaidKaleidoscope(Number(raid, "raid_id"), selected.Select(id => owned[id]).ToArray());
        await ExecuteAsync(c, t, "UPDATE player_rescue_requests SET acceptor_snapshot=jsonb_set(COALESCE(acceptor_snapshot,'{}'::jsonb),'{kaleidoscope}',@value),updated_at=@now WHERE auth_id=@auth;", ct, ("value", Jsonb(info)), ("now", now), ("auth", row.AuthId));
        var projectedPieces = pieces.DeepClone().AsArray();
        foreach (var piece in projectedPieces.OfType<JsonObject>())
            piece["is_in_kaleidoscope"] = selected.Contains(LongNumber(piece, "auth_id")) ? "1" : "0";
        return new JsonObject { ["exit_status"] = "0", ["kaleidoscope_info"] = info, ["request_user_raid_pieces"] = projectedPieces };
    }

    private static async Task<JsonObject> BattleStartOngoingAsync(NpgsqlConnection c, NpgsqlTransaction t, long user, JsonObject body, DateTimeOffset now, CancellationToken ct)
    {
        var row = await ResolveAcceptedAsync(c, t, user, body, now, ct) ?? throw Error("rescue_request_missing", "没有待进行的救援战斗。");
        if (row.AcceptedUserId != user || row.Status is not (1 or 2)) throw Error("rescue_battle_unavailable", "救援持续战斗当前不可开始。");
        if (row.PastPostingDeadline(now)) throw ExpiredRequest();
        await ReadSupportedBattleCategoryAsync(c, t, row.AuthId, ct);
        var phase = Number(body, "phase_no"); var deckId = Number(body, "deck_id");
        var snapshot = await ReadRequesterSnapshotAsync(c, t, row.AuthId, ct);
        var state = await ReadAcceptorSnapshotAsync(c, t, row.AuthId, ct);
        if (snapshot["raid_info"] is not JsonObject raid || raid["phases"] is not JsonArray phases)
            throw Error("rescue_raid_snapshot_unavailable", "该请求没有调伏战快照，请重新发布。");
        if (state["active_attempt"] is not null) throw Error("rescue_battle_running", "请先结算当前代行队伍。");
        var commits = state["committed_infos"] as JsonArray ?? new JsonArray();
        var expectedPhase = NumberOrDefault(state, "phase_no", 1);
        if (phase != expectedPhase || phases.OfType<JsonObject>().SingleOrDefault(p => Number(p, "phase_no") == phase) is not { } phaseInfo)
            throw Error("invalid_rescue_phase", "代行战局与当前进度不一致。");
        var deck = (state["decks"] as JsonArray)?.OfType<JsonObject>().SingleOrDefault(d => Number(d, "deck_id") == deckId);
        if (deck?["positions"] is not JsonArray positions || positions.Count == 0 || commits.OfType<JsonObject>().Any(p => Number(p, "deck_id") == deckId))
            throw Error("rescue_borrowed_deck_unavailable", "该代行队伍为空或已经出战。");
        var hp = state["remaining_boss_hp"] is null ? LongNumber(phaseInfo, "hp") : LongNumber(state, "remaining_boss_hp");
        state["active_deck_id"] = deckId;
        state["active_attempt"] = new JsonObject { ["phase_no"] = phase, ["deck_id"] = deckId, ["remaining_boss_hp"] = hp };
        await ExecuteAsync(c, t, "UPDATE player_rescue_requests SET status=2,acceptor_snapshot=@state,updated_at=@now WHERE auth_id=@auth;", ct, ("state", Jsonb(state)), ("now", now), ("auth", row.AuthId));
        return new JsonObject { ["remaining_boss_hp"] = hp.ToString(CultureInfo.InvariantCulture) };
    }

    private static async Task<JsonObject> BattleFinishOngoingAsync(NpgsqlConnection c, NpgsqlTransaction t, long user, JsonObject body, DateTimeOffset now, CancellationToken ct)
    {
        var row = await ResolveAcceptedAsync(c, t, user, body, now, ct) ?? throw Error("rescue_request_missing", "没有待进行的救援战斗。");
        if (row.AcceptedUserId != user || row.Status != 2) throw Error("rescue_battle_unavailable", "救援持续战斗当前不可结算。");
        await ReadSupportedBattleCategoryAsync(c, t, row.AuthId, ct);
        var result = Number(body, "battle_result_type"); if (result is not (1 or 2)) throw Error("invalid_rescue_result", "救援战斗结果不正确。");
        var state = await ReadAcceptorSnapshotAsync(c, t, row.AuthId, ct);
        if (state["active_attempt"] is not JsonObject attempt) throw Error("rescue_battle_not_active", "没有待结算的代行队伍。");
        var beforeHp = LongNumber(attempt, "remaining_boss_hp");
        if (body["boss_info"] is not JsonObject boss) throw Error("invalid_rescue_boss_info", "代行战斗需要首领状态。");
        var hp = LongNumber(boss, "hp");
        if (hp < 0 || hp > beforeHp || (result == 1 && hp != 0)) throw Error("invalid_rescue_boss_info", "首领生命值与战斗结果不一致。");
        var decks = state["decks"]!.AsArray();
        var deck = decks.OfType<JsonObject>().Single(d => Number(d, "deck_id") == Number(attempt, "deck_id"));
        var hasSurvivor = ValidateRescueUnits(body, deck);
        result = hp == 0 && hasSurvivor ? 1 : 2;
        // A mutual defeat cannot hand the next deck a boss that is already dead.
        if (hp == 0 && !hasSurvivor) hp = beforeHp;
        var commits = state["committed_infos"] as JsonArray ?? new JsonArray();
        var phase = Number(attempt, "phase_no");
        commits.Add(new JsonObject { ["no"] = (commits.Count + 1).ToString(CultureInfo.InvariantCulture), ["phase_no"] = phase.ToString(CultureInfo.InvariantCulture), ["deck_id"] = attempt["deck_id"]!.DeepClone(), ["result_type"] = result.ToString(CultureInfo.InvariantCulture), ["boss_hp"] = hp.ToString(CultureInfo.InvariantCulture) });
        state["committed_infos"] = commits; state.Remove("active_attempt");
        var snapshot = await ReadRequesterSnapshotAsync(c, t, row.AuthId, ct);
        var phases = snapshot["raid_info"]!["phases"]!.AsArray();
        var completed = result == 1 && phase == phases.Count;
        state["phase_no"] = result == 1 ? phase + 1 : phase;
        state["remaining_boss_hp"] = result == 1 && !completed ? phases.OfType<JsonObject>().Single(p => Number(p, "phase_no") == phase + 1)["hp"]!.DeepClone() : hp;
        await ExecuteAsync(c, t, "UPDATE player_rescue_requests SET status=@status,acceptor_snapshot=@state,result_json=@result,completed_at=CASE WHEN @complete THEN @now ELSE NULL END,updated_at=@now WHERE auth_id=@auth;", ct,
            ("status", completed ? 3 : 2), ("state", Jsonb(state)), ("result", Jsonb(body)), ("complete", completed), ("now", now), ("auth", row.AuthId));
        if (completed) await RecordHumanSuccessAsync(c, t, user, row.AuthId, now, ct);
        return new JsonObject();
    }

    private static async Task<JsonObject> RequestedDetailAsync(NpgsqlConnection c, NpgsqlTransaction t, long user, JsonObject body, DateTimeOffset now, CancellationToken ct)
    {
        if (body["auth_ids"] is not JsonArray ids || ids.Any(item => !TryLong(item, out _))) throw Error("invalid_requested_request_detail_body", "The requested rescue detail must contain a non-negative auth_ids array.");
        var requestedIds = ids.Select(item => { TryLong(item, out var id); return id; }).ToArray();
        var rows = await ReadRequestsAsync(c, t, requestedIds, ct, now);
        var result = new JsonArray();
        foreach (var id in requestedIds)
            if (rows.TryGetValue(id, out var row) && row["requester_user_id"]?.GetValue<string>() == user.ToString(CultureInfo.InvariantCulture))
                result.Add(row.DeepClone());
        return new JsonObject { ["rescue_requests"] = result };
    }

    private static async Task<JsonObject> ResultListAsync(NpgsqlConnection c, NpgsqlTransaction t, long user, JsonObject body,
        bool includeCompatibility, CancellationToken ct, bool includeRuin = false)
    {
        var authId = NumberOrDefault(body, "auth_id", 0); var rows = authId > 0 ? await QueryRequestsAsync(c, t, "auth_id=@auth AND (requester_user_id=@user OR accepted_user_id=@user)", [("auth", (long)authId), ("user", user)], ct) : new JsonArray();
        var achievements = new JsonArray();
        var helpers = new JsonArray();
        foreach (var request in rows.OfType<JsonObject>())
        {
            if (Number(request, "database_status") != 3) continue;
            await using var command = new NpgsqlCommand(
                "SELECT r.accepted_user_id,r.completed_at,r.acceptor_snapshot::text,p.user_rank,p.user_name,p.favorite_unit_id,p.is_favorite_unit_promotion " +
                "FROM player_rescue_requests r JOIN players p ON p.user_id=r.accepted_user_id WHERE r.auth_id=@auth;", c, t);
            command.Parameters.AddWithValue("auth", (long)Number(request, "auth_id"));
            await using var reader = await command.ExecuteReaderAsync(ct);
            if (!await reader.ReadAsync(ct)) continue;
            var snapshot = JsonNode.Parse(reader.GetString(2))!.AsObject();
            achievements.Add(new JsonObject
            {
                ["request_auth_id"] = request["auth_id"]!.DeepClone(), ["accept_user_id"] = reader.GetInt64(0).ToString(CultureInfo.InvariantCulture),
                ["achieved_time"] = ProtocolTime.Format(new DateTimeOffset(reader.GetDateTime(1), TimeSpan.Zero)),
                ["deck_info"] = new JsonObject { ["decks"] = ProjectRescueResultDecks(snapshot["decks"]!.AsArray()) }, ["kaleidoscope_info"] = snapshot["kaleidoscope"]?.DeepClone(),
                ["battle_info"] = new JsonObject { ["committed_infos"] = snapshot["committed_infos"]?.DeepClone() ?? new JsonArray(), ["request_user_rank"] = request["user_rank"]!.DeepClone() }
            });
            helpers.Add(new JsonObject
            {
                ["user_id"] = reader.GetInt64(0).ToString(CultureInfo.InvariantCulture), ["user_rank"] = reader.GetInt32(3).ToString(CultureInfo.InvariantCulture),
                ["user_name"] = reader.GetString(4), ["favorite_unit_id"] = reader.GetInt32(5).ToString(CultureInfo.InvariantCulture),
                ["is_view_promotion"] = reader.GetBoolean(6) ? "1" : "0"
            });
        }
        return new JsonObject { ["is_deleted_result"] = "0", ["rescue_results"] = achievements, ["accept_user_infos"] = helpers,
            ["user_friend_info"] = RescueFriendInfo(), ["user_rescue_request_records"] = await RequestRecordsAsync(c, t, user, includeCompatibility, ct, includeRuin), ["rescue_requests"] = rows, ["user_rescue_requests"] = rows.DeepClone() };
    }

    private static JsonObject RescueFriendInfo() => new()
    {
        // RescueResultListResponseData deserializes this object unconditionally
        // after a completed report. Keep the native string fields present even
        // when this local compatibility flow has no social counters to add.
        ["friend_num"] = "0",
        ["friend_requested_num"] = "0"
    };

    private static async Task<JsonObject> CancelAsync(NpgsqlConnection c, NpgsqlTransaction t, long user, JsonObject body, bool requester,
        DateTimeOffset now, bool includeCompatibility, CancellationToken ct, bool includeRuin = false)
    {
        var row = (requester ? await FindRequestAsync(c, t, body, true, ct) : await ResolveAcceptedAsync(c, t, user, body, now, ct))
            ?? throw Error("rescue_request_missing", "救援请求不存在。");
        if (!requester && await CancelNpcAsync(c, t, user, row, now, ct)) return new JsonObject();
        if (requester ? row.RequesterUserId != user : row.AcceptedUserId != user) throw Error("rescue_not_owner", "无权操作该救援请求。");
        if (requester ? row.Status is not (0 or 1) : row.Status is not (1 or 2 or 3 or 4) || row.RewardCommitted)
            throw Error("rescue_cancel_unavailable", "该救援请求当前不可取消。");
        var category = await ReadSupportedBattleCategoryAsync(c, t, row.AuthId, ct);
        if (category == 3 && row.Status == 3)
            throw Error("rescue_cancel_unavailable", "遗迹采配已经成功并开始探索，请提交战果领取报酬。");
        if (!requester && row.Status >= 2 && category is not (1 or 3))
            throw Error("rescue_cancel_unavailable", "该救援请求当前不可取消。");
        if (category == 3) await PostgresRuinExplorationStore.ReleaseRescueAsync(c, t, row.AuthId, now, ct);
        // The native home restart dialog also offers withdrawal after a win/loss
        // that has not been reported. Discard that attempt without granting rewards,
        // so neither startup nor the next acceptor restores its completed result.
        var sql = requester || row.PastPostingDeadline(now)
            ? "UPDATE player_rescue_requests SET status=5,updated_at=@now WHERE auth_id=@auth;"
            : "UPDATE player_rescue_requests SET status=0,accepted_user_id=NULL,accepted_at=NULL,acceptor_snapshot=NULL,battle_id=NULL,result_json=NULL,completed_at=NULL,updated_at=@now WHERE auth_id=@auth;";
        await ExecuteAsync(c, t, sql, ct, ("now", now), ("auth", row.AuthId));
        var request = (await ReadRequestAsync(c, t, row.AuthId, ct))!;
        if (!requester) return new JsonObject();
        var response = await RequestListAsync(c, t, user, includeCompatibility, now, ct, includeRuin);
        response["auth_id"] = request["auth_id"]!.DeepClone();
        response["status"] = request["status"]!.DeepClone();
        response["user_rescue_request_record"] = RequestRecord(response["user_rescue_request_records"]!.AsArray(), request, includeCompatibility, includeRuin);
        response["user_rescue_request"] = request;
        response["is_achieved_request"] = "0";
        return response;
    }

    private async Task<JsonObject> BattleStartAsync(NpgsqlConnection c, NpgsqlTransaction t, long user, JsonObject body, DateTimeOffset now, CancellationToken ct)
    {
        var row = await ResolveAcceptedAsync(c, t, user, body, now, ct) ?? throw Error("rescue_request_missing", "没有可开始的救援请求。");
        if (row.AcceptedUserId != user || row.Status is not (1 or 2)) throw Error("rescue_battle_unavailable", "救援请求当前不可开始。");
        var category = await ReadSupportedBattleCategoryAsync(c, t, row.AuthId, ct);
        if (row.Status == 2 && category is not (1 or 3)) throw Error("rescue_battle_unavailable", "救援请求当前不可开始。");
        var request = (await ReadRequestAsync(c, t, row.AuthId, ct))!;
        // An already accepted request keeps its frozen stage across a release
        // switch. New acceptance is gated, settlement/cancellation stay usable.
        // Native ExplorationRescueBattle clears the ordinary stage key and
        // serializes stage_id=0. The accepted request and its frozen snapshot
        // identify the ruin and floor; ordinary/raid targets remain exact.
        if (body.ContainsKey("stage_id") && Number(body, "stage_id") != Number(request, "target_battle_id") &&
            !(category == 3 && Number(body, "stage_id") == 0))
            throw Error("rescue_target_mismatch", "代行关卡与委托目标不一致。");
        if (body.ContainsKey("boss_level") || body.ContainsKey("phase") || body.ContainsKey("raid_id"))
            throw Error("rescue_raid_phase_contract_not_recovered", "调伏战代行的阶段战斗协议尚未恢复。");
        var snapshot = await ReadRequesterSnapshotAsync(c, t, row.AuthId, ct);
        if (category == 2 && snapshot["raid_info"] is null) throw Error("rescue_raid_snapshot_unavailable", "该请求没有调伏战快照，请重新发布。");
        var state = await ReadAcceptorSnapshotAsync(c, t, row.AuthId, ct);
        var decks = row.Status == 1 && body["decks"] is JsonArray input
            ? ProjectRescueDecks(DeckFlowService.BuildUserDecks(ExpeditionDeckPolicy.Parse(NormalizeRescueDecks(input))), snapshot)
            : state["decks"]!.DeepClone().AsArray();
        if (row.Status == 1 && body.ContainsKey("mercenary")) ApplyRescueMercenary(decks, body["mercenary"], snapshot);
        else RestoreRescueMercenary(decks, state["decks"]!.AsArray(), snapshot);
        state["decks"] = decks.DeepClone();
        if (!decks.OfType<JsonObject>().Any(deck => deck["positions"] is JsonArray positions && positions.Count > 0))
            throw Error("rescue_borrowed_deck_empty", "请先编成请求者的代行队伍。");
        var battle = Guid.NewGuid();
        var selectedDeck = decks.OfType<JsonObject>().SingleOrDefault(deck => Number(deck, "deck_id") == NumberOrDefault(body, "deck_id", 1));
        if (selectedDeck?["positions"] is not JsonArray selectedPositions || selectedPositions.Count == 0)
            throw Error("rescue_borrowed_deck_empty", "请先编成请求者的代行队伍。");
        if (row.Status == 2)
        {
            // Re-entry after a client failure resumes the frozen ordinary-stage
            // battle. It must not replace the active deck or create another trip.
            if (state["active_deck_id"] is null || Number(state, "active_deck_id") != Number(selectedDeck, "deck_id"))
                throw Error("rescue_battle_unavailable", "请继续当前代行战斗或先取消助战。");
            var activeBattle = await ScalarAsync(c, t, "SELECT battle_id FROM player_rescue_requests WHERE auth_id=@auth;", ct, ("auth", row.AuthId));
            if (activeBattle is not Guid existingBattle) throw Error("rescue_battle_not_active", "没有待继续的代行战斗。");
            var resumed = new JsonObject { ["battle_id"] = existingBattle.ToString("D"), ["auth_id"] = row.AuthId.ToString(CultureInfo.InvariantCulture),
                ["decks"] = decks, ["request_info"] = request };
            if (category == 3)
                resumed["prologues"] = (await RuinRescueStore.ReadRescueOpeningAsync(c, t, row.RequesterUserId, row.AuthId, ct))["prologues"]!.DeepClone();
            EnsureBattleStartPrologues(resumed, Number(selectedDeck, "deck_id"), NumberOrDefault(body, "prologue_unit_id", 0), services?.GetService<AlphaPlayableUnitCatalog>());
            return resumed;
        }
        state["active_deck_id"] = selectedDeck["deck_id"]!.DeepClone();
        JsonObject? ruinOpening = null;
        if (category == 3)
            ruinOpening = await RuinRescueStore.StartRescueAsync(c, t, row.RequesterUserId, row.AuthId, battle,
                snapshot, selectedDeck, NumberOrDefault(body, "prologue_unit_id", 0), now, ct);
        if (snapshot["raid_info"]?["phases"] is JsonArray phases)
        {
            var phase = phases.OfType<JsonObject>().Single(p => Number(p, "phase_no") == 1);
            state["active_attempt"] = new JsonObject { ["phase_no"] = 1, ["deck_id"] = selectedDeck["deck_id"]!.DeepClone(), ["remaining_boss_hp"] = phase["hp"]!.DeepClone() };
        }
        await ExecuteAsync(c, t, "UPDATE player_rescue_requests SET status=2,battle_id=@battle,acceptor_snapshot=@state,updated_at=@now WHERE auth_id=@auth;", ct, ("battle", battle), ("state", Jsonb(state)), ("now", now), ("auth", row.AuthId));
        var response = new JsonObject { ["battle_id"] = battle.ToString("D"), ["auth_id"] = row.AuthId.ToString(CultureInfo.InvariantCulture),
            ["decks"] = decks, ["request_info"] = (await ReadRequestAsync(c, t, row.AuthId, ct))! };
        if (ruinOpening is not null) response["prologues"] = ruinOpening["prologues"]!.DeepClone();
        EnsureBattleStartPrologues(response, Number(selectedDeck, "deck_id"), NumberOrDefault(body, "prologue_unit_id", 0), services?.GetService<AlphaPlayableUnitCatalog>());
        return response;
    }

    internal static void EnsureBattleStartPrologues(JsonObject response, int deckId, int prologueUnitId = 0,
        AlphaPlayableUnitCatalog? unitCatalog = null)
    {
        if (response["prologues"] is JsonObject existing && existing["ally"] is JsonObject) return;
        var deck = response["decks"]!.AsArray().OfType<JsonObject>().Single(row => Number(row, "deck_id") == deckId);
        JsonObject? ally = null;
        foreach (var position in deck["positions"]!.AsArray().OfType<JsonObject>().OrderBy(row => Number(row, "pos")))
        {
            var unitId = position["mercenary"]?["mercenary_info"] is JsonObject guest
                ? Number(guest, "unit_id") : Number(position, "unit_id");
            if (prologueUnitId > 0 && unitId != prologueUnitId) continue;
            var found = unitCatalog is null
                ? RecoveredBattlePrologueCatalog.TryGetDeterministicPerformanceId(unitId, out var performanceId)
                : unitCatalog.TryGetBattleOpeningPerformanceId(unitId, out performanceId);
            if (!found) continue;
            ally = new JsonObject
            {
                ["pos"] = Number(position, "pos").ToString(CultureInfo.InvariantCulture),
                ["unit_id"] = unitId.ToString(CultureInfo.InvariantCulture),
                ["prologue_performance_id"] = performanceId.ToString(CultureInfo.InvariantCulture)
            };
            break;
        }
        // The native regular opening dereferences its ally slot even if setup
        // skipped a null/zero opening. Never send an empty ally as a fallback.
        if (ally is null) throw Error("rescue_prologue_unavailable", "该代行队伍缺少可用开场语音，请编入其他角色后重试。");
        JsonObject? enemy = null;
        if (RecoveredBattlePrologueCatalog.TryGetEnemyPerformance(Number(response["request_info"]!.AsObject(), "target_battle_id"),
                out var pos, out var unit, out var performance))
            enemy = new JsonObject { ["pos"] = pos.ToString(CultureInfo.InvariantCulture), ["unit_id"] = unit.ToString(CultureInfo.InvariantCulture),
                ["prologue_performance_id"] = performance.ToString(CultureInfo.InvariantCulture) };
        response["prologues"] = new JsonObject { ["ally"] = ally, ["enemy"] = enemy };
    }

    private async Task<JsonObject> BattleFinishAsync(NpgsqlConnection c, NpgsqlTransaction t, long user, JsonObject body, DateTimeOffset now, CancellationToken ct)
    {
        var row = await ResolveAcceptedAsync(c, t, user, body, now, ct) ?? throw Error("rescue_request_missing", "没有待结算的救援请求。");
        if (row.AcceptedUserId != user || row.Status is not (2 or 3)) throw Error("rescue_battle_unavailable", "救援战斗当前不可结算。");
        var category = await ReadSupportedBattleCategoryAsync(c, t, row.AuthId, ct);
        var result = body.ContainsKey("rescue_result_type") ? Number(body, "rescue_result_type") : Number(body, "battle_result_type");
        if (result is not (1 or 2)) throw Error("invalid_rescue_result", "救援战斗结果不正确。");
        var state = await ReadAcceptorSnapshotAsync(c, t, row.AuthId, ct);
        var requesterSnapshot = await ReadRequesterSnapshotAsync(c, t, row.AuthId, ct);
        var isNpc = requesterSnapshot["additional_info"]?["npc_commission"] is JsonObject;
        if (category == 2 && requesterSnapshot["raid_info"] is null) throw Error("rescue_raid_snapshot_unavailable", "该请求没有调伏战快照，请重新发布。");
        if (requesterSnapshot["raid_info"] is JsonObject raid)
        {
            if (state["active_attempt"] is not null)
            {
                await BattleFinishOngoingAsync(c, t, user, body, now, ct);
                state = await ReadAcceptorSnapshotAsync(c, t, row.AuthId, ct);
            }
            var phases = raid["phases"]!.AsArray();
            var completed = NumberOrDefault(state, "phase_no", 1) > phases.Count && LongNumber(state, "remaining_boss_hp") == 0;
            if (result == 1 && !completed) throw Error("invalid_rescue_result", "代行结果与冻结战局进度不一致。");
            result = completed ? 1 : 2;
        }
        else if (row.Status != 2) throw Error("rescue_battle_unavailable", "救援战斗当前不可结算。");
        if (state["active_deck_id"] is null) throw Error("rescue_battle_not_active", "没有待结算的代行队伍。");
        var activeDeck = state["decks"]!.AsArray().OfType<JsonObject>()
            .Single(deck => Number(deck, "deck_id") == Number(state, "active_deck_id"));
        if (category == 1) result = ResolveOrdinaryRescueOutcome(body, activeDeck, result, isNpc);
        else if (body.ContainsKey("units")) ValidateRescueUnits(body, activeDeck);
        if (isNpc) await FinishNpcAsync(c, t, user, row.AuthId, result == 1, now, ct);
        if (category == 3)
            await RuinRescueStore.FinishRescueAsync(c, t, row.RequesterUserId, row.AuthId, result, now, ct);
        var resultJson = (JsonObject)body.DeepClone();
        resultJson["rescue_result_type"] = result.ToString(CultureInfo.InvariantCulture);
        resultJson["battle_result_type"] = result.ToString(CultureInfo.InvariantCulture);
        await ExecuteAsync(c, t, "UPDATE player_rescue_requests SET status=@status,result_json=@result,completed_at=@now,updated_at=@now WHERE auth_id=@auth;", ct,
            ("status", result == 1 ? 3 : 4), ("result", Jsonb(resultJson)), ("now", now), ("auth", row.AuthId));
        if (result == 1 && !IsNpcRequester(row.RequesterUserId))
            await RecordHumanSuccessAsync(c, t, user, row.AuthId, now, ct);
        var response = EmptyBattleFinish();
        var helper = await PostgresPlayerStore.ReadInTransactionAsync(c, t, user, ct) ?? throw Error("rescue_helper_missing", "代行玩家不存在。");
        var helperAssets = await new PostgresPlayerAssetStore(configuration).ReadInTransactionAsync(c, t, user, false, ct);
        BattleStaminaState? helperStamina = null;
        await using (var command = new NpgsqlCommand("SELECT max_stamina,current_stamina,reserved_stamina,updated_at FROM player_battle_stamina WHERE user_id=@user;", c, t))
        {
            command.Parameters.AddWithValue("user", user);
            await using var reader = await command.ExecuteReaderAsync(ct);
            if (await reader.ReadAsync(ct))
            {
                var recovered = StaminaNaturalRecoveryPolicy.Settle(reader.GetInt32(1), reader.GetInt32(0), reader.GetFieldValue<DateTimeOffset>(3), DateTimeOffset.UtcNow);
                helperStamina = new(reader.GetInt32(0), recovered.Stamina, reader.GetInt32(2), recovered.RecoveryElapsedSeconds);
            }
        }
        response["user_status"] = PlayerProtocolProjection.BuildUserStatus(helper, now, helperStamina, helperAssets);
        response["before_user_status"] = response["user_status"]!.DeepClone();
        var helperSkills = new List<PlayerUnitSkillRecord>();
        await using (var command = new NpgsqlCommand("SELECT unit_id,learning_type,skill_slot,skill_id,skill_level FROM player_unit_skills WHERE user_id=@user ORDER BY unit_id,learning_type,skill_slot;", c, t))
        {
            command.Parameters.AddWithValue("user", user);
            await using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct)) helperSkills.Add(new(reader.GetInt32(0), reader.GetInt32(1), reader.GetInt32(2), reader.GetInt32(3), reader.GetInt32(4)));
        }
        response["user_units"] = PlayerProtocolProjection.BuildUserUnits(helper, false, helperSkills);
        response["before_user_units"] = response["user_units"]!.DeepClone();
        response["auth_id"] = row.AuthId.ToString(CultureInfo.InvariantCulture); response["rescue_result_type"] = result.ToString(CultureInfo.InvariantCulture); response["rescue_info"] = resultJson;
        return response;
    }

    private static async Task<JsonObject> BattleRetireAsync(NpgsqlConnection c, NpgsqlTransaction t, long user, JsonObject body, DateTimeOffset now, CancellationToken ct)
    {
        var row = await ResolveAcceptedAsync(c, t, user, body, now, ct) ?? throw Error("rescue_request_missing", "没有待停止的救援战斗。");
        if (row.AcceptedUserId != user || row.Status != 2) throw Error("rescue_battle_unavailable", "救援战斗当前不可停止。");
        if (await CancelNpcAsync(c, t, user, row, now, ct)) return new JsonObject { ["auth_id"] = row.AuthId.ToString(CultureInfo.InvariantCulture), ["status"] = "90" };
        await PostgresRuinExplorationStore.ReleaseRescueAsync(c, t, row.AuthId, now, ct);
        await ExecuteAsync(c, t, "UPDATE player_rescue_requests SET status=5,updated_at=@now WHERE auth_id=@auth;", ct, ("now", now), ("auth", row.AuthId));
        return new JsonObject { ["auth_id"] = row.AuthId.ToString(CultureInfo.InvariantCulture), ["status"] = "90" };
    }

    private static async Task<JsonObject> CommitAsync(NpgsqlConnection c, NpgsqlTransaction t, long user, JsonObject body, DateTimeOffset now, CancellationToken ct)
    {
        var row = await ResolveAcceptedAsync(c, t, user, body, now, ct) ?? throw Error("rescue_request_missing", "没有待提交的救援结果。");
        if (row.AcceptedUserId != user || row.Status is not (3 or 4)) throw Error("rescue_result_unavailable", "救援结果当前不可提交。");
        var awardedPoint = false;
        var npcPoint = await ScalarAsync(c, t, "SELECT reward_point FROM npc_rescue_successes WHERE request_auth_id=@auth AND user_id=@user;", ct, ("auth", row.AuthId), ("user", user));
        var rewardPoint = npcPoint is null ? 100L : Convert.ToInt64(npcPoint, CultureInfo.InvariantCulture);
        if (row.Status == 3 && !IsNpcRequester(row.RequesterUserId))
        {
            var humanPoint = await ScalarAsync(c, t, "SELECT reward_point FROM human_rescue_successes WHERE request_auth_id=@auth AND user_id=@user;", ct, ("auth", row.AuthId), ("user", user));
            if (humanPoint is null) throw Error("human_rescue_success_missing", "真人委托成功记录不存在，请重新打开采配列表。");
            rewardPoint = Convert.ToInt64(humanPoint, CultureInfo.InvariantCulture);
        }
        long acceptPoint = 0;
        if (!row.RewardCommitted)
        {
            if (IsNpcRequester(row.RequesterUserId) && row.Status == 3 && npcPoint is null) throw Error("npc_rescue_success_missing", "NPC委托成功记录不存在，不能领取报酬。");
            if (row.Status == 3)
            {
                // Each independently accepted request earns once. A different
                // request for the same stage is not a replay of this reward.
                var stageClaim = await ScalarAsync(c, t,
                    "INSERT INTO player_rescue_rewarded_requests(user_id,request_auth_id,target_battle_category,target_battle_id,target_battle_level,rewarded_at) " +
                    "SELECT @user,auth_id,target_battle_category,target_battle_id,target_battle_level,@now FROM player_rescue_requests WHERE auth_id=@auth " +
                    "ON CONFLICT(user_id,request_auth_id) DO NOTHING RETURNING request_auth_id;",
                    ct, ("user", user), ("auth", row.AuthId), ("now", now));
                awardedPoint = stageClaim is not null && rewardPoint > 0;
                // Native help 24007: successful reports grant sos_count + 1,
                // independently of the separate, limited medal reward.
                var requester = await ReadRequesterSnapshotAsync(c, t, row.AuthId, ct);
                acceptPoint = checked((long)NumberOrDefault(requester, "sos_count", 0) + 1);
                if (acceptPoint <= 0) throw Error("invalid_rescue_sos_count", "呼援次数不正确。");
                await ExecuteAsync(c, t,
                    "INSERT INTO player_rescue_profiles(user_id,rescue_point,accept_point,total_rescue_count,updated_at) VALUES(@user,@point,@accept,1,@now) " +
                    "ON CONFLICT(user_id) DO UPDATE SET rescue_point=player_rescue_profiles.rescue_point+EXCLUDED.rescue_point," +
                    "accept_point=player_rescue_profiles.accept_point+EXCLUDED.accept_point," +
                    "total_rescue_count=player_rescue_profiles.total_rescue_count+1,updated_at=EXCLUDED.updated_at;",
                    ct, ("user", user), ("point", awardedPoint ? rewardPoint : 0L), ("accept", acceptPoint), ("now", now));
                if (awardedPoint)
                {
                    await ExecuteAsync(c, t,
                        "INSERT INTO player_asset_ledger(user_id,source_key,source_kind,source_id,assortment_type,asset_id,delta,created_at) " +
                        "VALUES(@user,@key,'rescue_stage',@auth,1040,0,@point,@now);",
                        ct, ("user", user), ("key", "rescue-stage:" + row.AuthId.ToString(CultureInfo.InvariantCulture)), ("auth", row.AuthId), ("point", rewardPoint), ("now", now));
                    await ExecuteAsync(c, t,
                        "INSERT INTO player_asset_balances(user_id,assortment_type,asset_id,amount,updated_at) VALUES(@user,1040,0,@point,@now) " +
                        "ON CONFLICT(user_id,assortment_type,asset_id) DO UPDATE SET amount=player_asset_balances.amount+EXCLUDED.amount,updated_at=EXCLUDED.updated_at;",
                        ct, ("user", user), ("point", rewardPoint), ("now", now));
                }
            }
            await ExecuteAsync(c, t, "UPDATE player_rescue_requests SET reward_committed=TRUE,updated_at=@now WHERE auth_id=@auth;", ct, ("now", now), ("auth", row.AuthId));
        }
        if (IsNpcRequester(row.RequesterUserId) && row.Status == 4) await ReopenNpcAsync(c, t, row.AuthId, now, ct);
        return new JsonObject { ["auth_id"] = row.AuthId.ToString(CultureInfo.InvariantCulture), ["reward_committed"] = "1",
            ["reward_accept_point"] = acceptPoint.ToString(CultureInfo.InvariantCulture), ["rewards"] = awardedPoint ? new JsonArray(new JsonObject
            { ["any_type"] = "1040", ["any_id"] = "0", ["any_num"] = rewardPoint.ToString(CultureInfo.InvariantCulture), ["added_num"] = rewardPoint.ToString(CultureInfo.InvariantCulture),
                ["posted_num"] = "0", ["discarded_num"] = "0", ["is_hidden"] = "0", ["is_skipped"] = "0" }) : new JsonArray(),
            ["user_rescue_status"] = await ReadProfileAsync(c, t, user, ct) };
    }

    private static async Task<JsonObject> SaveDecksAsync(NpgsqlConnection c, NpgsqlTransaction t, long user, JsonObject body, DateTimeOffset now, CancellationToken ct)
    {
        var row = await ResolveAcceptedAsync(c, t, user, body, now, ct) ?? throw Error("rescue_request_missing", "没有正在接受的代行请求。");
        var prior = await ReadAcceptorSnapshotAsync(c, t, row.AuthId, ct);
        var snapshot = await ReadRequesterSnapshotAsync(c, t, row.AuthId, ct);
        // A failed ordinary attempt may be edited before its result is reported.
        // Raid attempts instead keep their committed decks and remaining boss HP.
        var retryFailedBattle = row.Status == 4 && !row.RewardCommitted &&
            await ReadSupportedBattleCategoryAsync(c, t, row.AuthId, ct) is 1 or 3;
        if (row.AcceptedUserId != user || row.RewardCommitted ||
            (row.Status is not (1 or 2) && !retryFailedBattle) ||
            prior["active_attempt"] is not null ||
            (row.Status == 2 && snapshot["raid_info"] is not JsonObject))
            throw Error("rescue_deck_unavailable", "当前代行编队不可更改。");
        var type = Convert.ToInt32(await ScalarAsync(c, t, "SELECT rescue_battle_type FROM player_rescue_requests WHERE auth_id=@auth;", ct, ("auth", row.AuthId)), CultureInfo.InvariantCulture);
        var values = body["user_decks"] ?? body["decks"] ?? body["deck"] ??
            (body["requestData"] is JsonObject requestData ? requestData["user_decks"] ?? requestData["decks"] : null);
        var updated = ProjectRescueDecks(DeckFlowService.BuildUserDecks(ExpeditionDeckPolicy.Parse(NormalizeRescueDecks(values))), snapshot);
        var deck = new JsonArray((prior["decks"] as JsonArray ?? new JsonArray()).OfType<JsonObject>()
            .Where(saved => !updated.OfType<JsonObject>().Any(change => Number(change, "deck_id") == Number(saved, "deck_id")))
            .Concat(updated.OfType<JsonObject>()).OrderBy(saved => Number(saved, "deck_id")).Select(saved => (JsonNode)saved.DeepClone()).ToArray());
        if (body.ContainsKey("mercenary")) ApplyRescueMercenary(deck, body["mercenary"], snapshot);
        else RestoreRescueMercenary(deck, prior["decks"]!.AsArray(), snapshot);
        var usedDeckIds = (prior["committed_infos"] as JsonArray ?? new JsonArray())
            .OfType<JsonObject>().Select(commit => Number(commit, "deck_id")).ToHashSet();
        foreach (var used in prior["decks"]!.AsArray().OfType<JsonObject>()
                     .Where(saved => usedDeckIds.Contains(Number(saved, "deck_id"))))
        {
            var candidate = deck.OfType<JsonObject>().SingleOrDefault(saved =>
                Number(saved, "deck_id") == Number(used, "deck_id"));
            if (!JsonNode.DeepEquals(used, candidate))
                throw Error("rescue_borrowed_deck_unavailable", "已经出战的代行队伍不可更改。");
        }
        await ExecuteAsync(c, t, "INSERT INTO player_rescue_decks(user_id,rescue_battle_type,deck_json,updated_at) VALUES(@user,@type,@deck,@now) ON CONFLICT(user_id,rescue_battle_type) DO UPDATE SET deck_json=EXCLUDED.deck_json,updated_at=EXCLUDED.updated_at;", ct, ("user", user), ("type", type), ("deck", Jsonb(deck)), ("now", now));
        if (retryFailedBattle)
        {
            prior["decks"] = deck.DeepClone();
            prior.Remove("active_deck_id");
            // Completed operation receipts retain the failed result for replay.
            // Reset only the current attempt after the replacement deck validates.
            await ExecuteAsync(c, t, "UPDATE player_rescue_requests SET status=1,battle_id=NULL,result_json=NULL,completed_at=NULL,acceptor_snapshot=@state,updated_at=@now WHERE auth_id=@auth;",
                ct, ("state", Jsonb(prior)), ("now", now), ("auth", row.AuthId));
        }
        else
            await ExecuteAsync(c, t, "UPDATE player_rescue_requests SET acceptor_snapshot=jsonb_set(acceptor_snapshot,'{decks}',@deck),updated_at=@now WHERE auth_id=@auth;",
                ct, ("deck", Jsonb(deck)), ("now", now), ("auth", row.AuthId));
        return new JsonObject { ["exit_status"] = "0", ["decks"] = deck, ["request_user_info"] = snapshot["request_user_info"]!.DeepClone(),
            ["request_user_units"] = snapshot["units"]!.DeepClone(), ["request_user_equipments"] = snapshot["equipments"]!.DeepClone() };
    }

    private sealed record RequestRow(long AuthId, long RequesterUserId, long? AcceptedUserId, int Status,
        bool RewardCommitted, DateTimeOffset CreatedAt, bool Human)
    {
        internal bool PastPostingDeadline(DateTimeOffset now) => Human && now - CreatedAt >= RescueRequestExpiry.Lifetime;
        internal bool IsExpired(DateTimeOffset now) => Status switch
        {
            0 or 1 or 5 => PastPostingDeadline(now),
            4 => !RewardCommitted && PastPostingDeadline(now),
            2 => Human && now - CreatedAt >= RescueRequestExpiry.Lifetime + RescueRequestExpiry.SettlementGrace,
            _ => false
        };
    }

    private static ProtocolException ExpiredRequest() => Error("rescue_request_unavailable", "这条代行委托已取消或到期，请刷新列表。发起人可以重新发布。");

    // Manage native and added targets for the same ordinary activities together.
    // A native setting must not bypass publication/unlock gates when its event
    // also has compatibility targets (or disappear from accept/search checks).
    private static int[] CompatibilityBattleIds => NativeRescueRequestSettingCatalog.Instance.PublishedSettings(true)
        .Where(row => row.BattleCategory == 1 && NativeRescueRequestSettingCatalog.CompatibilityInstance.Settings
            .Any(local => local.EventId == row.EventId))
        .Select(row => row.BattleId).Distinct().ToArray();
    private const string CompatibilityVisibilityPredicate = " AND (target_battle_category<>1 OR target_battle_id<>ALL(@local_battles) OR target_battle_id=ANY(@active_local_battles))";

    private async Task<int[]> ActiveCompatibilityBattleIdsAsync(CancellationToken ct)
    {
        if (!compatibilityEnabled || services?.GetService<Microsoft.Extensions.Options.IOptions<LostFlag.Server.Configuration.EventOptions>>()?.Value.EnableEventStageBattles != true)
            return [];
        var active = await services.GetRequiredService<EventReleaseProjectionService>().GetActiveAsync(ct);
        if (active is null) return [];
        var policy = services.GetRequiredService<EventStageBattlePolicy>();
        var result = new List<int>();
        foreach (var stageId in CompatibilityBattleIds.Where(active.PublishedStageIds.Contains))
            if (await policy.ResolveActivePublishedStageAsync(stageId, ct) is not null)
                result.Add(stageId);
        return result.ToArray();
    }

    private async Task RequireCompatibilityTargetAsync(NativeRescueRequestSetting setting, int eventId, long? requester, CancellationToken ct)
    {
        if (!compatibilityEnabled || setting.EventId != eventId)
            throw Error("rescue_target_unavailable", "这个活动采配目标尚未开放。");
        var policy = services?.GetService<EventStageBattlePolicy>();
        var stage = policy is null ? null : await policy.ResolveActivePublishedStageAsync(setting.BattleId, ct);
        if (stage is null || stage.Group.RootEvent.EventId != eventId)
            throw Error("rescue_target_unavailable", "这个活动采配目标尚未开放或已结束。");
        if (requester.HasValue && !await policy!.IsUnlockedAsync(requester.Value, stage, ct))
            throw Error("rescue_target_locked", "请先解锁这个活动关卡，再发布采配委托。");
    }

    private async Task RequireCompatibilityRequestAsync(JsonObject request, CancellationToken ct)
    {
        if (Number(request, "target_battle_category") == 3)
            RequireRuinRescueTarget(Number(request, "target_battle_id"), Number(request, "target_battle_level"),
                Number(request, "target_event_id"));
        if (Number(request, "target_battle_category") == 1 &&
            CompatibilityBattleIds.Contains(Number(request, "target_battle_id")) &&
            NativeRescueRequestSettingCatalog.Instance.TryResolvePublishedTarget(true, 1,
                Number(request, "target_battle_id"), Number(request, "target_battle_level"), out var setting))
            await RequireCompatibilityTargetAsync(setting!, Number(request, "target_event_id"), null, ct);
    }

    internal static void RequireRuinRescueClient(bool supportsRuinRescue, int category)
    {
        if (category == 3 && !supportsRuinRescue)
            throw Error("ruin_rescue_client_required", "遗迹采配需要1.9.7或更新版本，请更新完整客户端。");
    }

    private static void RequireSupportedBattleCategory(int category)
    {
        // Native BattleTypeToBattleCategory maps Normal=1, RaidBoss=2, Exploration=3.
        if (category is not (1 or 2 or 3)) throw Error("rescue_battle_category_not_recovered", "该玩法的代行战斗协议尚未恢复。");
    }

    private static async Task<int> ReadSupportedBattleCategoryAsync(NpgsqlConnection c, NpgsqlTransaction t, long auth, CancellationToken ct)
    {
        var category = Convert.ToInt32(await ScalarAsync(c, t, "SELECT target_battle_category FROM player_rescue_requests WHERE auth_id=@auth;", ct, ("auth", auth)), CultureInfo.InvariantCulture);
        RequireSupportedBattleCategory(category);
        return category;
    }

    private static async Task<RequestRow?> FindRequestAsync(NpgsqlConnection c, NpgsqlTransaction t, JsonObject body, bool forUpdate, CancellationToken ct)
    {
        var auth = RequestAuthId(body);
        var code = StringValue(body["rescue_code"]);
        if (auth is null && string.IsNullOrWhiteSpace(code)) return null;
        var sql = "SELECT auth_id,COALESCE(requester_user_id,npc_user_id),accepted_user_id,status,reward_committed,created_at,requester_user_id IS NOT NULL FROM player_rescue_requests WHERE " +
            (auth.HasValue ? "auth_id=@auth" : "(rescue_code=@code OR native_rescue_code=@code)") + (forUpdate ? " FOR UPDATE" : "");
        await using var command = new NpgsqlCommand(sql, c, t);
        if (auth.HasValue) command.Parameters.AddWithValue("auth", auth.Value);
        else command.Parameters.AddWithValue("code", code!.Trim());
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return null;
        var row = ReadRow(reader);
        if (body.ContainsKey("request_user_id") && (!TryLong(body["request_user_id"], out var requester) || requester != row.RequesterUserId))
            throw Error("rescue_request_identity_mismatch", "救援请求编号与请求玩家不匹配。");
        return row;
    }

    private static long? RequestAuthId(JsonObject body)
    {
        long? result = null;
        foreach (var node in new[] { body["request_auth_id"], body["auth_id"], body["rescue_info"] is JsonObject info ? info["request_auth_id"] : null })
        {
            if (node is null) continue;
            if (!TryLong(node, out var id) || id <= 0 || result.HasValue && result.Value != id)
                throw Error("invalid_rescue_request_identity", "救援请求编号不正确或存在冲突。");
            result = id;
        }
        return result;
    }

    private static async Task<RequestRow?> ResolveAcceptedAsync(NpgsqlConnection c, NpgsqlTransaction t, long user, JsonObject body, DateTimeOffset now, CancellationToken ct, bool forUpdate = true, bool validateIdentity = true)
    {
        if (validateIdentity && body["rescue_info"] is JsonObject info && info.ContainsKey("accept_user_id") &&
            (!TryLong(info["accept_user_id"], out var acceptor) || acceptor != user))
            throw Error("rescue_not_owner", "救援接受玩家与当前会话不匹配。");
        var row = RequestAuthId(body).HasValue || body.ContainsKey("rescue_code")
            ? await FindRequestAsync(c, t, body, forUpdate, ct)
            : await FindCurrentAcceptedAsync(c, t, user, now, ct, forUpdate);
        if (validateIdentity && row is not null && body.ContainsKey("request_user_id") &&
            (!TryLong(body["request_user_id"], out var requester) || requester != row.RequesterUserId))
            throw Error("rescue_request_identity_mismatch", "救援请求编号与请求玩家不匹配。");
        if (validateIdentity && row is not null && row.AcceptedUserId == user && (row.Status == 5 || row.IsExpired(now)))
            throw ExpiredRequest();
        return row;
    }

    private static async Task<RequestRow?> FindCurrentAcceptedAsync(NpgsqlConnection c, NpgsqlTransaction t, long user, DateTimeOffset now, CancellationToken ct, bool forUpdate = true)
    {
        // Native cancel/commit/ongoing requests identify the acceptor through the session.
        await using var command = new NpgsqlCommand(
            "SELECT auth_id,COALESCE(requester_user_id,npc_user_id),accepted_user_id,status,reward_committed,created_at,requester_user_id IS NOT NULL FROM player_rescue_requests " +
            "WHERE accepted_user_id=@user AND status IN (1,2,3,4) AND NOT reward_committed AND NOT " + RescueRequestExpiry.Expired +
            " ORDER BY auth_id LIMIT 2" + (forUpdate ? " FOR UPDATE" : "") + ";", c, t);
        Bind(command, [("user", user), ..RescueRequestExpiry.Parameters(now)]);
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return null;
        var row = ReadRow(reader);
        if (await reader.ReadAsync(ct)) throw Error("rescue_accept_state_ambiguous", "存在多个未完成的救援请求，请先刷新救援状态。");
        return row;
    }

    private static RequestRow ReadRow(NpgsqlDataReader reader) =>
        new(reader.GetInt64(0), reader.GetInt64(1), reader.IsDBNull(2) ? null : reader.GetInt64(2), reader.GetInt32(3),
            reader.GetBoolean(4), reader.GetFieldValue<DateTimeOffset>(5), reader.GetBoolean(6));

    private const string VisibleRequestPredicate =
        "(public_type IN (0,1) OR (public_type=2 AND EXISTS(SELECT 1 FROM friend_relationships f " +
        "WHERE f.low_user_id=LEAST(player_rescue_requests.requester_user_id,@user) AND f.high_user_id=GREATEST(player_rescue_requests.requester_user_id,@user) " +
        "AND f.is_friend AND NOT f.low_user_blocked AND NOT f.high_user_blocked))) " +
        "AND NOT EXISTS(SELECT 1 FROM friend_relationships f WHERE f.low_user_id=LEAST(player_rescue_requests.requester_user_id,@user) " +
        "AND f.high_user_id=GREATEST(player_rescue_requests.requester_user_id,@user) AND (f.low_user_blocked OR f.high_user_blocked))";

    private static async Task RequireVisibleAsync(NpgsqlConnection c, NpgsqlTransaction t, RequestRow row, long user, CancellationToken ct)
    {
        var visible = await ScalarAsync(c, t, "SELECT COUNT(*) FROM player_rescue_requests WHERE auth_id=@auth AND " + VisibleRequestPredicate,
            ct, ("auth", row.AuthId), ("user", user));
        if (Convert.ToInt64(visible, CultureInfo.InvariantCulture) != 1) throw Error("rescue_request_unavailable", "该救援请求对当前玩家不可用。");
    }

    internal static JsonArray RequestUserInfos(JsonArray rows) => new(rows.Select(row => (JsonNode?)new JsonObject
    {
        ["user_id"] = row!["user_id"]!.DeepClone(), ["user_rank"] = row["user_rank"]!.DeepClone(), ["user_name"] = row["user_name"]!.DeepClone(),
        ["favorite_unit_id"] = row["favorite_unit_id"]!.DeepClone(),
        ["is_view_promotion"] = row["is_view_promotion"]!.DeepClone()
    }).ToArray());

    // The native common-response updater consumes rescue status only here.
    // Keep the top-level field for preload and older protocol consumers.
    internal static void ProjectProfile(JsonObject response, JsonObject profile)
    {
        response["user_rescue_status"] = profile.DeepClone();
        var updated = response["updated_user_data"] as JsonObject;
        if (updated is null) response["updated_user_data"] = updated = new JsonObject();
        updated["user_rescue_status"] = profile.DeepClone();
    }

    public async Task<JsonObject> ReadProfileAsync(long user, CancellationToken ct)
    {
        if (!postgresEnabled) return EmptyProfile();
        await using var c = new NpgsqlConnection(connectionString);
        await c.OpenAsync(ct);
        await using var t = await c.BeginTransactionAsync(ct);
        return await ReadProfileAsync(c, t, user, ct);
    }

    public static async Task<JsonObject> ReadProfileAsync(NpgsqlConnection c, NpgsqlTransaction t, long user, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand(
            "SELECT COALESCE((SELECT amount FROM player_asset_balances WHERE user_id=@user AND assortment_type=1040 AND asset_id=0),p.rescue_point,0)," +
            "COALESCE(p.accept_point,0),COALESCE(reward.reward_count,0),reward.last_rewarded_at," +
            "COALESCE((SELECT SUM(request_count)::bigint FROM player_rescue_request_stats WHERE requester_user_id=@user),0)," +
            "(SELECT MAX(last_created_at) FROM player_rescue_request_stats WHERE requester_user_id=@user) " +
            "FROM (SELECT @user::bigint AS user_id) u LEFT JOIN player_rescue_profiles p ON p.user_id=u.user_id " +
            "LEFT JOIN player_rescue_reward_stats reward ON reward.user_id=u.user_id;", c, t);
        command.Parameters.AddWithValue("user", user);
        await using var reader = await command.ExecuteReaderAsync(ct);
        await reader.ReadAsync(ct);
        return new JsonObject
        {
            ["rescue_point"] = reader.GetInt64(0).ToString(CultureInfo.InvariantCulture),
            ["accept_point"] = reader.GetInt64(1).ToString(CultureInfo.InvariantCulture),
            ["reward_received_count"] = reader.GetInt64(2).ToString(CultureInfo.InvariantCulture),
            // The native DTO skips parsing only for an empty value; the literal
            // "0" is sent through DateTime.ParseExact and crashes preload.
            ["last_reward_received_time"] = reader.IsDBNull(3) ? string.Empty : ProtocolTime.Format(reader.GetFieldValue<DateTimeOffset>(3)),
            ["requested_count"] = reader.GetInt64(4).ToString(CultureInfo.InvariantCulture),
            ["last_requested_time"] = reader.IsDBNull(5) ? string.Empty : ProtocolTime.Format(reader.GetFieldValue<DateTimeOffset>(5))
        };
    }

    internal static JsonObject EmptyProfile() => new()
    {
        ["rescue_point"] = "0", ["accept_point"] = "0", ["reward_received_count"] = "0",
        ["last_reward_received_time"] = string.Empty, ["requested_count"] = "0", ["last_requested_time"] = string.Empty
    };

    private async Task<JsonObject> CaptureRequesterAsync(NpgsqlConnection c, NpgsqlTransaction t, long user, CancellationToken ct)
    {
        var player = await PostgresPlayerStore.ReadInTransactionAsync(c, t, user, ct)
            ?? throw Error("rescue_requester_missing", "代行请求玩家不存在。");
        var skills = new List<PlayerUnitSkillRecord>();
        await using (var command = new NpgsqlCommand(
            "SELECT unit_id,learning_type,skill_slot,skill_id,skill_level FROM player_unit_skills WHERE user_id=@user ORDER BY unit_id,learning_type,skill_slot;", c, t))
        {
            command.Parameters.AddWithValue("user", user);
            await using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct)) skills.Add(new(reader.GetInt32(0), reader.GetInt32(1), reader.GetInt32(2), reader.GetInt32(3), reader.GetInt32(4)));
        }
        var equipments = new List<PlayerEquipmentRecord>();
        await using (var command = new NpgsqlCommand(
            "SELECT auth_id,equipment_id,status,level,exp,extended_count,got_at FROM player_equipments " +
            "WHERE user_id=@user AND sold_at IS NULL AND consumed_at IS NULL AND warehouse_id IS NULL ORDER BY auth_id;", c, t))
        {
            command.Parameters.AddWithValue("user", user);
            await using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct)) equipments.Add(new(reader.GetInt32(0), reader.GetInt32(1), reader.GetInt32(2), reader.GetInt32(3),
                reader.GetInt32(4), reader.GetInt32(5), reader.GetFieldValue<DateTimeOffset>(6)));
        }
        if (equipments.Count != 0 && equipmentProjection is null)
            throw Error("rescue_equipment_projection_unavailable", "代行镜子技能投影尚未配置。");
        var snapshot = new JsonObject
        {
            ["units"] = PlayerProtocolProjection.BuildUserUnits(player,
                configuration.GetValue("Quest:EnableStarterSkillCompatibilityProjection", false), skills),
            ["equipments"] = equipmentProjection?.Build(equipments) ?? new JsonArray(),
            ["request_user_info"] = new JsonObject
            {
                ["user_id"] = user.ToString(CultureInfo.InvariantCulture), ["user_rank"] = player.UserRank.ToString(CultureInfo.InvariantCulture),
                ["user_name"] = player.UserName, ["favorite_unit_id"] = player.FavoriteUnitId.ToString(CultureInfo.InvariantCulture),
                ["is_view_promotion"] = player.IsFavoriteUnitPromotion ? "1" : "0"
            }
        };
        snapshot["decks"] = ProjectRescueDecks(DeckFlowService.BuildUserDecks(player), snapshot);
        snapshot["mercenaries"] = new JsonArray();
        snapshot["mercenary_snapshots"] = new JsonArray();
        var directory = services?.GetService<IMercenaryDirectoryStore>();
        var parameters = services?.GetService<NativeUnitParameterCalculator>();
        var skillCatalog = services?.GetService<UnitSkillLevelUpCatalog>();
        if (directory is not null && parameters is not null && skillCatalog is not null)
        {
            var visible = await directory.ReadAsync(new FriendSession(user, player.AccessToken, player.SessionId, player.DeviceUuid), ct);
            if (!visible.Authorized) throw Error("rescue_requester_snapshot_unavailable", "请求者助战快照不可用。");
            foreach (var entry in visible.Entries)
            foreach (var support in entry.Supports)
            {
                var info = MercenaryDirectoryStrengthProjection.BuildInfo(support, parameters, skillCatalog);
                snapshot["mercenary_snapshots"]!.AsArray().Add(JsonSerializer.SerializeToNode(support));
                var mercenary = new JsonObject
                {
                    ["user_id"] = support.OwnerUserId.ToString(CultureInfo.InvariantCulture), ["mercenary_id"] = support.MercenaryId.ToString(CultureInfo.InvariantCulture),
                    ["auth_id"] = support.AuthId.ToString(CultureInfo.InvariantCulture), ["pos"] = "0", ["end_time"] = "",
                    ["user_name"] = entry.Owner.UserName,
                    ["user_rank"] = entry.Owner.UserRank.ToString(CultureInfo.InvariantCulture),
                    ["last_login_desc_order_id"] = (entry.Owner.LastLoginAt?.ToUnixTimeSeconds() ?? 0).ToString(CultureInfo.InvariantCulture),
                    ["mercenary_info"] = info, ["original_mercenary_info"] = info.DeepClone()
                };
                snapshot["mercenaries"]!.AsArray().Add(mercenary);
            }
        }
        return snapshot;
    }

    private static async Task<JsonObject> ReadRequesterSnapshotAsync(NpgsqlConnection c, NpgsqlTransaction t, long auth, CancellationToken ct)
    {
        var value = await ScalarAsync(c, t, "SELECT requester_snapshot::text FROM player_rescue_requests WHERE auth_id=@auth;", ct, ("auth", auth));
        if (value is not string json || JsonNode.Parse(json) is not JsonObject snapshot ||
            snapshot["units"] is not JsonArray || snapshot["equipments"] is not JsonArray || snapshot["decks"] is not JsonArray)
            throw Error("rescue_requester_snapshot_not_recovered", "该请求没有完整的请求者角色与镜子快照，请重新发布。");
        return snapshot;
    }

    private static async Task<JsonObject> ReadAcceptorSnapshotAsync(NpgsqlConnection c, NpgsqlTransaction t, long auth, CancellationToken ct)
    {
        var json = await ScalarAsync(c, t, "SELECT acceptor_snapshot::text FROM player_rescue_requests WHERE auth_id=@auth;", ct, ("auth", auth));
        return json is string value && JsonNode.Parse(value) is JsonObject state ? state : throw Error("rescue_acceptor_snapshot_unavailable", "代行编队快照不存在。");
    }

    private async Task CaptureRaidAsync(NpgsqlConnection c, NpgsqlTransaction t, long user, int raidId, int level, JsonObject snapshot, CancellationToken ct)
    {
        var catalog = raidCatalog ?? throw Error("rescue_raid_catalog_unavailable", "调伏战原生资料尚未配置。");
        var challenge = catalog.Resolve(raidId, level);
        var phases = new JsonArray(challenge.Phases.Select(phase => (JsonNode)new JsonObject
        {
            ["phase_no"] = phase.PhaseNo, ["hp"] = Math.Max(1L, catalog.Growth(catalog.Unit(phase.UnitId).GrowthGroupId).GrowthMaxHpValue)
        }).ToArray());
        snapshot["raid_info"] = new JsonObject { ["raid_id"] = raidId, ["raid_level"] = level, ["phases"] = phases };
        var specialized = await PostgresSpecializedDeckStore.ReadInTransactionAsync(c, t, user, ct);
        snapshot["decks"] = ProjectRescueDecks(DeckFlowService.BuildUserDecks(specialized.RaidDecks), snapshot);
        var pieces = new JsonArray();
        await using (var command = new NpgsqlCommand("SELECT auth_id,is_locked,is_in_kaleidoscope,raid_piece_element_id,rarity,cost,raid_piece_effect_id,effect_size,effect_value FROM player_raid_pieces WHERE user_id=@user AND raid_id=@raid AND disposed_at IS NULL ORDER BY auth_id;", c, t))
        {
            Bind(command, ("user", user), ("raid", raidId));
            await using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
                pieces.Add(new JsonObject
                {
                    ["auth_id"] = reader.GetInt64(0).ToString(CultureInfo.InvariantCulture), ["raid_id"] = raidId.ToString(CultureInfo.InvariantCulture), ["status"] = "1",
                    ["is_locked"] = reader.GetBoolean(1) ? "1" : "0", ["is_in_kaleidoscope"] = reader.GetBoolean(2) ? "1" : "0",
                    ["raid_piece_element_id"] = reader.GetInt32(3).ToString(CultureInfo.InvariantCulture), ["rarity"] = reader.GetInt32(4).ToString(CultureInfo.InvariantCulture),
                    ["cost"] = reader.GetInt32(5).ToString(CultureInfo.InvariantCulture), ["raid_piece_effect_id"] = reader.GetInt32(6).ToString(CultureInfo.InvariantCulture),
                    ["effect_size"] = reader.GetInt64(7).ToString(CultureInfo.InvariantCulture), ["effect_value"] = reader.GetInt64(8).ToString(CultureInfo.InvariantCulture),
                    ["assessment_score"] = reader.GetInt32(4).ToString(CultureInfo.InvariantCulture)
                });
        }
        snapshot["raid_pieces"] = pieces;
        snapshot["kaleidoscope"] = ProjectRaidKaleidoscope(raidId, pieces.OfType<JsonObject>().Where(piece => Number(piece, "is_in_kaleidoscope") == 1).ToArray());
    }

    private JsonObject ProjectRaidKaleidoscope(int raidId, IReadOnlyList<JsonObject> pieces)
    {
        var catalog = raidCatalog ?? throw Error("rescue_raid_catalog_unavailable", "调伏战原生资料尚未配置。");
        var assessment = catalog.EvaluateKaleidoscope(raidId, pieces.Select(piece => new RaidPieceSlot(Number(piece, "raid_piece_element_id"), Number(piece, "rarity"))));
        var effectMasters = catalog.PieceEffects.ToDictionary(effect => Number(effect, "id"));
        var capacity = checked(30 + assessment.Combinations.SelectMany(combination => combination.Effects)
            .Where(effect => Number(effectMasters[effect.EffectId], "effect_type") == 11).Sum(effect => effect.EffectValue));
        var cost = pieces.Sum(piece => (long)Number(piece, "cost"));
        if (cost > capacity) throw Error("rescue_kaleidoscope_cost_exceeded", "代行镜阵总容量超过万华镜上限。");
        return new JsonObject
        {
            ["max_cost"] = capacity.ToString(CultureInfo.InvariantCulture), ["cost"] = cost.ToString(CultureInfo.InvariantCulture),
            ["raid_pieces"] = new JsonArray(pieces.Select(piece => (JsonNode)piece.DeepClone()).ToArray()),
            ["piece_effects"] = new JsonArray(pieces.GroupBy(piece => Number(piece, "raid_piece_effect_id")).Select(group => (JsonNode)new JsonObject
                { ["raid_piece_effect_id"] = group.Key.ToString(CultureInfo.InvariantCulture), ["effect_value"] = group.Sum(piece => LongNumber(piece, "effect_value")).ToString(CultureInfo.InvariantCulture) }).ToArray()),
            ["combination_effects"] = new JsonArray(assessment.Combinations.Select(combination => (JsonNode)new JsonObject
            {
                ["raid_piece_element_id"] = combination.ElementId.ToString(CultureInfo.InvariantCulture), ["priority"] = combination.Priority.ToString(CultureInfo.InvariantCulture),
                ["effects"] = new JsonArray(combination.Effects.Select(effect => (JsonNode)new JsonObject
                    { ["raid_piece_effect_id"] = effect.EffectId.ToString(CultureInfo.InvariantCulture), ["effect_value"] = effect.EffectValue.ToString(CultureInfo.InvariantCulture) }).ToArray())
            }).ToArray())
        };
    }

    internal static int ResolveOrdinaryRescueOutcome(JsonObject body, JsonObject deck, int declaredResult,
        bool requireSurvivorEvidence = false)
    {
        var hasSurvivor = body.ContainsKey("units") ? ValidateRescueUnits(body, deck) : (bool?)null;
        if (requireSurvivorEvidence && declaredResult == 1 && hasSurvivor is null)
            throw Error("invalid_rescue_units", "代行战斗需要己方角色状态。");
        // Older ordinary-stage clients omit boss HP, or send an empty boss_info.
        if (body["boss_info"] is not JsonObject boss || !boss.ContainsKey("hp"))
            return hasSurvivor == false ? 2 : declaredResult;
        if (!TryLong(boss["hp"], out var hp) || hp < 0)
            throw Error("invalid_rescue_boss_info", "首领生命值不正确。");
        if (hp > 0) return 2;
        if (hasSurvivor is null) throw Error("invalid_rescue_units", "代行战斗需要己方角色状态。");
        return hasSurvivor.Value ? 1 : 2;
    }

    internal static bool ValidateRescueUnits(JsonObject body, JsonObject deck)
    {
        if (body["units"] is not JsonArray units)
            throw Error("invalid_rescue_units", "代行战斗角色状态不正确。");
        var positions = deck["positions"]!.AsArray().OfType<JsonObject>().ToDictionary(position => Number(position, "pos"), position =>
            position["mercenary"]?["mercenary_info"] is JsonObject guest ? Number(guest, "unit_id") : Number(position, "unit_id"));
        QuestBattleFinishFlowService.ValidateSummonedUnits(body["summoned_units"],
            positions.Select(position => new BattleDeckPositionSnapshot(position.Key, position.Value)).ToArray());
        if (units.Count != positions.Count) throw Error("invalid_rescue_units", "代行战斗角色数量不匹配。");
        var seen = new HashSet<int>();
        var hasSurvivor = false;
        foreach (var unit in units.OfType<JsonObject>())
        {
            var position = Number(unit, "pos");
            if (!seen.Add(position) || !positions.TryGetValue(position, out var id) || id != Number(unit, "unit_id") || !TryLong(unit["hp"], out var hp) || hp < 0)
                throw Error("invalid_rescue_units", "代行战斗角色与冻结编队不匹配。");
            hasSurvivor |= hp > 0;
        }
        if (seen.Count != positions.Count) throw Error("invalid_rescue_units", "代行战斗角色状态不完整。");
        return hasSurvivor;
    }

    private static JsonObject EmptyBattleFinish() => new()
    {
        ["reward"] = new JsonObject { ["user_exp"] = "0", ["unit_exp"] = "0", ["ordinary_coin"] = "0", ["skill_point"] = "0", ["boost_user_exp"] = "0", ["boost_unit_exp"] = "0", ["boost_ordinary_coin"] = "0", ["boost_skill_point"] = "0" },
        ["rewards"] = new JsonArray(), ["extends_rewards"] = null, ["user_status"] = new JsonObject(), ["before_user_status"] = new JsonObject(),
        ["before_user_units"] = new JsonArray(), ["user_units"] = new JsonArray(), ["user_items"] = new JsonArray(), ["stage_mission_statuses"] = new JsonArray(),
        ["released_stage_ids"] = new JsonArray(), ["released_episode_ids"] = new JsonArray(), ["is_first_clear"] = "0", ["skipped_stage_info"] = new JsonArray()
    };

    private static long LongNumber(JsonObject body, string key) => TryLong(body[key], out var value) ? value : throw Error("invalid_rescue_body", "救援参数格式不正确。");

    internal async Task<RescueCompletionSnapshot?> ValidateRequesterStartAsync(long user, int stageId, JsonObject body, CancellationToken ct)
    {
        var identity = ReadCompletionIdentity(body);
        if (identity is null) return null;
        if (!postgresEnabled) throw Error("rescue_requester_storage_unavailable", "请求者代行战斗需要持久化结算。");
        await using var c = new NpgsqlConnection(connectionString);
        await c.OpenAsync(ct);
        await using var t = await c.BeginTransactionAsync(ct);
        if (identity.RequestAuthId == 0)
        {
            // The native successful-deck copy path sets the helper and assured
            // flags, but leaves request_auth_id at its default zero. Resolve only
            // an unambiguous owned, reported result with the exact frozen deck.
            await using var lookup = new NpgsqlCommand("SELECT auth_id,acceptor_snapshot::text FROM player_rescue_requests " +
                "WHERE requester_user_id=@user AND accepted_user_id=@helper AND status=3 AND reward_committed " +
                "AND target_battle_category=1 AND target_battle_id=@stage AND acceptor_snapshot IS NOT NULL LIMIT 101;", c, t);
            lookup.Parameters.AddWithValue("user", user);
            lookup.Parameters.AddWithValue("helper", identity.AcceptUserId);
            lookup.Parameters.AddWithValue("stage", stageId);
            await using var candidates = await lookup.ExecuteReaderAsync(ct);
            RescueCompletionSnapshot? resolved = null;
            var count = 0;
            while (await candidates.ReadAsync(ct))
            {
                if (++count > 100) throw Error("rescue_requester_result_ambiguous", "代行结果无法唯一确认，请重新打开成功编队。");
                var candidate = JsonNode.Parse(candidates.GetString(1))!.AsObject();
                if (candidate["decks"] is not JsonArray candidateDecks || body["deck"] is not JsonArray copiedPositions ||
                    !candidateDecks.OfType<JsonObject>().Any(deck => Number(deck, "deck_id") == NumberOrDefault(candidate, "active_deck_id", 0) &&
                        DeckMatches(copiedPositions, deck["positions"] as JsonArray))) continue;
                if (resolved is not null) throw Error("rescue_requester_result_ambiguous", "代行结果无法唯一确认，请重新打开成功编队。");
                resolved = identity with { RequestAuthId = candidates.GetInt64(0), IsAssured = true };
            }
            return resolved ?? throw Error(count == 0 ? "rescue_requester_result_unavailable" : "rescue_requester_deck_mismatch",
                count == 0 ? "请求者战斗必须使用已报告成功的代行结果。" : "请求者战斗编队与成功代行结果不一致。");
        }
        await using var command = new NpgsqlCommand("SELECT COALESCE(requester_user_id,npc_user_id),accepted_user_id,status,reward_committed,target_battle_id,acceptor_snapshot::text,target_battle_category FROM player_rescue_requests WHERE auth_id=@auth;", c, t);
        command.Parameters.AddWithValue("auth", identity.RequestAuthId);
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct) || reader.GetInt64(0) != user || reader.IsDBNull(1) || reader.GetInt64(1) != identity.AcceptUserId ||
            reader.GetInt32(2) != 3 || !reader.GetBoolean(3) || reader.GetInt32(4) != stageId || reader.IsDBNull(5) || reader.GetInt32(6) != 1)
            throw Error("rescue_requester_result_unavailable", "请求者战斗必须使用已报告成功的代行结果。");
        var snapshot = JsonNode.Parse(reader.GetString(5))!.AsObject();
        if (snapshot["decks"] is not JsonArray decks || body["deck"] is not JsonArray positions ||
            !decks.OfType<JsonObject>().Any(deck => Number(deck, "deck_id") == NumberOrDefault(snapshot, "active_deck_id", 0) && DeckMatches(positions, deck["positions"] as JsonArray)))
            throw Error("rescue_requester_deck_mismatch", "请求者战斗编队与成功代行结果不一致。");
        return identity with { IsAssured = true };
    }

    internal static bool ValidateRequesterFinish(IReadOnlyList<BattleDeckPositionSnapshot> deck, JsonObject body)
    {
        var frozen = deck.Select(position => position.RescueCompletion).SingleOrDefault(identity => identity is not null);
        var supplied = ReadCompletionIdentity(body);
        if (frozen is null)
        {
            if (supplied is not null) throw Error("rescue_requester_ticket_mismatch", "当前战斗没有冻结代行结果。");
            return false;
        }
        if (supplied is null || (supplied.RequestAuthId != 0 && supplied.RequestAuthId != frozen.RequestAuthId) || supplied.AcceptUserId != frozen.AcceptUserId)
            throw Error("rescue_requester_ticket_mismatch", "代行结果与当前战斗不一致。");
        return frozen.IsAssured;
    }

    private static RescueCompletionSnapshot? ReadCompletionIdentity(JsonObject body)
    {
        if (body["rescue_info"] is null) return null;
        if (body["rescue_info"] is not JsonObject info || info.Count != 3 || !TryLong(info["request_auth_id"], out var auth) ||
            !TryLong(info["accept_user_id"], out var helper) || !TryLong(info["is_assured"], out var assured) || assured is not (0 or 1) || auth < 0 || helper < 0)
            throw Error("invalid_rescue_requester_identity", "请求者代行战斗身份不正确。");
        if (auth == 0 && helper == 0 && assured == 0) return null;
        if (helper <= 0 || (auth == 0 && assured != 1)) throw Error("invalid_rescue_requester_identity", "请求者代行战斗身份不正确。");
        return new(auth, helper, assured == 1);
    }

    private static bool DeckMatches(JsonArray supplied, JsonArray? frozen)
    {
        if (frozen is null || supplied.Count != frozen.Count || supplied.Any(position => position is not JsonObject)) return false;
        var expected = frozen.OfType<JsonObject>().ToDictionary(position => Number(position, "pos"));
        var seen = new HashSet<int>();
        foreach (var position in supplied.OfType<JsonObject>())
        {
            var pos = Number(position, "pos");
            if (!seen.Add(pos) || !expected.TryGetValue(pos, out var target) || Number(position, "unit_id") != Number(target, "unit_id"))
                return false;
            if (target["mercenary"] is JsonObject frozenGuest)
            {
                if (position["mercenary"] is not JsonObject guest || new[] { "user_id", "mercenary_id", "auth_id" }.Any(key => LongNumber(guest, key) != LongNumber(frozenGuest, key)))
                    return false;
                continue;
            }
            if (position["mercenary"] is not null) return false;
            var equipment = position["equipments"] as JsonArray;
            var frozenEquipment = target["equipments"] as JsonArray;
            if (equipment is null || frozenEquipment is null) return false;
            var actual = equipment.OfType<JsonObject>().Where(gear => Number(gear, "auth_id") > 0).Select(gear => (Number(gear, "slot"), Number(gear, "auth_id"))).Order().ToArray();
            var wanted = frozenEquipment.OfType<JsonObject>().Where(gear => Number(gear, "auth_id") > 0).Select(gear => (Number(gear, "slot"), Number(gear, "auth_id"))).Order().ToArray();
            if (!actual.SequenceEqual(wanted)) return false;
        }
        return seen.Count == expected.Count;
    }

    private static JsonArray NormalizeRescueDecks(JsonNode? value)
    {
        if (value?.DeepClone() is not JsonArray decks) throw Error("invalid_rescue_decks_body", "代行编队格式不正确。");
        foreach (var deck in decks.OfType<JsonObject>())
        {
            foreach (var key in deck.Select(pair => pair.Key).Where(key => key is not ("deck_id" or "positions" or "auto_settings" or "ruin_id")).ToArray()) deck.Remove(key);
            deck["deck_id"] = Number(deck, "deck_id"); deck["ruin_id"] = 0;
            foreach (var position in (deck["positions"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
            {
                foreach (var key in position.Select(pair => pair.Key).Where(key => key is not ("pos" or "unit_id" or "equipments")).ToArray()) position.Remove(key);
                position["pos"] = Number(position, "pos"); position["unit_id"] = Number(position, "unit_id");
                foreach (var gear in (position["equipments"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
                {
                    foreach (var key in gear.Select(pair => pair.Key).Where(key => key is not ("slot" or "auth_id")).ToArray()) gear.Remove(key);
                    gear["slot"] = Number(gear, "slot"); gear["auth_id"] = Number(gear, "auth_id");
                }
            }
            if (deck["auto_settings"] is JsonObject settings)
            {
                foreach (var key in settings.Select(pair => pair.Key).Where(key => key is not ("auto_timeline" or "auto_loop_start" or "auto_loop_end" or "auto_timeline_skip_setting")).ToArray()) settings.Remove(key);
                foreach (var key in new[] { "auto_loop_start", "auto_loop_end", "auto_timeline_skip_setting" }) settings[key] = Number(settings, key);
                foreach (var entry in (settings["auto_timeline"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
                { entry["id"] = Number(entry, "id"); entry["pos"] = Number(entry, "pos"); entry["auto_setting"] = Number(entry, "auto_setting"); }
            }
        }
        return decks;
    }

    private static void ApplyRescueMercenary(JsonArray decks, JsonNode? value, JsonObject snapshot)
    {
        foreach (var deckRow in decks.OfType<JsonObject>())
            if (deckRow["positions"] is JsonArray deckPositions)
                foreach (var row in deckPositions.OfType<JsonObject>().Where(position => position["mercenary"] is not null).ToArray())
                    deckPositions.Remove(row);
        if (value is null) return;
        if (value is not JsonObject mercenary || !TryLong(mercenary["mercenary_id"], out var slot) || !TryLong(mercenary["auth_id"], out var auth) ||
            slot is < 1 or > 3 || auth <= 0)
            throw Error("invalid_rescue_mercenary", "代行助战身份不正确。");
        var allowed = (snapshot["mercenaries"] as JsonArray ?? new JsonArray()).OfType<JsonObject>().SingleOrDefault(entry =>
            TryLong(entry["mercenary_id"], out var entrySlot) && TryLong(entry["auth_id"], out var entryAuth) && entrySlot == slot && entryAuth == auth);
        if (allowed is null) throw Error("rescue_mercenary_unavailable", "所选助战已变更或不可用，请打开助战列表重新选择后再保存或出战。");
        var pos = Number(mercenary, "pos");
        if (pos is < 1 or > 9) throw Error("invalid_rescue_mercenary", "代行助战位置不正确。");
        var deck = decks.OfType<JsonObject>().SingleOrDefault(row => Number(row, "deck_id") == Number(mercenary, "deck_id"));
        if (deck?["positions"] is not JsonArray positions) throw Error("rescue_mercenary_position_unavailable", "助战位置不在代行编队中。");
        var existing = positions.OfType<JsonObject>().SingleOrDefault(position => Number(position, "pos") == pos);
        if (existing is not null) positions.Remove(existing);
        var guest = allowed.DeepClone().AsObject(); guest["pos"] = pos.ToString(CultureInfo.InvariantCulture);
        var info = allowed["mercenary_info"]!.AsObject();
        var target = new JsonObject { ["pos"] = pos.ToString(CultureInfo.InvariantCulture), ["unit_id"] = "0", ["equipments"] = new JsonArray(), ["mercenary"] = guest, ["rank"] = info["unit_rank"]!.DeepClone(),
            ["skills"] = RescueSkills(info["skills"]!.AsArray()) };
        foreach (var key in new[] { "level", "promotion_level", "skill_max_step", "synonyms", "synonym_max_hp", "synonym_attack" }) target[key] = info[key]!.DeepClone();
        positions.Add(target);
    }

    private static void RestoreRescueMercenary(JsonArray decks, JsonArray previous, JsonObject snapshot)
    {
        var selection = previous.OfType<JsonObject>().SelectMany(deck => (deck["positions"] as JsonArray ?? new JsonArray()).OfType<JsonObject>()
            .Where(position => position["mercenary"] is JsonObject).Select(position => new JsonObject
            {
                ["deck_id"] = deck["deck_id"]!.DeepClone(), ["pos"] = position["pos"]!.DeepClone(),
                ["mercenary_id"] = position["mercenary"]!["mercenary_id"]!.DeepClone(), ["auth_id"] = position["mercenary"]!["auth_id"]!.DeepClone()
            })).SingleOrDefault();
        if (selection is not null && decks.OfType<JsonObject>().Any(deck => Number(deck, "deck_id") == Number(selection, "deck_id")))
            ApplyRescueMercenary(decks, selection, snapshot);
    }

    internal static JsonArray ProjectRescueResultDecks(JsonArray decks)
    {
        var result = decks.DeepClone().AsArray();
        foreach (var deck in result.OfType<JsonObject>())
        {
            var positions = deck["positions"]!.AsArray();
            foreach (var position in positions.OfType<JsonObject>())
            foreach (var gear in position["equipments"]!.AsArray().OfType<JsonObject>())
            {
                // RescueClearDeckInfo constructs UserEquipmentData before filtering
                // empty slots. Repair display copies, keeping the frozen deck intact.
                if (Number(gear, "auth_id") == 0 && gear["additional_parameters"] is null)
                    gear["additional_parameters"] = new JsonObject { ["max_hp"] = "0", ["attack"] = "0" };
            }
            // RescueClearDeckBoard also resolves a character for each of its nine
            // cells, including unoccupied cells. The native model accepts UnitId 0.
            var occupied = positions.OfType<JsonObject>().Select(position => Number(position, "pos")).ToHashSet();
            for (var pos = 1; pos <= 9; pos++)
                if (!occupied.Contains(pos)) positions.Add(new JsonObject
                {
                    ["pos"] = pos.ToString(CultureInfo.InvariantCulture), ["unit_id"] = "0", ["level"] = "0", ["rank"] = "0",
                    ["promotion_level"] = "0", ["skill_max_step"] = "0", ["synonym_max_hp"] = "0", ["synonym_attack"] = "0",
                    ["skills"] = new JsonArray(), ["synonyms"] = new JsonArray(), ["equipments"] = new JsonArray(), ["mercenary"] = null
                });
        }
        return result;
    }

    internal static JsonArray ProjectRescueDecks(JsonArray decks, JsonObject snapshot)
    {
        var units = snapshot["units"]!.AsArray().OfType<JsonObject>().ToDictionary(unit => Number(unit, "unit_id"));
        var equipments = snapshot["equipments"]!.AsArray().OfType<JsonObject>().ToDictionary(gear => Number(gear, "auth_id"));
        var result = decks.DeepClone().AsArray();
        foreach (var deck in result.OfType<JsonObject>())
        foreach (var position in deck["positions"]!.AsArray().OfType<JsonObject>())
        {
            if (!units.TryGetValue(Number(position, "unit_id"), out var unit))
                throw Error("rescue_borrowed_unit_unavailable", "代行编队只能使用请求者快照中的角色。");
            foreach (var field in new[] { "level", "promotion_level", "skill_max_step", "synonyms", "synonym_max_hp", "synonym_attack" })
                position[field] = unit[field]!.DeepClone();
            position["rank"] = unit["unit_rank"]!.DeepClone();
            position["skills"] = RescueSkills(unit["skills"]!.AsArray());
            foreach (var gear in position["equipments"]!.AsArray().OfType<JsonObject>())
            {
                var authId = Number(gear, "auth_id");
                // Native decks retain four slot placeholders even with no mirror equipped.
                if (authId == 0)
                {
                    gear["equipment_id"] = "0"; gear["level"] = "0"; gear["extended_count"] = "0";
                    gear["skills"] = new JsonArray(); gear["additional_parameters"] = null;
                    continue;
                }
                if (!equipments.TryGetValue(authId, out var owned))
                    throw Error("rescue_borrowed_equipment_unavailable", "代行编队只能使用请求者快照中的镜子。");
                foreach (var field in new[] { "equipment_id", "level", "extended_count", "additional_parameters" }) gear[field] = owned[field]!.DeepClone();
                gear["skills"] = RescueSkills(owned["skills"]!.AsArray());
            }
            position["mercenary"] = null;
        }
        return result;
    }

    private static JsonArray RescueSkills(JsonArray skills) => new(skills.OfType<JsonObject>().Select(skill => (JsonNode?)new JsonObject
    {
        ["id"] = (skill["id"] ?? skill["skill_id"])!.DeepClone(),
        ["level"] = (skill["level"] ?? skill["skill_level"])!.DeepClone()
    }).ToArray());

    private static async Task<JsonObject> DetailResponseAsync(NpgsqlConnection c, NpgsqlTransaction t, RequestRow row, CancellationToken ct)
    {
        var request = (await ReadRequestAsync(c, t, row.AuthId, ct))!;
        var snapshot = await ReadRequesterSnapshotAsync(c, t, row.AuthId, ct);
        var state = row.AcceptedUserId is not null ? await ReadAcceptorSnapshotAsync(c, t, row.AuthId, ct) : null;
        return new JsonObject
        {
            ["auth_id"] = row.AuthId.ToString(CultureInfo.InvariantCulture), ["status"] = request["status"]!.DeepClone(),
            ["rescue_request"] = request, ["request_user_info"] = snapshot["request_user_info"]?.DeepClone() ?? RequestUserInfos(new JsonArray(request.DeepClone()))[0]!.DeepClone(),
            ["request_user_units"] = snapshot["units"]!.DeepClone(), ["request_user_equipments"] = snapshot["equipments"]!.DeepClone(),
            ["request_user_raid_pieces"] = snapshot["raid_pieces"]?.DeepClone() ?? new JsonArray(),
            ["request_user_artifact_modules"] = snapshot["artifact_modules"]?.DeepClone() ?? new JsonArray(),
            ["decks"] = (state?["decks"] ?? snapshot["decks"])!.DeepClone(),
            ["request_info"] = new JsonObject { ["sos_count"] = request["sos_count"]!.DeepClone(), ["last_updated_time"] = request["last_updated_time"]!.DeepClone(),
                ["public_type"] = request["public_type"]!.DeepClone(), ["additional_info"] = request["additional_info"]?.DeepClone() }
        };
    }
    private static async Task<RequestRow?> ReadRequestRecordAsync(NpgsqlConnection c, NpgsqlTransaction t, long auth, bool forUpdate, CancellationToken ct) => await FindRequestAsync(c, t, new JsonObject { ["auth_id"] = auth }, forUpdate, ct);
    private const string RequestProjectionSql =
            "SELECT r.auth_id,COALESCE(r.native_rescue_code,r.rescue_code),COALESCE(r.requester_user_id,r.npc_user_id),r.target_event_id,r.target_battle_category,r.target_battle_id," +
            "r.target_battle_level,r.public_type,r.rescue_battle_type,r.status,r.accepted_user_id,r.result_json,r.reward_committed," +
            "r.updated_at,r.requester_snapshot,COALESCE(p.user_rank,1),COALESCE(p.user_name,'【NPC】'),COALESCE(p.favorite_unit_id,0),COALESCE(p.is_favorite_unit_promotion,FALSE)," +
            "CASE WHEN r.requester_user_id IS NOT NULL THEN r.created_at+INTERVAL '24 hours' ELSE " +
            "(SELECT CASE WHEN r.status IN (1,2,4) THEN COALESCE(n.lease_expires_at,n.expires_at) ELSE n.expires_at END " +
            "FROM npc_rescue_commissions n WHERE n.request_auth_id=r.auth_id) END,CURRENT_TIMESTAMP " +
            "FROM player_rescue_requests r LEFT JOIN players p " +
            "ON p.user_id=r.requester_user_id ";

    private static async Task<JsonObject?> ReadRequestAsync(NpgsqlConnection c, NpgsqlTransaction t, long auth, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand(RequestProjectionSql + "WHERE r.auth_id=@auth;", c, t);
        command.Parameters.AddWithValue("auth", auth);
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return null;
        return ReadRequest(reader);
    }

    private static async Task<Dictionary<long, JsonObject>> ReadRequestsAsync(NpgsqlConnection c, NpgsqlTransaction t, long[] ids, CancellationToken ct, DateTimeOffset? now = null)
    {
        var rows = new Dictionary<long, JsonObject>();
        if (ids.Length == 0) return rows;
        await using var command = new NpgsqlCommand(RequestProjectionSql + "WHERE r.auth_id=ANY(@ids)" +
            (now.HasValue ? " AND NOT " + RescueRequestExpiry.ExpiredPredicate("r.") : "") + ";", c, t);
        command.Parameters.AddWithValue("ids", ids);
        if (now is { } time) Bind(command, RescueRequestExpiry.Parameters(time));
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) rows.Add(reader.GetInt64(0), ReadRequest(reader));
        return rows;
    }

    private static JsonObject ReadRequest(NpgsqlDataReader reader)
    {
        var result = reader.IsDBNull(11) ? null : JsonNode.Parse(reader.GetString(11));
        var snapshot = JsonNode.Parse(reader.GetString(14))!.AsObject();
        var status = reader.GetInt32(9);
        var wireStatus = status switch
        {
            0 => 10, 1 => 20, 2 => 30, 3 => reader.GetBoolean(12) ? 50 : 51,
            4 => result is JsonObject body && NumberOrDefault(body, "battle_result_type", 2) == 1 ? 52 : 53, _ => 90
        };
        return new JsonObject
        {
            ["auth_id"] = reader.GetInt64(0).ToString(CultureInfo.InvariantCulture), ["rescue_code"] = reader.GetString(1),
            ["requester_user_id"] = reader.GetInt64(2).ToString(CultureInfo.InvariantCulture),
            ["request_user_id"] = reader.GetInt64(2).ToString(CultureInfo.InvariantCulture),
            ["request_auth_id"] = reader.GetInt64(0).ToString(CultureInfo.InvariantCulture),
            ["user_id"] = reader.GetInt64(2).ToString(CultureInfo.InvariantCulture),
            ["target_event_id"] = reader.GetInt32(3).ToString(CultureInfo.InvariantCulture),
            ["target_battle_category"] = reader.GetInt32(4).ToString(CultureInfo.InvariantCulture),
            ["target_battle_id"] = reader.GetInt32(5).ToString(CultureInfo.InvariantCulture),
            ["target_battle_level"] = reader.GetInt32(6).ToString(CultureInfo.InvariantCulture),
            ["public_type"] = Math.Max(1, reader.GetInt32(7)).ToString(CultureInfo.InvariantCulture),
            ["rescue_battle_type"] = reader.GetInt32(8).ToString(CultureInfo.InvariantCulture),
            ["status"] = wireStatus.ToString(CultureInfo.InvariantCulture), ["database_status"] = status.ToString(CultureInfo.InvariantCulture),
            ["accepted_user_id"] = reader.IsDBNull(10) ? null : reader.GetInt64(10).ToString(CultureInfo.InvariantCulture),
            ["result"] = result, ["reward_committed"] = reader.GetBoolean(12) ? "1" : "0",
            ["last_updated_time"] = ProtocolTime.Format(new DateTimeOffset(reader.GetDateTime(13))),
            ["expires_at"] = reader.IsDBNull(19) ? null : reader.GetFieldValue<DateTimeOffset>(19).ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture),
            ["server_time"] = reader.GetFieldValue<DateTimeOffset>(20).ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture),
            ["sos_count"] = StringValue(snapshot["sos_count"]) ?? "0",
            ["last_sos_time"] = StringValue(snapshot["last_sos_time"]) is { } sosTime && sosTime != "0" ? sosTime : string.Empty,
            ["additional_info"] = snapshot["additional_info"]?.DeepClone(),
            ["user_rank"] = reader.GetInt32(15).ToString(CultureInfo.InvariantCulture), ["user_name"] = snapshot["additional_info"]?["npc_commission"] is JsonObject npc ? "【NPC】" + StringValue(npc["name"]) : reader.GetString(16),
            ["favorite_unit_id"] = reader.GetInt32(17).ToString(CultureInfo.InvariantCulture),
            ["is_view_promotion"] = reader.GetBoolean(18) ? "1" : "0",
            // Native RescueRequestData aliases consumed by the home list.
            ["updated_time"] = ProtocolTime.Format(new DateTimeOffset(reader.GetDateTime(13))),
            ["help_count"] = "0", ["last_help_time"] = string.Empty,
            ["battle_type"] = (reader.GetInt32(4) switch { 1 => 0, 2 => 3, 3 => 4, _ => 0 }).ToString(CultureInfo.InvariantCulture),
            ["battle_id"] = reader.GetInt32(5).ToString(CultureInfo.InvariantCulture),
            ["battle_level"] = reader.GetInt32(6).ToString(CultureInfo.InvariantCulture),
            ["event_id"] = reader.GetInt32(3).ToString(CultureInfo.InvariantCulture),
            ["icon_type"] = "0", ["effectiveness_counts"] = new JsonArray(),
            ["unit_counts"] = new JsonArray(), ["achieved_level"] = "0"
        };
    }
    private void NormalizeLegacyEquipmentParameters(JsonNode node)
    {
        if (equipmentProjection is null) return;
        if (node is JsonObject body)
        {
            // Repair old frozen response snapshots from their frozen ID/level,
            // never from the requester's current inventory or a client override.
            if (body["additional_parameters"] is JsonObject parameters &&
                StringValue(parameters["max_hp"]) == "0" && StringValue(parameters["attack"]) == "0" &&
                int.TryParse(StringValue(body["equipment_id"]), out var equipmentId) && equipmentId > 0 &&
                int.TryParse(StringValue(body["level"]), out var level) && level > 0)
                body["additional_parameters"] = equipmentProjection.BuildParameters(equipmentId, level);
            foreach (var child in body.Select(entry => entry.Value))
                if (child is not null) NormalizeLegacyEquipmentParameters(child);
        }
        else if (node is JsonArray array)
            foreach (var child in array)
                if (child is not null) NormalizeLegacyEquipmentParameters(child);
    }

    // RescueRequestData.UpdateData parses every nonempty last_sos_time with
    // DateTime.ParseExact; unlike other native timestamps, "0" is not a sentinel.
    // Also repair pre-fix persisted operation responses on replay, without
    // rewriting player requests or repeating the original mutation.
    private static void NormalizeLegacyRescueTimes(JsonNode node)
    {
        if (node is JsonObject body)
        {
            foreach (var key in new[] { "last_sos_time", "last_help_time" })
                if (StringValue(body[key]) == "0") body[key] = string.Empty;
            foreach (var child in body.Select(entry => entry.Value))
                if (child is not null) NormalizeLegacyRescueTimes(child);
        }
        else if (node is JsonArray array)
            foreach (var child in array)
                if (child is not null) NormalizeLegacyRescueTimes(child);
    }
    private static async Task<JsonArray> QueryRequestsAsync(NpgsqlConnection c, NpgsqlTransaction t, string predicate, (string Name, object Value)[] values, CancellationToken ct)
    {
        var ids = new List<long>();
        await using (var command = new NpgsqlCommand("SELECT auth_id FROM player_rescue_requests WHERE " + predicate + " ORDER BY created_at DESC LIMIT 100;", c, t))
        {
            foreach (var value in values) command.Parameters.AddWithValue(value.Name, value.Value);
            await using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct)) ids.Add(reader.GetInt64(0));
        }
        var rows = await ReadRequestsAsync(c, t, ids.ToArray(), ct);
        var result = new JsonArray();
        foreach (var id in ids)
            if (rows.TryGetValue(id, out var row)) result.Add(row);
        return result;
    }
    private static void RequireAcceptableBody(JsonObject body)
    {
        if (body["target_event_id"] is not JsonValue eventId || !eventId.TryGetValue<int>(out var eventNumber) || eventNumber < 0 ||
            body["target_battle_category"] is not JsonValue category || !category.TryGetValue<int>(out var categoryNumber) || categoryNumber <= 0 ||
            body["filter_condition"] is not JsonObject filter || filter["public_types"] is not JsonArray publicTypes ||
            filter["rescue_request_setting_ids"] is not JsonArray settingIds ||
            publicTypes.Any(item => item is not JsonValue value || !value.TryGetValue<int>(out var type) || type is not (1 or 2)) ||
            settingIds.Any(item => item is not JsonValue value || !value.TryGetValue<int>(out var id) || id <= 0))
            throw Error("invalid_rescue_acceptable_request_list_body", "The acceptable rescue list request must contain the native filter context.");
    }
    private static int Number(JsonObject body, string key) { if (body[key] is JsonValue value && (value.TryGetValue<int>(out var number) || value.TryGetValue<string>(out var raw) && int.TryParse(raw, out number))) return number; throw Error("invalid_rescue_body", "救援参数格式不正确。"); }
    private static int NumberOrDefault(JsonObject body, string key, int fallback) { if (body[key] is JsonValue value && value.TryGetValue<int>(out var number)) return number; if (body[key] is JsonValue text && text.TryGetValue<string>(out var raw) && int.TryParse(raw, out number)) return number; return fallback; }
    private static bool TryLong(JsonNode? node, out long value)
    {
        value = 0;
        return node is JsonValue scalar &&
            (scalar.TryGetValue<long>(out value) || scalar.TryGetValue<int>(out var number) && (value = number) >= 0 ||
             scalar.TryGetValue<string>(out var text) && long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out value)) && value >= 0;
    }
    private static string? StringValue(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : node?.ToJsonString().Trim('"');
    private static async Task NormalizeLegacyRescueCodesAsync(NpgsqlConnection c, NpgsqlTransaction t, JsonNode response, CancellationToken ct)
    {
        var objects = new List<JsonObject>();
        void Visit(JsonNode? node)
        {
            if (node is JsonObject obj)
            {
                if (obj["rescue_code"] is JsonValue value && value.TryGetValue<string>(out var code) && !IsNativeRescueCode(code))
                    objects.Add(obj);
                foreach (var child in obj) Visit(child.Value);
            }
            else if (node is JsonArray array) foreach (var child in array) Visit(child);
        }
        Visit(response);
        if (objects.Count == 0) return;
        var codes = objects.Select(obj => obj["rescue_code"]!.GetValue<string>()).Distinct().ToArray();
        var aliases = new Dictionary<string, string>(StringComparer.Ordinal);
        await using (var command = new NpgsqlCommand("SELECT rescue_code,native_rescue_code FROM player_rescue_requests WHERE rescue_code=ANY(@codes) AND native_rescue_code IS NOT NULL;", c, t))
        {
            command.Parameters.AddWithValue("codes", codes);
            await using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct)) aliases.Add(reader.GetString(0), reader.GetString(1));
        }
        foreach (var obj in objects)
            if (aliases.TryGetValue(obj["rescue_code"]!.GetValue<string>(), out var alias)) obj["rescue_code"] = alias;
    }
    private static string GenerateCode() => Convert.ToHexString(RandomNumberGenerator.GetBytes(6));
    internal const string NativeRescueCodeAlphabet = "23458defhjmnrtABDEFGHJLMNQRT";
    internal static bool IsNativeRescueCode(string code) => code.Length == 9 && code.All(NativeRescueCodeAlphabet.Contains);
    internal static string GenerateNativeRescueCode() => new(Enumerable.Range(0, 9)
        .Select(_ => NativeRescueCodeAlphabet[RandomNumberGenerator.GetInt32(NativeRescueCodeAlphabet.Length)]).ToArray());
    private static JsonNode Jsonb(JsonNode node) => node.DeepClone();
    private static async Task<object?> ScalarAsync(NpgsqlConnection c, NpgsqlTransaction t, string sql, CancellationToken ct, params (string Name, object Value)[] values) { await using var command = new NpgsqlCommand(sql, c, t); Bind(command, values); return await command.ExecuteScalarAsync(ct); }
    private static async Task ExecuteAsync(NpgsqlConnection c, NpgsqlTransaction t, string sql, CancellationToken ct, params (string Name, object Value)[] values) { await using var command = new NpgsqlCommand(sql, c, t); Bind(command, values); await command.ExecuteNonQueryAsync(ct); }
    private static void Bind(NpgsqlCommand command, params (string Name, object Value)[] values) { foreach (var (name, value) in values) { if (value is JsonNode node) command.Parameters.Add(name, NpgsqlDbType.Jsonb).Value = node.ToJsonString(); else command.Parameters.AddWithValue(name, value); } }
    // RescueRequesterUserData.UpdateDecks unconditionally constructs a timeline
    // for every returned deck, including unchanged/empty decks. Unlike ordinary
    // user decks, a null setting crashes both SaveRescueDeck and Home recovery.
    // Project the native Init defaults without rewriting frozen decks or receipts.
    internal static void NormalizeRescueDeckAutoSettings(JsonNode node)
    {
        if (node is JsonObject obj)
        {
            if (obj.ContainsKey("deck_id") && obj["positions"] is JsonArray &&
                obj.ContainsKey("auto_settings") && obj["auto_settings"] is null)
            {
                obj["auto_settings"] = new JsonObject
                {
                    ["deck_id"] = obj["deck_id"]!.DeepClone(),
                    ["ruin_id"] = "0", ["deck_group_id"] = "0",
                    ["auto_loop_start"] = "1", ["auto_loop_end"] = "6",
                    ["auto_timeline_skip_setting"] = "0",
                    ["auto_timeline"] = new JsonArray(Enumerable.Range(1, 24)
                        .Select(id => (JsonNode)new JsonObject
                        {
                            ["id"] = id.ToString(CultureInfo.InvariantCulture),
                            ["pos"] = (id <= 6 ? id : 0).ToString(CultureInfo.InvariantCulture),
                            ["auto_setting"] = id <= 6 ? "14" : "10"
                        }).ToArray())
                };
            }
            foreach (var child in obj.Select(pair => pair.Value))
                if (child is not null) NormalizeRescueDeckAutoSettings(child);
        }
        else if (node is JsonArray array)
            foreach (var child in array)
                if (child is not null) NormalizeRescueDeckAutoSettings(child);
    }

    private static ProtocolException Error(string code, string message) => new(code, message);
}
