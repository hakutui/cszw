namespace LostFlag.Server.Storage;

internal static class KoikoiStoryRewardPolicy
{
    // Verified native Master/episodes reward_type/reward_id/reward_num.
    public static readonly LaunchMissionReward Reward = new(1002, 0, 50);

    public static PlayerAssetTransactionCommand? Create(
        long userId, int episodeId, DateTimeOffset createdAtUtc) =>
        RecoveredStoryCatalog.KoikoiStoryEpisodeIds.Contains(episodeId)
            ? new PlayerAssetTransactionCommand(
                userId,
                $"story_episode_reward:{episodeId}:v1",
                $"episode_finish:{episodeId}:v1",
                "story_episode_reward",
                episodeId,
                [new PlayerAssetMutation(Reward.AnyType, Reward.AnyId, Reward.Amount)],
                "[]",
                createdAtUtc.ToUniversalTime())
            : null;
}
