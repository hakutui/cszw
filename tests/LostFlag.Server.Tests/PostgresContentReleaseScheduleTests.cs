using LostFlag.Server.Application;
using LostFlag.Server.Storage;
using Microsoft.Extensions.Configuration;
using Npgsql;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class PostgresContentReleaseScheduleTests
{
    [Fact]
    public async Task FiveAdjacentWeeksActivateInOrderAndPreserveIndependentGachaAndStaticUpdates()
    {
        await using var scope = await PostgresScheduleScope.CreateAsync();
        var baseline = await CreateProtocolVerifiedAsync(scope.Store, "weekly-baseline", Now.AddHours(-2));
        await scope.Store.PublishAsync(baseline.RevisionId, "publisher", Now.AddHours(-1), CancellationToken.None);
        var schedules = (IContentReleaseScheduleStore)scope.Store;
        var start = Now.AddHours(1);
        var targets = new List<ContentReleaseRevision>();
        for (var group = 1; group <= 5; group++)
        {
            var target = await CreateProtocolVerifiedAsync(scope.Store, $"weekly-{group}", Now.AddMinutes(-20));
            targets.Add(target);
            await ScheduleAsync(scope.Store, target, start.AddDays((group - 1) * 7), start.AddDays(group * 7), true);
        }
        for (var group = 1; group <= 5; group++)
        {
            var at = start.AddDays((group - 1) * 7);
            if (group > 1)
                Assert.Equal(targets[group - 2].Snapshot.ActivityRevision,
                    (await schedules.ResolveScheduledAsync(() => at.AddTicks(-1), (_, _, _) => Task.CompletedTask,
                        CancellationToken.None)).Revision!.Snapshot.ActivityRevision);
            var active = await schedules.ResolveScheduledAsync(() => at, (_, _, _) => Task.CompletedTask, CancellationToken.None);
            Assert.False(active.ActivityExpired);
            Assert.Equal(targets[group - 1].Snapshot.ActivityRevision, active.Revision!.Snapshot.ActivityRevision);
            Assert.Equal(baseline.Snapshot.GachaRevision, active.Revision.Snapshot.GachaRevision);
            Assert.Equal(baseline.Snapshot.ResourceRevision, active.Revision.Snapshot.ResourceRevision);
        }
        Assert.True((await schedules.ResolveScheduledAsync(() => start.AddDays(35), (_, _, _) => Task.CompletedTask,
            CancellationToken.None)).ActivityExpired);
    }

    [Fact]
    public async Task ShorteningCurrentWeekPreservesIdsAuditsHistoryAndRollsBackAtomically()
    {
        await using var scope = await PostgresScheduleScope.CreateAsync();
        var sampledAt = DateTimeOffset.UtcNow;
        var now = sampledAt.AddTicks(-(sampledAt.Ticks % TimeSpan.TicksPerSecond));
        var start = now.AddHours(-1);
        var oldEnd = start.AddDays(30);
        var newEnd = start.AddDays(7);
        var eventRevision = Guid.NewGuid();
        var deployment = Guid.NewGuid();
        await using var connection = new NpgsqlConnection(scope.Configuration.GetConnectionString("LostFlag"));
        await connection.OpenAsync();
        await using (var seed = new NpgsqlCommand("""
            INSERT INTO event_release_revisions(revision_id,event_group_id,event_top_group_id,root_event_id,root_chapter_id,content_state,created_at)
            VALUES(@event,2,201,21,0,40,@start);
            INSERT INTO event_release_deployments(deployment_id,revision_id,event_group_id,starts_at,ends_at,published_at)
            VALUES(@deployment,@event,2,@start,@end,@start);
            """, connection))
        {
            seed.Parameters.AddWithValue("event", eventRevision); seed.Parameters.AddWithValue("deployment", deployment);
            seed.Parameters.AddWithValue("start", start); seed.Parameters.AddWithValue("end", oldEnd);
            await seed.ExecuteNonQueryAsync();
        }
        var target = await CreateProtocolVerifiedAsync(scope.Store, "amended-week", start.AddHours(-1),
            activityRevision: eventRevision.ToString("D"));
        var schedules = (IContentReleaseScheduleStore)scope.Store;
        await schedules.ScheduleAsync(new(target.RevisionId, start, oldEnd, start.AddMinutes(-30), "scheduler", ActivityOnly: true),
            (_, _) => Task.CompletedTask, CancellationToken.None);
        await schedules.ResolveScheduledAsync(() => start, (_, _, _) => Task.CompletedTask, CancellationToken.None);
        async Task Amend(NpgsqlTransaction? tx = null)
        {
            await using var command = new NpgsqlCommand("SELECT shorten_current_activity_schedule(@revision,@old,@new,'operator','weekly calendar');", connection, tx);
            command.Parameters.AddWithValue("revision", target.RevisionId);
            command.Parameters.AddWithValue("old", oldEnd); command.Parameters.AddWithValue("new", newEnd);
            await command.ExecuteScalarAsync();
        }
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await Amend(transaction);
            await transaction.RollbackAsync();
        }
        Assert.Equal(oldEnd, Assert.Single(await schedules.ListSchedulesAsync(CancellationToken.None)).EndsAtUtc);
        await Amend();
        var amended = Assert.Single(await schedules.ListSchedulesAsync(CancellationToken.None));
        Assert.Equal(start, amended.StartsAtUtc); Assert.Equal(newEnd, amended.EndsAtUtc);
        await using var evidence = new NpgsqlCommand("SELECT count(*) FROM activity_schedule_end_amendments a JOIN event_release_deployments d USING(deployment_id) WHERE d.deployment_id=@deployment AND d.starts_at=@start AND d.ends_at=@end AND a.previous_ends_at=@old;", connection);
        evidence.Parameters.AddWithValue("deployment", deployment); evidence.Parameters.AddWithValue("start", start);
        evidence.Parameters.AddWithValue("end", newEnd); evidence.Parameters.AddWithValue("old", oldEnd);
        Assert.Equal(1L, await evidence.ExecuteScalarAsync());
        await Assert.ThrowsAsync<PostgresException>(() => Amend());
        await using var tamper = new NpgsqlCommand("UPDATE content_release_schedules SET ends_at=ends_at+interval '1 day';", connection);
        await Assert.ThrowsAsync<PostgresException>(() => tamper.ExecuteNonQueryAsync());
        var rebuilt = (IContentReleaseScheduleStore)await scope.RebuildStoreAsync();
        Assert.True((await rebuilt.ReadPublishedResolutionAsync(() => newEnd, CancellationToken.None)).ActivityExpired);
    }
    private static readonly DateTimeOffset Now =
        new(2026, 9, 30, 8, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task ActivityScheduleComposesLatestStaticContentAtomicallyAndSurvivesRebuild()
    {
        await using var scope = await PostgresScheduleScope.CreateAsync();
        var current = await CreateProtocolVerifiedAsync(scope.Store, "activity-baseline", Now.AddHours(-2),
            ShopReleaseRevisionBundle.Create(Guid.NewGuid(), NormalShopCatalog.ProductLedgerRevision));
        await scope.Store.PublishAsync(current.RevisionId, "publisher", Now.AddHours(-1), CancellationToken.None);
        var activityShop = Guid.NewGuid();
        var target = await CreateProtocolVerifiedAsync(scope.Store, "activity-target", Now.AddMinutes(-20),
            ShopReleaseRevisionBundle.Create(activityShop, NormalShopCatalog.ProductLedgerRevision));
        var schedules = (IContentReleaseScheduleStore)scope.Store;
        await schedules.ScheduleAsync(new ContentReleaseSchedule(target.RevisionId,
            Now.AddHours(1), Now.AddHours(2), Now, "scheduler", ActivityOnly: true),
            (_, _) => Task.CompletedTask, CancellationToken.None);
        var updated = await CreateProtocolVerifiedAsync(scope.Store, "static-updated", Now.AddMinutes(-10),
            ShopReleaseRevisionBundle.Create(Guid.NewGuid(), NormalShopCatalog.ProductLedgerRevisionV3), "2");
        await scope.Store.PublishAsync(updated.RevisionId, "publisher", Now.AddMinutes(1), CancellationToken.None);
        var countBefore = (await scope.Store.ListAsync(CancellationToken.None)).Count;
        await Assert.ThrowsAsync<InvalidOperationException>(() => schedules.ResolveScheduledAsync(
            () => Now.AddHours(1), (_, _, _) => throw new InvalidOperationException("invalid dependency"),
            CancellationToken.None));
        Assert.Equal(countBefore, (await scope.Store.ListAsync(CancellationToken.None)).Count);
        Assert.Equal(updated.RevisionId, (await scope.Store.GetPublishedAsync(CancellationToken.None))!.RevisionId);
        Assert.Null(Assert.Single(await schedules.ListSchedulesAsync(CancellationToken.None)).ActivatedRevisionId);
        var results = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => schedules.ResolveScheduledAsync(
            () => Now.AddHours(1), (_, _, _) => Task.CompletedTask, CancellationToken.None)));
        var active = results[0].Revision!;
        Assert.All(results, result => Assert.Equal(active.RevisionId, result.Revision!.RevisionId));
        Assert.NotEqual(target.RevisionId, active.RevisionId);
        Assert.Equal(updated.Snapshot.ClientRevision, active.Snapshot.ClientRevision);
        Assert.NotEqual(target.Snapshot.ClientRevision, active.Snapshot.ClientRevision);
        Assert.Equal(updated.Snapshot.MasterRevision, active.Snapshot.MasterRevision);
        Assert.Equal(updated.Snapshot.ResourceRevision, active.Snapshot.ResourceRevision);
        Assert.Equal(updated.Snapshot.TranslationRevision, active.Snapshot.TranslationRevision);
        Assert.Equal(updated.Snapshot.MainlineRevision, active.Snapshot.MainlineRevision);
        Assert.Equal(updated.Snapshot.GachaRevision, active.Snapshot.GachaRevision);
        Assert.Equal(updated.Snapshot.TrainingRevision, active.Snapshot.TrainingRevision);
        Assert.Equal(updated.Snapshot.PlayerGrowthRevision, active.Snapshot.PlayerGrowthRevision);
        Assert.Equal(target.Snapshot.ActivityRevision, active.Snapshot.ActivityRevision);
        Assert.True(ShopReleaseRevisionBundle.TryParse(active.Snapshot.ShopRevision, out var bundle));
        Assert.Equal(activityShop, bundle!.EventShopRevisionId);
        Assert.Equal(NormalShopCatalog.ProductLedgerRevisionV3, bundle.ProductRevision);
        Assert.Equal(target.Snapshot, (await scope.Store.GetAsync(target.RevisionId, CancellationToken.None))!.Snapshot);
        Assert.Equal(ContentReleaseState.ProtocolVerified,
            (await scope.Store.GetAsync(target.RevisionId, CancellationToken.None))!.State);
        Assert.Equal(countBefore + 1, (await scope.Store.ListAsync(CancellationToken.None)).Count);
        var rebuilt = (IContentReleaseScheduleStore)await scope.RebuildStoreAsync();
        var expired = await rebuilt.ReadPublishedResolutionAsync(() => Now.AddHours(2), CancellationToken.None);
        Assert.True(expired.ActivityExpired);
        Assert.Equal(active.RevisionId, expired.Revision!.RevisionId);
        Assert.Equal(active.RevisionId, Assert.Single(await rebuilt.ListSchedulesAsync(CancellationToken.None)).ActivatedRevisionId);
    }

    [Fact]
    public async Task SystemClockStoreIgnoresFutureCallbackUntilTheDatabaseWindowIsDue()
    {
        await using var scope = await PostgresScheduleScope.CreateAsync();
        var capturedAt = TimeProvider.System.GetUtcNow();
        var store = new PostgresContentReleaseStore(
            scope.Configuration,
            TimeProvider.System);
        await store.InitializeAsync(CancellationToken.None);
        var current = await CreateProtocolVerifiedAsync(
            store,
            "database-clock-current",
            capturedAt.AddHours(-2));
        await store.PublishAsync(
            current.RevisionId,
            "publisher",
            capturedAt.AddHours(-1),
            CancellationToken.None);
        var target = await CreateProtocolVerifiedAsync(
            store,
            "database-clock-future",
            capturedAt.AddMinutes(-10));
        var startsAt = capturedAt.AddHours(1);
        var endsAt = capturedAt.AddHours(2);
        var schedules = (IContentReleaseScheduleStore)store;
        await schedules.ScheduleAsync(
            new ContentReleaseSchedule(
                target.RevisionId,
                startsAt,
                endsAt,
                capturedAt,
                "scheduler"),
            (_, _) => Task.CompletedTask,
            CancellationToken.None);
        var validationCount = 0;

        var resolution = await schedules.ResolveScheduledAsync(
            () => endsAt,
            (_, _, _) =>
            {
                Interlocked.Increment(ref validationCount);
                return Task.CompletedTask;
            },
            CancellationToken.None);

        Assert.Equal(current.RevisionId, resolution.Revision!.RevisionId);
        Assert.True(resolution.ResolvedAtUtc < startsAt);
        Assert.NotEqual(endsAt, resolution.ResolvedAtUtc);
        Assert.Equal(0, validationCount);
        Assert.Null(Assert.Single(
            await schedules.ListSchedulesAsync(CancellationToken.None)).ActivatedAtUtc);
        Assert.Equal(
            ContentReleaseState.ProtocolVerified,
            (await store.GetAsync(target.RevisionId, CancellationToken.None))!.State);
    }

    [Fact]
    public async Task SystemClockStoreRejectsAWindowWhoseStartIsAlreadyPastInDatabaseTime()
    {
        await using var scope = await PostgresScheduleScope.CreateAsync();
        var store = new PostgresContentReleaseStore(
            scope.Configuration,
            TimeProvider.System);
        await store.InitializeAsync(CancellationToken.None);
        var scheduledAt = TimeProvider.System.GetUtcNow().AddDays(-2);
        var startsAt = scheduledAt.AddHours(1);
        var target = await CreateProtocolVerifiedAsync(
            store,
            "database-clock-historical",
            scheduledAt.AddMinutes(-10));
        var validationCount = 0;

        await Assert.ThrowsAsync<ContentReleaseScheduleConflictException>(() =>
            ((IContentReleaseScheduleStore)store).ScheduleAsync(
                new ContentReleaseSchedule(
                    target.RevisionId,
                    startsAt,
                    startsAt.AddHours(1),
                    scheduledAt,
                    "scheduler"),
                (_, _) =>
                {
                    Interlocked.Increment(ref validationCount);
                    return Task.CompletedTask;
                },
                CancellationToken.None));

        Assert.Equal(1, validationCount);
        Assert.Empty(await ((IContentReleaseScheduleStore)store)
            .ListSchedulesAsync(CancellationToken.None));
        Assert.Equal(
            ContentReleaseState.ProtocolVerified,
            (await store.GetAsync(target.RevisionId, CancellationToken.None))!.State);
    }

    [Fact]
    public async Task RebuiltConcurrentStoresActivateOnceAndWriteOneLifecycleOutboxSet()
    {
        await using var scope = await PostgresScheduleScope.CreateAsync();
        var current = await CreateProtocolVerifiedAsync(
            scope.Store,
            "current",
            Now.AddHours(-2));
        await scope.Store.PublishAsync(
            current.RevisionId,
            "publisher",
            Now.AddHours(-1),
            CancellationToken.None);
        var target = await CreateProtocolVerifiedAsync(
            scope.Store,
            "scheduled",
            Now.AddMinutes(-10));
        var startsAt = Now.AddHours(1);
        await ScheduleAsync(
            scope.Store,
            target,
            startsAt,
            startsAt.AddHours(1));

        var rebuiltA = await scope.RebuildStoreAsync();
        var rebuiltB = await scope.RebuildStoreAsync();
        var validationCount = 0;
        Task ValidateAsync(
            ContentReleaseRevision revision,
            DateTimeOffset validatedAtUtc,
            CancellationToken cancellationToken)
        {
            Assert.Equal(target.RevisionId, revision.RevisionId);
            Assert.Equal(startsAt, validatedAtUtc);
            Interlocked.Increment(ref validationCount);
            return Task.CompletedTask;
        }

        var resolutions = await Task.WhenAll(
            ((IContentReleaseScheduleStore)rebuiltA).ResolveScheduledAsync(
                () => startsAt,
                ValidateAsync,
                CancellationToken.None),
            ((IContentReleaseScheduleStore)rebuiltB).ResolveScheduledAsync(
                () => startsAt,
                ValidateAsync,
                CancellationToken.None));

        Assert.Equal(1, validationCount);
        Assert.All(
            resolutions,
            resolution => Assert.Equal(target.RevisionId, resolution.Revision!.RevisionId));
        Assert.Equal(
            target.RevisionId,
            (await scope.Store.GetPublishedAsync(CancellationToken.None))!.RevisionId);
        var schedule = Assert.Single(
            await ((IContentReleaseScheduleStore)scope.Store)
                .ListSchedulesAsync(CancellationToken.None));
        Assert.Equal(startsAt, schedule.ActivatedAtUtc);

        var jobKeys = await scope.ReadContentReleaseJobKeysAsync(CancellationToken.None);
        Assert.Equal(3, jobKeys.Count);
        Assert.Equal(3, jobKeys.Distinct(StringComparer.Ordinal).Count());
        Assert.Contains(LifecycleJobKey(current.RevisionId, ContentReleaseState.Published), jobKeys);
        Assert.Contains(LifecycleJobKey(current.RevisionId, ContentReleaseState.Retired), jobKeys);
        Assert.Contains(LifecycleJobKey(target.RevisionId, ContentReleaseState.Published), jobKeys);

        var afterReplay = await ((IContentReleaseScheduleStore)await scope.RebuildStoreAsync())
            .ResolveScheduledAsync(
                () => startsAt.AddMinutes(1),
                ValidateAsync,
                CancellationToken.None);
        Assert.Equal(target.RevisionId, afterReplay.Revision!.RevisionId);
        Assert.Equal(1, validationCount);
        Assert.Equal(
            jobKeys.ToArray(),
            (await scope.ReadContentReleaseJobKeysAsync(CancellationToken.None)).ToArray());
    }

    [Fact]
    public async Task ProtocolRequestsWaitForDuePublicationInsteadOfReturningOldActivity()
    {
        await using var scope = await PostgresScheduleScope.CreateAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = timeout.Token;
        var current = await CreateProtocolVerifiedAsync(scope.Store, "prior-activity", Now.AddHours(-2));
        await scope.Store.PublishAsync(current.RevisionId, "publisher", Now.AddHours(-1), ct);
        var next = await CreateProtocolVerifiedAsync(scope.Store, "next-activity", Now.AddMinutes(-10));
        var cutover = Now.AddHours(1);
        await ScheduleAsync(scope.Store, next, cutover, cutover.AddHours(1));

        var validating = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var publish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var validator = new PausingValidator(validating, publish);
        var service = new ContentReleaseSchedulingService(scope.Store, validator, new FixedClock(cutover));
        var first = service.ResolveRequestAsync(ct);
        Task<ContentReleaseScheduledResolution>[] followers;
        try
        {
            await validating.Task.WaitAsync(ct);
            followers = Enumerable.Range(0, 8).Select(_ => service.ResolveRequestAsync(ct)).ToArray();
            // Leave the transaction paused long enough for a read through the old fallback to return.
            await Task.WhenAny(Task.WhenAny(followers), Task.Delay(TimeSpan.FromMilliseconds(500), ct));
        }
        finally
        {
            publish.TrySetResult();
        }

        var resolutions = await Task.WhenAll(followers.Prepend(first));
        Assert.Equal(1, validator.Calls);
        Assert.All(resolutions, resolution =>
        {
            Assert.False(resolution.ActivityExpired);
            Assert.Equal(next.RevisionId, resolution.Revision?.RevisionId);
        });
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class PausingValidator(TaskCompletionSource validating, TaskCompletionSource publish)
        : IContentReleaseReferenceValidator
    {
        private int calls;
        public int Calls => Volatile.Read(ref calls);

        public async Task<ContentReleaseReferenceValidation> ValidateAsync(ContentReleaseSnapshot snapshot,
            DateTimeOffset validatedAtUtc, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref calls);
            validating.TrySetResult();
            await publish.Task.WaitAsync(cancellationToken);
            return new(validatedAtUtc, []);
        }
    }

    [Fact]
    public async Task ValidationFailureRollsBackRevisionScheduleAndOutboxChanges()
    {
        await using var scope = await PostgresScheduleScope.CreateAsync();
        var current = await CreateProtocolVerifiedAsync(
            scope.Store,
            "current",
            Now.AddHours(-2));
        await scope.Store.PublishAsync(
            current.RevisionId,
            "publisher",
            Now.AddHours(-1),
            CancellationToken.None);
        var target = await CreateProtocolVerifiedAsync(
            scope.Store,
            "invalid",
            Now.AddMinutes(-10));
        var startsAt = Now.AddHours(1);
        await ScheduleAsync(
            scope.Store,
            target,
            startsAt,
            startsAt.AddHours(1));
        var jobsBefore = await scope.ReadContentReleaseJobKeysAsync(CancellationToken.None);
        var failure = new ContentReleaseReferenceValidationException(
            [new ContentReleaseReferenceIssue(
                "activity_revision",
                "not_publishable",
                "expected",
                "actual")]);

        var thrown = await Assert.ThrowsAsync<ContentReleaseReferenceValidationException>(() =>
            ((IContentReleaseScheduleStore)scope.Store).ResolveScheduledAsync(
                () => startsAt,
                (_, _, _) => Task.FromException(failure),
                CancellationToken.None));

        Assert.Same(failure, thrown);
        Assert.Equal(
            current.RevisionId,
            (await scope.Store.GetPublishedAsync(CancellationToken.None))!.RevisionId);
        Assert.Equal(
            ContentReleaseState.ProtocolVerified,
            (await scope.Store.GetAsync(target.RevisionId, CancellationToken.None))!.State);
        Assert.Null(Assert.Single(
            await ((IContentReleaseScheduleStore)scope.Store)
                .ListSchedulesAsync(CancellationToken.None)).ActivatedAtUtc);
        Assert.Equal(
            jobsBefore.ToArray(),
            (await scope.ReadContentReleaseJobKeysAsync(CancellationToken.None)).ToArray());
    }

    [Fact]
    public async Task PendingScheduleBlocksManualPublishUntilItIsCancelled()
    {
        await using var scope = await PostgresScheduleScope.CreateAsync();
        var current = await CreateProtocolVerifiedAsync(
            scope.Store,
            "current",
            Now.AddHours(-2));
        await scope.Store.PublishAsync(
            current.RevisionId,
            "publisher",
            Now.AddHours(-1),
            CancellationToken.None);
        var target = await CreateProtocolVerifiedAsync(
            scope.Store,
            "scheduled-manual",
            Now.AddMinutes(-10));
        await ScheduleAsync(
            scope.Store,
            target,
            Now.AddHours(1),
            Now.AddHours(2));

        await Assert.ThrowsAsync<ContentReleaseScheduleConflictException>(() =>
            scope.Store.PublishAsync(
                target.RevisionId,
                "manual-publisher",
                Now.AddMinutes(10),
                CancellationToken.None));

        Assert.Equal(
            current.RevisionId,
            (await scope.Store.GetPublishedAsync(CancellationToken.None))!.RevisionId);
        await ((IContentReleaseScheduleStore)scope.Store).CancelScheduleAsync(
            target.RevisionId,
            "scheduler",
            Now.AddMinutes(1),
            CancellationToken.None);

        var published = await scope.Store.PublishAsync(
            target.RevisionId,
            "manual-publisher",
            Now.AddMinutes(10),
            CancellationToken.None);

        Assert.Equal(target.RevisionId, published.RevisionId);
        Assert.Equal(
            target.RevisionId,
            (await scope.Store.GetPublishedAsync(CancellationToken.None))!.RevisionId);
        var jobKeys = await scope.ReadContentReleaseJobKeysAsync(CancellationToken.None);
        Assert.Contains(
            LifecycleJobKey(current.RevisionId, ContentReleaseState.Retired),
            jobKeys);
        Assert.Contains(
            LifecycleJobKey(target.RevisionId, ContentReleaseState.Published),
            jobKeys);
    }

    [Fact]
    public async Task RestartAfterSeveralExpiredWindowsActivatesOnlyTheCurrentWindow()
    {
        await using var scope = await PostgresScheduleScope.CreateAsync();
        var current = await CreateProtocolVerifiedAsync(
            scope.Store,
            "current",
            Now.AddHours(-2));
        await scope.Store.PublishAsync(
            current.RevisionId,
            "publisher",
            Now.AddHours(-1),
            CancellationToken.None);
        var first = await CreateProtocolVerifiedAsync(scope.Store, "window-1", Now.AddMinutes(-30));
        var second = await CreateProtocolVerifiedAsync(scope.Store, "window-2", Now.AddMinutes(-20));
        var third = await CreateProtocolVerifiedAsync(scope.Store, "window-3", Now.AddMinutes(-10));
        await ScheduleAsync(scope.Store, first, Now.AddHours(1), Now.AddHours(2));
        await ScheduleAsync(scope.Store, second, Now.AddHours(2), Now.AddHours(3));
        await ScheduleAsync(scope.Store, third, Now.AddHours(3), Now.AddHours(4));
        var resumedAt = Now.AddHours(3).AddMinutes(30);

        var rebuilt = await scope.RebuildStoreAsync();
        var resolution = await ((IContentReleaseScheduleStore)rebuilt).ResolveScheduledAsync(
            () => resumedAt,
            (_, _, _) => Task.CompletedTask,
            CancellationToken.None);

        Assert.Equal(third.RevisionId, resolution.Revision!.RevisionId);
        Assert.Equal(resumedAt, resolution.ResolvedAtUtc);
        var schedules = await ((IContentReleaseScheduleStore)rebuilt)
            .ListSchedulesAsync(CancellationToken.None);
        Assert.Null(schedules.Single(schedule => schedule.RevisionId == first.RevisionId).ActivatedAtUtc);
        Assert.Null(schedules.Single(schedule => schedule.RevisionId == second.RevisionId).ActivatedAtUtc);
        Assert.Equal(
            resumedAt,
            schedules.Single(schedule => schedule.RevisionId == third.RevisionId).ActivatedAtUtc);
        var jobKeys = await scope.ReadContentReleaseJobKeysAsync(CancellationToken.None);
        Assert.DoesNotContain(
            LifecycleJobKey(first.RevisionId, ContentReleaseState.Published),
            jobKeys);
        Assert.DoesNotContain(
            LifecycleJobKey(second.RevisionId, ContentReleaseState.Published),
            jobKeys);
        Assert.Contains(
            LifecycleJobKey(third.RevisionId, ContentReleaseState.Published),
            jobKeys);
    }

    [Fact]
    public async Task DatabaseFallbackKeepsAuthoritativeTimeWhenTheApplicationClockIsSkewed()
    {
        await using var scope = await PostgresScheduleScope.CreateAsync();
        var store = new PostgresContentReleaseStore(scope.Configuration, TimeProvider.System);
        await store.InitializeAsync(CancellationToken.None);
        var capturedAt = TimeProvider.System.GetUtcNow();
        var current = await CreateProtocolVerifiedAsync(store, "fallback-clock", capturedAt.AddHours(-2));
        await store.PublishAsync(current.RevisionId, "publisher", capturedAt.AddHours(-1), CancellationToken.None);

        var resolved = await ((IContentReleaseScheduleStore)store).ReadPublishedResolutionAsync(
            () => capturedAt.AddDays(10), CancellationToken.None);

        Assert.Equal(current.RevisionId, resolved.Revision!.RevisionId);
        Assert.InRange(resolved.ResolvedAtUtc, capturedAt, TimeProvider.System.GetUtcNow());
    }

    [Fact]
    public async Task RebuiltScheduleCannotRollBackAnInterveningNormalShopPublication()
    {
        await using var scope = await PostgresScheduleScope.CreateAsync();
        var current = await CreateProtocolVerifiedAsync(scope.Store, "shop-baseline", Now.AddHours(-2),
            ShopReleaseRevisionBundle.Create(Guid.NewGuid(), NormalShopCatalog.ProductLedgerRevision));
        await scope.Store.PublishAsync(current.RevisionId, "publisher", Now.AddHours(-1), CancellationToken.None);
        var target = await CreateProtocolVerifiedAsync(scope.Store, "scheduled-old-shop", Now.AddMinutes(-20),
            ShopReleaseRevisionBundle.Create(Guid.NewGuid(), NormalShopCatalog.ProductLedgerRevision));
        await ScheduleAsync(scope.Store, target, Now.AddHours(1), Now.AddHours(2));
        var updated = await CreateProtocolVerifiedAsync(scope.Store, "new-normal-shop", Now.AddMinutes(-10),
            ShopReleaseRevisionBundle.Create(Guid.NewGuid(), NormalShopCatalog.ProductLedgerRevisionV3));
        await scope.Store.PublishAsync(updated.RevisionId, "publisher", Now.AddMinutes(1), CancellationToken.None);
        var rebuilt = await scope.RebuildStoreAsync();

        await Assert.ThrowsAsync<ContentReleaseScheduleConflictException>(() =>
            ((IContentReleaseScheduleStore)rebuilt).ResolveScheduledAsync(() => Now.AddHours(1),
                (_, _, _) => Task.CompletedTask, CancellationToken.None));

        Assert.Equal(updated.RevisionId, (await rebuilt.GetPublishedAsync(CancellationToken.None))!.RevisionId);
        Assert.Equal(ContentReleaseState.ProtocolVerified, (await rebuilt.GetAsync(target.RevisionId, CancellationToken.None))!.State);
        Assert.Null(Assert.Single(await ((IContentReleaseScheduleStore)rebuilt).ListSchedulesAsync(CancellationToken.None)).ActivatedAtUtc);
        Assert.DoesNotContain(LifecycleJobKey(target.RevisionId, ContentReleaseState.Published),
            await scope.ReadContentReleaseJobKeysAsync(CancellationToken.None));
    }

    [Fact]
    public async Task ExpiredWindowKeepsStaticContentAndExplicitExpiredStateAfterRestart()
    {
        await using var scope = await PostgresScheduleScope.CreateAsync();
        var current = await CreateProtocolVerifiedAsync(scope.Store, "expiry-current", Now.AddHours(-2));
        await scope.Store.PublishAsync(current.RevisionId, "publisher", Now.AddHours(-1), CancellationToken.None);
        var target = await CreateProtocolVerifiedAsync(scope.Store, "expiry-target", Now.AddMinutes(-10));
        var starts = Now.AddHours(1);
        var ends = Now.AddHours(2);
        await ScheduleAsync(scope.Store, target, starts, ends);
        var schedules = (IContentReleaseScheduleStore)scope.Store;
        await schedules.ResolveScheduledAsync(() => starts, (_, _, _) => Task.CompletedTask, CancellationToken.None);
        Assert.True((await schedules.ReadPublishedResolutionAsync(() => ends, CancellationToken.None)).ActivityExpired);
        var rebuilt = (IContentReleaseScheduleStore)await scope.RebuildStoreAsync();

        var resolved = await rebuilt.ResolveScheduledAsync(() => ends, (_, _, _) =>
            throw new InvalidOperationException("Expired content must not be activated."), CancellationToken.None);

        Assert.Equal(target.RevisionId, resolved.Revision!.RevisionId);
        Assert.True(resolved.ActivityExpired);
        Assert.Equal(target.RevisionId, (await scope.Store.GetPublishedAsync(CancellationToken.None))!.RevisionId);
        Assert.Equal(ContentReleaseState.Published,
            (await scope.Store.GetAsync(target.RevisionId, CancellationToken.None))!.State);
        var jobs = await scope.ReadContentReleaseJobKeysAsync(CancellationToken.None);
        Assert.Equal(3, jobs.Count);
        Assert.DoesNotContain(LifecycleJobKey(target.RevisionId, ContentReleaseState.Retired), jobs);
        Assert.True((await rebuilt.ResolveScheduledAsync(() => ends.AddHours(1),
            (_, _, _) => Task.CompletedTask, CancellationToken.None)).ActivityExpired);
        Assert.Equal(jobs.ToArray(), (await scope.ReadContentReleaseJobKeysAsync(CancellationToken.None)).ToArray());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExpiryAndAdjacentSuccessorActivationCommitInOnePublicationTransaction(bool activityOnly)
    {
        await using var scope = await PostgresScheduleScope.CreateAsync();
        var current = await CreateProtocolVerifiedAsync(scope.Store, "adjacent-current", Now.AddHours(-2));
        await scope.Store.PublishAsync(current.RevisionId, "publisher", Now.AddHours(-1), CancellationToken.None);
        var first = await CreateProtocolVerifiedAsync(scope.Store, "adjacent-first", Now.AddMinutes(-20));
        var second = await CreateProtocolVerifiedAsync(scope.Store, "adjacent-second", Now.AddMinutes(-10));
        var starts = Now.AddHours(1);
        var ends = Now.AddHours(2);
        await ScheduleAsync(scope.Store, first, starts, ends, activityOnly);
        await ScheduleAsync(scope.Store, second, ends, ends.AddHours(1), activityOnly);
        var schedules = (IContentReleaseScheduleStore)scope.Store;
        var firstActive = (await schedules.ResolveScheduledAsync(
            () => starts, (_, _, _) => Task.CompletedTask, CancellationToken.None)).Revision!;
        Assert.Equal(firstActive.RevisionId, (await schedules.ResolveScheduledAsync(
            () => ends.AddSeconds(-1), (_, _, _) => Task.CompletedTask, CancellationToken.None)).Revision!.RevisionId);

        var resolved = await schedules.ResolveScheduledAsync(() => ends,
            (_, _, _) => Task.CompletedTask, CancellationToken.None);

        var secondSchedule = (await schedules.ListSchedulesAsync(CancellationToken.None))
            .Single(schedule => schedule.RevisionId == second.RevisionId);
        Assert.Equal(secondSchedule.ActivatedRevisionId, resolved.Revision!.RevisionId);
        Assert.Equal(second.Snapshot.ActivityRevision, resolved.Revision.Snapshot.ActivityRevision);
        Assert.False(resolved.ActivityExpired);
        Assert.Equal(ContentReleaseState.Retired,
            (await scope.Store.GetAsync(firstActive.RevisionId, CancellationToken.None))!.State);
        Assert.Equal(resolved.Revision.RevisionId, (await scope.Store.GetPublishedAsync(CancellationToken.None))!.RevisionId);
        var jobs = await scope.ReadContentReleaseJobKeysAsync(CancellationToken.None);
        Assert.Equal(5, jobs.Count);
        Assert.Contains(LifecycleJobKey(firstActive.RevisionId, ContentReleaseState.Retired), jobs);
        Assert.Contains(LifecycleJobKey(resolved.Revision.RevisionId, ContentReleaseState.Published), jobs);
        Assert.Equal(resolved.Revision.RevisionId, (await schedules.ResolveScheduledAsync(
            () => ends.AddSeconds(1), (_, _, _) => Task.CompletedTask, CancellationToken.None)).Revision!.RevisionId);
    }

    private static async Task<ContentReleaseSchedule> ScheduleAsync(
        PostgresContentReleaseStore store,
        ContentReleaseRevision revision,
        DateTimeOffset startsAt,
        DateTimeOffset endsAt,
        bool activityOnly = false) =>
        await ((IContentReleaseScheduleStore)store).ScheduleAsync(
            new ContentReleaseSchedule(
                revision.RevisionId,
                startsAt,
                endsAt,
                Now,
                "scheduler",
                ActivityOnly: activityOnly),
            (_, _) => Task.CompletedTask,
            CancellationToken.None);

    private static async Task<ContentReleaseRevision> CreateProtocolVerifiedAsync(
        IContentReleaseStore store,
        string releaseId,
        DateTimeOffset createdAtUtc, string? shopRevision = null, string staticRevision = "1", string? activityRevision = null)
    {
        var draft = await store.CreateDraftAsync(
            Snapshot(releaseId, shopRevision, staticRevision, activityRevision),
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

    private static ContentReleaseSnapshot Snapshot(
        string releaseId, string? shopRevision = null, string staticRevision = "1", string? activityRevision = null) => new(
        releaseId,
        "client-" + staticRevision,
        "master-" + staticRevision,
        "resource-" + staticRevision,
        "translation-" + staticRevision,
        "mainline-" + staticRevision,
        activityRevision ?? "activity-" + releaseId,
        "gacha-" + staticRevision,
        shopRevision ?? "shop-1",
        "mission-1",
        "reward-1",
        "training-" + staticRevision,
        "growth-" + staticRevision);

    private static string LifecycleJobKey(Guid revisionId, ContentReleaseState state) =>
        $"content-release:{revisionId:D}:{state.ToString().ToLowerInvariant()}";

    private sealed class PostgresScheduleScope : IAsyncDisposable
    {
        private readonly string schemaName;
        private readonly string schemaConnectionString;
        private readonly string scopedConnectionString;

        private PostgresScheduleScope(
            string schemaName,
            string schemaConnectionString,
            IConfiguration configuration,
            PostgresContentReleaseStore store)
        {
            this.schemaName = schemaName;
            this.schemaConnectionString = schemaConnectionString;
            scopedConnectionString = configuration.GetConnectionString("LostFlag")!;
            Configuration = configuration;
            Store = store;
        }

        public IConfiguration Configuration { get; }

        public PostgresContentReleaseStore Store { get; }

        public static async Task<PostgresScheduleScope> CreateAsync()
        {
            var schemaConnectionString = PostgresTestEnvironment.RequireConnectionString();
            var schemaName = $"lostflag_content_release_schedule_{Guid.NewGuid():N}";
            try
            {
                await using var connection = new NpgsqlConnection(schemaConnectionString);
                await connection.OpenAsync();
                await using var command = new NpgsqlCommand(
                    $"CREATE SCHEMA \"{schemaName}\";",
                    connection);
                await command.ExecuteNonQueryAsync();
            }
            catch (NpgsqlException exception)
            {
                throw PostgresTestEnvironment.Unavailable(exception);
            }

            try
            {
                var scopedConnectionString = new NpgsqlConnectionStringBuilder(schemaConnectionString)
                {
                    SearchPath = schemaName
                }.ConnectionString;
                var configuration = new ConfigurationBuilder()
                    .AddInMemoryCollection(new Dictionary<string, string?>
                    {
                        ["ConnectionStrings:LostFlag"] = scopedConnectionString
                    })
                    .Build();
                var store = new PostgresContentReleaseStore(configuration);
                var scope = new PostgresScheduleScope(
                    schemaName,
                    schemaConnectionString,
                    configuration,
                    store);
                await PostgresTestEnvironment.MigrateAsync(
                    configuration,
                    CancellationToken.None);
                await store.InitializeAsync(CancellationToken.None);
                return scope;
            }
            catch
            {
                await DropSchemaAsync(schemaConnectionString, schemaName);
                throw;
            }
        }

        public async Task<PostgresContentReleaseStore> RebuildStoreAsync()
        {
            var rebuilt = new PostgresContentReleaseStore(Configuration);
            await rebuilt.InitializeAsync(CancellationToken.None);
            return rebuilt;
        }

        public async Task<IReadOnlyList<string>> ReadContentReleaseJobKeysAsync(
            CancellationToken cancellationToken)
        {
            await using var connection = new NpgsqlConnection(scopedConnectionString);
            await connection.OpenAsync(cancellationToken);
            await using var command = new NpgsqlCommand(
                "SELECT job_key FROM outbox_jobs " +
                "WHERE aggregate_type = 'content_release' ORDER BY job_key;",
                connection);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            var keys = new List<string>();
            while (await reader.ReadAsync(cancellationToken)) keys.Add(reader.GetString(0));
            return keys;
        }

        public async ValueTask DisposeAsync()
        {
            await DropSchemaAsync(schemaConnectionString, schemaName);
        }

        private static async Task DropSchemaAsync(
            string connectionString,
            string exactSchemaName)
        {
            try
            {
                await using var connection = new NpgsqlConnection(connectionString);
                await connection.OpenAsync();
                await using var command = new NpgsqlCommand(
                    $"DROP SCHEMA IF EXISTS \"{exactSchemaName}\" CASCADE;",
                    connection);
                await command.ExecuteNonQueryAsync();
            }
            catch (NpgsqlException exception)
            {
                throw PostgresTestEnvironment.Unavailable(exception);
            }
        }
    }
}
