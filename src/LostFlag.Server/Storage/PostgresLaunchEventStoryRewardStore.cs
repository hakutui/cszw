using System.Globalization;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Configuration;
using LostFlag.Server.Protocol;
using Microsoft.Extensions.Options;
using Npgsql;

namespace LostFlag.Server.Storage;

public sealed class PostgresLaunchEventStoryRewardStore(
    IConfiguration configuration,
    PostgresPlayerAssetStore assets,
    LaunchEventStoryRewardCatalog launchCatalog,
    EventStoryRewardCatalog catalog,
    StoryEpisodeRewardCatalog ordinaryCatalog,
    RecoveredEventStoryArchive archive,
    IOptions<StoryOptions> storyOptions,
    AlphaPlayableUnitCatalog units,
    UnitSkillLevelUpCatalog skills,
    TimeProvider time)
{
    // Retain the deployed claim and asset identities across archive/live viewing.
    private const string Route = "launch_story/episode_finish";
    private readonly string connectionString = configuration.GetConnectionString("LostFlag")
        ?? throw new InvalidOperationException("PostgreSQL connection required.");

    public async Task<JsonArray?> TryCompleteAsync(
        long userId, int episodeId, bool episodePublished, CancellationToken ct)
    {
        if (!episodePublished || !TryGetReward(episodeId, out var entry) || entry!.Rewards.Count == 0)
            return null;
        await using var c = new NpgsqlConnection(connectionString);
        await c.OpenAsync(ct);
        await using var t = await c.BeginTransactionAsync(ct);
        await PostgresPlayerAssetLock.AcquireAsync(c, t, userId, ct);
        var rewards = await SettleAsync(c, t, userId, entry, ct);
        await t.CommitAsync(ct);
        return rewards;
    }

    public async Task<int> ReconcileCompletedAsync(long userId, CancellationToken ct)
    {
        var published = storyOptions.Value.GetPublishedEventArchiveEpisodeIds(archive);
        var eligibleIds = catalog.Episodes.Where(e => published.Contains(e.EpisodeId))
            .Concat(ordinaryCatalog.Episodes.Where(e => storyOptions.Value.IsEpisodePublished(e.EpisodeId)))
            .Where(e => e.Rewards.Count > 0)
            .Select(e => e.EpisodeId).ToArray();
        if (eligibleIds.Length == 0) return 0;
        await using var c = new NpgsqlConnection(connectionString);
        await c.OpenAsync(ct);
        await using var t = await c.BeginTransactionAsync(ct);
        await PostgresPlayerAssetLock.AcquireAsync(c, t, userId, ct);
        var pending = new List<int>();
        await using (var query = new NpgsqlCommand("""
            SELECT p.episode_id,
                   EXISTS(SELECT 1 FROM story_exhibition_battles b
                          WHERE b.user_id=p.user_id AND b.episode_id=p.episode_id AND b.has_victory)
            FROM story_progress p
            WHERE p.user_id=@user AND p.is_completed AND p.episode_id=ANY(@ids)
              AND NOT EXISTS(SELECT 1 FROM player_operations o
                             WHERE o.user_id=p.user_id AND o.route=@route
                               AND o.operation_id='episode:' || p.episode_id::text)
            ORDER BY p.episode_id;
            """, c, t))
        {
            query.Parameters.AddWithValue("user", userId);
            query.Parameters.AddWithValue("ids", eligibleIds);
            query.Parameters.AddWithValue("route", Route);
            await using var reader = await query.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                var id = reader.GetInt32(0);
                // Older archive versions auto-completed exhibition nodes. Only
                // genuine battle victories qualify those nodes for backfill.
                if (!archive.TryGetEpisode(id, out var episode) ||
                    episode!.ExhibitionStageId is null || reader.GetBoolean(1))
                    pending.Add(id);
            }
        }
        foreach (var id in pending)
        {
            TryGetReward(id, out var entry);
            await SettleAsync(c, t, userId, entry!, ct);
        }
        await t.CommitAsync(ct);
        return pending.Count;
    }

    private bool TryGetReward(int episodeId, out EventStoryReward? entry) =>
        catalog.TryGet(episodeId, out entry) || ordinaryCatalog.TryGet(episodeId, out entry);

    private async Task<JsonArray> SettleAsync(
        NpgsqlConnection c, NpgsqlTransaction t, long userId, EventStoryReward entry, CancellationToken ct)
    {
        var episodeId = entry.EpisodeId;
        var now = time.GetUtcNow();
        var operation = "episode:" + episodeId.ToString(CultureInfo.InvariantCulture);
        var ordinary = ordinaryCatalog.TryGet(episodeId, out _);
        var revision = ordinary ? StoryEpisodeRewardCatalog.Revision : launchCatalog.TryGet(episodeId, out _)
            ? LaunchEventStoryRewardCatalog.Revision : EventStoryRewardCatalog.Revision;
        var claim = await PostgresPlayerOperationStore.ClaimAsync(c, t, userId, Route, operation, revision, now, ct);
        if (claim.Status == PostgresPlayerOperationClaimStatus.Replayed)
        {
            var replay = JsonNode.Parse(claim.ResponseJson!)!.AsArray();
            if (ordinary)
                foreach (var row in replay)
                {
                    row!["is_first_time"] = "0";
                    row["is_skipped"] = "1";
                }
            return replay;
        }
        if (claim.Status != PostgresPlayerOperationClaimStatus.Started)
            throw new ProtocolException("operation_conflict", "剧情奖励领取冲突。");

        var mutations = entry.Rewards.Where(r => r.AnyType is not (2102 or 2501))
            .Select(r => new PlayerAssetMutation(r.AnyType, r.AnyId, r.Amount)).ToArray();
        var paid = await assets.TransactInTransactionAsync(c, t, new PlayerAssetTransactionCommand(userId,
            $"story_episode_reward:{episodeId}:v1", $"episode_finish:{episodeId}:v1", "story_episode_reward", episodeId,
            mutations, "[]", now), ct);
        if (paid.Status is not (PlayerAssetTransactionStatus.Completed or PlayerAssetTransactionStatus.Replayed))
            throw new InvalidOperationException("The story reward ledger conflicts with an existing claim.");

        var rewards = new JsonArray();
        foreach (var reward in entry.Rewards)
        {
            var projected = LaunchEventMissionProjection.Reward(reward, episodeId);
            if (reward.AnyType is not (2102 or 2501) && paid.Status == PlayerAssetTransactionStatus.Replayed)
            {
                projected["is_first_time"] = "0";
                projected["is_skipped"] = "1";
            }
            if (reward.AnyType == 2102)
            {
                var unitId = checked((int)reward.AnyId);
                if (!units.TryGetUnit(unitId, out var unit) || unit is null)
                    throw new InvalidOperationException("Missing reward unit.");
                await using var insert = new NpgsqlCommand("""
                    INSERT INTO player_units(user_id,unit_id,got_at,level,exp,promotion_level,unit_rank,
                                             skill_max_step,is_view_promotion,synonym_max_hp,synonym_attack)
                    VALUES(@user,@unit,@now,1,0,0,1,@skill_max_step,FALSE,0,0)
                    ON CONFLICT(user_id,unit_id) DO NOTHING RETURNING unit_rank;
                    """, c, t);
                insert.Parameters.AddWithValue("user", userId);
                insert.Parameters.AddWithValue("unit", unitId);
                insert.Parameters.AddWithValue("now", now);
                insert.Parameters.AddWithValue("skill_max_step", CompatibilityPlayerDefaults.StarterSkillMaxStep);
                var rank = await insert.ExecuteScalarAsync(ct);
                if (rank is not null)
                    await PostgresNormalGachaAlphaStore.InsertInitialSkillsAsync(c, t, userId, unit,
                        Convert.ToInt32(rank), now, skills, ct);
                projected["uq"] = unitId.ToString(CultureInfo.InvariantCulture);
                projected["is_first_time"] = rank is null ? "0" : "1";
                projected["is_skipped"] = rank is null ? "1" : "0";
            }
            if (reward.AnyType == 2501)
            {
                var equipment = await PostgresPlayerEquipmentStore.InsertAsync(c, t, userId,
                    checked((int)reward.AnyId), now, ct);
                projected["uq"] = equipment.AuthId.ToString(CultureInfo.InvariantCulture);
                if (equipment.WarehouseId is not null)
                {
                    projected["added_num"] = "0";
                    projected["posted_num"] = "1";
                }
            }
            rewards.Add(projected);
        }
        await PostgresStoryStore.SaveProgressAsync(c, t, userId, episodeId, 1, true, ct);
        await PostgresPlayerOperationStore.CompleteAsync(c, t, userId, Route, operation, revision,
            rewards.ToJsonString(), now, ct);
        return rewards;
    }
}
