using LostFlag.Server.Storage;
namespace LostFlag.Server.Application;

public sealed class LaunchEventLoginBonusService(ContentReleaseRequestSnapshotAccessor snapshots,IEventReleaseStore events,
    LaunchEventStageCatalog stages,PostgresLaunchEventLoginBonusStore store,TimeProvider time,
    LaunchEventLoginBonusCatalog loginCatalog)
{
    public async Task DeliverAsync(long user,CancellationToken ct)
    {
        var now=time.GetUtcNow();
        var closing=loginCatalog.Bonuses.Single(b=>b.Id==93003);
        foreach(var past in (await events.ListDeploymentHistoryAsync(ct)).Where(d=>
            d.EventGroupId==93 && closing.IsAvailableAt(d,now)).OrderByDescending(d=>d.EndsAtUtc).Take(1))
        {
            var pastRevision=await events.GetRevisionAsync(past.RevisionId,ct);
            if(pastRevision is not null && EventReleasePolicy.IsReadyForProjection(pastRevision) &&
                stages.IsPublishedStageSetClosed(93,pastRevision.PublishedStageIds))
                await store.DeliverRetrospectiveClosingAsync(user,past,now,ct);
        }
        if(snapshots.Current?.ActivityExpired==true)return;
        var release=snapshots.Current?.Revision;
        if(release?.Snapshot.MissionRevision!=LaunchEventMissionCatalog.ReleaseRevision ||
            release.Snapshot.RewardRevision!=RewardReleaseCatalog.LaunchRevision)return;
        var deployment=await events.GetCurrentAsync(snapshots.Current?.ResolvedAtUtc ?? now,ct);
        if(deployment is null || release.Snapshot.ActivityRevision!=deployment.RevisionId.ToString("D"))return;
        var revision=await events.GetRevisionAsync(deployment.RevisionId,ct);
        if(revision is null || !EventReleasePolicy.IsReadyForProjection(revision) ||
            !stages.IsPublishedStageSetClosed(revision.EventGroupId,revision.PublishedStageIds))return;
        await store.DeliverAsync(user,deployment,now,LaunchEventMissionCatalog.BusinessDate(now),ct,
            snapshots.Current?.Revision?.RevisionId);
    }
}
