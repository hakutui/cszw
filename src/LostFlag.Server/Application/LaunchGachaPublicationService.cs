using LostFlag.Server.Configuration;
using LostFlag.Server.Storage;
using Microsoft.Extensions.Options;

namespace LostFlag.Server.Application;

/// <summary>Scheduled pools bind to published content; event-bound pools also require its active event.</summary>
public sealed class LaunchGachaPublicationService(
    LaunchGachaCatalog catalog,
    IOptionsMonitor<LaunchGachaOptions> options,
    Func<string, bool> resourceAvailable)
{
    public IReadOnlyList<PublishedLaunchGacha> Resolve(
        ContentReleaseRequestSnapshot? content, EventCompatibilitySnapshot? activity, DateTimeOffset now, int clientVersionCode = 0)
    {
        var release = content?.Revision;
        var deployment = activity?.Deployment;
        var revision = activity?.ResolvedRevision;
        if (release is null || release.State != ContentReleaseState.Published)
            return [];
        var currentActivity = deployment is not null && revision is not null &&
            deployment.IsCurrentAt(now) && revision.ContentState == EventContentState.Published &&
            revision.RevisionId == deployment.RevisionId &&
            activity!.ContentReleaseRevisionId == release.RevisionId &&
            activity.ActivityRevisionId == revision.RevisionId &&
            release.Snapshot.ActivityRevision == revision.RevisionId.ToString("D");
        var settings = options.CurrentValue.Pools;
        var duplicateIds = settings.GroupBy(p => p.PoolId).Where(g => g.Count() != 1).Select(g => g.Key).ToHashSet();
        var result = new List<PublishedLaunchGacha>();
        foreach (var schedule in settings)
        {
            var pool = catalog.Find(schedule.PoolId);
            if (pool is null || duplicateIds.Contains(schedule.PoolId) || !schedule.Enabled ||
                schedule.MinimumClientVersionCode < 0 || clientVersionCode < schedule.MinimumClientVersionCode ||
                schedule.StartsAtUtc.Offset != TimeSpan.Zero || schedule.EndsAtUtc.Offset != TimeSpan.Zero ||
                schedule.StartsAtUtc >= schedule.EndsAtUtc || now < schedule.StartsAtUtc || now >= schedule.EndsAtUtc ||
                schedule.PoolRevision != pool.PoolRevision ||
                string.IsNullOrWhiteSpace(schedule.ResourceRevision) || schedule.ResourceRevision != release.Snapshot.ResourceRevision ||
                string.IsNullOrWhiteSpace(schedule.MasterRevision) || schedule.MasterRevision != release.Snapshot.MasterRevision ||
                !pool.RequiredResourcePaths.All(resourceAvailable))
                continue;
            if (schedule.IndependentOfActivity)
            {
                // Bind to exactly one publication identity. Activity-only cutovers
                // inherit GachaRevision while creating a new ContentReleaseId.
                var revisionBinding = !string.IsNullOrWhiteSpace(schedule.GachaRevision);
                var releaseBinding = !string.IsNullOrWhiteSpace(schedule.ContentReleaseId);
                if (revisionBinding == releaseBinding ||
                    (revisionBinding && schedule.GachaRevision != release.Snapshot.GachaRevision) ||
                    (releaseBinding && schedule.ContentReleaseId != release.Snapshot.ReleaseId) ||
                    schedule.ActivityRevisionId != Guid.Empty)
                    continue;
                // The compatibility clock can differ from UTC. Preserve the real remaining duration.
                var clientNow = activity?.ServerTime ?? now;
                result.Add(new PublishedLaunchGacha(pool, schedule.EndsAtUtc,
                    clientNow + (schedule.EndsAtUtc - now)));
                continue;
            }
            if (!currentActivity || schedule.ActivityRevisionId != revision!.RevisionId ||
                pool.EventGroupId != revision.EventGroupId || pool.EventGroupId != deployment!.EventGroupId)
                continue;
            var end = schedule.EndsAtUtc < deployment.EffectiveEndsAtUtc ? schedule.EndsAtUtc : deployment.EffectiveEndsAtUtc;
            result.Add(new PublishedLaunchGacha(pool, end, activity!.ServerTime + (end - now)));
        }
        return result.AsReadOnly();
    }
}
public sealed record PublishedLaunchGacha(LaunchGachaPool Pool, DateTimeOffset EndsAtUtc, DateTimeOffset ClientEndsAt);
