using LostFlag.Server.Application;
using LostFlag.Server.Storage;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class ContentReleaseScheduleTests
{
    private static readonly DateTimeOffset Now =
        new(2026, 9, 30, 8, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task SchedulingRequiresTheWindowToStartStrictlyAfterItIsCreated()
    {
        var store = new InMemoryContentReleaseStore();
        var target = await CreateProtocolVerifiedAsync(store, "not-future", Now.AddMinutes(-10));
        var validator = new RecordingValidator();
        var service = new ContentReleaseSchedulingService(
            store,
            validator,
            new ManualTimeProvider(Now));

        await Assert.ThrowsAsync<ArgumentException>(() =>
            service.ScheduleAsync(
                target.RevisionId,
                Now,
                Now.AddHours(1),
                "scheduler",
                CancellationToken.None));

        Assert.Empty(validator.Calls);
        Assert.Empty(await service.ListAsync(CancellationToken.None));
    }

    [Fact]
    public async Task SchedulingServiceValidatesTheStartAndTheLastTenTicksOfTheWindow()
    {
        var store = new InMemoryContentReleaseStore();
        var target = await CreateProtocolVerifiedAsync(store, "scheduled", Now.AddMinutes(-10));
        var clock = new ManualTimeProvider(Now);
        var validator = new RecordingValidator();
        var service = new ContentReleaseSchedulingService(store, validator, clock);
        var startsAt = Now.AddHours(1);
        var endsAt = Now.AddHours(2);

        var schedule = await service.ScheduleAsync(
            target.RevisionId,
            startsAt,
            endsAt,
            "scheduler",
            CancellationToken.None);

        Assert.Equal(target.RevisionId, schedule.RevisionId);
        Assert.Equal(
            new[] { startsAt, endsAt.AddTicks(-10) },
            validator.Calls.Select(call => call.ValidatedAtUtc));
        Assert.All(validator.Calls, call => Assert.Equal("scheduled", call.ReleaseId));
    }

    [Fact]
    public async Task FailedWindowValidationDoesNotEnqueueOrChangeTheCurrentRelease()
    {
        var store = new InMemoryContentReleaseStore();
        var current = await CreateProtocolVerifiedAsync(store, "current", Now.AddHours(-2));
        await store.PublishAsync(
            current.RevisionId,
            "publisher",
            Now.AddHours(-1),
            CancellationToken.None);
        var target = await CreateProtocolVerifiedAsync(store, "invalid", Now.AddMinutes(-10));
        var clock = new ManualTimeProvider(Now);
        var endsAt = Now.AddHours(2);
        var validator = new RecordingValidator(at =>
            at == endsAt.AddTicks(-10)
                ? Invalid(at)
                : Valid(at));
        var service = new ContentReleaseSchedulingService(store, validator, clock);

        await Assert.ThrowsAsync<ContentReleaseReferenceValidationException>(() =>
            service.ScheduleAsync(
                target.RevisionId,
                Now.AddHours(1),
                endsAt,
                "scheduler",
                CancellationToken.None));

        Assert.Empty(await service.ListAsync(CancellationToken.None));
        Assert.Equal(
            current.RevisionId,
            (await store.GetPublishedAsync(CancellationToken.None))!.RevisionId);
        Assert.Equal(
            ContentReleaseState.ProtocolVerified,
            (await store.GetAsync(target.RevisionId, CancellationToken.None))!.State);
    }

    [Fact]
    public async Task ResolutionUsesInclusiveStartAndExclusiveEndBoundaries()
    {
        var startsAt = Now.AddHours(1);
        var endsAt = Now.AddHours(2);
        var beforeStart = await CreateScheduledFixtureAsync(startsAt, endsAt, "before-start");

        var early = await beforeStart.Schedules.ResolveScheduledAsync(
            () => startsAt.AddTicks(-1),
            SuccessfulResolutionValidation,
            CancellationToken.None);

        Assert.Equal(beforeStart.Current.RevisionId, early.Revision!.RevisionId);
        Assert.Null((await SingleScheduleAsync(beforeStart.Schedules)).ActivatedAtUtc);

        var atStart = await beforeStart.Schedules.ResolveScheduledAsync(
            () => startsAt,
            SuccessfulResolutionValidation,
            CancellationToken.None);

        Assert.Equal(beforeStart.Target.RevisionId, atStart.Revision!.RevisionId);
        Assert.Equal(startsAt, atStart.ResolvedAtUtc);
        Assert.Equal(startsAt, (await SingleScheduleAsync(beforeStart.Schedules)).ActivatedAtUtc);

        var atEnd = await CreateScheduledFixtureAsync(startsAt, endsAt, "at-end");
        var expired = await atEnd.Schedules.ResolveScheduledAsync(
            () => endsAt,
            SuccessfulResolutionValidation,
            CancellationToken.None);

        Assert.Equal(atEnd.Current.RevisionId, expired.Revision!.RevisionId);
        Assert.Equal(endsAt, expired.ResolvedAtUtc);
        Assert.Null((await SingleScheduleAsync(atEnd.Schedules)).ActivatedAtUtc);
    }

    [Fact]
    public async Task ConcurrentResolversActivateAWindowOnlyOnce()
    {
        var startsAt = Now.AddHours(1);
        var fixture = await CreateScheduledFixtureAsync(
            startsAt,
            startsAt.AddHours(1),
            "concurrent");
        var validatorEntered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseValidator = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var validationCount = 0;

        async Task ValidateAsync(
            ContentReleaseRevision revision,
            DateTimeOffset validatedAtUtc,
            CancellationToken cancellationToken)
        {
            Assert.Equal(fixture.Target.RevisionId, revision.RevisionId);
            Assert.Equal(startsAt, validatedAtUtc);
            Assert.Equal(1, Interlocked.Increment(ref validationCount));
            validatorEntered.SetResult();
            await releaseValidator.Task.WaitAsync(cancellationToken);
        }

        var first = fixture.Schedules.ResolveScheduledAsync(
            () => startsAt,
            ValidateAsync,
            CancellationToken.None);
        await validatorEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var second = fixture.Schedules.ResolveScheduledAsync(
            () => startsAt,
            ValidateAsync,
            CancellationToken.None);
        releaseValidator.SetResult();

        var resolutions = await Task.WhenAll(first, second);

        Assert.Equal(1, validationCount);
        Assert.All(
            resolutions,
            resolution => Assert.Equal(fixture.Target.RevisionId, resolution.Revision!.RevisionId));
        Assert.Equal(startsAt, (await SingleScheduleAsync(fixture.Schedules)).ActivatedAtUtc);
    }

    [Fact]
    public async Task ActivationThatExpiresDuringValidationDoesNotCommit()
    {
        var startsAt = Now.AddHours(1);
        var endsAt = startsAt.AddHours(1);
        var fixture = await CreateScheduledFixtureAsync(
            startsAt,
            endsAt,
            "expires-during-validation");
        var samples = new Queue<DateTimeOffset>([startsAt, endsAt]);

        await Assert.ThrowsAsync<ContentReleaseScheduleConflictException>(() =>
            fixture.Schedules.ResolveScheduledAsync(
                () => samples.Dequeue(),
                SuccessfulResolutionValidation,
                CancellationToken.None));

        Assert.Equal(
            fixture.Current.RevisionId,
            (await fixture.Store.GetPublishedAsync(CancellationToken.None))!.RevisionId);
        Assert.Equal(
            ContentReleaseState.ProtocolVerified,
            (await fixture.Store.GetAsync(fixture.Target.RevisionId, CancellationToken.None))!.State);
        Assert.Null((await SingleScheduleAsync(fixture.Schedules)).ActivatedAtUtc);
    }

    [Fact]
    public async Task RestartAcrossSeveralWindowsActivatesOnlyTheCurrentWindow()
    {
        var store = new InMemoryContentReleaseStore();
        var current = await CreateProtocolVerifiedAsync(store, "current", Now.AddHours(-2));
        await store.PublishAsync(
            current.RevisionId,
            "publisher",
            Now.AddHours(-1),
            CancellationToken.None);
        var first = await CreateProtocolVerifiedAsync(store, "window-1", Now.AddMinutes(-30));
        var second = await CreateProtocolVerifiedAsync(store, "window-2", Now.AddMinutes(-20));
        var third = await CreateProtocolVerifiedAsync(store, "window-3", Now.AddMinutes(-10));
        var schedules = (IContentReleaseScheduleStore)store;
        await ScheduleAsync(schedules, first, Now.AddHours(1), Now.AddHours(2));
        await ScheduleAsync(schedules, second, Now.AddHours(2), Now.AddHours(3));
        await ScheduleAsync(schedules, third, Now.AddHours(3), Now.AddHours(4));
        var resumedAt = Now.AddHours(3).AddMinutes(30);

        var resolution = await schedules.ResolveScheduledAsync(
            () => resumedAt,
            SuccessfulResolutionValidation,
            CancellationToken.None);

        Assert.Equal(third.RevisionId, resolution.Revision!.RevisionId);
        Assert.Equal(resumedAt, resolution.ResolvedAtUtc);
        var persisted = await schedules.ListSchedulesAsync(CancellationToken.None);
        Assert.Null(persisted.Single(schedule => schedule.RevisionId == first.RevisionId).ActivatedAtUtc);
        Assert.Null(persisted.Single(schedule => schedule.RevisionId == second.RevisionId).ActivatedAtUtc);
        Assert.Equal(
            resumedAt,
            persisted.Single(schedule => schedule.RevisionId == third.RevisionId).ActivatedAtUtc);
    }

    [Fact]
    public async Task ActivationValidationFailureLeavesTheCurrentReleaseAndScheduleUnchanged()
    {
        var startsAt = Now.AddHours(1);
        var fixture = await CreateScheduledFixtureAsync(
            startsAt,
            startsAt.AddHours(1),
            "activation-failure");
        var failure = new ContentReleaseReferenceValidationException(
            Invalid(startsAt).Issues);

        var thrown = await Assert.ThrowsAsync<ContentReleaseReferenceValidationException>(() =>
            fixture.Schedules.ResolveScheduledAsync(
                () => startsAt,
                (_, _, _) => Task.FromException(failure),
                CancellationToken.None));

        Assert.Same(failure, thrown);
        Assert.Equal(
            fixture.Current.RevisionId,
            (await fixture.Store.GetPublishedAsync(CancellationToken.None))!.RevisionId);
        Assert.Equal(
            ContentReleaseState.ProtocolVerified,
            (await fixture.Store.GetAsync(fixture.Target.RevisionId, CancellationToken.None))!.State);
        Assert.Null((await SingleScheduleAsync(fixture.Schedules)).ActivatedAtUtc);

        var retried = await fixture.Schedules.ResolveScheduledAsync(
            () => startsAt.AddTicks(1),
            SuccessfulResolutionValidation,
            CancellationToken.None);
        Assert.Equal(fixture.Target.RevisionId, retried.Revision!.RevisionId);
    }

    [Fact]
    public async Task CancellingAWindowRejectsRepeatCancellationAndReleasesItsOverlap()
    {
        var store = new InMemoryContentReleaseStore();
        var first = await CreateProtocolVerifiedAsync(store, "first", Now.AddMinutes(-20));
        var replacement = await CreateProtocolVerifiedAsync(store, "replacement", Now.AddMinutes(-10));
        var schedules = (IContentReleaseScheduleStore)store;
        await ScheduleAsync(schedules, first, Now.AddHours(1), Now.AddHours(3));

        await Assert.ThrowsAsync<ContentReleaseScheduleConflictException>(() =>
            ScheduleAsync(schedules, replacement, Now.AddHours(2), Now.AddHours(4)));

        var cancelledAt = Now.AddMinutes(5);
        var cancelled = await schedules.CancelScheduleAsync(
            first.RevisionId,
            "operator",
            cancelledAt,
            CancellationToken.None);
        Assert.Equal(cancelledAt, cancelled.CancelledAtUtc);
        Assert.Equal("operator", cancelled.CancelledBy);
        await Assert.ThrowsAsync<ContentReleaseScheduleConflictException>(() =>
            schedules.CancelScheduleAsync(
                first.RevisionId,
                "operator",
                cancelledAt.AddTicks(1),
                CancellationToken.None));

        var replacementSchedule = await ScheduleAsync(
            schedules,
            replacement,
            Now.AddHours(2),
            Now.AddHours(4));
        Assert.Equal(replacement.RevisionId, replacementSchedule.RevisionId);
    }

    [Fact]
    public async Task PendingScheduleBlocksManualPublishUntilItIsCancelled()
    {
        var store = new InMemoryContentReleaseStore();
        var current = await CreateProtocolVerifiedAsync(store, "current", Now.AddHours(-2));
        await store.PublishAsync(
            current.RevisionId,
            "publisher",
            Now.AddHours(-1),
            CancellationToken.None);
        var target = await CreateProtocolVerifiedAsync(store, "scheduled", Now.AddMinutes(-10));
        var schedules = (IContentReleaseScheduleStore)store;
        await ScheduleAsync(schedules, target, Now.AddHours(1), Now.AddHours(2));

        await Assert.ThrowsAsync<ContentReleaseScheduleConflictException>(() =>
            store.PublishAsync(
                target.RevisionId,
                "manual-publisher",
                Now.AddMinutes(10),
                CancellationToken.None));

        Assert.Equal(
            current.RevisionId,
            (await store.GetPublishedAsync(CancellationToken.None))!.RevisionId);
        await schedules.CancelScheduleAsync(
            target.RevisionId,
            "scheduler",
            Now.AddMinutes(1),
            CancellationToken.None);

        var published = await store.PublishAsync(
            target.RevisionId,
            "manual-publisher",
            Now.AddMinutes(10),
            CancellationToken.None);

        Assert.Equal(target.RevisionId, published.RevisionId);
        Assert.Equal(
            target.RevisionId,
            (await store.GetPublishedAsync(CancellationToken.None))!.RevisionId);
    }

    [Fact]
    public async Task RequestResolutionFallsBackToCurrentWhenTheNextReleaseFailsValidation()
    {
        var store = new InMemoryContentReleaseStore();
        var current = await CreateProtocolVerifiedAsync(store, "current", Now.AddHours(-2));
        await store.PublishAsync(
            current.RevisionId,
            "publisher",
            Now.AddHours(-1),
            CancellationToken.None);
        var target = await CreateProtocolVerifiedAsync(store, "invalid-next", Now.AddMinutes(-10));
        var startsAt = Now.AddHours(1);
        var rejectActivation = false;
        var validator = new RecordingValidator(at =>
            rejectActivation ? Invalid(at) : Valid(at));
        var clock = new ManualTimeProvider(Now);
        var service = new ContentReleaseSchedulingService(store, validator, clock);
        await service.ScheduleAsync(
            target.RevisionId,
            startsAt,
            startsAt.AddHours(1),
            "scheduler",
            CancellationToken.None);
        rejectActivation = true;
        clock.SetUtcNow(startsAt);

        var resolved = await service.ResolveRequestAsync(CancellationToken.None);

        Assert.Equal(current.RevisionId, resolved.Revision!.RevisionId);
        Assert.Equal(startsAt, resolved.ResolvedAtUtc);
        Assert.Equal(3, validator.Calls.Count);
        Assert.Equal(startsAt, validator.Calls[^1].ValidatedAtUtc);
        Assert.Equal(
            ContentReleaseState.ProtocolVerified,
            (await store.GetAsync(target.RevisionId, CancellationToken.None))!.State);
        Assert.Null((await SingleScheduleAsync((IContentReleaseScheduleStore)store)).ActivatedAtUtc);
    }

    [Fact]
    public async Task SnapshotResolverCanUseSchedulingOrPreserveLegacyResolution()
    {
        var startsAt = Now.AddHours(1);
        var store = new InMemoryContentReleaseStore();
        var current = await CreateProtocolVerifiedAsync(store, "current", Now.AddHours(-2));
        await store.PublishAsync(
            current.RevisionId,
            "publisher",
            Now.AddHours(-1),
            CancellationToken.None);
        var target = await CreateProtocolVerifiedAsync(store, "scheduled", Now.AddMinutes(-10));
        var clock = new ManualTimeProvider(Now);
        var scheduling = new ContentReleaseSchedulingService(store, new RecordingValidator(), clock);
        await scheduling.ScheduleAsync(
            target.RevisionId,
            startsAt,
            startsAt.AddHours(1),
            "scheduler",
            CancellationToken.None);

        var legacyResolver = new ContentReleaseRequestSnapshotResolver(store);
        var legacy = await legacyResolver.ResolveAsync(CancellationToken.None);
        Assert.Equal(current.RevisionId, legacy.Revision!.RevisionId);
        Assert.Null(legacy.ResolvedAtUtc);

        clock.SetUtcNow(startsAt);
        var scheduledResolver = new ContentReleaseRequestSnapshotResolver(
            store,
            scheduling: scheduling);
        var scheduled = await scheduledResolver.ResolveAsync(CancellationToken.None);

        Assert.Equal(target.RevisionId, scheduled.Revision!.RevisionId);
        Assert.Equal(startsAt, scheduled.ResolvedAtUtc);
    }

    [Fact]
    public async Task ScheduledActivityDoesNotRestoreAnOlderNormalShopAfterInterveningPublication()
    {
        var store = new InMemoryContentReleaseStore();
        var current = await CreateProtocolVerifiedAsync(store, "shop-baseline", Now.AddHours(-2),
            ShopReleaseRevisionBundle.Create(Guid.NewGuid(), NormalShopCatalog.ProductLedgerRevision));
        await store.PublishAsync(current.RevisionId, "publisher", Now.AddHours(-1), CancellationToken.None);
        var target = await CreateProtocolVerifiedAsync(store, "scheduled-old-shop", Now.AddMinutes(-20),
            ShopReleaseRevisionBundle.Create(Guid.NewGuid(), NormalShopCatalog.ProductLedgerRevision));
        var schedules = (IContentReleaseScheduleStore)store;
        await ScheduleAsync(schedules, target, Now.AddHours(1), Now.AddHours(2));
        var updated = await CreateProtocolVerifiedAsync(store, "new-normal-shop", Now.AddMinutes(-10),
            ShopReleaseRevisionBundle.Create(Guid.NewGuid(), NormalShopCatalog.ProductLedgerRevisionV3));
        await store.PublishAsync(updated.RevisionId, "publisher", Now.AddMinutes(1), CancellationToken.None);

        await Assert.ThrowsAsync<ContentReleaseScheduleConflictException>(() => schedules.ResolveScheduledAsync(
            () => Now.AddHours(1), SuccessfulResolutionValidation, CancellationToken.None));

        Assert.Equal(updated.RevisionId, (await store.GetPublishedAsync(CancellationToken.None))!.RevisionId);
        Assert.Equal(ContentReleaseState.ProtocolVerified, (await store.GetAsync(target.RevisionId, CancellationToken.None))!.State);
        Assert.Null((await SingleScheduleAsync(schedules)).ActivatedAtUtc);
    }

    [Fact]
    public async Task ActivityOnlyScheduleUsesTheLatestStaticReleaseAtCutover()
    {
        var store = new InMemoryContentReleaseStore();
        var current = await CreateProtocolVerifiedAsync(store, "activity-current", Now.AddHours(-2),
            ShopReleaseRevisionBundle.Create(Guid.NewGuid(), NormalShopCatalog.ProductLedgerRevision));
        await store.PublishAsync(current.RevisionId, "publisher", Now.AddHours(-1), CancellationToken.None);

        var activityShopId = Guid.NewGuid();
        var target = await CreateProtocolVerifiedAsync(store, "activity-target", Now.AddMinutes(-20),
            ShopReleaseRevisionBundle.Create(activityShopId, NormalShopCatalog.ProductLedgerRevision));
        var schedules = (IContentReleaseScheduleStore)store;
        await schedules.ScheduleAsync(
            new ContentReleaseSchedule(
                target.RevisionId,
                Now.AddHours(1),
                Now.AddHours(2),
                Now,
                "scheduler",
                ActivityOnly: true),
            (_, _) => Task.CompletedTask,
            CancellationToken.None);

        var updated = await CreateProtocolVerifiedAsync(store, "static-update", Now.AddMinutes(-10),
            ShopReleaseRevisionBundle.Create(Guid.NewGuid(), NormalShopCatalog.ProductLedgerRevisionV3),
            staticRevision: "2");
        await store.PublishAsync(updated.RevisionId, "publisher", Now.AddMinutes(1), CancellationToken.None);

        var resolved = await schedules.ResolveScheduledAsync(
            () => Now.AddHours(1),
            (_, _, _) => Task.CompletedTask,
            CancellationToken.None);

        Assert.NotEqual(target.RevisionId, resolved.Revision!.RevisionId);
        Assert.Equal(ContentReleaseState.ProtocolVerified,
            (await store.GetAsync(target.RevisionId, CancellationToken.None))!.State);
        Assert.Equal(target.Snapshot,
            (await store.GetAsync(target.RevisionId, CancellationToken.None))!.Snapshot);
        Assert.Equal(resolved.Revision.RevisionId,
            (await SingleScheduleAsync(schedules)).ActivatedRevisionId);
        Assert.Equal(updated.Snapshot.ClientRevision, resolved.Revision.Snapshot.ClientRevision);
        Assert.NotEqual(target.Snapshot.ClientRevision, resolved.Revision.Snapshot.ClientRevision);
        Assert.Equal(updated.Snapshot.MasterRevision, resolved.Revision.Snapshot.MasterRevision);
        Assert.Equal(updated.Snapshot.ResourceRevision, resolved.Revision.Snapshot.ResourceRevision);
        Assert.Equal(updated.Snapshot.TranslationRevision, resolved.Revision.Snapshot.TranslationRevision);
        Assert.Equal(updated.Snapshot.MainlineRevision, resolved.Revision.Snapshot.MainlineRevision);
        Assert.Equal(updated.Snapshot.GachaRevision, resolved.Revision.Snapshot.GachaRevision);
        Assert.Equal(updated.Snapshot.TrainingRevision, resolved.Revision.Snapshot.TrainingRevision);
        Assert.Equal(updated.Snapshot.PlayerGrowthRevision, resolved.Revision.Snapshot.PlayerGrowthRevision);
        Assert.Equal(target.Snapshot.ActivityRevision, resolved.Revision.Snapshot.ActivityRevision);
        Assert.True(ShopReleaseRevisionBundle.TryParse(resolved.Revision.Snapshot.ShopRevision, out var shop));
        Assert.Equal(activityShopId, shop!.EventShopRevisionId);
        Assert.Equal(NormalShopCatalog.ProductLedgerRevisionV3, shop.ProductRevision);
        Assert.True((await schedules.ReadPublishedResolutionAsync(
            () => Now.AddHours(2), CancellationToken.None)).ActivityExpired);
    }

    [Fact]
    public async Task WindowCompletionExpiresActivityButKeepsStaticContentWhenNoSuccessorExists()
    {
        var startsAt = Now.AddHours(1);
        var endsAt = Now.AddHours(2);
        var fixture = await CreateScheduledFixtureAsync(startsAt, endsAt, "completed");
        await fixture.Schedules.ResolveScheduledAsync(() => startsAt, SuccessfulResolutionValidation, CancellationToken.None);
        Assert.True((await fixture.Schedules.ReadPublishedResolutionAsync(
            () => endsAt, CancellationToken.None)).ActivityExpired);
        var validations = 0;
        var resolved = await fixture.Schedules.ResolveScheduledAsync(() => endsAt,
            (_, _, _) => { validations++; return Task.CompletedTask; }, CancellationToken.None);

        Assert.Equal(fixture.Target.RevisionId, resolved.Revision!.RevisionId);
        Assert.True(resolved.ActivityExpired);
        Assert.Equal(ContentReleaseState.Published,
            (await fixture.Store.GetAsync(fixture.Target.RevisionId, CancellationToken.None))!.State);
        Assert.Equal(ContentReleaseScheduleState.Expired,
            (await SingleScheduleAsync(fixture.Schedules)).StateAt(endsAt));
        Assert.Equal(0, validations);
        Assert.True((await fixture.Schedules.ResolveScheduledAsync(
            () => endsAt.AddHours(1), SuccessfulResolutionValidation, CancellationToken.None)).ActivityExpired);
        var missed = new ContentReleaseSchedule(Guid.NewGuid(), startsAt, endsAt, Now, "scheduler");
        Assert.Equal(ContentReleaseScheduleState.Missed, missed.StateAt(endsAt));
        Assert.Equal(ContentReleaseScheduleState.Pending, missed.StateAt(Now));
        Assert.Equal(ContentReleaseScheduleState.Due, missed.StateAt(startsAt));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WindowCompletionActivatesPreparedSuccessorWithoutServingExpiredActivity(bool activityOnly)
    {
        var firstStarts = Now.AddHours(1);
        var firstEnds = Now.AddHours(2);
        var store = new InMemoryContentReleaseStore();
        var current = await CreateProtocolVerifiedAsync(store, "current-successor", Now.AddHours(-2));
        await store.PublishAsync(current.RevisionId, "publisher", Now.AddHours(-1), CancellationToken.None);
        var first = await CreateProtocolVerifiedAsync(store, "first-successor", Now.AddMinutes(-20));
        var second = await CreateProtocolVerifiedAsync(store, "second-successor", Now.AddMinutes(-10));
        var schedules = (IContentReleaseScheduleStore)store;
        await ScheduleAsync(schedules, first, firstStarts, firstEnds, activityOnly);
        await ScheduleAsync(schedules, second, firstEnds, firstEnds.AddHours(1), activityOnly);

        var firstActive = (await schedules.ResolveScheduledAsync(
            () => firstStarts, SuccessfulResolutionValidation, CancellationToken.None)).Revision!;
        Assert.Equal(firstActive.RevisionId, (await schedules.ResolveScheduledAsync(
            () => firstEnds.AddSeconds(-1), SuccessfulResolutionValidation, CancellationToken.None)).Revision!.RevisionId);
        var resolved = await schedules.ResolveScheduledAsync(() => firstEnds, SuccessfulResolutionValidation, CancellationToken.None);

        var secondSchedule = (await schedules.ListSchedulesAsync(CancellationToken.None))
            .Single(schedule => schedule.RevisionId == second.RevisionId);
        Assert.Equal(secondSchedule.ActivatedRevisionId, resolved.Revision!.RevisionId);
        Assert.False(resolved.ActivityExpired);
        Assert.Equal(ContentReleaseState.Retired,
            (await store.GetAsync(firstActive.RevisionId, CancellationToken.None))!.State);
        Assert.Equal(ContentReleaseState.Published,
            (await store.GetAsync(resolved.Revision.RevisionId, CancellationToken.None))!.State);
        Assert.Equal(resolved.Revision.RevisionId, (await schedules.ResolveScheduledAsync(
            () => firstEnds.AddSeconds(1), SuccessfulResolutionValidation, CancellationToken.None)).Revision!.RevisionId);
    }

    private static async Task<ScheduledFixture> CreateScheduledFixtureAsync(
        DateTimeOffset startsAt,
        DateTimeOffset endsAt,
        string suffix)
    {
        var store = new InMemoryContentReleaseStore();
        var current = await CreateProtocolVerifiedAsync(store, $"current-{suffix}", Now.AddHours(-2));
        await store.PublishAsync(
            current.RevisionId,
            "publisher",
            Now.AddHours(-1),
            CancellationToken.None);
        var target = await CreateProtocolVerifiedAsync(store, $"target-{suffix}", Now.AddMinutes(-10));
        var schedules = (IContentReleaseScheduleStore)store;
        await ScheduleAsync(schedules, target, startsAt, endsAt);
        return new ScheduledFixture(store, schedules, current, target);
    }

    private static async Task<ContentReleaseSchedule> ScheduleAsync(
        IContentReleaseScheduleStore schedules,
        ContentReleaseRevision revision,
        DateTimeOffset startsAt,
        DateTimeOffset endsAt,
        bool activityOnly = false) =>
        await schedules.ScheduleAsync(
            new ContentReleaseSchedule(
                revision.RevisionId,
                startsAt,
                endsAt,
                Now,
                "scheduler",
                ActivityOnly: activityOnly),
            (_, _) => Task.CompletedTask,
            CancellationToken.None);

    private static async Task<ContentReleaseSchedule> SingleScheduleAsync(
        IContentReleaseScheduleStore schedules) =>
        Assert.Single(await schedules.ListSchedulesAsync(CancellationToken.None));

    private static Task SuccessfulResolutionValidation(
        ContentReleaseRevision revision,
        DateTimeOffset validatedAtUtc,
        CancellationToken cancellationToken) => Task.CompletedTask;

    private static async Task<ContentReleaseRevision> CreateProtocolVerifiedAsync(
        IContentReleaseStore store,
        string releaseId,
        DateTimeOffset createdAtUtc, string? shopRevision = null, string staticRevision = "1")
    {
        var draft = await store.CreateDraftAsync(
            Snapshot(releaseId, shopRevision, staticRevision),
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
        string releaseId, string? shopRevision = null, string staticRevision = "1") => new(
        releaseId,
        "client-" + staticRevision,
        "master-" + staticRevision,
        "resource-" + staticRevision,
        "translation-" + staticRevision,
        "mainline-" + staticRevision,
        "activity-" + releaseId,
        "gacha-" + staticRevision,
        shopRevision ?? "shop-1",
        "mission-1",
        "reward-1",
        "training-" + staticRevision,
        "growth-" + staticRevision);

    private static ContentReleaseReferenceValidation Valid(DateTimeOffset at) => new(at, []);

    [Fact]
    public async Task InvalidDueScheduleDoesNotRepeatedlyValidateForEveryProtocolRequest()
    {
        var startsAt = Now.AddHours(1);
        var fixture = await CreateScheduledFixtureAsync(startsAt, Now.AddHours(2), "throttled");
        var clock = new ManualTimeProvider(startsAt);
        var valid = false;
        var validator = new RecordingValidator(at => valid ? Valid(at) : Invalid(at));
        var service = new ContentReleaseSchedulingService(fixture.Store, validator, clock);

        var requests = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ =>
            service.ResolveRequestAsync(CancellationToken.None)));

        Assert.Single(validator.Calls);
        Assert.All(requests, result => Assert.Equal(fixture.Current.RevisionId, result.Revision!.RevisionId));
        Assert.Null((await SingleScheduleAsync(fixture.Schedules)).ActivatedAtUtc);
        valid = true;
        clock.SetUtcNow(startsAt.AddMinutes(1));
        var retried = await service.ResolveRequestAsync(CancellationToken.None);
        Assert.Equal(fixture.Target.RevisionId, retried.Revision!.RevisionId);
        Assert.Equal(2, validator.Calls.Count);
    }

    private static ContentReleaseReferenceValidation Invalid(DateTimeOffset at) => new(
        at,
        [new ContentReleaseReferenceIssue(
            "activity_revision",
            "not_publishable",
            "expected",
            "actual")]);

    private sealed record ScheduledFixture(
        InMemoryContentReleaseStore Store,
        IContentReleaseScheduleStore Schedules,
        ContentReleaseRevision Current,
        ContentReleaseRevision Target);

    private sealed class ManualTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        private DateTimeOffset current = utcNow;

        public override DateTimeOffset GetUtcNow() => current;

        public void SetUtcNow(DateTimeOffset value) => current = value;
    }

    private sealed class RecordingValidator(
        Func<DateTimeOffset, ContentReleaseReferenceValidation>? validate = null)
        : IContentReleaseReferenceValidator
    {
        private readonly object gate = new();
        private readonly List<ValidationCall> calls = [];

        public IReadOnlyList<ValidationCall> Calls
        {
            get
            {
                lock (gate) return calls.ToArray();
            }
        }

        public Task<ContentReleaseReferenceValidation> ValidateAsync(
            ContentReleaseSnapshot snapshot,
            DateTimeOffset validatedAtUtc,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (gate) calls.Add(new ValidationCall(snapshot.ReleaseId, validatedAtUtc));
            return Task.FromResult(validate?.Invoke(validatedAtUtc) ?? Valid(validatedAtUtc));
        }
    }

    public sealed record ValidationCall(string ReleaseId, DateTimeOffset ValidatedAtUtc);
}
