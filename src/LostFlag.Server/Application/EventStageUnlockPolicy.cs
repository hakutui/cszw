using LostFlag.Server.Storage;

namespace LostFlag.Server.Application;

/// <summary>
/// Applies battle progression from the recovered event-stage tuples. Event
/// stories are freely viewable and no longer gate playable event stages.
/// </summary>
public static class EventStageUnlockPolicy
{
    public static IReadOnlyList<RecoveredEventStage> Resolve(
        RecoveredEventGroup group,
        IReadOnlySet<int> clearedStageIds,
        IReadOnlySet<int> completedStoryEpisodeIds)
    {
        ArgumentNullException.ThrowIfNull(group);
        ArgumentNullException.ThrowIfNull(clearedStageIds);
        ArgumentNullException.ThrowIfNull(completedStoryEpisodeIds);

        return group.Stages
            .Where(stage => IsUnlocked(stage, clearedStageIds, completedStoryEpisodeIds))
            .ToArray();
    }

    public static bool IsUnlocked(
        RecoveredEventStage stage,
        IReadOnlySet<int> clearedStageIds,
        IReadOnlySet<int> completedStoryEpisodeIds)
    {
        ArgumentNullException.ThrowIfNull(stage);
        ArgumentNullException.ThrowIfNull(clearedStageIds);
        ArgumentNullException.ThrowIfNull(completedStoryEpisodeIds);

        foreach (var condition in stage.RawUnlockConditionTuples)
        {
            switch (condition.Type)
            {
                case 0:
                    continue;
                // Master uses a zero target for eleven follow-up entry stages.
                // It represents no previous battle, not a clear of stage zero.
                case 4104 when condition.Id == 0 || clearedStageIds.Contains(condition.Id):
                    continue;
                // Keep the recovered story tuple as evidence, but do not require
                // a reading record for events whose stories are freely viewable.
                case 4203:
                    continue;
                default:
                    return false;
            }
        }

        return true;
    }
}
