using LostFlag.Server.Application;
using LostFlag.Server.Storage;

namespace LostFlag.Server.Tests;

internal static class EventReleaseTestExtensions
{
    public static async Task<EventReleaseRevision> CreateProtocolVerifiedRevisionAsync(
        this IEventReleaseStore store,
        int eventGroupId,
        DateTimeOffset createdAtUtc,
        CancellationToken cancellationToken,
        EventUnlockPolicy unlockPolicy = EventUnlockPolicy.Prerequisites,
        IReadOnlyCollection<int>? publishedStageIds = null,
        IReadOnlyCollection<int>? publishedExhibitionStageIds = null,
        IReadOnlyCollection<int>? publishedEpisodeIds = null)
    {
        var revision = await store.CreateDraftRevisionAsync(
            eventGroupId,
            createdAtUtc,
            cancellationToken,
            unlockPolicy,
            publishedStageIds,
            publishedExhibitionStageIds,
            publishedEpisodeIds);
        await store.AdvanceRevisionAsync(
            revision.RevisionId,
            EventContentState.ResourceComplete,
            cancellationToken,
            resourceEvidence: new EventReleaseEvidence(
                $"event-release/{eventGroupId}/resources",
                createdAtUtc));
        return await store.AdvanceRevisionAsync(
            revision.RevisionId,
            EventContentState.ProtocolVerified,
            cancellationToken,
            protocolEvidence: new EventReleaseEvidence(
                $"event-release/{eventGroupId}/protocol",
                createdAtUtc.AddMinutes(1)));
    }

    public static async Task<ContentReleaseRevision> PublishContentReleaseAsync(
        this IContentReleaseStore store,
        string releaseId,
        string activityRevision,
        DateTimeOffset createdAtUtc,
        CancellationToken cancellationToken,
        string rewardRevision = RewardReleaseCatalog.Revision,
        string gachaRevision = "gacha-test",
        string missionRevision = "mission-test",
        string mainlineRevision = MainlineReleaseCatalog.UnpublishedRevision,
        string trainingRevision = TrainingReleaseCatalog.UnpublishedRevision,
        string playerGrowthRevision = ContentReleaseSnapshot.UnpublishedPlayerGrowthRevision,
        string shopRevision = "shop-test")
    {
        var draft = await store.CreateDraftAsync(
            new ContentReleaseSnapshot(
                releaseId,
                "client-test",
                "master-test",
                "resource-test",
                "translation-test",
                mainlineRevision,
                activityRevision,
                gachaRevision,
                shopRevision,
                missionRevision,
                rewardRevision,
                trainingRevision,
                playerGrowthRevision),
            "test-operator",
            createdAtUtc,
            cancellationToken);
        await store.AdvanceAsync(
            draft.RevisionId,
            ContentReleaseState.Imported,
            "test-operator",
            createdAtUtc.AddMinutes(1),
            null,
            null,
            cancellationToken);
        await store.AdvanceAsync(
            draft.RevisionId,
            ContentReleaseState.ResourceComplete,
            "test-operator",
            createdAtUtc.AddMinutes(2),
            new ContentReleaseEvidence(
                $"content-release/{releaseId}/resources",
                createdAtUtc.AddMinutes(2)),
            null,
            cancellationToken);
        await store.AdvanceAsync(
            draft.RevisionId,
            ContentReleaseState.ProtocolVerified,
            "test-operator",
            createdAtUtc.AddMinutes(3),
            null,
            new ContentReleaseEvidence(
                $"content-release/{releaseId}/protocol",
                createdAtUtc.AddMinutes(3)),
            cancellationToken);
        return await store.PublishAsync(
            draft.RevisionId,
            "test-publisher",
            createdAtUtc.AddMinutes(4),
            cancellationToken);
    }
}
