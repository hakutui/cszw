using LostFlag.Server.Configuration;
using LostFlag.Server.Storage;
using Microsoft.Extensions.Options;

namespace LostFlag.Server.Application;

/// <summary>
/// Resolves the one effective database-backed event deployment. Existing
/// static definitions remain as a compatibility fallback for isolated tests
/// and legacy release-candidate profiles.
/// </summary>
public sealed class EventReleaseProjectionService(
    IEventReleaseStore releases,
    RecoveredEventCatalog catalog,
    EventNativeCombatDependencyLedgerCatalog eventNativeCombatDependencies,
    IOptions<EventOptions> eventOptionsAccessor,
    IOptions<LostFlagOptions> lostFlagOptionsAccessor,
    EventCompatibilitySnapshotAccessor? requestSnapshotAccessor = null,
    IContentReleaseStore? contentReleases = null,
    IOptions<RuntimeOptions>? runtimeOptionsAccessor = null,
    IOptions<PublicBetaOptions>? publicBetaOptionsAccessor = null,
    LaunchEventStageCatalog? launchStages = null,
    TimeProvider? timeProvider = null)
{
    private readonly EventOptions eventOptions = eventOptionsAccessor.Value;
    private readonly LostFlagOptions lostFlagOptions = lostFlagOptionsAccessor.Value;
    private readonly bool requirePublishedContentRelease =
        ContentReleaseRuntimePolicy.RequiresPublishedRelease(
            runtimeOptionsAccessor?.Value,
            publicBetaOptionsAccessor?.Value);

    public async Task<EventDefinition?> GetActiveAsync(CancellationToken cancellationToken)
    {
        if (!eventOptions.EnablePublishedEvents)
        {
            return null;
        }

        var selection = requestSnapshotAccessor?.Current is { } requestSnapshot
            ? await EventReleaseSelectionResolver.ResolveSnapshotAsync(
                releases,
                catalog,
                requestSnapshot,
                cancellationToken)
            : await EventReleaseSelectionResolver.ResolveAsync(
                releases,
                contentReleases,
                catalog,
                DateTimeOffset.UtcNow,
                cancellationToken,
                requirePublishedContentRelease);
        if (selection.IsResolved)
        {
            var deployment = selection.Deployment!;
            var revision = selection.Revision!;
            if (revision.PublishedStageIds.Count > 0 &&
                !IsPublishedStageSetClosed(revision.EventGroupId, revision.PublishedStageIds))
            {
                return null;
            }

            var group = catalog.Groups.Single(candidate =>
                candidate.EventGroupId == deployment.EventGroupId);
            return BuildPlayableSlice(deployment, revision, group);
        }

        if (selection.RequiresContentRelease)
        {
            return null;
        }

        if (!eventOptions.EnableStaticDefinitionFallback)
        {
            return null;
        }

        var scheduleTime = eventOptions.ResolveScheduleTime(
            lostFlagOptions.CompatibilityServerTime);
        return eventOptions.GetActiveEvent(scheduleTime);
    }

    private bool IsPublishedStageSetClosed(int eventGroupId, IEnumerable<int> stageIds) =>
        launchStages?.IsPublishedStageSetClosed(eventGroupId, stageIds) == true ||
        (eventGroupId == EventNativeCombatDependencyLedgerCatalog.EventGroupId &&
         eventNativeCombatDependencies.IsPublishedStageSetClosed(eventGroupId, stageIds));

    internal async Task<EventDefinition?> GetExchangeAsync(int topGroupId, CancellationToken ct)
    {
        if (!eventOptions.EnablePublishedEvents) return null;
        var now = timeProvider?.GetUtcNow() ?? DateTimeOffset.UtcNow;
        var exchange = (await EventExchangePolicy.ResolveAsync(releases, catalog, contentReleases, now,
            requirePublishedContentRelease, ct)).FirstOrDefault(item => item.Revision.EventTopGroupId == topGroupId);
        if (exchange is null || !catalog.TryGetGroup(exchange.Revision.EventGroupId, out var group) || group is null ||
            exchange.Revision.PublishedStageIds.Count == 0 ||
            !IsPublishedStageSetClosed(exchange.Revision.EventGroupId, exchange.Revision.PublishedStageIds)) return null;
        return new EventDefinition
        {
            DeploymentId = exchange.Deployment.DeploymentId,
            Key = $"event-{group.RootEvent.EventId}", EventGroupId = group.EventGroupId,
            EventTopGroupId = group.EventTopGroupId, Template = group.RootEvent.EventType == 20 ? "RedWhite" : "StoryEvent",
            StartsAt = exchange.Deployment.StartsAtUtc, EndsAt = EventExchangePolicy.EndsAt(exchange.Deployment, catalog),
            Enabled = true, PublishedStageIds = [], PublishedEpisodeIds = [], PublishedExhibitionStageIds = []
        };
    }

    private static EventDefinition BuildPlayableSlice(
        EventReleaseDeployment deployment,
        EventReleaseRevision revision,
        RecoveredEventGroup group)
    {
        return new EventDefinition
        {
            DeploymentId = deployment.DeploymentId,
            EventTopGroupId = group.EventTopGroupId,
            EventGroupId = group.EventGroupId,
            Key = $"event-{group.RootEvent.EventId}",
            Template = group.RootEvent.EventType == 20 ? "RedWhite" : "StoryEvent",
            StartsAt = deployment.StartsAtUtc,
            EndsAt = deployment.EffectiveEndsAtUtc,
            Enabled = true,
            UnlockPolicy = revision.UnlockPolicy,
            PublishedStageIds = revision.PublishedStageIds.ToList(),
            PublishedExhibitionStageIds = revision.PublishedExhibitionStageIds.ToList(),
            PublishedEpisodeIds = revision.PublishedEpisodeIds.ToList()
        };
    }
}
