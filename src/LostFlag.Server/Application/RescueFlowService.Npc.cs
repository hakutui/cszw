using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Npgsql;

namespace LostFlag.Server.Application;

internal sealed partial class RescueFlowService
{
    private bool NpcEnabled => configuration.GetValue("NpcRescue:Enabled", false);
    private static bool IsNpcRequester(long user) => user is >= 1900000000 and <= 1999999999;
    private const string LiveNpcCommission = " FROM npc_rescue_commissions n JOIN npc_rescue_batches b USING (batch_id) " +
        "WHERE n.request_auth_id=player_rescue_requests.auth_id AND n.expires_at>@npc_now AND n.completed_at IS NULL AND b.retired_at IS NULL";
    private const string NpcAvailablePredicate = "status=0 AND (npc_user_id IS NULL OR (@npc_enabled AND EXISTS(SELECT 1" + LiveNpcCommission + ")))";
    private static readonly Lazy<NpcRescueCatalog> NpcCatalog = new(NpcRescueCatalog.Load);
    // Fixed hourly product quota; legacy BatchSize/Weights settings must not change it.
    internal static IReadOnlyList<int> NpcBatchQualities { get; } = Array.AsReadOnly(
        Enumerable.Range(1, 3).SelectMany(quality => Enumerable.Repeat(quality, 5)).ToArray());

