using System.Globalization;
using System.Text.Json.Nodes;

namespace LostFlag.Server.Application;

/// <summary>
/// Builds the "what did this clear just unlock" arrays carried by battle
/// settlement responses. These used to be hard-coded to empty arrays, so the
/// client never learned about the next stage or the follow-up story episodes
/// and kept showing them as locked until the projection was rebuilt from
/// scratch.
/// </summary>
internal static class StageClearUnlockProjection
{
    /// <summary>
    /// Stages that become playable now that <paramref name="clearedStageId"/>
    /// is cleared. When <paramref name="visibleStageIds"/> is non-empty the
    /// result is restricted to it, so an unpublished stage is never announced.
    /// </summary>
    public static JsonArray BuildReleasedStageIds(
        int clearedStageId,
        IReadOnlySet<int>? visibleStageIds = null)
    {
        var released = new JsonArray();
        foreach (var stageId in MainlineReleaseCatalog.GetSuccessorStageIds(clearedStageId))
        {
            if (visibleStageIds is { Count: > 0 } && !visibleStageIds.Contains(stageId))
            {
                continue;
            }

            released.Add(JsonValue.Create(stageId.ToString(CultureInfo.InvariantCulture)));
        }

        return released;
    }

    /// <summary>
    /// Story episodes gated behind <paramref name="clearedStageId"/>. When the
    /// player state is supplied, only episodes that are actually enterable are
    /// announced; this keeps a battle response from opening a later chapter while
    /// its preceding episode is still incomplete.
    /// </summary>
    public static JsonArray BuildReleasedEpisodeIds(
        int clearedStageId,
        IReadOnlySet<int>? completedEpisodeIds = null,
        IReadOnlySet<int>? releasedEpisodeIds = null)
    {
        var released = new JsonArray();
        foreach (var rule in StoryUnlockPolicy.GetMainlineRules())
        {
            if (IsNewlyUnlocked(rule, clearedStageId, completedEpisodeIds, releasedEpisodeIds))
            {
                released.Add(
                    JsonValue.Create(rule.EpisodeId.ToString(CultureInfo.InvariantCulture)));
            }
        }

        foreach (var rule in StoryUnlockPolicy.GetStoryEventRules())
        {
            if (IsNewlyUnlocked(rule, clearedStageId, completedEpisodeIds, releasedEpisodeIds))
            {
                released.Add(
                    JsonValue.Create(rule.EpisodeId.ToString(CultureInfo.InvariantCulture)));
            }
        }

        return released;
    }

    private static bool IsNewlyUnlocked(
        StoryUnlockRule rule,
        int clearedStageId,
        IReadOnlySet<int>? completedEpisodeIds,
        IReadOnlySet<int>? releasedEpisodeIds) =>
        rule.RequiredStageId == clearedStageId &&
        (releasedEpisodeIds is null || releasedEpisodeIds.Contains(rule.EpisodeId)) &&
        (rule.RequiredPreviousEpisodeId is null ||
         completedEpisodeIds is null ||
         completedEpisodeIds.Contains(rule.RequiredPreviousEpisodeId.Value));
}
