namespace LostFlag.Server.Storage;

internal static class ActivityStoryRewardPolicy
{
    public const string RewardComponentRevision = "story-event-30010001/v1";
    // Verified from the 7.4.0 Master/episodes row for the first Sword Slave story.
    public const int FirstSwordSlaveEpisodeId =
        RecoveredStoryCatalog.FirstStoryEventEpisodeOneId;
    public const int SwordSlaveEventGroupId = 1;
    public const int FreeCoinAssortmentType = 1002;
    public const long FreeCoinAssetId = 0;
    public const long FirstEpisodeRewardAmount = 50;

    public static PlayerAssetTransactionCommand? CreateFirstEpisodeReward(
        long userId,
        int episodeId,
        int? activeEventGroupId,
        bool activeEpisodePublished,
        DateTimeOffset createdAtUtc)
    {
        if (!activeEpisodePublished ||
            activeEventGroupId != SwordSlaveEventGroupId ||
            episodeId != FirstSwordSlaveEpisodeId)
        {
            return null;
        }

        return new PlayerAssetTransactionCommand(
            userId,
            $"story_episode_reward:{episodeId}:v1",
            $"episode_finish:{episodeId}:v1",
            "story_episode_reward",
            episodeId,
            [new PlayerAssetMutation(
                FreeCoinAssortmentType,
                FreeCoinAssetId,
                FirstEpisodeRewardAmount)],
            "[]",
            createdAtUtc.ToUniversalTime());
    }
}