    private async Task EnsureNpcBatchAsync(NpgsqlConnection c, NpgsqlTransaction t, DateTimeOffset now, CancellationToken ct)
    {
        var content = services?.GetService<ContentReleaseRequestSnapshotAccessor>()?.Current;
        var activity = services?.GetService<EventCompatibilitySnapshotAccessor>()?.Current;
        var resolvedAt = content?.ResolvedAtUtc ?? now;
        var deployment = activity?.Deployment;
        var revision = activity?.ResolvedRevision;
        var targets = Array.Empty<NativeRescueRequestSetting>();
        NpcRescuePeriod? period = null;
        if (deployment is not null && revision is not null && deployment.IsCurrentAt(resolvedAt) &&
            revision.ContentState == EventContentState.Published && revision.RevisionId == deployment.RevisionId &&
            services!.GetRequiredService<RecoveredEventCatalog>().TryGetGroup(deployment.EventGroupId, out var group) && group is not null)
        {
            var allowedBattles = await ActiveCompatibilityBattleIdsAsync(ct);
            var configured = configuration.GetSection("NpcRescue:BattleIds").Get<int[]>() ?? [];
            targets = NativeRescueRequestSettingCatalog.Instance.PublishedSettings(compatibilityEnabled)
                .Where(setting => setting.BattleCategory == 1 && setting.EventId == group.RootEvent.EventId &&
                    allowedBattles.Contains(setting.BattleId) &&
                    FollowupEventBonusCatalog.Default.TryGetStage(setting.BattleId, out var stage) && stage!.Difficulty == 3 &&
                    (configured.Length == 0 || configured.Contains(setting.BattleId)))
                .DistinctBy(setting => setting.BattleId).ToArray();
            if (targets.Length > 0)
            {
                var supportedClient = configuration.GetValue<int>("ServerProtection:MinimumClientVersionCode");
                var pools = services!.GetRequiredService<LaunchGachaPublicationService>().Resolve(content, activity, resolvedAt, supportedClient)
                    .Where(pool => pool.Pool.EventGroupId == group.EventGroupId)
                    .OrderBy(pool => pool.Pool.PoolId).ToArray();
                var ordinaryEventOrdinal = services!.GetRequiredService<RecoveredEventCatalog>().Groups.Count(candidate =>
                    candidate.RootEvent.EventType == 10 && candidate.EventGroupId <= group.EventGroupId);
                period = new(deployment.DeploymentId, revision.RevisionId, group.EventGroupId, pools, ordinaryEventOrdinal);
            }
        }

        await ScalarAsync(c, t, "SELECT pg_advisory_xact_lock(54961620261112);", ct);
        // A request frozen before a cutover cannot retire a board created by a newer request.
        if (await ScalarAsync(c, t, "SELECT 1 FROM npc_rescue_batches WHERE starts_at>@now LIMIT 1;", ct, ("now", resolvedAt)) is not null)
            return;
        if (period is not null && await ScalarAsync(c, t,
            "SELECT 1 FROM npc_rescue_batches WHERE publication_key=@key AND refresh_at>@now AND retired_at IS NULL;", ct,
            ("key", period.BatchKey), ("now", resolvedAt)) is not null)
            return;

        await ExecuteAsync(c, t, "UPDATE npc_rescue_batches SET retired_at=@now WHERE retired_at IS NULL;", ct, ("now", resolvedAt));
        if (period is null) return;

        var refresh = DateTimeOffset.FromUnixTimeSeconds(resolvedAt.ToUnixTimeSeconds() / 3600 * 3600 + 3600);
        if (deployment!.EffectiveEndsAtUtc < refresh) refresh = deployment.EffectiveEndsAtUtc;
        foreach (var pool in period.Pools)
            if (pool.EndsAtUtc < refresh) refresh = pool.EndsAtUtc;
        if (refresh <= now) return;

        var catalog = NpcCatalog.Value;
        var count = NpcBatchQualities.Count;
        var unitsCount = configuration.GetValue("NpcRescue:UnitCount", 15);
        var mirrorCount = configuration.GetValue("NpcRescue:MirrorCount", 16);
        if (unitsCount < NpcRescueCatalog.TeamSize || unitsCount > catalog.Units.Count ||
            mirrorCount < NpcRescueCatalog.TeamSize || mirrorCount > catalog.Mirrors.Count)
            throw new InvalidDataException("NPC rescue configuration is outside its supported bounds.");
        var rewards = new[] { 0L, configuration.GetValue("NpcRescue:Rewards:1", 50L), configuration.GetValue("NpcRescue:Rewards:2", 75L), configuration.GetValue("NpcRescue:Rewards:3", 100L) };
        if (rewards.Skip(1).Any(x => x is < 1 or > 100000)) throw new InvalidDataException("NPC rewards are invalid.");
        var projection = equipmentProjection ?? throw new InvalidDataException("NPC equipment projection is not configured.");
        var skills = services!.GetRequiredService<UnitSkillLevelUpCatalog>();
        var roster = catalog.CreateRoster(period, services!.GetRequiredService<AlphaPlayableUnitCatalog>(), skills);
        var recent = new Dictionary<string, long>(StringComparer.Ordinal);
        await using (var command = new NpgsqlCommand("SELECT DISTINCT ON (n.npc_id) n.npc_id,b.starts_at,n.ordinal " +
            "FROM npc_rescue_commissions n JOIN npc_rescue_batches b USING (batch_id) " +
            "WHERE b.starts_at>=@since AND b.starts_at<=@start ORDER BY n.npc_id,b.starts_at DESC,n.ordinal DESC;", c, t))
        {
            command.Parameters.AddWithValue("since", resolvedAt.AddDays(-1));
            command.Parameters.AddWithValue("start", resolvedAt);
            await using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
                recent[reader.GetString(0)] = new DateTimeOffset(reader.GetDateTime(1)).ToUnixTimeSeconds() * 1000 + reader.GetInt32(2);
        }
        var actorUses = new Dictionary<string, int>(StringComparer.Ordinal);
        var avatarUses = new Dictionary<int, int>();
        var actorsByQuality = catalog.Actors.Where(actor => actor.Enabled).GroupBy(actor => actor.Quality)
            .ToDictionary(group => group.Key, group => group.ToArray());
        var batchId = await ScalarAsync(c, t, """
            INSERT INTO npc_rescue_batches(starts_at,refresh_at,catalog_revision,configured_count,created_at,publication_key)
            VALUES(@start,@refresh,@revision,@count,@now,@key) RETURNING batch_id;
            """, ct, ("start", resolvedAt), ("refresh", refresh), ("revision", NpcRescueCatalog.Revision),
            ("count", count), ("now", now), ("key", period.BatchKey));
        for (var i = 1; i <= count; i++)
        {
            var quality = NpcBatchQualities[i - 1];
            var actor = PickNpcActor(actorsByQuality[quality], actorUses, avatarUses, recent);
            recent[actor.Id] = resolvedAt.ToUnixTimeSeconds() * 1000 + i;
            var target = targets[RandomNumberGenerator.GetInt32(targets.Length)];
            var unitIds = roster.PickUnits(unitsCount);
            var mirrorIds = ShuffleNpc(catalog.Mirrors.Select(mirror => mirror.EquipmentId)).Take(mirrorCount).ToArray();
            var snapshot = catalog.BuildSnapshot(actor, quality, rewards[quality], unitIds, mirrorIds, projection, skills, period);
            snapshot["decks"] = ProjectRescueDecks(snapshot["decks"]!.AsArray(), snapshot);
            var actorIndex = catalog.Actors.ToList().IndexOf(actor);
            var npcUser = 1900000000L + actorIndex;
            snapshot["request_user_info"] = new JsonObject
            {
                ["user_id"] = npcUser.ToString(CultureInfo.InvariantCulture), ["user_rank"] = "1", ["user_name"] = "【NPC】" + actor.Name,
                ["favorite_unit_id"] = actor.AvatarUnitId.ToString(CultureInfo.InvariantCulture), ["is_view_promotion"] = "0",
                ["additional_info"] = snapshot["additional_info"]!.DeepClone()
            };
            var auth = Convert.ToInt64(await ScalarAsync(c, t,
                "INSERT INTO player_rescue_requests(rescue_code,requester_user_id,npc_user_id,target_event_id,target_battle_category,target_battle_id,target_battle_level,public_type,rescue_battle_type,status,requester_snapshot,created_at,updated_at) " +
                "VALUES(@code,NULL,@npc,@event,1,@battle,0,1,2,0,@snapshot,@now,@now) RETURNING auth_id;", ct,
                ("code", "NPC-" + GenerateCode()), ("npc", npcUser), ("event", target.EventId), ("battle", target.BattleId), ("snapshot", Jsonb(snapshot)), ("now", now)), CultureInfo.InvariantCulture);
            await ExecuteAsync(c, t, "INSERT INTO npc_rescue_commissions(request_auth_id,batch_id,ordinal,npc_id,quality,reward_point,expires_at) VALUES(@auth,@batch,@ordinal,@npc,@quality,@reward,@refresh);", ct,
                ("auth", auth), ("batch", batchId!), ("ordinal", i), ("npc", actor.Id), ("quality", quality), ("reward", rewards[quality]), ("refresh", refresh));
        }
    }

