using LostFlag.Server.Configuration;
using LostFlag.Server.Storage;
using Microsoft.Extensions.Options;

namespace LostFlag.Server.Application;

public sealed class StoryUnlockService(
    IStoryStore storyStore,
    IStageProgressReader stageProgressReader,
    IOptions<StoryOptions> storyOptions,
    IOptions<EventOptions> eventOptions,
    IOptions<LostFlagOptions> lostFlagOptions,
    RecoveredEventCatalog eventCatalog,
    RecoveredEventStoryArchive eventStoryArchive,
    EventReleaseProjectionService? eventReleaseProjection = null,
    AlphaPlayableUnitCatalog? playableUnitCatalog = null)
{
    private sealed record CompiledRuleCache(
        IReadOnlyList<StoryChapter> Catalog,
        StoryUnlockCatalogIndex Index);

    private readonly object ruleCacheGate = new();
    private CompiledRuleCache? ruleCache;
    private readonly IReadOnlySet<int> publishedArchiveEpisodeIds =
        storyOptions.Value.GetPublishedEventArchiveEpisodeIds(eventStoryArchive);

    public async Task<IReadOnlyList<UserEpisodeState>> ListUnlockedEpisodesAsync(
        PlayerRecord player,
        CancellationToken cancellationToken)
    {
        var catalogTask = storyStore.ListChaptersAsync(cancellationToken);
        var progressTask = storyStore.ListProgressAsync(player.UserId, cancellationToken);
        var clearedStagesTask = stageProgressReader.ListClearedStageIdsAsync(
            player.UserId,
            cancellationToken);
        var activeStoryEventTask = GetActiveStoryEventAsync(cancellationToken);
        var catalog = await catalogTask;
        var compiledCatalog = GetCompiledCatalog(catalog);
        var activeStoryEvent = await activeStoryEventTask;
        var activeStoryEventEpisodeIds = activeStoryEvent?.PublishedEpisodeIds.ToHashSet()
            ?? new HashSet<int>();
        var ownedCharacterVariationIds = playableUnitCatalog is null
            ? null
            : player.Units
                .Select(unit => playableUnitCatalog.TryGetUnit(unit.UnitId, out var playableUnit)
                    ? playableUnit?.CharacterVariationId
                    : null)
                .Where(variationId => variationId.HasValue)
                .Select(variationId => variationId!.Value)
                .ToHashSet();

        return StoryUnlockPolicy.Resolve(
            player,
            catalog,
            await progressTask,
            await clearedStagesTask,
            activeStoryEventEpisodeIds,
            publishedArchiveEpisodeIds,
            eventStoryArchive,
            storyOptions.Value.EnableDirectEventStoryArchiveViewing,
            activeStoryEvent?.UnlockPolicy == EventUnlockPolicy.DirectView,
            ownedCharacterVariationIds,
            compiledCatalog.Index.Rules,
            compiledCatalog.Index.ReleasedEpisodeIds,
            compiledCatalog.Index.EpisodeIds,
            storyOptions.Value.EnableAllCharacterStoryViewing);
    }

    public async Task<bool> IsEpisodeUnlockedAsync(
        PlayerRecord player,
        int episodeId,
        CancellationToken cancellationToken)
    {
        var episodes = await ListUnlockedEpisodesAsync(player, cancellationToken);
        return episodes.Any(episode => episode.EpisodeId == episodeId);
    }

    private async Task<EventDefinition?> GetActiveStoryEventAsync(
        CancellationToken cancellationToken)
    {
        if (eventReleaseProjection is not null)
        {
            return await eventReleaseProjection.GetActiveAsync(cancellationToken);
        }

        var options = eventOptions.Value;
        if (!options.EnablePublishedEvents)
        {
            return null;
        }

        var scheduleTime = options.ResolveScheduleTime(
            lostFlagOptions.Value.CompatibilityServerTime);
        var active = options.GetActiveEvent(scheduleTime);
        if (active is null ||
            !eventCatalog.TryGetGroup(active.EventGroupId, out var activeGroup) ||
            activeGroup is null ||
            activeGroup.EventTopGroupId != active.EventTopGroupId)
        {
            return null;
        }

        return active;
    }

    private CompiledRuleCache GetCompiledCatalog(
        IReadOnlyList<StoryChapter> catalog)
    {
        var current = Volatile.Read(ref ruleCache);
        if (current is not null && ReferenceEquals(current.Catalog, catalog))
        {
            return current;
        }

        lock (ruleCacheGate)
        {
            current = ruleCache;
            if (current is not null && ReferenceEquals(current.Catalog, catalog))
            {
                return current;
            }

            var compiled = new CompiledRuleCache(
                catalog,
                StoryUnlockPolicy.CompileCatalogIndex(catalog, eventStoryArchive));
            Volatile.Write(ref ruleCache, compiled);
            return compiled;
        }
    }
}
