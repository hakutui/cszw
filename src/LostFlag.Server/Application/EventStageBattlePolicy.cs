using LostFlag.Server.Configuration;
using LostFlag.Server.Storage;
using Microsoft.Extensions.Options;

namespace LostFlag.Server.Application;

/// <summary>
/// Resolves an explicitly published event stage that is active on the
/// compatibility schedule. It interprets recovered Master prerequisites but
/// does not create progress, rewards, or event economy state.
/// </summary>
internal sealed class EventStageBattlePolicy(
    IStageProgressReader stageProgressReader,
    IStoryStore storyStore,
    IOptions<EventOptions> eventOptionsAccessor,
    EventReleaseProjectionService eventReleaseProjection,
    RecoveredEventCatalog catalog,
    EventCompatibilitySnapshotAccessor? requestSnapshotAccessor = null,
    EventCompatibilityTimeResolver? compatibilityTimeResolver = null)
{
    private readonly EventOptions eventOptions = eventOptionsAccessor.Value;

    public async Task<ActiveEventStage?> ResolveActivePublishedStageAsync(
        int stageId,
        CancellationToken cancellationToken)
    {
        if (!eventOptions.EnableEventStageBattles)
        {
            return null;
        }

        var definition = await eventReleaseProjection.GetActiveAsync(cancellationToken);
        if (definition is null || !definition.PublishedStageIds.Contains(stageId))
        {
            return null;
        }

        if (!catalog.TryGetGroup(definition.EventGroupId, out var group) ||
            group is null ||
            group.EventTopGroupId != definition.EventTopGroupId)
        {
            return null;
        }

        var stage = group.Stages.SingleOrDefault(candidate => candidate.StageId == stageId);
        if (stage is null)
        {
            return null;
        }
        DateTimeOffset? serverTime = null;
        if (EventReleasePolicy.IsFollowupEventGroup(group.EventGroupId))
        {
            var snapshot = requestSnapshotAccessor?.Current;
            if (snapshot is null && compatibilityTimeResolver is not null)
                snapshot = await compatibilityTimeResolver.ResolveAsync(cancellationToken);
            // A phase must belong to the same immutable publication as the stage list.
            if (snapshot?.Deployment is not { } deployment ||
                definition.DeploymentId != deployment.DeploymentId ||
                definition.StartsAt != deployment.StartsAtUtc ||
                definition.EndsAt != deployment.EffectiveEndsAtUtc ||
                !FollowupEventStagePhaseCatalog.Default.IsActive(group, stageId, snapshot.HistoricalPhaseTime))
                return null;
            serverTime = snapshot.HistoricalPhaseTime;
        }
        return new ActiveEventStage(definition, group, stage, serverTime);
    }

    public RecoveredEventStage? ResolveRecoveredStage(int stageId) =>
        catalog.TryGetStage(stageId, out var stage) ? stage : null;

    public async Task<IReadOnlyList<int>> ListStagesReleasedByClearAsync(
        long userId,
        int stageId,
        CancellationToken cancellationToken)
    {
        var activeStage = await ResolveActivePublishedStageAsync(stageId, cancellationToken);
        if (activeStage is null)
        {
            return [];
        }

        var before = await stageProgressReader.ListClearedStageIdsAsync(userId, cancellationToken);
        if (before.Contains(stageId))
        {
            return [];
        }

        var after = before.ToHashSet();
        after.Add(stageId);
        IReadOnlySet<int> noStories = new HashSet<int>();
        return activeStage.Group.Stages
            .Where(stage => activeStage.Definition.PublishedStageIds.Contains(stage.StageId) &&
                IsPhaseActive(activeStage.Group, stage.StageId, activeStage.ServerTime) &&
                !EventStageUnlockPolicy.IsUnlocked(stage, before, noStories) &&
                EventStageUnlockPolicy.IsUnlocked(stage, after, noStories))
            .Select(stage => stage.StageId)
            .ToArray();
    }

    public async Task<bool> IsUnlockedAsync(
        long userId,
        ActiveEventStage activeStage,
        CancellationToken cancellationToken)
    {
        if (!IsPhaseActive(activeStage.Group, activeStage.Stage.StageId, activeStage.ServerTime))
            return false;
        var clearedStageIdsTask = stageProgressReader.ListClearedStageIdsAsync(
            userId,
            cancellationToken);
        var storyProgressTask = storyStore.ListProgressAsync(userId, cancellationToken);
        await Task.WhenAll(clearedStageIdsTask, storyProgressTask);

        var completedStoryEpisodeIds = storyProgressTask.Result
            .Where(progress => progress.IsCompleted)
            .Select(progress => progress.EpisodeId)
            .ToHashSet();
        return EventStageUnlockPolicy.IsUnlocked(
            activeStage.Stage,
            clearedStageIdsTask.Result,
            completedStoryEpisodeIds);
    }

    private static bool IsPhaseActive(RecoveredEventGroup group, int stageId, DateTimeOffset? serverTime) =>
        !EventReleasePolicy.IsFollowupEventGroup(group.EventGroupId) ||
        serverTime is { } now && FollowupEventStagePhaseCatalog.Default.IsActive(group, stageId, now);
}

internal sealed record ActiveEventStage(
    EventDefinition Definition,
    RecoveredEventGroup Group,
    RecoveredEventStage Stage,
    DateTimeOffset? ServerTime = null);