    internal static NpcRescueActor PickNpcActor(IReadOnlyList<NpcRescueActor> actors,
        Dictionary<string, int> actorUses, Dictionary<int, int> avatarUses, IReadOnlyDictionary<string, long> recent)
    {
        // Exhaust each quality's identities before repeating. Shared soldier portraits
        // also wait behind unused portraits; equally eligible actors stay random.
        var leastUses = actors.Min(x => actorUses.GetValueOrDefault(x.Id));
        var candidates = actors.Where(x => actorUses.GetValueOrDefault(x.Id) == leastUses).ToArray();
        var leastAvatarUses = candidates.Min(x => avatarUses.GetValueOrDefault(x.AvatarUnitId));
        candidates = candidates.Where(x => avatarUses.GetValueOrDefault(x.AvatarUnitId) == leastAvatarUses).ToArray();
        var leastRecent = candidates.Min(x => recent.GetValueOrDefault(x.Id));
        candidates = candidates.Where(x => recent.GetValueOrDefault(x.Id) == leastRecent).ToArray();
        var actor = candidates[RandomNumberGenerator.GetInt32(candidates.Length)];
        actorUses[actor.Id] = leastUses + 1;
        avatarUses[actor.AvatarUnitId] = leastAvatarUses + 1;
        return actor;
    }

    private static int[] ShuffleNpc(IEnumerable<int> source)
    {
        var values = source.ToArray();
        for (var i = values.Length - 1; i > 0; i--)
        {
            var j = RandomNumberGenerator.GetInt32(i + 1);
            (values[i], values[j]) = (values[j], values[i]);
        }
        return values;
    }

