using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Protocol;
using Npgsql;

namespace LostFlag.Server.Storage;

internal sealed class PostgresLaunchEventMissionStore(
    IConfiguration configuration, PostgresPlayerAssetStore assets, LaunchEventMissionCatalog catalog,
    TimeProvider? timeProvider = null)
{
    private const string Route = "launch_mission/reward_gain";
    private readonly string connectionString = configuration.GetConnectionString("LostFlag")
        ?? throw new InvalidOperationException("LostFlag PostgreSQL connection is required.");
    private readonly TimeProvider clock = timeProvider ?? TimeProvider.System;

    public async Task<IReadOnlyList<LaunchMissionProgress>> ListAsync(long userId,
        EventReleaseDeployment deployment, DateTimeOffset now, CancellationToken ct)
    {
        await using var c = new NpgsqlConnection(connectionString);
        await c.OpenAsync(ct);
        return await ReadProgressAsync(c, null, userId, deployment, now, ct);
    }

    public async Task<JsonObject> ClaimAsync(long userId, IReadOnlyList<int> ids, string? requestedOperation,
        EventReleaseDeployment? deployment, DateTimeOffset now, CancellationToken ct,
        Guid? contentReleaseRevisionId = null, bool isBulkClaim = false,
        string? legacyReceiptOperation = null, IReadOnlyList<int>? legacyReceiptIds = null)
    {
        var missions = ids.Select(id => catalog.TryGet(id, out var m) ? m! : throw Failure("invalid_mission_reward_gain_body")).ToArray();
        if (missions.Length is < 1 or > 138 || missions.Select(m => m.MissionId).Distinct().Count() != missions.Length ||
            missions.Select(m => LaunchEventMissionCatalog.ResolveMissionFamily(m.EventGroupId)).Distinct().Count() != 1)
            throw Failure("invalid_mission_reward_gain_body");
        isBulkClaim |= missions.Length > 1;
        var fingerprint = string.Join(',', ids.Order());
        if (fingerprint.Length > 128) fingerprint = JsonSemanticFingerprint.Compute(new JsonObject { ["ids"] = fingerprint });
        await using var c = new NpgsqlConnection(connectionString);
        await c.OpenAsync(ct);
        await using var t = await c.BeginTransactionAsync(ct);
        await ExecuteAsync(c, t, "SET LOCAL lock_timeout = '5s';", ct);
        await PostgresPlayerAssetLock.AcquireAsync(c, t, userId, ct);
        // Only replay a completed pre-upgrade mixed receipt. Never execute or grant
        // the overlapping legacy launch IDs again, and never relax new batch shape.
        if (legacyReceiptIds is not null && !ids.Order().SequenceEqual(legacyReceiptIds.Order()))
        {
            var oldMissions = legacyReceiptIds.Select(id => catalog.TryGet(id, out var m) ? m : null).ToArray();
            if (oldMissions.Length is >= 1 and <= 138 && oldMissions.All(m => m is not null) &&
                oldMissions.Select(m => LaunchEventMissionCatalog.ResolveMissionFamily(m!.EventGroupId)).Distinct().Count() == 1)
            {
                var oldFingerprint = string.Join(',', legacyReceiptIds.Order());
                if (oldFingerprint.Length > 128) oldFingerprint = JsonSemanticFingerprint.Compute(new JsonObject { ["ids"] = oldFingerprint });
                var oldOperation = BuildOperationId(oldMissions!, requestedOperation, now);
                string? oldResponse;
                if (requestedOperation is not null)
                    oldResponse = await PostgresPlayerOperationStore.ReadCompletedAsync(c, t, userId, Route, oldOperation, oldFingerprint, ct);
                else
                {
                    var receiptMissions = catalog.Missions.Where(m => oldMissions.Any(s =>
                        s!.MissionId == m.MissionId || s.PrerequisiteMissionId == m.MissionId)).ToArray();
                    var oldProgress = await ReadProgressAsync(c, t, userId, deployment, now, ct, receiptMissions);
                    oldResponse = oldMissions.All(m => oldProgress.Any(p => p.Mission.MissionId == m!.MissionId && p.Claimed))
                        ? await PostgresPlayerOperationStore.ReadCompletedAsync(c, t, userId, Route, legacyReceiptOperation ?? oldOperation, oldFingerprint, ct)
                        : null;
                    oldResponse ??= await PostgresPlayerOperationStore.ReadCompletedAsync(c, t, userId, Route,
                        BuildBulkOperationId(oldMissions!, oldProgress, now), oldFingerprint, ct);
                }
                if (oldResponse is not null)
                {
                    await t.CommitAsync(ct);
                    return JsonNode.Parse(oldResponse)!.AsObject();
                }
            }
        }
        var operation = BuildOperationId(missions, requestedOperation, now);
        if (requestedOperation is null && isBulkClaim)
        {
            // Read candidates for receipt lookup even after their activity expires.
            // Authorization and availability are still checked before any new grant.
            var receiptMissions = catalog.Missions.Where(m => missions.Any(s =>
                s.MissionId == m.MissionId || s.PrerequisiteMissionId == m.MissionId)).ToArray();
            var listedProgress = await ReadProgressAsync(c, t, userId, deployment, now, ct, receiptMissions);
            if (missions.All(m => listedProgress.Any(p => p.Mission.MissionId == m.MissionId && p.Claimed)))
            {
                var legacy = await PostgresPlayerOperationStore.ReadCompletedAsync(c, t, userId, Route,
                    legacyReceiptOperation ?? operation, fingerprint, ct);
                if (legacy is not null)
                {
                    await t.CommitAsync(ct);
                    return JsonNode.Parse(legacy)!.AsObject();
                }
            }
            operation = BuildBulkOperationId(missions, listedProgress, now);
        }
        var op = await PostgresPlayerOperationStore.ClaimAsync(c, t, userId, Route, operation, fingerprint, now, ct);
        if (op.Status == PostgresPlayerOperationClaimStatus.Replayed)
        {
            await t.CommitAsync(ct);
            return JsonNode.Parse(op.ResponseJson!)!.AsObject();
        }
        if (op.Status != PostgresPlayerOperationClaimStatus.Started) throw Failure("operation_conflict");
        var executionNow = deployment is null ? null : await PostgresEventRewardExecution.AuthorizeAsync(
            c, t, deployment.DeploymentId, deployment.RevisionId, deployment.EventGroupId,
            contentReleaseRevisionId, clock, ct);
        if (executionNow is not { } authorizedAt || deployment is null ||
            missions.Any(m => !LaunchEventMissionCatalog.IsAvailable(m, deployment, authorizedAt)))
            throw Failure("event_mission_unavailable");
        var progress = await ReadProgressAsync(c, t, userId, deployment, authorizedAt, ct);
        var available = progress.ToDictionary(p => p.Mission.MissionId);
        var claimed = await ReadClaimedAsync(c, t, userId, authorizedAt, ct);
        var selected = SelectClaims(missions, available, claimed, isBulkClaim);
        var rewards = new JsonArray();
        var episodes = new JsonArray();
        foreach (var p in selected)
        {
            var m = p.Mission;
            var claimId = Guid.NewGuid();
            await ExecuteAsync(c, t,
                "INSERT INTO launch_event_mission_claims(claim_id,user_id,mission_id,event_group_id,claim_date,catalog_revision,deployment_id,progress,rewards_json,claimed_at) " +
                "VALUES(@claim,@user,@mission,@group,@day,@revision,@deployment,@progress,@rewards::jsonb,@now);", ct,
                ("claim", claimId), ("user", userId), ("mission", m.MissionId), ("group", m.EventGroupId),
                ("day", LaunchEventMissionCatalog.ClaimDate(m, authorizedAt)), ("revision", LaunchEventMissionCatalog.Revision),
                ("deployment", deployment.DeploymentId), ("progress", p.Progress), ("rewards", JsonSerializer.Serialize(m.Rewards)), ("now", authorizedAt));
            foreach (var reward in m.Rewards)
            {
                if (ExpeditionDrawingSelectionPolicy.IsDisabled(reward.AnyType, reward.AnyId)) continue;
                long uniqueId = m.MissionId;
                if (reward.AnyType == 1030)
                {
                    await ExecuteAsync(c, t,
                        "INSERT INTO player_event_progress(user_id,event_group_id,event_point,total_event_point,updated_at) VALUES(@user,@group,@amount,@amount,@now) " +
                        "ON CONFLICT(user_id,event_group_id) DO UPDATE SET event_point=player_event_progress.event_point+@amount,total_event_point=player_event_progress.total_event_point+@amount,updated_at=@now;",
                        ct, ("user", userId), ("group", m.PointEventGroupId > 0 ? m.PointEventGroupId :
                            LaunchEventMissionCatalog.ResolveMissionFamily(m.EventGroupId)), ("amount", reward.Amount), ("now", authorizedAt));
                }
                else if (reward.AnyType == 2202)
                    uniqueId = await GrantExpeditionAsync(c, t, userId, claimId, reward, authorizedAt, ct, deployment);
                else if (reward.AnyType == 4204)
                {
                    if (m.UnlocksEpisodeId is int episodeId)
                    {
                        await ExecuteAsync(c, t, "INSERT INTO launch_event_episode_entitlements(user_id,episode_id,claim_id) VALUES(@user,@episode,@claim) ON CONFLICT DO NOTHING;",
                            ct, ("user", userId), ("episode", episodeId), ("claim", claimId));
                        episodes.Add(episodeId.ToString(CultureInfo.InvariantCulture));
                    }
                }
                else
                {
                    await assets.InsertLedgerEntriesInTransactionAsync(c, t,
                        [new PlayerAssetLedgerEntry(null, userId, $"launch-mission:{claimId:D}:{reward.AnyType}:{reward.AnyId}",
                            "mission", m.MissionId, reward.AnyType, reward.AnyId, reward.Amount, authorizedAt)], false, ct);
                    if (reward.AnyType == 2601)
                        await PostgresRuinInventoryStore.RecordGrantsAsync(c, t, userId,
                            [new PlayerAssetMutation(reward.AnyType, reward.AnyId, reward.Amount)], authorizedAt, ct);
                }
                rewards.Add(LaunchEventMissionProjection.Reward(reward, uniqueId));
            }
        }
        var body = new JsonObject
        {
            ["rewards"] = rewards,
            ["user_missions"] = new JsonArray(selected.Select(p => (JsonNode)LaunchEventMissionProjection.Row(p with { Claimed = true })).ToArray()),
            ["released_episode_ids"] = episodes
        };
        var balances = await assets.ReadInTransactionAsync(c, t, userId, false, ct);
        body["user_items"] = PlayerProtocolProjection.BuildUserItems(balances);
        if (selected.Any(p => p.Mission.Rewards.Any(reward => reward.AnyType == 2601)))
            body["user_synonyms"] = RuinInventoryProtocolProjection.BuildUserSynonyms(balances,
                await PostgresRuinInventoryStore.ReadInTransactionAsync(c, t, userId, ct), authorizedAt);
        await PostgresPlayerOperationStore.CompleteAsync(c, t, userId, Route, operation, fingerprint, body.ToJsonString(), authorizedAt, ct);
        await t.CommitAsync(ct);
        return body;
    }

    private async Task<IReadOnlyList<LaunchMissionProgress>> ReadProgressAsync(NpgsqlConnection c, NpgsqlTransaction? t,
        long userId, EventReleaseDeployment? deployment, DateTimeOffset now, CancellationToken ct,
        IReadOnlyList<LaunchEventMission>? receiptMissions = null)
    {
        var claimed = await ReadClaimedAsync(c, t, userId, now, ct);
        var stages = await ReadMapAsync(c, t, "SELECT stage_id,clear_count::bigint FROM player_stage_progress WHERE user_id=@user;", userId, ct);
        var stories = await ReadMapAsync(c, t, "SELECT episode_id,1::bigint FROM story_progress WHERE user_id=@user AND is_completed;", userId, ct);
        var points = await ReadMapAsync(c, t, "SELECT event_group_id,total_event_point FROM player_event_progress WHERE user_id=@user;", userId, ct);
        var daily = new Dictionary<int, long>();
        await using (var cmd = Command(c, t, "SELECT stage_id,count(*) FROM event_point_ledger WHERE user_id=@user AND created_at>=@start AND created_at<@end GROUP BY stage_id;",
            ("user", userId), ("start", LaunchEventMissionCatalog.BusinessDayStart(now).ToUniversalTime()),
            ("end", LaunchEventMissionCatalog.BusinessDayStart(now).AddDays(1).ToUniversalTime())))
        {
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct)) daily[r.GetInt32(0)] = r.GetInt64(1);
        }
        var missions = receiptMissions ?? catalog.Missions.Where(m => deployment is not null &&
            LaunchEventMissionCatalog.IsAvailable(m, deployment, now)).ToArray();
        var featured = deployment is not null && missions.Any(m => m.ConditionType is 203 or 204 or 311)
            ? await SpecializedGameplayMissionService.ReadFeaturedProgressAsync(c, t, userId,
                deployment.StartsAtUtc, deployment.EndsAtUtc, ct,
                missions.Select(m => LaunchEventMissionCatalog.AvailableFrom(m, deployment)).ToArray())
            : (new Dictionary<int, SpecializedGameplayMissionService.FeaturedUnitProgress>(), new HashSet<int>(),
                new List<SpecializedGameplayMissionService.FeaturedVictory>());
        return missions.Select(m => new LaunchMissionProgress(m, ResolveConditionProgress(m, stages, stories, points,
            daily, featured.Item1, featured.Item3, deployment is null ? now : LaunchEventMissionCatalog.AvailableFrom(m, deployment)),
            claimed.Contains(m.MissionId))).ToArray();
    }

    internal static long ResolveConditionProgress(LaunchEventMission m, IReadOnlyDictionary<int, long> stages,
        IReadOnlyDictionary<int, long> stories, IReadOnlyDictionary<int, long> points,
        IReadOnlyDictionary<int, long> daily,
        IReadOnlyDictionary<int, SpecializedGameplayMissionService.FeaturedUnitProgress> units,
        IReadOnlyList<SpecializedGameplayMissionService.FeaturedVictory> victories, DateTimeOffset from) =>
        m.ConditionType switch
        {
            1 => 1, // This request is authenticated during the mission's business day.
            203 => units.GetValueOrDefault(m.ConditionId)?.Rank ?? 0,
            204 => units.GetValueOrDefault(m.ConditionId)?.Promotion ?? 0,
            301 => stages.GetValueOrDefault(m.ConditionId),
            302 => m.ConditionStageIds.Sum(id => (m.ResetType == 1 ? daily : stages).GetValueOrDefault(id)),
            311 => victories.Where(v => v.UnitId == m.SubCondition && v.At >= from).Sum(v => (long)v.Count),
            601 => stories.GetValueOrDefault(m.ConditionId),
            1012 => points.GetValueOrDefault(m.AvailabilityWindows.Count > 0 ? m.ConditionId :
                LaunchEventMissionCatalog.ResolveMissionFamily(m.EventGroupId)),
            _ => throw new InvalidOperationException("Unsupported mission condition.")
        };

    internal static string BuildOperationId(
        IReadOnlyList<LaunchEventMission> missions, string? requestedOperation, DateTimeOffset now)
    {
        // Keep the original comma-delimited input for hashes that may already be persisted.
        // Single missions retain their identity; daily legacy claims keep their daily scope.
        var operation = requestedOperation ?? "legacy:" + string.Join(',', missions.OrderBy(m => m.MissionId)
            .Select(m => $"{m.MissionId}:{LaunchEventMissionCatalog.ClaimDate(m, now):yyyyMMdd}"));
        if (operation.Length > PlayerOperationIdPolicy.MaxLength)
            return "batch:" + JsonSemanticFingerprint.Compute(new JsonObject { ["key"] = operation });

        // Short legacy batches previously failed validation and cannot have successful replays.
        return requestedOperation is null ? operation.Replace(',', '_') : operation;
    }

    internal static string BuildBulkOperationId(IReadOnlyList<LaunchEventMission> missions,
        IReadOnlyList<LaunchMissionProgress> progress, DateTimeOffset now)
    {
        var key = new JsonObject
        {
            ["scope"] = BuildOperationId(missions, null, now),
            ["achieved"] = string.Join(',', progress.Where(p => missions.Any(m => m.MissionId == p.Mission.MissionId) &&
                p.Progress >= p.Mission.ConditionTarget).Select(p => p.Mission.MissionId).Order())
        };
        var externalPrerequisites = progress.Where(p => p.Claimed &&
            missions.All(m => m.MissionId != p.Mission.MissionId) &&
            missions.Any(m => m.PrerequisiteMissionId == p.Mission.MissionId))
            .Select(p => p.Mission.MissionId).Distinct().Order().ToArray();
        if (externalPrerequisites.Length > 0)
            key["prerequisites"] = string.Join(',', externalPrerequisites);
        return "candidate-batch:" + JsonSemanticFingerprint.Compute(key);
    }

    internal static IReadOnlyList<LaunchMissionProgress> SelectClaims(
        IReadOnlyList<LaunchEventMission> missions, IReadOnlyDictionary<int, LaunchMissionProgress> available,
        IReadOnlySet<int> priorClaims, bool isBulkClaim)
    {
        var claimed = priorClaims.ToHashSet();
        if (!isBulkClaim && missions.Any(m => claimed.Contains(m.MissionId))) throw Failure("mission_already_claimed");
        var pending = missions.OrderBy(m => m.MissionId).Where(m => !claimed.Contains(m.MissionId) &&
            available.TryGetValue(m.MissionId, out var p) && p.Progress >= m.ConditionTarget).ToList();
        if (!isBulkClaim && pending.Count == 0) throw Failure("mission_not_completed");
        var selected = new List<LaunchMissionProgress>();
        // Native bulk lists are candidate sets. Dependencies may become payable
        // within this batch, but an unfinished prerequisite blocks its descendants.
        while (pending.Count > 0)
        {
            var ready = pending.FirstOrDefault(m => m.PrerequisiteMissionId is null || claimed.Contains(m.PrerequisiteMissionId.Value));
            if (ready is null)
            {
                if (isBulkClaim) break;
                throw Failure("mission_not_completed");
            }
            selected.Add(available[ready.MissionId]);
            claimed.Add(ready.MissionId);
            pending.Remove(ready);
        }
        return selected;
    }

    private async Task<HashSet<int>> ReadClaimedAsync(NpgsqlConnection c, NpgsqlTransaction? t, long userId, DateTimeOffset now, CancellationToken ct)
    {
        await using var cmd = Command(c, t,
            "SELECT mission_id,claim_date FROM launch_event_mission_claims WHERE user_id=@user " +
            "UNION SELECT mission_id,DATE '1970-01-01' FROM event_mission_reward_claims WHERE user_id=@user;", ("user", userId));
        await using var r = await cmd.ExecuteReaderAsync(ct);
        var ids = new HashSet<int>();
        while (await r.ReadAsync(ct))
        {
            var id = r.GetInt32(0);
            // Keep every historical claim of a restored once-only mission, even
            // when the previous guessed catalog incorrectly dated it as daily.
            if (catalog.TryGet(id, out var mission) && IsClaimCurrent(mission!, r.GetFieldValue<DateOnly>(1), now)) ids.Add(id);
        }
        return ids;
    }

    internal static bool IsClaimCurrent(LaunchEventMission mission, DateOnly claimDate, DateTimeOffset now) =>
        mission.ResetType == 0 || claimDate == LaunchEventMissionCatalog.BusinessDate(now) ||
        claimDate == new DateOnly(1970, 1, 1);

    private static async Task<Dictionary<int, long>> ReadMapAsync(NpgsqlConnection c, NpgsqlTransaction? t, string sql, long user, CancellationToken ct)
    {
        await using var cmd = Command(c, t, sql, ("user", user));
        await using var r = await cmd.ExecuteReaderAsync(ct);
        var map = new Dictionary<int, long>();
        while (await r.ReadAsync(ct)) map.Add(r.GetInt32(0), r.GetInt64(1));
        return map;
    }

    private static async Task<long> GrantExpeditionAsync(NpgsqlConnection c, NpgsqlTransaction t, long user, Guid claimId,
        LaunchMissionReward reward, DateTimeOffset now, CancellationToken ct, EventReleaseDeployment deployment)
    {
        if (reward.Amount != 1) throw new InvalidOperationException("Unsupported mission expedition reward.");
        var requestId = ExpeditionDrawingSelectionPolicy.SelectRequest(
            reward.AnyId, RandomNumberGenerator.GetInt32);
        var occupied = new HashSet<int>();
        await using (var cmd = Command(c, t, "SELECT position FROM player_expeditions WHERE user_id=@user AND NOT capacity_overflow AND (status IN (20,30,50) OR (status=40 AND is_expired));", ("user", user)))
        {
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct)) occupied.Add(r.GetInt32(0));
        }
        long authId;
        do
        {
            await using var next = Command(c, t, "SELECT nextval('player_expedition_auth_id_seq');");
            authId = Convert.ToInt64(await next.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
            if (authId is < 1 or > int.MaxValue) throw new InvalidOperationException("Expedition identifier overflow.");
        } while (authId == PermanentExpeditionPolicy.ResolveAuthId(user));
        var seconds = ExpeditionRequestCompatibilityPolicy.ResolveDurationSeconds(requestId);
        var deadline = ExpeditionOfferExpiryPolicy.Deadline(now);
        if (RedWhiteExpeditionRewards.Supports(requestId) && deadline > deployment.EndsAtUtc)
            deadline = deployment.EndsAtUtc;
        await ExecuteAsync(c, t,
            "INSERT INTO player_expeditions(user_id,auth_id,run_id,request_revision,status,position,event_id,request_id,deck_id,strength,order_available_at,received_at,end_at,duration_seconds,reduced_time,is_expired,deck_json,updated_at,drawing_item_id,source_mission_claim_id,activity_deployment_id) " +
            "VALUES(@user,@auth,@run,@revision,20,@position,@event,@request,0,0,@deadline,@now,@end,@seconds,0,FALSE,'[]',@now,@drawing,@claim,@deployment);", ct,
            ("user", user), ("auth", authId), ("run", Guid.NewGuid()), ("revision", ExpeditionRequestCompatibilityPolicy.Revision),
            ("position", ExpeditionDiscardPolicy.TakeFreePosition(occupied)), ("request", requestId),
            ("event", requestId >= ExpeditionRequestCompatibilityPolicy.EventFirstRequestId ? 42 : 0),
            ("deadline", deadline), ("now", now), ("end", now.AddSeconds(seconds)),
            ("seconds", seconds), ("drawing", reward.AnyId), ("claim", claimId), ("deployment", deployment.DeploymentId));
        await PostgresExpeditionStore.RefreshDrawingCapacityAsync(c, t, user, now, ct);
        return authId;
    }

    private static NpgsqlCommand Command(NpgsqlConnection c, NpgsqlTransaction? t, string sql, params (string Name, object Value)[] parameters)
    {
        var cmd = new NpgsqlCommand(sql, c, t);
        foreach (var (name, value) in parameters) cmd.Parameters.AddWithValue(name, value is DateTimeOffset date ? date.ToUniversalTime() : value);
        return cmd;
    }
    private static async Task ExecuteAsync(NpgsqlConnection c, NpgsqlTransaction? t, string sql, CancellationToken ct, params (string Name, object Value)[] parameters)
    {
        await using var cmd = Command(c, t, sql, parameters);
        await cmd.ExecuteNonQueryAsync(ct);
    }
    private static ProtocolException Failure(string code) => new(code, code switch
    {
        "mission_not_completed" => "任务尚未完成或前置奖励未领取。",
        "mission_already_claimed" => "任务奖励已经领取。",
        "event_mission_unavailable" => "活动任务当前未开放。",
        _ => "任务领取请求无效或操作编号冲突。"
    });
}
