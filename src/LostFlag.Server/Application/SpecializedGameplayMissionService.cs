using System.Globalization;
using System.Numerics;
using System.Text.Json;
using System.Text.Json.Nodes;
using LostFlag.Server.Configuration;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Microsoft.Extensions.Options;
using Npgsql;

namespace LostFlag.Server.Application;

internal sealed partial class SpecializedGameplayMissionService(
    IConfiguration configuration, SpecializedGameplayMissionCatalog catalog,
    SpecializedGameplayFlowService rewards, PostgresPlayerAssetStore assets,
    IOptionsMonitor<GameplayPublicationOptions> publication, TimeProvider clock,
    RecoveredTotalWarCatalog totalWars,
    RecoveredRuinExplorationCatalog ruins,
    PostgresRuinInventoryMutationStore ruinInventory)
{
    private const string Route = "specialized_mission/reward_gain";
    private readonly string connectionString = configuration.GetConnectionString("LostFlag")
        ?? throw new InvalidOperationException("Specialized missions require PostgreSQL.");

    internal bool ContainsRequestedMission(JsonObject body) => body["mission_ids"] is JsonArray list &&
        list.Any(id => int.TryParse(id?.ToString(), out var value) && catalog.TryGet(value, out _));

    internal IReadOnlyList<int> FilterKnownMissionIds(IEnumerable<int> missionIds) =>
        missionIds.Where(id => catalog.TryGet(id, out _)).Distinct().Order().ToArray();

    internal async Task AddListAsync(JsonObject body, long user, CancellationToken ct)
    {
        SpecializedMissionListOwnership.RemoveOwnedRows(body, catalog);
        var now = clock.GetUtcNow();
        var options = publication.CurrentValue;
        if (!catalog.Missions.Any(m => IsAvailable(m, options, now))) return;
        await using var c = new NpgsqlConnection(connectionString);
        await c.OpenAsync(ct);
        var rows = await ReadAsync(c, null, user, options, now, ct);
        var claimed = rows.Where(r => r.Claimed).Select(r => r.Mission.MissionId).ToHashSet();
        foreach (var row in rows.Where(r => r.Mission.PrerequisiteMissionId is not int prior || claimed.Contains(prior)))
        {
            var key = row.Mission.Category switch { 1 => "daily_missions", 2 => "normal_missions", 3 => "campaign_missions", _ => "event_missions" };
            body["missions"]![key]!.AsArray().Add(Project(row));
        }
    }

    internal async Task<JsonObject> ClaimAsync(ProtocolRequest request, long user, CancellationToken ct,
        bool isBulkClaim = false, string? legacyReceiptOperation = null)
    {
        if (ProtocolBodyGuard.DomainKeyCount(request.Body) != 1 || request.Body["mission_ids"] is not JsonArray list ||
            list.Count < 1 || list.Count > catalog.Missions.Count)
            throw Error("invalid_mission_reward_gain_body");
        var selected = list.Select(id => int.TryParse(id?.ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out var value) &&
            catalog.TryGet(value, out var m) ? m! : throw Error("invalid_mission_reward_gain_body")).OrderBy(m => m.MissionId).ToArray();
        if (selected.Select(m => m.MissionId).Distinct().Count() != selected.Length)
            throw Error("invalid_mission_reward_gain_body");
        isBulkClaim |= selected.Length > 1;
        var now = clock.GetUtcNow();
        var options = publication.CurrentValue;
        var fingerprint = JsonSemanticFingerprint.Compute(new JsonObject
        { ["ids"] = new JsonArray(selected.Select(m => (JsonNode?)JsonValue.Create(m.MissionId)).ToArray()) });
        await using var c = new NpgsqlConnection(connectionString);
        await c.OpenAsync(ct);
        await using var t = await c.BeginTransactionAsync(ct);
        await ExecuteAsync(c, t, "SET LOCAL lock_timeout='5s';", ct);
        await PostgresPlayerAssetLock.AcquireAsync(c, t, user, ct);
        Dictionary<int, ProgressRow>? progress = null;
        if (request.OperationId is null && isBulkClaim)
        {
            // Availability gates grants below, but must not hide an existing receipt.
            var receiptMissions = catalog.Missions.Where(m => selected.Any(s =>
                s.MissionId == m.MissionId || s.PrerequisiteMissionId == m.MissionId)).ToArray();
            progress = (await ReadAsync(c, t, user, options, now, ct, receiptMissions)).ToDictionary(r => r.Mission.MissionId);
            if (selected.All(m => progress.TryGetValue(m.MissionId, out var row) && row.Claimed))
            {
                var legacy = await ReadLegacyReceiptAsync(c, t, user,
                    legacyReceiptOperation ?? BuildLegacyOperationId(selected, options, now), fingerprint, ct);
                if (legacy is not null)
                {
                    var replay = await RefreshTreasureStockAsync(c, t, user, legacy, ct);
                    await t.CommitAsync(ct);
                    return replay;
                }
            }
        }
        var operation = request.OperationId ?? BuildLegacyOperationId(selected, options, now,
            progress?.Values.Where(r => r.Progress >= r.Mission.Target).Select(r => r.Mission.MissionId)
                .Where(id => selected.Any(m => m.MissionId == id)).ToArray(),
            progress?.Values.Where(r => r.Claimed).Select(r => r.Mission.MissionId).ToHashSet());
        if (!PlayerOperationIdPolicy.IsValid(operation)) throw Error("invalid_mission_reward_gain_body");
        var op = await ClaimOperationAsync(c, t, user, operation, fingerprint, now, ct,
            request.OperationId is null, selected, options);
        if (op.Status == PostgresPlayerOperationClaimStatus.Replayed)
        {
            var replay = await RefreshTreasureStockAsync(c, t, user, op.ResponseJson!, ct);
            await t.CommitAsync(ct);
            return replay;
        }
        if (op.Status != PostgresPlayerOperationClaimStatus.Started) throw Error("operation_conflict");
        // Claims use the execution clock. A listed mission does not prolong its window.
        now = clock.GetUtcNow();
        if (selected.Any(m => !IsAvailable(m, options, now)))
            throw Error("event_mission_unavailable");
        progress = (await ReadAsync(c, t, user, options, now, ct)).ToDictionary(r => r.Mission.MissionId);
        var claimed = progress.Values.Where(r => r.Claimed).Select(r => r.Mission.MissionId).ToHashSet();
        var achieved = progress.Values.Where(r => r.Progress >= r.Mission.Target)
            .Select(r => r.Mission.MissionId).ToHashSet();
        var ordered = OrderClaims(selected, claimed, achieved, isBulkClaim);
        var response = new JsonObject { ["rewards"] = new JsonArray(), ["user_missions"] = new JsonArray(), ["released_episode_ids"] = new JsonArray() };
        foreach (var m in ordered)
        {
            var row = progress[m.MissionId];
            await ExecuteAsync(c, t, """
                INSERT INTO specialized_gameplay_mission_claims(user_id,mission_id,scope_key,claim_date,progress,rewards_json,claimed_at)
                VALUES(@user,@mission,@scope,@day,@progress::numeric,@rewards::jsonb,@now);
                """, ct, ("user", user), ("mission", m.MissionId),
                ("scope", SpecializedGameplayMissionCatalog.ScopeKey(m, options)), ("day", SpecializedGameplayMissionCatalog.ClaimDate(m, now)),
                ("progress", row.Progress.ToString(CultureInfo.InvariantCulture)), ("rewards", JsonSerializer.Serialize(m.Rewards)), ("now", now));
            await rewards.GrantMissionRewardsAsync(c, t, user, m, now, ct, response);
            response["user_missions"]!.AsArray().Add(Project(row with { Claimed = true }));
        }
        var moduleChanges = await ruinInventory.ReconcileModulesInTransactionAsync(c, t, user, now, ct);
        PostgresRuinInventoryMutationStore.ApplyModuleRewardFlags(response, moduleChanges);
        var balance = await assets.ReadInTransactionAsync(c, t, user, false, ct);
        var state = await PostgresRuinInventoryStore.ReadInTransactionAsync(c, t, user, ct);
        await rewards.AppendMissionPlayerStatusAsync(c, t, user, balance, now, ct, response);
        response["user_items"] = PlayerProtocolProjection.BuildUserItems(balance);
        response["user_growth_equipments"] = PlayerGrowthEquipmentProtocolProjection.Build(balance.GrowthEquipments
            .Select(item => new PlayerGrowthEquipmentRecord(checked((int)item.EquipmentId), item.Amount)).ToArray());
        response["user_deposit_amount"] = PlayerProtocolProjection.BuildUserDepositAmount(balance);
        response["user_synonyms"] = RuinInventoryProtocolProjection.BuildUserSynonyms(balance, state, now);
        response["user_treasures"] = RuinInventoryProtocolProjection.BuildUserTreasures(balance, state.Treasures.Keys);
        response["user_artifact_modules"] = RuinInventoryProtocolProjection.BuildUserArtifactModules(balance, state);
        response["user_ruin_status"] = await PostgresRuinInventoryStore.BuildStatusAsync(c, t, user, balance, ct);
        await PostgresPlayerOperationStore.CompleteAsync(c, t, user, Route, operation, fingerprint, response.ToJsonString(), now, ct);
        await t.CommitAsync(ct);
        return response;
    }

    private async Task<JsonObject> RefreshTreasureStockAsync(
        NpgsqlConnection c, NpgsqlTransaction t, long user, string receipt, CancellationToken ct)
    {
        // Keep the reward receipt immutable, but never resurrect spent boxes in the
        // native client's merging inventory cache when an old claim is retried.
        var response = JsonNode.Parse(receipt)!.AsObject();
        var balance = await assets.ReadInTransactionAsync(c, t, user, false, ct);
        var state = await PostgresRuinInventoryStore.ReadInTransactionAsync(c, t, user, ct);
        response["user_treasures"] = RuinInventoryProtocolProjection.BuildUserTreasures(balance, state.Treasures.Keys);
        return response;
    }

    internal static IReadOnlyList<SpecializedGameplayMission> OrderClaims(
        IReadOnlyList<SpecializedGameplayMission> selected, IReadOnlySet<int> priorClaims,
        IReadOnlySet<int>? achievedMissionIds = null, bool isBulkClaim = false)
    {
        isBulkClaim |= selected.Count > 1;
        var claimed = priorClaims.ToHashSet();
        if (!isBulkClaim && selected.Any(m => claimed.Contains(m.MissionId))) throw Error("mission_already_claimed");
        // Native claim-all submits candidates from the whole tab, including paid
        // and unfinished rows. Only the newly payable prerequisite closure is granted.
        var pending = selected.Where(m => !claimed.Contains(m.MissionId) &&
            (achievedMissionIds is null || achievedMissionIds.Contains(m.MissionId))).ToList();
        if (!isBulkClaim && pending.Count == 0) throw Error("mission_not_completed");
        var result = new List<SpecializedGameplayMission>();
        while (pending.Count > 0)
        {
            var ready = pending.FirstOrDefault(m => m.PrerequisiteMissionId is not int prior || claimed.Contains(prior));
            if (ready is null)
            {
                if (isBulkClaim) break;
                throw Error("mission_not_completed");
            }
            result.Add(ready); claimed.Add(ready.MissionId); pending.Remove(ready);
        }
        return result;
    }

    internal static string BuildLegacyOperationId(IReadOnlyList<SpecializedGameplayMission> selected,
        GameplayPublicationOptions options, DateTimeOffset now, IReadOnlyList<int>? achievedMissionIds = null,
        IReadOnlySet<int>? claimedMissionIds = null)
    {
        var key = new JsonObject
        { ["ids"] = string.Join(',', selected.OrderBy(m => m.MissionId).Select(m =>
            $"{m.MissionId}:{SpecializedGameplayMissionCatalog.ClaimDate(m, now):yyyyMMdd}:{SpecializedGameplayMissionCatalog.ScopeKey(m, options)}")) };
        // Keep achieved IDs (including paid rows) stable across retries, while a
        // newly completed candidate starts a new receipt for the same native tab.
        if (achievedMissionIds is not null)
            key["achieved"] = string.Join(',', achievedMissionIds.Order());
        var externalPrerequisites = selected.Select(m => m.PrerequisiteMissionId)
            .OfType<int>().Where(id => selected.All(m => m.MissionId != id) && claimedMissionIds?.Contains(id) == true)
            .Distinct().Order().ToArray();
        if (externalPrerequisites.Length > 0)
            key["prerequisites"] = string.Join(',', externalPrerequisites);
        return "legacy:" + JsonSemanticFingerprint.Compute(key);
    }

    private async Task<IReadOnlyList<ProgressRow>> ReadAsync(NpgsqlConnection c, NpgsqlTransaction? t,
        long user, GameplayPublicationOptions options, DateTimeOffset now, CancellationToken ct,
        IReadOnlyList<SpecializedGameplayMission>? receiptMissions = null)
    {
        var available = receiptMissions?.ToArray() ?? catalog.Missions.Where(m => IsAvailable(m, options, now)).ToArray();
        if (available.Length == 0) return [];
        var raidId = SpecializedGameplayPublicationResolver.CurrentRaidId(options, now, Enumerable.Range(1, 17).ToArray());
        var totalWarId = receiptMissions?.FirstOrDefault(m => m.Mode == GameplayMode.TotalWar)?.TotalWarId ??
            SpecializedGameplayPublicationResolver.CurrentTotalWarId(options, now, totalWars.ChronologicalTotalWarIds);
        var totalWarWindow = options.ForTotalWarPeriod(totalWarId);
        var claims = new HashSet<(int Id, string Scope, DateOnly Day)>();
        await using (var cmd = Command(c, t, """
            SELECT c.mission_id,c.scope_key,c.claim_date FROM specialized_gameplay_mission_claims c
            JOIN unnest(@ids::int[],@scopes::text[],@days::date[]) requested(mission_id,scope_key,claim_date)
                USING(mission_id,scope_key,claim_date) WHERE c.user_id=@user;
            """, ("user", user), ("ids", available.Select(m => m.MissionId).ToArray()),
            ("scopes", available.Select(m => SpecializedGameplayMissionCatalog.ScopeKey(m, options)).ToArray()),
            ("days", available.Select(m => SpecializedGameplayMissionCatalog.ClaimDate(m, now)).ToArray())))
        {
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct)) claims.Add((reader.GetInt32(0), reader.GetString(1), reader.GetFieldValue<DateOnly>(2)));
        }
        var raidWins = new Dictionary<(int Raid, int Level), long>();
        var raidPeriods = options.EnableRaidMonthlyCalendar
            ? available.Where(m => m.Mode == GameplayMode.Raid).Select(m => m.EventRaidId).Distinct().ToArray()
            : [raidId];
        foreach (var period in raidPeriods)
        {
        var window = options.ForRaidPeriod(period);
        await using (var cmd = Command(c, t, """
            WITH edges AS MATERIALIZED (
                SELECT DISTINCT date_bin('1 hour',cut,'2000-01-01Z') AS hour
                FROM unnest(ARRAY[@start,@end]::timestamptz[]) cut
                WHERE cut<>date_bin('1 hour',cut,'2000-01-01Z')
            ), counts AS (
                SELECT raid_level,win_count FROM raid_victory_hours WHERE user_id=@user AND raid_id=@raid
                    AND hour>=@start AND hour+interval '1 hour'<=@end
                UNION ALL
                SELECT raid_level,1::bigint FROM edges e JOIN raid_ranking_facts f
                    ON f.completed_at>=e.hour AND f.completed_at<e.hour+interval '1 hour'
                WHERE user_id=@user AND raid_id=@raid
                    AND completed_at>=@start AND completed_at<@end
            ) SELECT raid_level,SUM(win_count)::bigint FROM counts GROUP BY raid_level;
            """, ("user", user), ("raid", period), ("start", window.StartsAtUtc), ("end", window.EndsAtUtc)))
        {
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct)) raidWins[(period, reader.GetInt32(0))] = reader.GetInt64(1);
        }
        }
        var ruinLevels = new Dictionary<int, int>();
        await using (var cmd = Command(c, t, "SELECT ruin_id,max_level FROM ruin_mission_levels WHERE user_id=@user;", ("user", user)))
        {
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct)) ruinLevels[reader.GetInt32(0)] = reader.GetInt32(1);
        }
        var cycles = new Dictionary<(int Ruin, int Level), (long All, long Week)>();
        var weekStart = SpecializedGameplayMissionCatalog.BusinessStart(GameBusinessCalendar.GetWeekStart(GameBusinessCalendar.GetBusinessDate(now)));
        await using (var cmd = Command(c, t, """
            SELECT all_time.ruin_id,all_time.ruin_level,all_time.cycle_count,COALESCE(weekly.cycle_count,0)::bigint
            FROM ruin_mission_cycles all_time LEFT JOIN (
                SELECT ruin_id,ruin_level,SUM(cycle_count)::bigint cycle_count FROM ruin_mission_cycle_hours
                WHERE user_id=@user AND hour>=@week AND hour<@week_end GROUP BY ruin_id,ruin_level
            ) weekly USING(ruin_id,ruin_level) WHERE all_time.user_id=@user;
            """, ("user", user), ("week", weekStart), ("week_end", weekStart.AddDays(7))))
        {
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct)) cycles[(reader.GetInt32(0), reader.GetInt32(1))] = (reader.GetInt64(2), reader.GetInt64(3));
        }
        var (contribution, rescueEarned) = await ReadContributionProgressAsync(
            c, t, user, options, totalWarWindow, raidPeriods, ct);
        var synonyms = new HashSet<int>();
        await using (var cmd = Command(c, t, "SELECT asset_id FROM player_asset_balances WHERE user_id=@user AND assortment_type IN(2601,2602) AND amount>0;", ("user", user)))
        {
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct)) synonyms.Add(checked((int)reader.GetInt64(0)));
        }
        DateTimeOffset MissionFrom(SpecializedGameplayMission mission)
        {
            var from = SpecializedGameplayMissionCatalog.AvailableFrom(mission, options);
            return mission.ResetType == 1 ? Max(from, SpecializedGameplayMissionCatalog.BusinessStart(GameBusinessCalendar.GetBusinessDate(now))) : from;
        }
        var cuts = available.Select(MissionFrom).Append(totalWarWindow.StartsAtUtc).Append(totalWarWindow.EndsAtUtc)
            .Select(at => at.ToUniversalTime()).Distinct().ToArray();
        var commits = new List<(DateTimeOffset At, long Count, BigInteger Score)>();
        await using (var cmd = Command(c, t, """
            WITH edges AS MATERIALIZED (
                SELECT DISTINCT date_bin('1 hour',cut,'2000-01-01Z') AS hour FROM unnest(@cuts::timestamptz[]) cut
                WHERE cut<>date_bin('1 hour',cut,'2000-01-01Z')
            )
            SELECT hour,commit_count,best_score::text FROM totalwar_mission_hours h
            WHERE user_id=@user AND totalwar_id=@totalwar AND hour>=@start AND hour<@end
                AND NOT EXISTS(SELECT 1 FROM unnest(@cuts::timestamptz[]) cut WHERE cut>h.hour AND cut<h.hour+interval '1 hour')
            UNION ALL
            SELECT committed_at,commit_count::bigint,single_score::text FROM edges e JOIN player_totalwar_mission_commits m
                ON m.committed_at>=e.hour AND m.committed_at<e.hour+interval '1 hour'
            WHERE user_id=@user AND totalwar_id=@totalwar AND committed_at>=@start AND committed_at<@end
            ;
            """, ("user", user), ("totalwar", totalWarId), ("start", totalWarWindow.StartsAtUtc), ("end", totalWarWindow.EndsAtUtc), ("cuts", cuts)))
        {
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct)) commits.Add((reader.GetFieldValue<DateTimeOffset>(0), reader.GetInt64(1), BigInteger.Parse(reader.GetString(2), CultureInfo.InvariantCulture)));
        }
        var featured = available.Any(m => m.EventTotalWarId > 0)
            ? await ReadFeaturedProgressAsync(c, t, user, totalWarWindow.StartsAtUtc, totalWarWindow.EndsAtUtc, ct, cuts)
            : (new Dictionary<int, FeaturedUnitProgress>(), new HashSet<int>(), new List<FeaturedVictory>());
        return available.Select(m =>
        {
            var from = SpecializedGameplayMissionCatalog.AvailableFrom(m, options);
            if (m.ResetType == 1) from = Max(from, SpecializedGameplayMissionCatalog.BusinessStart(GameBusinessCalendar.GetBusinessDate(now)));
            var progress = m.ConditionType switch
            {
                // An authenticated mission request is a login during this business day.
                1 => BigInteger.One,
                1303 => new BigInteger(raidWins.Where(row => row.Key.Raid == (options.EnableRaidMonthlyCalendar ? m.EventRaidId : raidId) &&
                    (m.SubConditionType != 8 || row.Key.Level >= m.SubCondition)).Sum(row => row.Value)),
                1306 or 1703 => contribution.GetValueOrDefault(m.ConditionId),
                1401 => ruinLevels.GetValueOrDefault(m.ConditionId) >= m.SubCondition ? BigInteger.One : BigInteger.Zero,
                1403 => ruinLevels.Any(row => ruins.Contains(row.Key) && row.Value >= m.SubCondition) ? BigInteger.One : BigInteger.Zero,
                1411 => new BigInteger(cycles.Where(row => row.Key.Ruin == m.ConditionId &&
                    (m.SubConditionType != 9 || row.Key.Level >= m.SubCondition))
                    .Sum(row => m.ResetType == 2 ? row.Value.Week : row.Value.All)),
                1502 => new BigInteger(synonyms.Count(id => catalog.SynonymSeries.GetValueOrDefault(id) == m.ConditionId)),
                1601 => rescueEarned,
                1702 => new BigInteger(commits.Where(row => row.At >= from).Sum(row => (long)row.Count)),
                1704 => commits.Select(row => row.Score).DefaultIfEmpty(BigInteger.Zero).Max(),
                203 => new BigInteger(featured.Item1.GetValueOrDefault(m.ConditionId)?.Rank ?? 0),
                204 => new BigInteger(featured.Item1.GetValueOrDefault(m.ConditionId)?.Promotion ?? 0),
                311 => new BigInteger(featured.Item3.Where(row => row.UnitId == m.SubCondition && row.At >= from).Sum(row => (long)row.Count)),
                601 => featured.Item2.Contains(m.ConditionId) ? BigInteger.One : BigInteger.Zero,
                _ => throw new InvalidDataException("Unsupported specialized mission condition.")
            };
            return new ProgressRow(m, progress, claims.Contains((m.MissionId, SpecializedGameplayMissionCatalog.ScopeKey(m, options), SpecializedGameplayMissionCatalog.ClaimDate(m, now))));
        }).ToArray();
    }

    private bool IsAvailable(SpecializedGameplayMission mission, GameplayPublicationOptions options, DateTimeOffset now) =>
        SpecializedGameplayMissionCatalog.IsAvailable(mission, options, now) &&
        (mission.Mode != GameplayMode.TotalWar || SpecializedGameplayMissionCatalog.IsForTotalWar(mission,
            totalWars.TotalWar(SpecializedGameplayPublicationResolver.CurrentTotalWarId(options, now, totalWars.ChronologicalTotalWarIds))));

    internal sealed record ProgressRow(SpecializedGameplayMission Mission, BigInteger Progress, bool Claimed);
    internal static JsonObject Project(ProgressRow row)
    {
        var number = row.Progress.ToString(CultureInfo.InvariantCulture).PadLeft(36, '0');
        return new JsonObject
        {
            ["mission_id"] = row.Mission.MissionId.ToString(CultureInfo.InvariantCulture),
            ["status"] = row.Claimed ? "3" : row.Progress >= row.Mission.Target ? "2" : "1",
            ["progress"] = BigInteger.Min(row.Progress, long.MaxValue).ToString(CultureInfo.InvariantCulture),
            ["chunked_huge_int_progress"] = new JsonObject
            {
                ["progress_36_25"] = BigInteger.Parse(number[..12], CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture),
                ["progress_24_13"] = BigInteger.Parse(number[12..24], CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture),
                ["progress_12_1"] = BigInteger.Parse(number[24..], CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture)
            }
        };
    }
    private static DateTimeOffset Max(DateTimeOffset a, DateTimeOffset b) => a > b ? a : b;
    internal static NpgsqlCommand Command(NpgsqlConnection c, NpgsqlTransaction? t, string sql, params (string Name, object Value)[] parameters)
    {
        var cmd = new NpgsqlCommand(sql, c, t);
        foreach (var (name, value) in parameters) cmd.Parameters.AddWithValue(name, value is DateTimeOffset date ? date.ToUniversalTime() : value);
        return cmd;
    }
    internal static async Task ExecuteAsync(NpgsqlConnection c, NpgsqlTransaction? t, string sql, CancellationToken ct, params (string Name, object Value)[] parameters)
    { await using var cmd = Command(c, t, sql, parameters); await cmd.ExecuteNonQueryAsync(ct); }
    private static async Task<object?> ScalarAsync(NpgsqlConnection c, NpgsqlTransaction? t, string sql, CancellationToken ct, params (string Name, object Value)[] parameters)
    { await using var cmd = Command(c, t, sql, parameters); return await cmd.ExecuteScalarAsync(ct); }
    // Legacy claim-all has no fresh request ID: an unchanged tab can name a
    // completed operation indefinitely. A storage tombstone must not restart it,
    // but must not permanently block claiming/listing either.
    private static async Task<string?> ReadLegacyReceiptAsync(
        NpgsqlConnection c, NpgsqlTransaction t, long user, string operation,
        string fingerprint, CancellationToken ct)
    {
        await using var command = Command(c, t, """
            SELECT response_json FROM player_operations
            WHERE user_id=@user AND route=@route AND operation_id=@operation
              AND request_fingerprint=@fingerprint AND state='completed';
            """, ("user", user), ("route", Route), ("operation", operation), ("fingerprint", fingerprint));
        var response = await command.ExecuteScalarAsync(ct) as string;
        return OperationResponseRetentionPolicy.IsExpiredResponse(response) ? null : response;
    }

    private async Task<PostgresPlayerOperationClaim> ClaimOperationAsync(
        NpgsqlConnection c, NpgsqlTransaction t, long user, string operation,
        string fingerprint, DateTimeOffset now, CancellationToken ct, bool legacy,
        IReadOnlyList<SpecializedGameplayMission> selected, GameplayPublicationOptions options)
    {
        if (legacy)
        {
            await using var command = Command(c, t, """
                SELECT response_json FROM player_operations
                WHERE user_id=@user AND route=@route AND operation_id=@operation
                  AND request_fingerprint=@fingerprint AND state='completed';
                """, ("user", user), ("route", Route), ("operation", operation), ("fingerprint", fingerprint));
            var receipt = await command.ExecuteScalarAsync(ct) as string;
            if (OperationResponseRetentionPolicy.IsExpiredResponse(receipt))
            {
                // Read-only recovery. Never reopen/update the operation or call
                // OrderClaims/GrantMissionRewards: individual claims remain truth.
                var rows = await ReadAsync(c, t, user, options, now, ct, selected);
                var response = new JsonObject
                {
                    ["rewards"] = new JsonArray(),
                    ["user_missions"] = new JsonArray(),
                    ["released_episode_ids"] = new JsonArray()
                };
                foreach (var row in rows)
                    if (row.Claimed) response["user_missions"]!.AsArray().Add(Project(row));
                var balance = await assets.ReadInTransactionAsync(c, t, user, false, ct);
                var state = await PostgresRuinInventoryStore.ReadInTransactionAsync(c, t, user, ct);
                response["user_items"] = PlayerProtocolProjection.BuildUserItems(balance);
                var growth = new List<PlayerGrowthEquipmentRecord>();
                foreach (var item in balance.GrowthEquipments)
                    growth.Add(new PlayerGrowthEquipmentRecord(checked((int)item.EquipmentId), item.Amount));
                response["user_growth_equipments"] = PlayerGrowthEquipmentProtocolProjection.Build(growth);
                response["user_deposit_amount"] = PlayerProtocolProjection.BuildUserDepositAmount(balance);
                response["user_synonyms"] = RuinInventoryProtocolProjection.BuildUserSynonyms(balance, state, now);
                response["user_treasures"] = RuinInventoryProtocolProjection.BuildUserTreasures(balance, state.Treasures.Keys);
                response["user_artifact_modules"] = RuinInventoryProtocolProjection.BuildUserArtifactModules(balance, state);
                response["user_ruin_status"] = await PostgresRuinInventoryStore.BuildStatusAsync(c, t, user, balance, ct);
                return new(PostgresPlayerOperationClaimStatus.Replayed, response.ToJsonString(), null);
            }
        }
        return await PostgresPlayerOperationStore.ClaimAsync(c, t, user, Route, operation, fingerprint, now, ct);
    }

    internal static ProtocolException Error(string code) => new(code, code switch
    {
        "mission_not_completed" => "任务尚未完成或前置奖励未领取。",
        "mission_already_claimed" => "任务奖励已经领取。",
        "event_mission_unavailable" => "玩法任务当前未开放。",
        _ => "任务领取请求无效或操作编号冲突。"
    });
}