    private static async Task ReleaseExpiredNpcAsync(NpgsqlConnection c, NpgsqlTransaction t, long user, DateTimeOffset now, CancellationToken ct)
    {
        var expired = new List<long>();
        await using (var command = new NpgsqlCommand("SELECT r.auth_id FROM player_rescue_requests r JOIN npc_rescue_commissions n ON n.request_auth_id=r.auth_id " +
            "WHERE r.status IN (1,2,4) AND n.completed_at IS NULL AND n.lease_expires_at<=@now ORDER BY r.auth_id LIMIT 500 FOR UPDATE OF r SKIP LOCKED;", c, t))
        {
            command.Parameters.AddWithValue("now", now);
            await using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct)) expired.Add(reader.GetInt64(0));
        }
        foreach (var auth in expired) await ReopenNpcAsync(c, t, auth, now, ct);
    }

    private static async Task ReopenNpcAsync(NpgsqlConnection c, NpgsqlTransaction t, long auth, DateTimeOffset now, CancellationToken ct)
    {
        // A new request identity fences every prior accept/start/finish replay.
        // Preserve the old attempt and its snapshots instead of overwriting it.
        var expires = await ScalarAsync(c, t, "SELECT n.expires_at FROM npc_rescue_commissions n WHERE n.request_auth_id=@auth AND n.completed_at IS NULL FOR UPDATE;", ct, ("auth", auth));
        if (expires is null) throw Error("npc_rescue_unavailable", "此NPC委托已结束。");
        await ExecuteAsync(c, t, "UPDATE player_rescue_requests SET status=5,reward_committed=TRUE,updated_at=@now WHERE auth_id=@auth;", ct, ("auth", auth), ("now", now));
        if ((DateTime)expires <= now.UtcDateTime || await ScalarAsync(c, t,
            "SELECT 1 FROM npc_rescue_commissions n JOIN npc_rescue_batches b USING (batch_id) WHERE n.request_auth_id=@auth AND b.retired_at IS NOT NULL;",
            ct, ("auth", auth)) is not null) return;
        var replacement = await ScalarAsync(c, t, "INSERT INTO player_rescue_requests(rescue_code,requester_user_id,npc_user_id,target_event_id,target_battle_category,target_battle_id,target_battle_level,public_type,rescue_battle_type,status,requester_snapshot,created_at,updated_at) " +
            "SELECT @code,NULL,npc_user_id,target_event_id,target_battle_category,target_battle_id,target_battle_level,public_type,rescue_battle_type,0,requester_snapshot,@now,@now FROM player_rescue_requests WHERE auth_id=@auth RETURNING auth_id;", ct,
            ("auth", auth), ("code", "NPC-" + GenerateCode()), ("now", now));
        await ExecuteAsync(c, t, "UPDATE npc_rescue_commissions SET request_auth_id=@new,lease_expires_at=NULL WHERE request_auth_id=@auth;", ct, ("new", replacement!), ("auth", auth));
    }

    private async Task PrepareNpcAcceptAsync(NpgsqlConnection c, NpgsqlTransaction t, long auth, DateTimeOffset now, CancellationToken ct)
    {
        if (!NpcEnabled) throw Error("npc_rescue_unavailable", "NPC委托尚未开放。");
        var expires = await ScalarAsync(c, t, "SELECT n.expires_at FROM npc_rescue_commissions n JOIN npc_rescue_batches b USING (batch_id) " +
            "WHERE n.request_auth_id=@auth AND n.completed_at IS NULL AND b.retired_at IS NULL;", ct, ("auth", auth));
        if (expires is not DateTime expiry || new DateTimeOffset(DateTime.SpecifyKind(expiry, DateTimeKind.Utc)) <= now)
            throw Error("npc_rescue_expired", "NPC委托已刷新，请刷新列表后重新选择。");
        var status = Convert.ToInt32(await ScalarAsync(c, t, "SELECT status FROM player_rescue_requests WHERE auth_id=@auth;", ct, ("auth", auth)), CultureInfo.InvariantCulture);
        if (status != 0) throw Error("rescue_request_unavailable", "此NPC委托已被其他玩家承接，请选择其他委托。");
        var leaseMinutes = configuration.GetValue("NpcRescue:LeaseMinutes", 20);
        if (leaseMinutes is < 2 or > 120) throw new InvalidDataException("NPC lease duration is invalid.");
        await ExecuteAsync(c, t, "UPDATE npc_rescue_commissions SET lease_expires_at=@lease WHERE request_auth_id=@auth;", ct, ("lease", now.AddMinutes(leaseMinutes)), ("auth", auth));
    }

    private static async Task FinishNpcAsync(NpgsqlConnection c, NpgsqlTransaction t, long user, long auth, bool success, DateTimeOffset now, CancellationToken ct)
    {
        var point = await ScalarAsync(c, t, "SELECT reward_point FROM npc_rescue_commissions WHERE request_auth_id=@auth AND completed_at IS NULL AND lease_expires_at>@now FOR UPDATE;", ct,
            ("auth", auth), ("now", now));
        if (point is null) throw Error("npc_rescue_lease_expired", "NPC委托的承接时间已结束，请刷新列表。");
        if (!success) return;
        await RecordRescueSuccessAsync(c, t, user, auth, npc: true, Convert.ToInt64(point, CultureInfo.InvariantCulture), now, ct);
        await ExecuteAsync(c, t, "UPDATE npc_rescue_commissions SET completed_by=@user,completed_at=@now WHERE request_auth_id=@auth;", ct, ("user", user), ("now", now), ("auth", auth));
    }

    private static async Task<bool> CancelNpcAsync(NpgsqlConnection c, NpgsqlTransaction t, long user, RequestRow row, DateTimeOffset now, CancellationToken ct)
    {
        if (!IsNpcRequester(row.RequesterUserId)) return false;
        if (row.AcceptedUserId != user || row.RewardCommitted) throw Error("rescue_not_owner", "无权取消此NPC委托。");
        if (row.Status == 3) throw Error("npc_rescue_already_succeeded", "此NPC委托已经完成，请领取报酬。");
        if (row.Status is not (1 or 2 or 4)) throw Error("rescue_cancel_unavailable", "当前NPC委托不能取消。");
        await ReopenNpcAsync(c, t, row.AuthId, now, ct);
        return true;
    }

    private async Task ProjectNpcUiAsync(NpgsqlConnection c, NpgsqlTransaction t, long user, JsonObject response,
        DateTimeOffset now, CancellationToken ct)
    {
        var remaining = await RescueRewardRemainingAsync(c, t, user, npc: true, now, ct);
        var humanRemaining = await RescueRewardRemainingAsync(c, t, user, npc: false, now, ct);
        var serverTime = now.ToUnixTimeSeconds();
        // Installed clients accept LFNC1 only with a quota of three and an hourly timestamp.
        const int legacyLimit = 3;
        var legacyRemaining = Math.Min(remaining, legacyLimit);
        var nextHour = serverTime / 3600 * 3600 + 3600;
        var refresh = await ScalarAsync(c, t, "SELECT MAX(refresh_at) FROM npc_rescue_batches WHERE refresh_at>@now AND retired_at IS NULL;", ct, ("now", now));
        var refreshAt = refresh is DateTime value
            ? new DateTimeOffset(DateTime.SpecifyKind(value, DateTimeKind.Utc)).ToUnixTimeSeconds()
            : nextHour;
        void Visit(JsonNode? node)
        {
            if (node is JsonObject obj)
            {
                if (obj["additional_info"]?["npc_commission"] is JsonObject npc && obj.ContainsKey("user_name"))
                {
                    npc["refresh_at"] = refreshAt;
                    npc["daily_remaining"] = remaining;
                    npc["daily_limit"] = DailyRewardLimit;
                    npc["server_time"] = serverTime;
                    var name = "【NPC】" + npc["name"]!.GetValue<string>();
                    obj["user_name"] = name + "\nLFNC1|" + string.Join('|', StringValue(npc["quality"]), StringValue(npc["reward_point"]),
                        nextHour.ToString(CultureInfo.InvariantCulture), legacyRemaining.ToString(CultureInfo.InvariantCulture),
                        serverTime.ToString(CultureInfo.InvariantCulture), StringValue(npc["npc_id"]), StringValue(npc["message"]));
                    obj["favorite_unit_id"] = StringValue(npc["avatar_unit_id"]);
                }
                foreach (var child in obj.ToArray()) Visit(child.Value);
            }
            else if (node is JsonArray array) foreach (var child in array) Visit(child);
        }
        Visit(response);
        if (response["rescue_requests"] is JsonArray requests && response.ContainsKey("request_user_infos"))
            response["request_user_infos"] = RequestUserInfos(requests);
        if (response["rescue_request"] is JsonObject request && request["additional_info"]?["npc_commission"] is JsonObject && response.ContainsKey("request_user_info"))
            response["request_user_info"] = RequestUserInfos(new JsonArray(request.DeepClone()))[0]!.DeepClone();
        var resetAt = new DateTimeOffset(GameBusinessCalendar.GetBusinessDate(now).AddDays(1).ToDateTime(TimeOnly.MinValue),
            ProtocolTime.JapanOffset).Add(GameBusinessCalendar.DailyResetOffset);
        response["npc_rescue_board"] = new JsonObject
        {
            ["daily_remaining"] = legacyRemaining, ["daily_limit"] = legacyLimit, ["refresh_at"] = nextHour,
            ["human_daily_remaining"] = Math.Min(humanRemaining, legacyLimit), ["human_daily_limit"] = legacyLimit,
            ["server_time"] = serverTime, ["daily_reset_at"] = resetAt.ToUnixTimeSeconds(),
            ["reward_daily_remaining"] = remaining, ["reward_daily_limit"] = DailyRewardLimit,
            ["human_reward_daily_remaining"] = humanRemaining, ["human_reward_daily_limit"] = DailyRewardLimit,
            ["next_batch_at"] = refreshAt
        };
    }
}
