using System.Text.Json.Nodes;
using LostFlag.Server.Configuration;
using LostFlag.Server.Storage;
using Microsoft.Extensions.Options;

namespace LostFlag.Server.Application;

internal sealed class OpenedEventIdsProjectionService(
    RecoveredRaidCatalog raids,
    RecoveredTotalWarCatalog totalWars,
    RecoveredEventCatalog events,
    EventReleaseProjectionService eventReleases,
    IOptions<EventOptions> eventOptions,
    IOptions<GameplayPublicationOptions> publicationOptions,
    TimeProvider timeProvider)
{
    public async Task<JsonArray> BuildAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var publication = publicationOptions.Value;
        var eventSettings = eventOptions.Value;
        var nowUtc = timeProvider.GetUtcNow();
        var raidId = SpecializedGameplayPublicationResolver.CurrentRaidId(publication, nowUtc, raids.RaidIds);
        var totalWarId = SpecializedGameplayPublicationResolver.CurrentTotalWarId(publication, nowUtc, totalWars.ChronologicalTotalWarIds);
        int? raidGroupId = publication.IsPublished(GameplayMode.Raid, nowUtc)
            ? raids.Raid(raidId).EventGroupId : null;
        int? totalWarGroupId = publication.IsPublished(GameplayMode.TotalWar, nowUtc)
            ? totalWars.TotalWar(totalWarId).EventGroupId : null;
        // PlaySelect and RescueAccept share this list. Include the active
        // ordinary event when its stage slice is published so the new activity
        // is reachable from 出征 as well as its Home banner. Archive key shops
        // remain excluded because they have no playable event-stage entry.
        RecoveredEventGroup? ordinaryEvent = null;
        var activeEvent = eventSettings.EnableEventStageBattles
            ? await eventReleases.GetActiveAsync(cancellationToken)
            : null;
        if (eventSettings.EnableEventStageBattles &&
            activeEvent is { PublishedStageIds.Count: > 0 } &&
            events.TryGetGroup(activeEvent.EventGroupId, out var activeGroup))
        {
            ordinaryEvent = activeGroup;
        }
        var result = SpecializedGameplayEntryProjection.BuildOpenedEventIds(
            null, publication, nowUtc, raidGroupId, totalWarGroupId);
        if (ordinaryEvent is not null)
        {
            foreach (var eventId in new[] { ordinaryEvent.RootEvent.EventId }
                         .Concat(ordinaryEvent.RelatedEvents.Select(entry => entry.EventId)))
            {
                var id = eventId.ToString(System.Globalization.CultureInfo.InvariantCulture);
                if (!result.Any(node => node?.ToString() == id))
                    result.Add((JsonNode?)JsonValue.Create(id));
            }
        }
        // Native activity switching also reads this list. Retain exchange-only
        // periods even when the three combat slots are occupied; the client
        // combat selector excludes specialized periods after battle closes.
        if (publication.EnableRaidMonthlyCalendar && publication.IsPublished(GameplayMode.Raid, nowUtc))
            foreach (var window in RaidCalendar.Visible(publication, nowUtc))
            {
                var id = (window.EventGroupId * 10 + 1).ToString(System.Globalization.CultureInfo.InvariantCulture);
                if (!result.Any(n => n?.ToString() == id))
                {
                    result.Add(id);
                }
            }
        if (publication.EnableTotalWarMonthlyCalendar && publication.IsPublished(GameplayMode.TotalWar, nowUtc))
            foreach (var window in TotalWarCalendar.Visible(publication, nowUtc))
            {
                var id = (totalWars.TotalWar(window.Id).EventGroupId * 10 + 1).ToString();
                if (!result.Any(n => n?.ToString() == id))
                {
                    result.Add((JsonNode?)JsonValue.Create(id));
                }
            }
        if (publication.EnableRescueCompatibility && publication.IsPublished(GameplayMode.Rescue, nowUtc)
            && eventSettings.EnableEventStageBattles)
        {
            if (activeEvent is not null && events.TryGetGroup(activeEvent.EventGroupId, out var group)
                && NativeRescueRequestSettingCatalog.CompatibilityInstance.Settings.Any(setting =>
                    setting.EventId == group!.RootEvent.EventId && activeEvent.PublishedStageIds.Contains(setting.BattleId)))
            {
                // RescueAccept selects events locally before calling request_list.
                // Advertising only their battle targets leaves the whole screen disabled.
                var id = group!.RootEvent.EventId.ToString(System.Globalization.CultureInfo.InvariantCulture);
                if (!result.Any(node => node?.ToString() == id)) result.Add((JsonNode?)JsonValue.Create(id));
            }
        }
        return result;
    }
}
