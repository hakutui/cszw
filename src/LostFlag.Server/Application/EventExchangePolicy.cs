using System.Globalization;
using LostFlag.Server.Storage;

namespace LostFlag.Server.Application;

// Exchange is a separate, read/shop-only window. Never extend IsCurrentAt:
// gameplay, login, missions and stories must continue to expire at battle end.
internal static class EventExchangePolicy
{
    internal static readonly TimeSpan MinimumExchangeDuration = TimeSpan.FromDays(3);
    private static readonly Lazy<RecoveredEventCatalog> DefaultCatalog = new(() =>
        RecoveredEventCatalog.LoadFromContentRoot(Path.Combine(AppContext.BaseDirectory, "Content"), "recovered-followup-events-740.json"));

    internal static DateTimeOffset EndsAt(EventReleaseDeployment deployment, RecoveredEventCatalog? catalog = null)
    {
        catalog ??= DefaultCatalog.Value;
        if (deployment.RetiredAtUtc is not null ||
            !catalog.TryGetGroup(deployment.EventGroupId, out var group) || group is null ||
            !DateTime.TryParseExact(group.RootEvent.Window.End, "yyyy-MM-dd HH:mm:ss",
                CultureInfo.InvariantCulture, DateTimeStyles.None, out var end) ||
            !DateTime.TryParseExact(group.RootEvent.Window.ExchangeEnd, "yyyy-MM-dd HH:mm:ss",
                CultureInfo.InvariantCulture, DateTimeStyles.None, out var exchangeEnd) || exchangeEnd <= end)
            return deployment.EffectiveEndsAtUtc;
        // Keep at least three real days for local weekly events. Preserve longer
        // native exchange windows without extending combat or reward eligibility.
        var duration = exchangeEnd - end;
        return deployment.EndsAtUtc.Add(duration < MinimumExchangeDuration ? MinimumExchangeDuration : duration);
    }

    internal static bool IsGrace(EventReleaseDeployment deployment, DateTimeOffset now,
        RecoveredEventCatalog? catalog = null) => deployment.RetiredAtUtc is null &&
        deployment.EndsAtUtc <= now && now < EndsAt(deployment, catalog);

    internal static bool IsShopOpen(EventReleaseDeployment deployment, DateTimeOffset now,
        RecoveredEventCatalog? catalog = null) => deployment.IsCurrentAt(now) || IsGrace(deployment, now, catalog);

    internal static int? FindOfferGroup(int itemId) => RaidTicketEventShopPolicy.IsTicketOffer(itemId)
        ? RaidTicketEventShopPolicy.EventGroupId(itemId) : JourneyTokenShop.ResolveGroup(itemId);

    internal static bool IsPublishedBinding(ContentReleaseRevision content, Guid activityRevision,
        IReadOnlyList<ContentReleaseSchedule> schedules) => content.PublishedAtUtc is not null &&
        content.Snapshot.ActivityRevision == activityRevision.ToString("D") &&
        !schedules.Any(schedule => (schedule.ActivatedRevisionId ?? schedule.RevisionId) == content.RevisionId &&
            (schedule.CancelledAtUtc is not null || schedule.ActivatedAtUtc is null));

    internal static async Task<IReadOnlyList<EventExchangeSelection>> ResolveAsync(
        IEventReleaseStore releases, RecoveredEventCatalog catalog, IContentReleaseStore? contentReleases,
        DateTimeOffset now, bool requirePublishedContent, CancellationToken ct)
    {
        var result = new List<EventExchangeSelection>();
        IReadOnlyList<ContentReleaseRevision> contents = contentReleases is null ? [] : await contentReleases.ListAsync(ct);
        IReadOnlyList<ContentReleaseSchedule> schedules = contentReleases is IContentReleaseScheduleStore scheduled
            ? await scheduled.ListSchedulesAsync(ct) : [];
        foreach (var deployment in (await releases.ListDeploymentHistoryAsync(ct))
                     .Where(item => IsGrace(item, now, catalog)).OrderByDescending(item => item.StartsAtUtc))
        {
            if (result.Any(item => item.Deployment.EventGroupId == deployment.EventGroupId)) continue;
            var revision = await releases.GetRevisionAsync(deployment.RevisionId, ct);
            if (revision is null || !EventReleasePolicy.IsReadyForProjection(revision) ||
                revision.EventGroupId != deployment.EventGroupId ||
                !EventReleasePolicy.IsPublishable(revision.EventGroupId) ||
                !catalog.TryGetGroup(revision.EventGroupId, out var group) || group is null ||
                group.EventTopGroupId != revision.EventTopGroupId ||
                group.RootEvent.EventId != revision.RootEventId ||
                group.RootEvent.ChapterEntry.ChapterId != revision.RootChapterId) continue;
            var bound = contents.Where(content => IsPublishedBinding(content, deployment.RevisionId, schedules))
                .OrderByDescending(content => content.PublishedAtUtc).FirstOrDefault();
            if ((requirePublishedContent || contents.Count > 0) && bound is null) continue;
            if (bound is not null && (!ShopReleaseRevisionBundle.TryParse(bound.Snapshot.ShopRevision, out var bundle) || bundle is null)) continue;
            result.Add(new(deployment, revision, bound));
        }
        return result;
    }
}

internal sealed record EventExchangeSelection(EventReleaseDeployment Deployment,
    EventReleaseRevision Revision, ContentReleaseRevision? ContentRelease);
