using LostFlag.Server.Storage;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class ContentReleaseStoreTests
{
    [Fact]
    public async Task AdvanceRequiresEveryStateAndItsEvidenceGate()
    {
        var store = new InMemoryContentReleaseStore();
        var createdAt = Utc(9, 0);
        var draft = await store.CreateDraftAsync(Snapshot("r1"), " release-operator ", createdAt, CancellationToken.None);

        Assert.Equal(ContentReleaseState.Draft, draft.State);
        Assert.Equal("release-operator", draft.CreatedBy);
        await Assert.ThrowsAsync<ContentReleaseInvalidStateTransitionException>(() =>
            store.AdvanceAsync(
                draft.RevisionId,
                ContentReleaseState.ResourceComplete,
                "operator",
                createdAt.AddMinutes(1),
                null,
                null,
                CancellationToken.None));

        var imported = await store.AdvanceAsync(
            draft.RevisionId,
            ContentReleaseState.Imported,
            "operator",
            createdAt.AddMinutes(1),
            null,
            null,
            CancellationToken.None);
        Assert.Equal(ContentReleaseState.Imported, imported.State);

        await Assert.ThrowsAsync<ContentReleaseResourceEvidenceRequiredException>(() =>
            store.AdvanceAsync(
                draft.RevisionId,
                ContentReleaseState.ResourceComplete,
                "operator",
                createdAt.AddMinutes(2),
                null,
                null,
                CancellationToken.None));

        var resourceComplete = await store.AdvanceAsync(
            draft.RevisionId,
            ContentReleaseState.ResourceComplete,
            "operator",
            createdAt.AddMinutes(2),
            new ContentReleaseEvidence(" resources/r1 ", createdAt.AddMinutes(2)),
            null,
            CancellationToken.None);
        Assert.Equal("resources/r1", resourceComplete.ResourceEvidence!.EvidenceReference);

        await Assert.ThrowsAsync<ContentReleaseProtocolEvidenceRequiredException>(() =>
            store.AdvanceAsync(
                draft.RevisionId,
                ContentReleaseState.ProtocolVerified,
                "operator",
                createdAt.AddMinutes(3),
                null,
                null,
                CancellationToken.None));

        var verified = await store.AdvanceAsync(
            draft.RevisionId,
            ContentReleaseState.ProtocolVerified,
            "operator",
            createdAt.AddMinutes(3),
            null,
            new ContentReleaseEvidence("protocol/r1", createdAt.AddMinutes(3)),
            CancellationToken.None);
        Assert.Equal(ContentReleaseState.ProtocolVerified, verified.State);
        Assert.NotNull(verified.ResourceEvidence);
        Assert.NotNull(verified.ProtocolEvidence);
        await Assert.ThrowsAsync<ContentReleaseInvalidStateTransitionException>(() =>
            store.AdvanceAsync(
                draft.RevisionId,
                ContentReleaseState.ProtocolVerified,
                "operator",
                createdAt.AddMinutes(4),
                null,
                new ContentReleaseEvidence("protocol/r2", createdAt.AddMinutes(4)),
                CancellationToken.None));
    }

    [Fact]
    public async Task PublishAtomicallyRetiresThePreviousPublishedRevision()
    {
        var store = new InMemoryContentReleaseStore();
        var first = await CreateProtocolVerifiedAsync(store, "r1", Utc(9, 0));
        var firstPublishedAt = Utc(10, 0);
        await store.PublishAsync(
            first.RevisionId,
            "publisher",
            firstPublishedAt,
            CancellationToken.None);

        var second = await CreateProtocolVerifiedAsync(store, "r2", Utc(10, 1));
        var replacementAt = Utc(11, 0);
        var published = await store.PublishAsync(
            second.RevisionId,
            "publisher",
            replacementAt,
            CancellationToken.None);

        var retiredFirst = await store.GetAsync(first.RevisionId, CancellationToken.None);
        var current = await store.GetPublishedAsync(CancellationToken.None);
        Assert.Equal(ContentReleaseState.Retired, retiredFirst!.State);
        Assert.Equal(replacementAt, retiredFirst.RetiredAtUtc);
        Assert.Equal(ContentReleaseState.Published, published.State);
        Assert.Equal(second.RevisionId, current!.RevisionId);
        Assert.Equal(published.RevisionId, current.RevisionId);
    }

    [Fact]
    public async Task ValidatedPublishBlocksEventShopSwitchUntilCommit()
    {
        var releases = new InMemoryContentReleaseStore();
        var shops = new InMemoryEventShopStore();
        var firstShop = await shops.CreateDraftAsync(
            1,
            EventShopPolicy.PublicBetaV1,
            Utc(8, 0),
            CancellationToken.None);
        await shops.SetStateAsync(
            firstShop.RevisionId,
            EventShopRevisionState.Published,
            Utc(8, 1),
            CancellationToken.None);
        var replacementShop = await shops.CreateDraftAsync(
            1,
            EventShopPolicy.PublicBetaV1,
            Utc(8, 2),
            CancellationToken.None);
        var release = await CreateProtocolVerifiedAsync(releases, "coordinated", Utc(9, 0));
        Task<EventShopRevision?>? switchTask = null;

        var transition = await releases.PublishValidatedAsync(
            release.RevisionId,
            "publisher",
            Utc(10, 0),
            async cancellationToken =>
            {
                switchTask = shops.SetStateAsync(
                    replacementShop.RevisionId,
                    EventShopRevisionState.Published,
                    Utc(10, 0),
                    cancellationToken);
                await Task.Yield();
                Assert.False(switchTask.IsCompleted);
            },
            CancellationToken.None);

        Assert.Equal(release.RevisionId, transition.Published.RevisionId);
        Assert.Null(transition.Retired);
        Assert.NotNull(switchTask);
        var switched = await switchTask;
        Assert.Equal(replacementShop.RevisionId, switched!.RevisionId);
    }

    [Fact]
    public async Task RollbackDraftCopiesAReleasedSnapshotIntoANewDraft()
    {
        var store = new InMemoryContentReleaseStore();
        var original = await CreateProtocolVerifiedAsync(store, "original", Utc(9, 0));
        await store.PublishAsync(
            original.RevisionId,
            "publisher",
            Utc(10, 0),
            CancellationToken.None);
        var replacement = await CreateProtocolVerifiedAsync(store, "replacement", Utc(10, 1));
        await store.PublishAsync(
            replacement.RevisionId,
            "publisher",
            Utc(11, 0),
            CancellationToken.None);

        var rollback = await store.CreateRollbackDraftAsync(
            original.RevisionId,
            "rollback-r1",
            " rollback-operator ",
            Utc(12, 0),
            CancellationToken.None);

        Assert.NotEqual(original.RevisionId, rollback.RevisionId);
        Assert.Equal(original.RevisionId, rollback.BasedOnRevisionId);
        Assert.Equal(ContentReleaseState.Draft, rollback.State);
        Assert.Equal("rollback-operator", rollback.CreatedBy);
        Assert.NotSame(original.Snapshot, rollback.Snapshot);
        Assert.Equal("rollback-r1", rollback.Snapshot.ReleaseId);
        Assert.Equal(
            new[]
            {
                original.Snapshot.ClientRevision,
                original.Snapshot.MasterRevision,
                original.Snapshot.ResourceRevision,
                original.Snapshot.TranslationRevision,
                original.Snapshot.MainlineRevision,
                original.Snapshot.TrainingRevision,
                original.Snapshot.PlayerGrowthRevision,
                original.Snapshot.ActivityRevision,
                original.Snapshot.GachaRevision,
                original.Snapshot.ShopRevision,
                original.Snapshot.MissionRevision,
                original.Snapshot.RewardRevision
            },
            new[]
            {
                rollback.Snapshot.ClientRevision,
                rollback.Snapshot.MasterRevision,
                rollback.Snapshot.ResourceRevision,
                rollback.Snapshot.TranslationRevision,
                rollback.Snapshot.MainlineRevision,
                rollback.Snapshot.TrainingRevision,
                rollback.Snapshot.PlayerGrowthRevision,
                rollback.Snapshot.ActivityRevision,
                rollback.Snapshot.GachaRevision,
                rollback.Snapshot.ShopRevision,
                rollback.Snapshot.MissionRevision,
                rollback.Snapshot.RewardRevision
            });
        Assert.Null(rollback.ResourceEvidence);
        Assert.Null(rollback.ProtocolEvidence);
        Assert.Null(rollback.PublishedAtUtc);
        Assert.Null(rollback.RetiredAtUtc);
        await Assert.ThrowsAsync<ArgumentException>(() => store.CreateRollbackDraftAsync(
            original.RevisionId,
            "rollback-too-early",
            "rollback-operator",
            Utc(10, 59),
            CancellationToken.None));
    }

    [Fact]
    public async Task RejectsInvalidTextAndNonUtcTimestamps()
    {
        var legacySnapshot = new ContentReleaseSnapshot(
            "legacy-release",
            "client",
            "master",
            "resource",
            "translation",
            "mainline",
            "activity",
            "gacha",
            "shop",
            "mission",
            "reward");
        Assert.Equal(TrainingReleaseCatalog.UnpublishedRevision, legacySnapshot.TrainingRevision);
        Assert.Equal(
            ContentReleaseSnapshot.UnpublishedPlayerGrowthRevision,
            legacySnapshot.PlayerGrowthRevision);

        Assert.Throws<ArgumentException>(() =>
            new ContentReleaseSnapshot(" ", "client", "master", "resource", "translation", "mainline", "activity", "gacha", "shop", "mission", "reward"));
        Assert.Throws<ArgumentException>(() =>
            new ContentReleaseSnapshot(new string('r', 161), "client", "master", "resource", "translation", "mainline", "activity", "gacha", "shop", "mission", "reward"));
        var longMainline = new ContentReleaseSnapshot(
            "release",
            "client",
            "master",
            "resource",
            "translation",
            new string('m', 256),
            "activity",
            "gacha",
            "shop",
            "mission",
            "reward");
        Assert.Equal(256, longMainline.MainlineRevision.Length);
        Assert.Throws<ArgumentException>(() =>
            new ContentReleaseSnapshot(
                "release",
                "client",
                "master",
                "resource",
                "translation",
                new string('m', 257),
                "activity",
                "gacha",
                "shop",
                "mission",
                "reward",
                new string('t', 161)));
        Assert.Throws<ArgumentException>(() =>
            new ContentReleaseSnapshot(
                "release",
                "client",
                "master",
                "resource",
                "translation",
                "mainline",
                "activity",
                "gacha",
                "shop",
                "mission",
                "reward",
                "training",
                new string('g', 161)));
        Assert.Throws<ArgumentException>(() =>
            new ContentReleaseSnapshot(
                "release",
                "client",
                "master",
                "resource",
                "translation",
                "mainline",
                "activity",
                "gacha",
                "shop",
                "mission",
                "reward",
                new string('t', 161)));
        Assert.Throws<ArgumentException>(() =>
            new ContentReleaseEvidence("protocol/r1", new DateTimeOffset(2026, 8, 27, 9, 0, 0, TimeSpan.FromHours(8))));

        var store = new InMemoryContentReleaseStore();
        await store.CreateDraftAsync(
            Snapshot("duplicate"),
            "operator",
            Utc(8, 0),
            CancellationToken.None);
        await Assert.ThrowsAsync<ContentReleaseIdConflictException>(() => store.CreateDraftAsync(
            Snapshot("duplicate"),
            "operator",
            Utc(8, 1),
            CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            store.CreateDraftAsync(
                Snapshot("r1"),
                "operator",
                new DateTimeOffset(2026, 8, 27, 9, 0, 0, TimeSpan.FromHours(8)),
                CancellationToken.None));

        var revision = await CreateProtocolVerifiedAsync(store, "r2", Utc(9, 0));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            store.PublishAsync(
                revision.RevisionId,
                "publisher",
                new DateTimeOffset(2026, 8, 27, 18, 0, 0, TimeSpan.FromHours(8)),
                CancellationToken.None));
    }

    private static async Task<ContentReleaseRevision> CreateProtocolVerifiedAsync(
        IContentReleaseStore store,
        string releaseId,
        DateTimeOffset createdAtUtc)
    {
        var draft = await store.CreateDraftAsync(
            Snapshot(releaseId),
            "operator",
            createdAtUtc,
            CancellationToken.None);
        await store.AdvanceAsync(
            draft.RevisionId,
            ContentReleaseState.Imported,
            "operator",
            createdAtUtc.AddMinutes(1),
            null,
            null,
            CancellationToken.None);
        await store.AdvanceAsync(
            draft.RevisionId,
            ContentReleaseState.ResourceComplete,
            "operator",
            createdAtUtc.AddMinutes(2),
            new ContentReleaseEvidence($"resources/{releaseId}", createdAtUtc.AddMinutes(2)),
            null,
            CancellationToken.None);
        return await store.AdvanceAsync(
            draft.RevisionId,
            ContentReleaseState.ProtocolVerified,
            "operator",
            createdAtUtc.AddMinutes(3),
            null,
            new ContentReleaseEvidence($"protocol/{releaseId}", createdAtUtc.AddMinutes(3)),
            CancellationToken.None);
    }

    private static ContentReleaseSnapshot Snapshot(string releaseId) => new(
        releaseId,
        "client-1",
        "master-1",
        "resource-1",
        "translation-1",
        "mainline-1",
        "activity-1",
        "gacha-1",
        "shop-1",
        "mission-1",
        "reward-1");

    private static DateTimeOffset Utc(int hour, int minute) =>
        new(2026, 8, 27, hour, minute, 0, TimeSpan.Zero);
}
