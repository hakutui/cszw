using System.ComponentModel.DataAnnotations;
using LostFlag.Server.Storage;

namespace LostFlag.Server.Configuration;

/// <summary>
/// Scheduled event definitions for the local content runtime.
/// Enabled event windows must not overlap, so only one configured event can be
/// active at a time while later historical events wait for their start date.
/// </summary>
public sealed class EventOptions
{
    public const string SectionName = "Events";

    // Selects an immutable content ledger; omitted profiles keep the current default.
    public string? NativeCombatLedgerFileName { get; init; }

    /// <summary>Explicit opt-in immutable launch closure; absent profiles retain legacy ledgers.</summary>
    public string? LaunchStageClosureFileName { get; init; }

    /// <summary>Explicit opt-in Master-reconstructed event catalog; absent profiles use the immutable recovered catalog.</summary>
    public string? RecoveredCatalogFileName { get; init; }

    public bool EnablePublishedEvents { get; init; }

    public bool EnableStaticDefinitionFallback { get; init; }

    /// <summary>
    /// Enables the evidence-bounded, read-only native event top projection.
    /// Publication must also be enabled and an event must be active on the
    /// configured compatibility schedule before the route can serve data.
    /// </summary>
    public bool EnableReadOnlyEventTop { get; init; } = false;

    /// <summary>
    /// Enables the recovered ordinary event-stage battle slice. The active
    /// definition still has to publish the requested stage explicitly.
    /// </summary>
    public bool EnableEventStageBattles { get; init; } = false;

    /// <summary>
    /// Optional deterministic schedule clock for local restoration previews.
    /// When omitted, callers should use the protocol compatibility time so
    /// the client-visible server clock and the schedule do not drift.
    /// </summary>
    public DateTimeOffset? ScheduleTime { get; init; }

    [Required]
    public List<EventDefinition> Definitions { get; init; } = [];

    public bool HasValidDefinitions() =>
        Definitions.All(definition =>
            definition.EventTopGroupId > 0 &&
            definition.EventGroupId > 0 &&
            (!definition.Enabled || EventReleasePolicy.IsPublishable(definition.EventGroupId)) &&
            !string.IsNullOrWhiteSpace(definition.Key) &&
            !string.IsNullOrWhiteSpace(definition.Template) &&
            definition.StartsAt < definition.EndsAt &&
            definition.PublishedStageIds.All(stageId => stageId > 0) &&
            definition.PublishedStageIds.Distinct().Count() ==
            definition.PublishedStageIds.Count &&
            definition.PublishedExhibitionStageIds.All(stageId => stageId > 0) &&
            definition.PublishedExhibitionStageIds.Distinct().Count() ==
            definition.PublishedExhibitionStageIds.Count &&
            definition.PublishedEpisodeIds.All(episodeId => episodeId > 0) &&
            definition.PublishedEpisodeIds.Distinct().Count() ==
            definition.PublishedEpisodeIds.Count);

    /// <summary>
    /// Event episode publication has its own explicit gate. Event windows are
    /// deliberately not applied here; StoryUnlockService owns that projection.
    /// </summary>
    public IReadOnlySet<int> GetPublishedEpisodeIds() =>
        EnablePublishedEvents
            ? Definitions
                .Where(definition =>
                    definition.Enabled &&
                    EventReleasePolicy.IsPublishable(definition.EventGroupId))
                .SelectMany(definition => definition.PublishedEpisodeIds)
                .Where(episodeId => episodeId > 0)
                .ToHashSet()
            : new HashSet<int>();

    public bool HasUniqueDefinitionIds() =>
        Definitions.Select(definition => definition.EventGroupId).Distinct().Count() ==
        Definitions.Count;

    public bool HasUniqueTopGroupIds() =>
        Definitions.Select(definition => definition.EventTopGroupId).Distinct().Count() ==
        Definitions.Count;

    public DateTimeOffset ResolveScheduleTime(DateTimeOffset compatibilityTime) =>
        ScheduleTime ?? compatibilityTime;

    public bool HasNonOverlappingEnabledWindows()
    {
        var ordered = Definitions
            .Where(definition => definition.Enabled)
            .OrderBy(definition => definition.StartsAt)
            .ThenBy(definition => definition.EventGroupId)
            .ToArray();

        for (var index = 1; index < ordered.Length; index++)
        {
            if (ordered[index].StartsAt < ordered[index - 1].EndsAt)
            {
                return false;
            }
        }

        return true;
    }

    public EventDefinition? GetActiveEvent(DateTimeOffset now) =>
        EnablePublishedEvents ? GetScheduledActiveEvent(now) : null;

    public EventDefinition? GetScheduledActiveEvent(DateTimeOffset now) =>
        Definitions
            .Where(definition =>
                definition.Enabled &&
                EventReleasePolicy.IsPublishable(definition.EventGroupId) &&
                definition.StartsAt <= now &&
                now < definition.EndsAt)
            .OrderByDescending(definition => definition.StartsAt)
            .ThenByDescending(definition => definition.EventGroupId)
            .FirstOrDefault();

    public IReadOnlyList<EventDefinition> GetUpcomingEvents(DateTimeOffset now) =>
        EnablePublishedEvents ? GetScheduledUpcomingEvents(now) : [];

    public IReadOnlyList<EventDefinition> GetScheduledUpcomingEvents(DateTimeOffset now) =>
        Definitions
            .Where(definition =>
                definition.Enabled &&
                EventReleasePolicy.IsPublishable(definition.EventGroupId) &&
                definition.StartsAt > now)
            .OrderBy(definition => definition.StartsAt)
            .ThenBy(definition => definition.EventGroupId)
            .ToArray();
}

public sealed class EventDefinition
{
    public Guid? DeploymentId { get; init; }

    public int EventTopGroupId { get; init; }

    public int EventGroupId { get; init; }

    public string Key { get; init; } = string.Empty;

    /// <summary>
    /// Local runtime template metadata, such as StoryPoint or RedWhite.
    /// It does not assert that rewards or formulas are official values.
    /// </summary>
    public string Template { get; init; } = string.Empty;

    public DateTimeOffset StartsAt { get; init; }

    public DateTimeOffset EndsAt { get; init; }

    public bool Enabled { get; init; } = true;

    public EventUnlockPolicy UnlockPolicy { get; init; } = EventUnlockPolicy.Prerequisites;

    /// <summary>
    /// Event stages independently approved for this historical event. IDs
    /// are checked against the recovered Master catalog at startup.
    /// </summary>
    public List<int> PublishedStageIds { get; init; } = [];

    /// <summary>
    /// Story-battle exhibition IDs independently approved for this event.
    /// These IDs are intentionally separate from ordinary event stage IDs.
    /// </summary>
    public List<int> PublishedExhibitionStageIds { get; init; } = [];

    /// <summary>
    /// Story episodes independently approved for this event period. IDs are
    /// checked against this definition's recovered event group at startup.
    /// </summary>
    public List<int> PublishedEpisodeIds { get; init; } = [];
}
