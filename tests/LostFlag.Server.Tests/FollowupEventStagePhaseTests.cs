using System.Globalization;
using LostFlag.Server.Application;
using LostFlag.Server.Configuration;
using LostFlag.Server.Storage;
using Microsoft.Extensions.Options;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class FollowupEventStagePhaseTests
{
    private static readonly TimeSpan JapanOffset = TimeSpan.FromHours(9);

    [Fact]
    public void EveryVeryHardStageUsesTheWholeActivityWindow()
    {
        var phases = FollowupEventStagePhaseCatalog.Default;
        var count = 0;
        foreach (var group in LoadCatalog().Groups.Where(phases.Covers))
        foreach (var stage in group.Stages)
        {
            if (!FollowupEventBonusCatalog.Default.TryGetStage(stage.StageId, out var rule) || rule!.Difficulty != 3)
                continue;
            count++;
            var start = MasterTime(group.RootEvent.Window.Start);
            var end = MasterTime(group.RootEvent.Window.End);
            Assert.False(phases.IsActive(group, stage.StageId, start.AddTicks(-1)));
            Assert.True(phases.IsActive(group, stage.StageId, start));
            Assert.True(phases.IsActive(group, stage.StageId, start.AddTicks((end - start).Ticks / 2)));
            Assert.True(phases.IsActive(group, stage.StageId, end.AddTicks(-1)));
            Assert.False(phases.IsActive(group, stage.StageId, end));
        }
        Assert.True(count > 100);
    }

    [Fact]
    public void ApprovedPhasesCoverEveryFollowupAndKeepTheSecondHalfAlias()
    {
        var catalog = LoadCatalog();
        var phases = FollowupEventStagePhaseCatalog.Default;
        Assert.Equal(48, phases.GroupCount);
        Assert.Equal(586, phases.StageCount);
        Assert.All(catalog.Groups.Where(group => group.EventGroupId >= 7),
            group => Assert.True(phases.Covers(group)));
        var alias = catalog.Groups.Single(group => group.EventGroupId == 8);
        Assert.Equal(72, alias.RootEvent.EventId);
        Assert.All(alias.Stages, stage => Assert.InRange(stage.StageId, 5007201, 5007299));
        Assert.False(phases.IsActive(alias, 5007201, MasterTime("2020-06-16 18:59:59")));
        Assert.True(phases.IsActive(alias, 5007201, MasterTime("2020-06-16 19:00:00")));
        Assert.False(phases.IsActive(alias, 5007201, MasterTime("2020-06-29 13:59:59")));
    }

    [Fact]
    public void RetrospectiveOpensAllVeryHardStagesAndKeepsHistoricalTopBoundaries()
    {
        var group = LoadCatalog().Groups.Single(group => group.EventGroupId == 93);
        var phases = FollowupEventStagePhaseCatalog.Default;
        var first = MasterTime("2026-03-01 14:00:00");
        Assert.Equal(32, group.Stages.Count(stage => phases.IsActive(group, stage.StageId, first)));
        Assert.Equal("Background/900000011/bg_900000011.png", phases.ResolveTop(group, first).BackgroundImagePath);
        Assert.Equal(string.Empty, phases.ResolveTop(group, first).BgmPath);
        var next = MasterTime("2026-03-02 14:00:00");
        Assert.True(phases.IsActive(group, 5093103, next.AddTicks(-1)));
        Assert.True(phases.IsActive(group, 5093103, next));
        Assert.Equal("Background/900000031/bg_900000031.png", phases.ResolveTop(group, next).BackgroundImagePath);
        var last = MasterTime("2026-04-11 14:00:00");
        Assert.Equal(32, group.Stages.Count(stage => phases.IsActive(group, stage.StageId, last)));
        Assert.Equal("Background/900000911/bg_900000911.png", phases.ResolveTop(group, last).BackgroundImagePath);
        Assert.False(phases.IsActive(group, 5093132, MasterTime(group.RootEvent.Window.End)));
    }

    [Fact]
    public async Task VeryHardBattlesAndClearReleaseDoNotWaitForLaterPhases()
    {
        var fixture = CreateFixture();
        var group = fixture.Catalog.Groups.Single(group => group.EventGroupId == 11);
        var revision = EventReleasePolicy.Snapshot(group, EventUnlockPolicy.Prerequisites,
            fixture.Clock.GetUtcNow()) with
        {
            ContentState = EventContentState.Published,
            ResourceEvidence = new("phase-test", fixture.Clock.GetUtcNow()),
            ProtocolEvidence = new("phase-test", fixture.Clock.GetUtcNow())
        };
        var deployment = new EventReleaseDeployment(Guid.NewGuid(), revision.RevisionId, 11,
            fixture.Clock.GetUtcNow(), fixture.Clock.GetUtcNow().AddDays(7),
            fixture.Clock.GetUtcNow(), null, null);
        var snapshots = new EventCompatibilitySnapshotAccessor
        {
            Current = new(MasterTime("2020-10-08 13:59:59"), deployment, ResolvedRevision: revision)
        };
        var projection = new EventReleaseProjectionService(fixture.Store, fixture.Catalog,
            fixture.Ledger, fixture.Events, fixture.LostFlag, snapshots, launchStages: fixture.Stages);
        var policy = new EventStageBattlePolicy(new FixedProgress(), new InMemoryStoryStore(),
            fixture.Events, projection, fixture.Catalog, snapshots);

        Assert.NotNull(await policy.ResolveActivePublishedStageAsync(5011101, CancellationToken.None));
        Assert.NotNull(await policy.ResolveActivePublishedStageAsync(5011114, CancellationToken.None));
        Assert.NotNull(await policy.ResolveActivePublishedStageAsync(5011115, CancellationToken.None));
        Assert.Equal([5011114], await policy.ListStagesReleasedByClearAsync(1, 5011113, CancellationToken.None));

        snapshots.Current = snapshots.Current! with { ServerTime = MasterTime("2020-10-08 14:00:00") };
        var active = Assert.IsType<ActiveEventStage>(
            await policy.ResolveActivePublishedStageAsync(5011114, CancellationToken.None));
        Assert.False(await policy.IsUnlockedAsync(1, active, CancellationToken.None));
        Assert.Equal([5011114], await policy.ListStagesReleasedByClearAsync(1, 5011113, CancellationToken.None));
        Assert.NotNull(await policy.ResolveActivePublishedStageAsync(5011115, CancellationToken.None));
        snapshots.Current = snapshots.Current! with { ServerTime = MasterTime("2020-10-15 14:00:00") };
        Assert.NotNull(await policy.ResolveActivePublishedStageAsync(5011115, CancellationToken.None));
    }

    [Fact]
    public async Task AShortReplacementMapsAllPhasesAndResolverRebuildCannotMoveTheirBoundary()
    {
        var fixture = CreateFixture();
        var revision = await fixture.Store.CreateProtocolVerifiedRevisionAsync(11,
            fixture.Clock.GetUtcNow(), CancellationToken.None);
        var start = fixture.Clock.GetUtcNow();
        var first = await fixture.Store.PublishAsync(revision.RevisionId,
            start, start.AddDays(7), start, CancellationToken.None);
        var historicalStart = MasterTime("2020-10-01 14:00:00");
        var historicalEnd = MasterTime("2020-10-29 13:59:59");
        var phase = MasterTime("2020-10-20 14:00:00");
        fixture.Clock.Set(start.AddDays(1));
        var replacement = await fixture.Store.RollbackAsync(revision.RevisionId,
            fixture.Clock.GetUtcNow(), fixture.Clock.GetUtcNow().AddHours(6),
            fixture.Clock.GetUtcNow(), CancellationToken.None);
        Assert.Equal(first.DeploymentId, replacement.ReplacesDeploymentId);
        var elapsedTicks = (long)(((Int128)(phase - historicalStart).Ticks *
            (replacement.EndsAtUtc - replacement.StartsAtUtc).Ticks +
            (historicalEnd - historicalStart).Ticks - 1) / (historicalEnd - historicalStart).Ticks);
        fixture.Clock.Set(replacement.StartsAtUtc.AddTicks(elapsedTicks - 1));
        var firstResolver = fixture.Resolver();
        var before = await firstResolver.ResolveAsync(CancellationToken.None);
        Assert.True(before.HistoricalPhaseTime < phase);
        fixture.Clock.Set(replacement.StartsAtUtc.AddTicks(elapsedTicks));
        var after = await firstResolver.ResolveAsync(CancellationToken.None);
        var rebuilt = await fixture.Resolver().ResolveAsync(CancellationToken.None);
        Assert.True(after.HistoricalPhaseTime >= phase);
        Assert.Equal(after.ServerTime, rebuilt.ServerTime);
        Assert.Equal(after.HistoricalPhaseTime, rebuilt.HistoricalPhaseTime);
        Assert.Equal(replacement.DeploymentId, rebuilt.Deployment!.DeploymentId);
        var group = fixture.Catalog.Groups.Single(group => group.EventGroupId == 11);
        Assert.True(FollowupEventStagePhaseCatalog.Default.IsActive(group, 5011116, before.HistoricalPhaseTime));
        Assert.True(FollowupEventStagePhaseCatalog.Default.IsActive(group, 5011116, after.HistoricalPhaseTime));
        Assert.Equal(historicalStart, EventCompatibilityTimeResolver.ProjectDeploymentTime(
            historicalStart, historicalEnd, replacement, replacement.StartsAtUtc));
        Assert.Equal(historicalEnd, EventCompatibilityTimeResolver.ProjectDeploymentTime(
            historicalStart, historicalEnd, replacement, replacement.EndsAtUtc));
    }

    [Fact]
    public async Task PublishedRequestKeepsItsPhaseTimeWhileTheRealClockAdvances()
    {
        var fixture = CreateFixture();
        var start = fixture.Clock.GetUtcNow();
        var revision = await fixture.Store.CreateProtocolVerifiedRevisionAsync(9, start, CancellationToken.None);
        await fixture.Store.PublishAsync(revision.RevisionId, start, start.AddDays(7), start, CancellationToken.None);
        var contentSnapshots = new ContentReleaseRequestSnapshotAccessor
        {
            Current = new(null, ResolvedAtUtc: start.AddDays(1))
        };
        EventCompatibilityTimeResolver Resolver() => new(fixture.Store, fixture.Catalog,
            fixture.Events, fixture.LostFlag, fixture.Clock, requestSnapshotAccessor: contentSnapshots);
        var before = await Resolver().ResolveAsync(CancellationToken.None);
        fixture.Clock.Set(start.AddDays(6));
        var after = await Resolver().ResolveAsync(CancellationToken.None);
        Assert.Equal(before.ServerTime, after.ServerTime);
        Assert.Equal(before.Deployment, after.Deployment);
    }

    [Fact]
    public async Task FinalExchangeGraceKeepsDisplayClockWithoutPublishingBattle()
    {
        var fixture = CreateFixture();
        var start = fixture.Clock.GetUtcNow();
        var revision = await fixture.Store.CreateProtocolVerifiedRevisionAsync(9, start, CancellationToken.None);
        var deployment = await fixture.Store.PublishAsync(revision.RevisionId, start, start.AddDays(7),
            start, CancellationToken.None);
        fixture.Clock.Set(deployment.EndsAtUtc);
        var atEnd = await fixture.Resolver().ResolveAsync(CancellationToken.None);
        Assert.Null(atEnd.Deployment);
        Assert.Null(atEnd.PhaseTime);
        fixture.Clock.Set(deployment.EndsAtUtc.AddHours(12));
        var grace = await fixture.Resolver().ResolveAsync(CancellationToken.None);
        Assert.Null(grace.Deployment);
        Assert.Equal(TimeSpan.FromHours(12), grace.ServerTime - atEnd.ServerTime);
        Assert.Null(await new EventReleaseProjectionService(fixture.Store, fixture.Catalog, fixture.Ledger,
            fixture.Events, fixture.LostFlag).GetActiveAsync(CancellationToken.None));
        fixture.Clock.Set(deployment.EndsAtUtc.AddDays(3));
        var expired = await fixture.Resolver().ResolveAsync(CancellationToken.None);
        Assert.Null(expired.Deployment);
        Assert.NotEqual(grace.ServerTime.AddHours(60), expired.ServerTime);
    }

    private static Fixture CreateFixture()
    {
        var root = FindContentRoot();
        var catalog = LoadCatalog();
        var stages = LaunchEventStageCatalog.Load(Path.Combine(root, "Content",
            "launch-event-stage-closure-followup-v1.json"));
        var ledger = EventNativeCombatDependencyLedgerCatalog.LoadFromContentRoot(root, catalog);
        var store = new InMemoryEventReleaseStore(catalog, ledger, stages);
        return new(catalog, stages, ledger, store,
            new ManualClock(new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero)),
            Options.Create(new EventOptions { EnablePublishedEvents = true, EnableEventStageBattles = true }),
            Options.Create(new LostFlagOptions()));
    }

    private static RecoveredEventCatalog LoadCatalog() =>
        RecoveredEventCatalog.Load(Path.Combine(FindContentRoot(), "Content", "recovered-followup-events-740.json"));

    private static string FindContentRoot()
    {
        if (Environment.GetEnvironmentVariable("LOSTFLAG_TEST_REPOSITORY_PATH") is { Length: > 0 } repository)
            return Path.Combine(repository, "src", "LostFlag.Server");
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            var root = Path.Combine(directory.FullName, "src", "LostFlag.Server");
            if (File.Exists(Path.Combine(root, "Content", "recovered-followup-events-740.json"))) return root;
        }
        throw new FileNotFoundException("Could not find follow-up content.");
    }

    private static DateTimeOffset MasterTime(string value) => new(DateTime.ParseExact(value,
        "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture), JapanOffset);

    private sealed class ManualClock(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset current = now;
        public override DateTimeOffset GetUtcNow() => current;
        public void Set(DateTimeOffset value) => current = value;
    }

    private sealed class FixedProgress : IStageProgressReader
    {
        public Task<IReadOnlySet<int>> ListClearedStageIdsAsync(long userId, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlySet<int>>(new HashSet<int>());
    }

    private sealed record Fixture(RecoveredEventCatalog Catalog, LaunchEventStageCatalog Stages,
        EventNativeCombatDependencyLedgerCatalog Ledger, InMemoryEventReleaseStore Store,
        ManualClock Clock, IOptions<EventOptions> Events, IOptions<LostFlagOptions> LostFlag)
    {
        public EventCompatibilityTimeResolver Resolver() => new(Store, Catalog, Events, LostFlag, Clock);
    }
}
