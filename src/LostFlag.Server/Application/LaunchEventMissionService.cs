using System.Globalization;
using System.Text.Json.Nodes;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;

namespace LostFlag.Server.Application;

internal sealed class LaunchEventMissionService(
    LaunchEventMissionCatalog catalog, LaunchEventStageCatalog stages,
    IEventReleaseStore events, ContentReleaseRequestSnapshotAccessor snapshots,
    PostgresLaunchEventMissionStore store, TimeProvider time)
{
    public async Task AddListAsync(JsonObject body, long userId, CancellationToken ct)
    {
        var deployment = await ResolveAsync(ct);
        if (deployment is null) return;
        var rows = await store.ListAsync(userId, deployment, snapshots.Current?.ResolvedAtUtc ?? time.GetUtcNow(), ct);
        var claimed = rows.Where(r => r.Claimed).Select(r => r.Mission.MissionId).ToHashSet();
        foreach (var row in rows.Where(r => r.Mission.PrerequisiteMissionId is null || claimed.Contains(r.Mission.PrerequisiteMissionId.Value)))
        {
            var key = row.Mission.Category switch { 1 => "daily_missions", 2 => "normal_missions", 3 => "campaign_missions", _ => "event_missions" };
            body["missions"]![key]!.AsArray().Add(LaunchEventMissionProjection.Row(row));
        }
    }

    public bool ContainsRequestedMission(JsonObject body) => body["mission_ids"] is JsonArray ids &&
        ids.Any(id => ReadId(id) is int value && catalog.TryGet(value, out _));

    public IReadOnlyList<int> FilterKnownMissionIds(IEnumerable<int> missionIds) =>
        missionIds.Where(id => catalog.TryGet(id, out _)).Distinct().Order().ToArray();

    internal void ValidateClaimIds(IReadOnlyList<int> ids)
    {
        if (ids.Count is < 1 or > 138 || ids.Distinct().Count() != ids.Count ||
            ids.Any(id => !catalog.TryGet(id, out _)) ||
            ids.Select(id =>
            {
                catalog.TryGet(id, out var mission);
                return LaunchEventMissionCatalog.ResolveMissionFamily(mission!.EventGroupId);
            }).Distinct().Count() != 1)
            throw new ProtocolException("invalid_mission_reward_gain_body", "任务领取列表无效。");
    }

    public async Task<JsonObject> ClaimAsync(ProtocolRequest request, long userId, CancellationToken ct,
        bool isBulkClaim = false, string? legacyReceiptOperation = null, IReadOnlyList<int>? legacyReceiptIds = null)
    {
        if (ProtocolBodyGuard.DomainKeyCount(request.Body) != 1 || request.Body["mission_ids"] is not JsonArray list || list.Count is < 1 or > 138)
            throw new ProtocolException("invalid_mission_reward_gain_body", "任务领取列表无效。");
        var ids = list.Select(id => ReadId(id) ?? throw new ProtocolException("invalid_mission_reward_gain_body", "任务编号无效。")).ToArray();
        // New reward claims must still be available when executed; a frozen list
        // does not extend the claim window. Stored retries are replayed first.
        return await store.ClaimAsync(userId, ids, request.OperationId, await ResolveAsync(ct), time.GetUtcNow(), ct,
            snapshots.Current?.Revision?.RevisionId, isBulkClaim, legacyReceiptOperation, legacyReceiptIds);
    }

    private async Task<EventReleaseDeployment?> ResolveAsync(CancellationToken ct)
    {
        if (snapshots.Current?.ActivityExpired == true) return null;
        var release = snapshots.Current?.Revision;
        if (release?.Snapshot.MissionRevision != LaunchEventMissionCatalog.ReleaseRevision) return null;
        var deployment = await events.GetCurrentAsync(snapshots.Current?.ResolvedAtUtc ?? time.GetUtcNow(), ct);
        if (deployment is null || !string.Equals(release.Snapshot.ActivityRevision,
                deployment.RevisionId.ToString("D"), StringComparison.OrdinalIgnoreCase)) return null;
        var revision = await events.GetRevisionAsync(deployment.RevisionId, ct);
        return revision is not null && EventReleasePolicy.IsReadyForProjection(revision) &&
            stages.IsPublishedStageSetClosed(revision.EventGroupId, revision.PublishedStageIds) ? deployment : null;
    }

    private static int? ReadId(JsonNode? value) => int.TryParse(value?.ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out var id) ? id : null;
}

internal static class LaunchEventMissionProjection
{
    public static JsonObject Row(LaunchMissionProgress p) => new()
    {
        ["mission_id"] = S(p.Mission.MissionId),
        ["status"] = p.Claimed ? "3" : p.Progress >= p.Mission.ConditionTarget ? "2" : "1",
        ["progress"] = S(p.Progress),
        ["chunked_huge_int_progress"] = new JsonObject
        {
            ["progress_36_25"] = S((p.Progress >> 24) & 0xfff),
            ["progress_24_13"] = S((p.Progress >> 12) & 0xfff),
            ["progress_12_1"] = S(p.Progress & 0xfff)
        }
    };
    public static JsonObject Reward(LaunchMissionReward r, long uniqueId) => new()
    {
        ["reward_type"] = S(r.AnyType), ["any_type"] = S(r.AnyType), ["any_id"] = S(r.AnyId), ["any_num"] = S(r.Amount),
        ["is_exchanged_to_item"] = "0", ["is_exchanged_from_unit"] = "0", ["added_num"] = "0", ["posted_num"] = "0",
        ["discarded_num"] = "0", ["is_skipped"] = "0", ["is_first_time"] = "1", ["uq"] = S(uniqueId), ["original_uq"] = "",
        ["is_activated_now"] = "0", ["is_level_max"] = "0", ["is_hidden"] = "0", ["treasure_element_id"] = "0",
        ["assortment_group_id"] = "0", ["assortment_id"] = "0"
    };
    private static string S(long number) => number.ToString(CultureInfo.InvariantCulture);
}
