using LostFlag.Server.Application;
using LostFlag.Server.Configuration;
using LostFlag.Server.Storage;
using Microsoft.Extensions.Options;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class LaunchGachaPublicationTests
{
    [Fact]
    public async Task ApkOnlyPoolsRequireTheirConfiguredClientVersion()
    {
        var fixture = await PublicationFixture.CreateAsync();
        var schedule = fixture.Schedule() with
        {
            IndependentOfActivity = true, ActivityRevisionId = Guid.Empty,
            GachaRevision = fixture.Content.Revision!.Snapshot.GachaRevision,
            MinimumClientVersionCode = 203
        };
        var service = fixture.CreateService(new MutableOptionsMonitor<LaunchGachaOptions>(fixture.Options(schedule)));
        Assert.Empty(service.Resolve(fixture.Content, null, fixture.Now));
        Assert.Empty(service.Resolve(fixture.Content, null, fixture.Now, 202));
        Assert.Single(service.Resolve(fixture.Content, null, fixture.Now, 203));
        Assert.Single(service.Resolve(fixture.Content, null, fixture.Now, 204));
    }

    [Fact]
    public async Task IndependentRevisionBindingSurvivesConsecutiveActivityPublications()
    {
        var fixture = await PublicationFixture.CreateAsync();
        var schedule = fixture.Schedule() with
        {
            IndependentOfActivity = true,
            ActivityRevisionId = Guid.Empty,
            GachaRevision = fixture.Content.Revision!.Snapshot.GachaRevision
        };
        var service = fixture.CreateService(new MutableOptionsMonitor<LaunchGachaOptions>(fixture.Options(schedule)));
        var current = fixture.Content.Revision!;
        for (var index = 0; index < 2; index++)
        {
            var at = fixture.Now.AddMinutes(index + 1);
            var source = current.Snapshot;
            var target = ContentReleaseRevision.CreateDraft(new ContentReleaseSnapshot(
                "activity-template-" + index, source.ClientRevision, source.MasterRevision,
                source.ResourceRevision, source.TranslationRevision, source.MainlineRevision,
                Guid.NewGuid().ToString("D"), source.GachaRevision, source.ShopRevision,
                source.MissionRevision, source.RewardRevision), "tester", at);
            target = target.Advance(ContentReleaseState.Imported, "tester", at, null, null)
                .Advance(ContentReleaseState.ResourceComplete, "tester", at,
                    new ContentReleaseEvidence("resources", at), null)
                .Advance(ContentReleaseState.ProtocolVerified, "tester", at,
                    null, new ContentReleaseEvidence("protocol", at));
            var composed = ContentReleaseSchedulePolicy.ComposeActivityPublication(target, current, at)[^1];
            current = composed.Publish("tester", at);
            Assert.NotEqual(source.ReleaseId, current.Snapshot.ReleaseId);
            Assert.Single(service.Resolve(new(current, true), null, at));
        }
        foreach (var invalid in new[]
        {
            schedule with { GachaRevision = "unrelated" },
            schedule with { ContentReleaseId = current.Snapshot.ReleaseId },
            schedule with { MasterRevision = "unrelated" },
            schedule with { ResourceRevision = "unrelated" }
        })
        {
            var rejected = fixture.CreateService(new MutableOptionsMonitor<LaunchGachaOptions>(fixture.Options(invalid)));
            Assert.Empty(rejected.Resolve(new(current, true), null, fixture.Now));
        }
        Assert.Empty(service.Resolve(new(current, true), null, schedule.StartsAtUtc.AddSeconds(-1)));
        Assert.Single(service.Resolve(new(current, true), null, schedule.StartsAtUtc));
        Assert.Single(service.Resolve(new(current, true), null, schedule.EndsAtUtc.AddSeconds(-1)));
        Assert.Empty(service.Resolve(new(current, true), null, schedule.EndsAtUtc));
        Assert.Empty(service.Resolve(new(current, true), null, schedule.EndsAtUtc.AddSeconds(1)));
        var missingResource = fixture.CreateService(
            new MutableOptionsMonitor<LaunchGachaOptions>(fixture.Options(schedule)), _ => false);
        Assert.Empty(missingResource.Resolve(new(current, true), null, fixture.Now));
    }

    [Fact]
    public async Task Full106PoolTimelineHonorsEveryBoundaryAcrossAll38ActivityPublications()
    {
        var fixture = await PublicationFixture.CreateAsync(FullFollowupRolloutPlan.StartsAtUtc.AddDays(-1));
        var schedules = FullRolloutSchedules(fixture);
        Assert.Equal(38, FullFollowupRolloutPlan.Weeks.Length);
        Assert.Equal(106, schedules.Count);
        Assert.Equal(106, schedules.Select(schedule => schedule.PoolId).Distinct().Count());
        Assert.Contains(FullFollowupRolloutPlan.Weeks, week => week.PoolIds.Length == 2);
        Assert.Contains(FullFollowupRolloutPlan.Weeks, week => week.PoolIds.Length == 3);
        var service = fixture.CreateService(new MutableOptionsMonitor<LaunchGachaOptions>(new() { Pools = schedules }));
        var current = fixture.Content.Revision!;
        for (var index = 0; index < FullFollowupRolloutPlan.Weeks.Length; index++)
        {
            var week = FullFollowupRolloutPlan.Weeks[index];
            var startsAt = FullFollowupRolloutPlan.StartsAt(index);
            var endsAt = FullFollowupRolloutPlan.EndsAt(index);
            var previousIds = index == 0 ? Array.Empty<int>() : FullFollowupRolloutPlan.Weeks[index - 1].PoolIds;
            Assert.Equal(previousIds, service.Resolve(new(current, true), null, startsAt.AddTicks(-1))
                .Select(published => published.Pool.PoolId));

            var activityRevisionId = Guid.NewGuid();
            var source = current.Snapshot;
            var target = ContentReleaseRevision.CreateDraft(new ContentReleaseSnapshot(
                $"full-story-{week.EventGroupId}", source.ClientRevision, source.MasterRevision,
                source.ResourceRevision, source.TranslationRevision, source.MainlineRevision,
                activityRevisionId.ToString("D"), source.GachaRevision, source.ShopRevision,
                source.MissionRevision, source.RewardRevision), "tester", startsAt);
            target = target.Advance(ContentReleaseState.Imported, "tester", startsAt, null, null)
                .Advance(ContentReleaseState.ResourceComplete, "tester", startsAt,
                    new ContentReleaseEvidence("resources", startsAt), null)
                .Advance(ContentReleaseState.ProtocolVerified, "tester", startsAt,
                    null, new ContentReleaseEvidence("protocol", startsAt));
            current = ContentReleaseSchedulePolicy.ComposeActivityPublication(target, current, startsAt)[^1]
                .Publish("tester", startsAt);
            Assert.NotEqual(source.ReleaseId, current.Snapshot.ReleaseId);
            Assert.Equal(fixture.Content.Revision!.Snapshot.GachaRevision, current.Snapshot.GachaRevision);
            var activity = fixture.Activity with
            {
                ContentReleaseRevisionId = current.RevisionId,
                ActivityRevisionId = activityRevisionId,
                ServerTime = startsAt.AddMinutes(7),
                ResolvedRevision = fixture.Activity.ResolvedRevision! with
                {
                    RevisionId = activityRevisionId, EventGroupId = week.EventGroupId
                },
                Deployment = fixture.Activity.Deployment! with
                {
                    RevisionId = activityRevisionId, EventGroupId = week.EventGroupId,
                    StartsAtUtc = startsAt, EndsAtUtc = startsAt.AddHours(1)
                }
            };
            // Each activity expires early; its independent pools keep the entire reviewed window.
            foreach (var at in new[] { startsAt, startsAt.AddDays(3), endsAt.AddTicks(-1) })
            {
                var published = service.Resolve(new(current, true), activity, at);
                Assert.Equal(week.PoolIds, published.Select(item => item.Pool.PoolId));
                Assert.All(published, item => Assert.Equal(endsAt, item.EndsAtUtc));
                Assert.All(published, item => Assert.Equal(endsAt - at, item.ClientEndsAt - activity.ServerTime));
                Assert.Equal(week.PoolIds, service.Resolve(new(current, true), null, at).Select(item => item.Pool.PoolId));
            }
            var nextIds = index + 1 == FullFollowupRolloutPlan.Weeks.Length
                ? Array.Empty<int>() : FullFollowupRolloutPlan.Weeks[index + 1].PoolIds;
            Assert.Equal(nextIds, service.Resolve(new(current, true), null, endsAt).Select(item => item.Pool.PoolId));
        }
        Assert.Equal(new DateTimeOffset(2027, 7, 29, 16, 0, 0, TimeSpan.Zero), schedules.Max(schedule => schedule.EndsAtUtc));
    }

    [Fact]
    public async Task Full106PoolTimelineClosesEachPoolWhenItsResourceIsMissing()
    {
        var fixture = await PublicationFixture.CreateAsync(FullFollowupRolloutPlan.StartsAtUtc.AddDays(-1));
        var schedules = FullRolloutSchedules(fixture);
        var monitor = new MutableOptionsMonitor<LaunchGachaOptions>(new() { Pools = schedules });
        for (var index = 0; index < FullFollowupRolloutPlan.Weeks.Length; index++)
        {
            var week = FullFollowupRolloutPlan.Weeks[index];
            var at = FullFollowupRolloutPlan.StartsAt(index);
            foreach (var poolId in week.PoolIds)
            {
                var pool = Assert.IsType<LaunchGachaPool>(fixture.Catalog.Find(poolId));
                var missing = $"Android/Gacha/{poolId}";
                Assert.Contains(missing, pool.RequiredResourcePaths);
                var service = fixture.CreateService(monitor, path => path != missing);
                Assert.Equal(week.PoolIds.Where(id => id != poolId),
                    service.Resolve(fixture.Content, null, at).Select(item => item.Pool.PoolId));
                foreach (var dependency in pool.RequiredResourcePaths)
                {
                    var unavailable = fixture.CreateService(monitor, path => path != dependency);
                    Assert.DoesNotContain(unavailable.Resolve(fixture.Content, null, at),
                        item => item.Pool.PoolId == poolId);
                }
            }
        }
        var missingSharedResource = fixture.CreateService(monitor, path => path != "Android/Gacha/BackGround");
        Assert.Empty(missingSharedResource.Resolve(fixture.Content, null, FullFollowupRolloutPlan.StartsAtUtc));
    }

    private static List<LaunchGachaSchedule> FullRolloutSchedules(PublicationFixture fixture) =>
        FullFollowupRolloutPlan.Weeks.SelectMany((week, index) => week.PoolIds.Select(poolId =>
            fixture.Schedule() with
            {
                PoolId = poolId,
                PoolRevision = Assert.IsType<LaunchGachaPool>(fixture.Catalog.Find(poolId)).PoolRevision,
                IndependentOfActivity = true,
                ActivityRevisionId = Guid.Empty,
                ContentReleaseId = "",
                GachaRevision = fixture.Content.Revision!.Snapshot.GachaRevision,
                StartsAtUtc = FullFollowupRolloutPlan.StartsAt(index),
                EndsAtUtc = FullFollowupRolloutPlan.EndsAt(index)
            })).ToList();

    [Fact]
    public async Task IndependentRotationPublishesExactlyTwoPoolsForEachSevenDayWindow()
    {
        var fixture = await PublicationFixture.CreateAsync();
        int[][] pairs = [[30001, 30003], [30008, 30011], [30009, 30012], [30019, 30020]];
        var schedules = pairs.SelectMany((pair, week) => pair.Select(id => fixture.Schedule() with
        {
            PoolId = id,
            PoolRevision = $"master-57201/pool-{id}",
            IndependentOfActivity = true,
            ActivityRevisionId = Guid.Empty,
            ContentReleaseId = fixture.Content.Revision!.Snapshot.ReleaseId,
            StartsAtUtc = fixture.Now.AddDays(week * 7),
            EndsAtUtc = fixture.Now.AddDays((week + 1) * 7)
        })).ToList();
        var service = fixture.CreateService(new MutableOptionsMonitor<LaunchGachaOptions>(new() { Pools = schedules }));
        // Activity ends in two hours, but all four independent weeks must remain available.
        for (var week = 0; week < pairs.Length; week++)
        {
            foreach (var instant in new[] { fixture.Now.AddDays(week * 7), fixture.Now.AddDays((week + 1) * 7).AddTicks(-1) })
            {
                var published = service.Resolve(fixture.Content, fixture.Activity, instant);
                Assert.Equal(pairs[week], published.Select(p => p.Pool.PoolId));
                Assert.All(published, p => Assert.Equal(fixture.Now.AddDays((week + 1) * 7), p.EndsAtUtc));
                Assert.All(published, p => Assert.Equal(p.EndsAtUtc - instant, p.ClientEndsAt - fixture.Activity.ServerTime));
            }
        }
        Assert.Empty(service.Resolve(fixture.Content, null, fixture.Now.AddTicks(-1)));
        Assert.Equal(pairs[0], service.Resolve(fixture.Content, null, fixture.Now).Select(p => p.Pool.PoolId));
        Assert.Empty(service.Resolve(fixture.Content, fixture.Activity, fixture.Now.AddDays(28)));
    }

    [Fact]
    public async Task IndependentPoolsStillRequireReleaseBindingAndEveryResource()
    {
        var fixture = await PublicationFixture.CreateAsync();
        var good = fixture.Schedule() with
        {
            IndependentOfActivity = true,
            ActivityRevisionId = Guid.Empty,
            ContentReleaseId = fixture.Content.Revision!.Snapshot.ReleaseId
        };
        foreach (var invalid in new[]
        {
            good with { ContentReleaseId = "" }, good with { ContentReleaseId = "unrelated" },
            good with { ActivityRevisionId = Guid.NewGuid() },
            good with { MasterRevision = "unrelated" }, good with { ResourceRevision = "unrelated" },
            good with { StartsAtUtc = fixture.Now.AddMinutes(1) }, good with { EndsAtUtc = fixture.Now }
        })
        {
            var service = fixture.CreateService(new MutableOptionsMonitor<LaunchGachaOptions>(fixture.Options(invalid)));
            Assert.Empty(service.Resolve(fixture.Content, null, fixture.Now));
        }
        var validService = fixture.CreateService(new MutableOptionsMonitor<LaunchGachaOptions>(fixture.Options(good)));
        Assert.Single(validService.Resolve(fixture.Content, null, fixture.Now));
        Assert.Empty(validService.Resolve(null, null, fixture.Now));
        var missingResource = fixture.CreateService(new MutableOptionsMonitor<LaunchGachaOptions>(fixture.Options(good)), _ => false);
        Assert.Empty(missingResource.Resolve(fixture.Content, null, fixture.Now));
        var duplicate = fixture.CreateService(new MutableOptionsMonitor<LaunchGachaOptions>(new() { Pools = [good, good] }));
        Assert.Empty(duplicate.Resolve(fixture.Content, null, fixture.Now));
    }

    [Fact]
    public async Task ResolvePublishesOnlyForTheCurrentContentAndMatchingEventSnapshot()
    {
        var fixture = await PublicationFixture.CreateAsync();
        var monitor = new MutableOptionsMonitor<LaunchGachaOptions>(fixture.Options());
        var service = fixture.CreateService(monitor);

        var published = Assert.Single(service.Resolve(fixture.Content, fixture.Activity, fixture.Now));
        Assert.Equal(fixture.Pool.PoolId, published.Pool.PoolId);
        Assert.Equal(fixture.Schedule().EndsAtUtc, published.EndsAtUtc);
        Assert.Equal(
            fixture.Activity.ServerTime + (published.EndsAtUtc - fixture.Now),
            published.ClientEndsAt);

        Assert.Empty(service.Resolve(null, fixture.Activity, fixture.Now));
        Assert.Empty(service.Resolve(fixture.Content, null, fixture.Now));
        Assert.Empty(service.Resolve(
            fixture.Content,
            fixture.Activity with { ContentReleaseRevisionId = Guid.NewGuid() },
            fixture.Now));
        Assert.Empty(service.Resolve(
            fixture.Content,
            fixture.Activity with { ActivityRevisionId = Guid.NewGuid() },
            fixture.Now));
        Assert.Empty(service.Resolve(
            fixture.Content,
            fixture.Activity with
            {
                ResolvedRevision = fixture.Activity.ResolvedRevision! with
                {
                    ContentState = EventContentState.ResourceComplete
                }
            },
            fixture.Now));
    }

    [Fact]
    public async Task ResolveFailsClosedForDisabledInactiveOrUnboundSchedules()
    {
        var fixture = await PublicationFixture.CreateAsync();

        foreach (var schedule in new[]
                 {
                     fixture.Schedule() with { Enabled = false },
                     fixture.Schedule() with { StartsAtUtc = fixture.Now.AddMinutes(1) },
                     fixture.Schedule() with { EndsAtUtc = fixture.Now },
                     fixture.Schedule() with { ActivityRevisionId = Guid.NewGuid() },
                     fixture.Schedule() with { PoolRevision = "master-57201/pool-invented" },
                     fixture.Schedule() with { ResourceRevision = "resource-revision-invented" },
                     fixture.Schedule() with { MasterRevision = "master-revision-invented" }
                 })
        {
            var service = fixture.CreateService(new MutableOptionsMonitor<LaunchGachaOptions>(
                fixture.Options(schedule)));
            Assert.Empty(service.Resolve(fixture.Content, fixture.Activity, fixture.Now));
        }

        var endedDeployment = fixture.Activity with
        {
            Deployment = fixture.Activity.Deployment! with { EndsAtUtc = fixture.Now }
        };
        var deploymentService = fixture.CreateService(new MutableOptionsMonitor<LaunchGachaOptions>(
            fixture.Options()));
        Assert.Empty(deploymentService.Resolve(fixture.Content, endedDeployment, fixture.Now));
    }

    [Fact]
    public async Task ResolveRequiresEveryCatalogResource()
    {
        var fixture = await PublicationFixture.CreateAsync();
        var missingResource = fixture.Pool.RequiredResourcePaths.Last();
        var service = fixture.CreateService(
            new MutableOptionsMonitor<LaunchGachaOptions>(fixture.Options()),
            resource => resource != missingResource);

        Assert.Empty(service.Resolve(fixture.Content, fixture.Activity, fixture.Now));
    }

    [Fact]
    public async Task ResolveReadsTheCurrentOptionsMonitorValueOnEveryRequest()
    {
        var fixture = await PublicationFixture.CreateAsync();
        var monitor = new MutableOptionsMonitor<LaunchGachaOptions>(
            fixture.Options(fixture.Schedule() with { Enabled = false }));
        var service = fixture.CreateService(monitor);

        Assert.Empty(service.Resolve(fixture.Content, fixture.Activity, fixture.Now));

        monitor.Value = fixture.Options();
        Assert.Single(service.Resolve(fixture.Content, fixture.Activity, fixture.Now));

        monitor.Value = fixture.Options(fixture.Schedule() with { EndsAtUtc = fixture.Now });
        Assert.Empty(service.Resolve(fixture.Content, fixture.Activity, fixture.Now));
    }

    private sealed class PublicationFixture(
        LaunchGachaCatalog catalog,
        LaunchGachaPool pool,
        ContentReleaseRequestSnapshot content,
        EventCompatibilitySnapshot activity,
        DateTimeOffset now)
    {
        public DateTimeOffset Now { get; } = now;

        public LaunchGachaCatalog Catalog { get; } = catalog;

        public LaunchGachaPool Pool { get; } = pool;

        public ContentReleaseRequestSnapshot Content { get; } = content;

        public EventCompatibilitySnapshot Activity { get; } = activity;

        public static async Task<PublicationFixture> CreateAsync(DateTimeOffset? at = null)
        {
            var contentRoot = FindServerContentRoot();
            var catalog = LaunchGachaCatalog.LoadFromContentRoot(contentRoot);
            var pool = Assert.IsType<LaunchGachaPool>(catalog.Find(30002));
            var now = at ?? new DateTimeOffset(2030, 1, 2, 3, 4, 5, TimeSpan.Zero);
            var activityRevisionId = Guid.Parse("11111111-1111-1111-1111-111111111111");
            var contentRelease = await CreatePublishedReleaseAsync(activityRevisionId, now);
            var revision = new EventReleaseRevision(
                activityRevisionId,
                pool.EventGroupId,
                101,
                1,
                1,
                EventContentState.Published,
                EventUnlockPolicy.Prerequisites,
                [],
                [],
                [],
                now.AddHours(-2));
            var deployment = new EventReleaseDeployment(
                Guid.Parse("22222222-2222-2222-2222-222222222222"),
                activityRevisionId,
                pool.EventGroupId,
                now.AddHours(-1),
                now.AddHours(2),
                now.AddHours(-1),
                null,
                null);
            var activity = new EventCompatibilitySnapshot(
                now.AddMinutes(7),
                deployment,
                contentRelease.RevisionId,
                activityRevisionId,
                true,
                revision);
            return new PublicationFixture(catalog, pool, new ContentReleaseRequestSnapshot(contentRelease, true), activity, now);
        }

        public LaunchGachaSchedule Schedule() => new()
        {
            PoolId = Pool.PoolId,
            Enabled = true,
            StartsAtUtc = Now.AddMinutes(-1),
            EndsAtUtc = Now.AddHours(1),
            ActivityRevisionId = Activity.ResolvedRevision!.RevisionId,
            PoolRevision = Pool.PoolRevision,
            ResourceRevision = Content.Revision!.Snapshot.ResourceRevision,
            MasterRevision = Content.Revision.Snapshot.MasterRevision
        };

        public LaunchGachaOptions Options(LaunchGachaSchedule? schedule = null) => new()
        {
            Pools = [schedule ?? Schedule()]
        };

        public LaunchGachaPublicationService CreateService(
            IOptionsMonitor<LaunchGachaOptions> monitor,
            Func<string, bool>? resourceAvailable = null) =>
            new(Catalog, monitor, resourceAvailable ?? (_ => true));

        private static async Task<ContentReleaseRevision> CreatePublishedReleaseAsync(
            Guid activityRevisionId,
            DateTimeOffset now)
        {
            var store = new InMemoryContentReleaseStore();
            var createdAt = now.AddHours(-4);
            var draft = await store.CreateDraftAsync(
                new ContentReleaseSnapshot(
                    "launch-gacha-publication-test",
                    "client-revision-test",
                    "57201",
                    "resource-revision-test",
                    "translation-revision-test",
                    "mainline-revision-test",
                    activityRevisionId.ToString("D"),
                    "launch-gacha-test",
                    "shop-revision-test",
                    "mission-revision-test",
                    "reward-revision-test"),
                "tester",
                createdAt,
                CancellationToken.None);
            var imported = await store.AdvanceAsync(
                draft.RevisionId,
                ContentReleaseState.Imported,
                "tester",
                createdAt.AddMinutes(1),
                null,
                null,
                CancellationToken.None);
            var resourceComplete = await store.AdvanceAsync(
                imported.RevisionId,
                ContentReleaseState.ResourceComplete,
                "tester",
                createdAt.AddMinutes(2),
                new ContentReleaseEvidence("resources", createdAt.AddMinutes(1)),
                null,
                CancellationToken.None);
            var verified = await store.AdvanceAsync(
                resourceComplete.RevisionId,
                ContentReleaseState.ProtocolVerified,
                "tester",
                createdAt.AddMinutes(3),
                null,
                new ContentReleaseEvidence("protocol", createdAt.AddMinutes(2)),
                CancellationToken.None);
            return await store.PublishAsync(
                verified.RevisionId,
                "tester",
                createdAt.AddMinutes(4),
                CancellationToken.None);
        }
    }

    private sealed class MutableOptionsMonitor<TOptions>(TOptions value) : IOptionsMonitor<TOptions>
        where TOptions : class
    {
        public TOptions Value { get; set; } = value;

        public TOptions CurrentValue => Value;

        public TOptions Get(string? name) => Value;

        public IDisposable OnChange(Action<TOptions, string?> listener) => NoopSubscription.Instance;
    }

    private sealed class NoopSubscription : IDisposable
    {
        public static NoopSubscription Instance { get; } = new();

        public void Dispose()
        {
        }
    }

    private static string FindServerContentRoot()
    {
        foreach (var startingDirectory in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            for (var directory = new DirectoryInfo(startingDirectory); directory is not null; directory = directory.Parent)
            {
                var contentRoot = Path.Combine(directory.FullName, "src", "LostFlag.Server");
                if (File.Exists(Path.Combine(contentRoot, "Content", LaunchGachaCatalog.FileName)))
                {
                    return contentRoot;
                }
            }
        }

        throw new DirectoryNotFoundException("Could not locate the Lost Flag server content root.");
    }
}
