using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Storage;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class OutboxJobStoreTests
{
    private static readonly DateTimeOffset Now = new(2026, 8, 27, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task EnqueueReplaysSameSemanticsAndRejectsConflicts()
    {
        var store = await CreateStoreAsync();
        var payload = new JsonObject { ["id"] = 7, ["nested"] = new JsonObject { ["value"] = "v1" } };
        var first = await store.EnqueueAsync(Request("release:7", payload: payload), CancellationToken.None);
        payload["id"] = 99;

        var replay = await store.EnqueueAsync(
            Request("release:7", payload: new JsonObject
            {
                ["nested"] = new JsonObject { ["value"] = "v1" },
                ["id"] = 7
            }),
            CancellationToken.None);

        Assert.Equal(first.JobId, replay.JobId);
        Assert.Equal(7, replay.Payload["id"]!.GetValue<int>());
        await Assert.ThrowsAsync<OutboxJobConflictException>(() => store.EnqueueAsync(
            Request("release:7", maxAttempts: 2),
            CancellationToken.None));
    }

    [Fact]
    public async Task LeaseDueUsesAvailabilityCreatedAndJobIdOrdering()
    {
        var store = await CreateStoreAsync();
        var earliest = await store.EnqueueAsync(
            Request("earliest", availableAtUtc: Now.AddMinutes(-2), createdAtUtc: Now.AddMinutes(-4)),
            CancellationToken.None);
        var createdFirst = await store.EnqueueAsync(
            Request("created-first", availableAtUtc: Now.AddMinutes(-1), createdAtUtc: Now.AddMinutes(-5)),
            CancellationToken.None);
        var firstTie = await store.EnqueueAsync(
            Request("tie-a", availableAtUtc: Now.AddMinutes(-1), createdAtUtc: Now.AddMinutes(-1)),
            CancellationToken.None);
        var secondTie = await store.EnqueueAsync(
            Request("tie-b", availableAtUtc: Now.AddMinutes(-1), createdAtUtc: Now.AddMinutes(-1)),
            CancellationToken.None);
        await store.EnqueueAsync(
            Request(
                "unregistered",
                jobType: "other",
                availableAtUtc: Now.AddMinutes(-3),
                createdAtUtc: Now.AddMinutes(-3)),
            CancellationToken.None);

        var leased = await store.LeaseDueAsync(
            "worker-a",
            ["publish"],
            Now,
            TimeSpan.FromMinutes(1),
            10,
            CancellationToken.None);

        var expectedTies = new[] { firstTie, secondTie }.OrderBy(job => job.JobId).Select(job => job.JobId);
        Assert.Equal(
            new[] { earliest.JobId, createdFirst.JobId }.Concat(expectedTies),
            leased.Select(job => job.JobId));
        Assert.All(leased, job =>
        {
            Assert.Equal(OutboxJobState.Leased, job.JobState);
            Assert.Equal(1, job.AttemptCount);
            Assert.Equal("worker-a", job.LeaseOwner);
            Assert.NotNull(job.LeaseToken);
        });
    }

    [Fact]
    public async Task ExpiredLeaseIsReclaimedAndOldTokenCannotTransitionJob()
    {
        var store = await CreateStoreAsync();
        var job = await store.EnqueueAsync(Request("expired"), CancellationToken.None);
        var first = Assert.Single(await store.LeaseDueAsync(
            "worker-a", ["publish"], Now, TimeSpan.FromMinutes(1), 1, CancellationToken.None));
        var reclaimAt = Now.AddMinutes(1);
        var second = Assert.Single(await store.LeaseDueAsync(
            "worker-b", ["publish"], reclaimAt, TimeSpan.FromMinutes(1), 1, CancellationToken.None));

        Assert.Equal(job.JobId, second.JobId);
        Assert.Equal(2, second.AttemptCount);
        Assert.NotEqual(first.LeaseToken, second.LeaseToken);
        Assert.Null(await store.CompleteAsync(
            job.JobId, "worker-a", first.LeaseToken!.Value, reclaimAt, CancellationToken.None));
        Assert.Null(await store.FailAsync(
            job.JobId,
            "worker-a",
            first.LeaseToken!.Value,
            reclaimAt,
            reclaimAt.AddMinutes(1),
            "stale",
            CancellationToken.None));

        var completed = await store.CompleteAsync(
            job.JobId, "worker-b", second.LeaseToken!.Value, reclaimAt, CancellationToken.None);
        Assert.NotNull(completed);
        Assert.Equal(OutboxJobState.Completed, completed!.JobState);
        Assert.Empty(await store.LeaseDueAsync(
            "worker-c", ["publish"], reclaimAt.AddHours(1), TimeSpan.FromMinutes(1), 1, CancellationToken.None));
    }

    [Fact]
    public async Task FailedFinalAttemptBecomesDead()
    {
        var store = await CreateStoreAsync();
        var job = await store.EnqueueAsync(Request("dead", maxAttempts: 2), CancellationToken.None);
        var first = Assert.Single(await store.LeaseDueAsync(
            "worker", ["publish"], Now, TimeSpan.FromMinutes(1), 1, CancellationToken.None));
        var retryAt = Now.AddMinutes(1);
        var pending = await store.FailAsync(
            job.JobId, "worker", first.LeaseToken!.Value, Now, retryAt, "first failure", CancellationToken.None);
        Assert.NotNull(pending);
        Assert.Equal(OutboxJobState.Pending, pending!.JobState);
        Assert.Equal(1, pending.AttemptCount);

        var second = Assert.Single(await store.LeaseDueAsync(
            "worker", ["publish"], retryAt, TimeSpan.FromMinutes(1), 1, CancellationToken.None));
        var dead = await store.FailAsync(
            job.JobId,
            "worker",
            second.LeaseToken!.Value,
            retryAt,
            retryAt.AddMinutes(1),
            "second failure",
            CancellationToken.None);

        Assert.NotNull(dead);
        Assert.Equal(OutboxJobState.Dead, dead!.JobState);
        Assert.Equal(retryAt, dead.DeadAtUtc);
        Assert.Equal("second failure", dead.LastError);
        Assert.Empty(await store.LeaseDueAsync(
            "worker", ["publish"], retryAt.AddHours(1), TimeSpan.FromMinutes(1), 1, CancellationToken.None));
    }

    [Fact]
    public async Task ExpiredFinalLeaseBecomesDeadInsteadOfBeingReclaimed()
    {
        var store = await CreateStoreAsync();
        await store.EnqueueAsync(Request("expired-final", maxAttempts: 1), CancellationToken.None);
        await store.LeaseDueAsync(
            "worker-a",
            ["publish"],
            Now,
            TimeSpan.FromMinutes(1),
            1,
            CancellationToken.None);

        Assert.Empty(await store.LeaseDueAsync(
            "worker-b",
            ["publish"],
            Now.AddMinutes(1),
            TimeSpan.FromMinutes(1),
            1,
            CancellationToken.None));
    }

    [Fact]
    public async Task RejectsNonUtcInvalidLengthsAndInvalidPositiveBounds()
    {
        await Assert.ThrowsAsync<ArgumentException>(() => Task.FromResult(Request(" ")));
        await Assert.ThrowsAsync<ArgumentException>(() => Task.FromResult(new OutboxJobRequest(
            "default-time",
            "publish",
            "content_release",
            "release-1",
            new JsonObject(),
            default,
            3,
            default)));
        await Assert.ThrowsAsync<ArgumentException>(() => Task.FromResult(Request(
            "utc",
            availableAtUtc: new DateTimeOffset(2026, 8, 27, 20, 0, 0, TimeSpan.FromHours(8)))));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => Task.FromResult(Request("attempts", maxAttempts: 101)));

        var store = await CreateStoreAsync();
        await store.EnqueueAsync(Request("bounds"), CancellationToken.None);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => store.LeaseDueAsync(
            "worker", ["publish"], Now, TimeSpan.Zero, 1, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => store.LeaseDueAsync(
            "worker", ["publish"], Now, TimeSpan.FromMinutes(1), 0, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() => store.LeaseDueAsync(
            "worker", ["publish"], Now.ToOffset(TimeSpan.FromHours(8)), TimeSpan.FromMinutes(1), 1, CancellationToken.None));
    }

    [Fact]
    public async Task DispatcherOnlyLeasesRegisteredTypesAndCompletesSuccessfulJobs()
    {
        var store = await CreateStoreAsync();
        var handled = await store.EnqueueAsync(Request("handled", jobType: "publish"), CancellationToken.None);
        var unsupported = await store.EnqueueAsync(Request("unsupported", jobType: "other"), CancellationToken.None);
        var handler = new RecordingHandler("publish");
        var dispatcher = new OutboxJobDispatcher(store, [handler], new ManualTimeProvider(Now));

        var result = await dispatcher.DispatchOnceAsync(
            "dispatcher", Now, TimeSpan.FromMinutes(1), 10, CancellationToken.None);

        Assert.Equal(new OutboxDispatchResult(1, 1, 0), result);
        Assert.Equal([handled.JobId], handler.HandledJobIds);
        var unsupportedLease = Assert.Single(await store.LeaseDueAsync(
            "worker", ["other"], Now, TimeSpan.FromMinutes(1), 1, CancellationToken.None));
        Assert.Equal(unsupported.JobId, unsupportedLease.JobId);
    }

    [Fact]
    public async Task DispatcherWithoutHandlersRemainsExplicitlyInactive()
    {
        var store = await CreateStoreAsync();
        await store.EnqueueAsync(Request("pending-without-handler"), CancellationToken.None);
        var dispatcher = new OutboxJobDispatcher(store, [], new ManualTimeProvider(Now));

        Assert.False(dispatcher.HasHandlers);
        Assert.Equal(
            new OutboxDispatchResult(0, 0, 0),
            await dispatcher.DispatchOnceAsync(
                "dispatcher",
                Now,
                TimeSpan.FromMinutes(1),
                1,
                CancellationToken.None));
    }

    [Fact]
    public async Task DispatcherFailsOrdinaryExceptionsWithDeterministicRetry()
    {
        var store = await CreateStoreAsync();
        var job = await store.EnqueueAsync(Request("retry"), CancellationToken.None);
        var dispatcher = new OutboxJobDispatcher(
            store,
            [new ThrowingHandler("publish")],
            new ManualTimeProvider(Now));

        var result = await dispatcher.DispatchOnceAsync(
            "dispatcher", Now, TimeSpan.FromMinutes(1), 1, CancellationToken.None);

        Assert.Equal(new OutboxDispatchResult(1, 0, 1), result);
        Assert.Empty(await store.LeaseDueAsync(
            "worker", ["publish"], Now.AddMilliseconds(999), TimeSpan.FromMinutes(1), 1, CancellationToken.None));
        var retry = Assert.Single(await store.LeaseDueAsync(
            "worker", ["publish"], Now.AddSeconds(1), TimeSpan.FromMinutes(1), 1, CancellationToken.None));
        Assert.Equal(job.JobId, retry.JobId);
        Assert.Equal(2, retry.AttemptCount);
    }

    [Fact]
    public async Task DispatcherDoesNotConfirmWhenCancellationIsRequested()
    {
        var store = await CreateStoreAsync();
        var job = await store.EnqueueAsync(Request("cancel"), CancellationToken.None);
        using var cancellation = new CancellationTokenSource();
        var dispatcher = new OutboxJobDispatcher(
            store,
            [new CancellingHandler("publish", cancellation)],
            new ManualTimeProvider(Now));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => dispatcher.DispatchOnceAsync(
            "dispatcher", Now, TimeSpan.FromMinutes(1), 1, cancellation.Token));

        var reclaimed = Assert.Single(await store.LeaseDueAsync(
            "worker", ["publish"], Now.AddMinutes(1), TimeSpan.FromMinutes(1), 1, CancellationToken.None));
        Assert.Equal(job.JobId, reclaimed.JobId);
        Assert.Equal(2, reclaimed.AttemptCount);
    }

    [Fact]
    public async Task DispatcherCannotCompleteAfterItsLeaseExpires()
    {
        var store = await CreateStoreAsync();
        var job = await store.EnqueueAsync(Request("slow-handler"), CancellationToken.None);
        var clock = new ManualTimeProvider(Now);
        var dispatcher = new OutboxJobDispatcher(
            store,
            [new AdvancingHandler("publish", clock, TimeSpan.FromMinutes(2))],
            clock);

        var result = await dispatcher.DispatchOnceAsync(
            "dispatcher",
            Now,
            TimeSpan.FromMinutes(1),
            1,
            CancellationToken.None);

        Assert.Equal(new OutboxDispatchResult(1, 0, 0), result);
        var reclaimed = Assert.Single(await store.LeaseDueAsync(
            "worker",
            ["publish"],
            clock.GetUtcNow(),
            TimeSpan.FromMinutes(1),
            1,
            CancellationToken.None));
        Assert.Equal(job.JobId, reclaimed.JobId);
        Assert.Equal(2, reclaimed.AttemptCount);
    }

    private static async Task<InMemoryOutboxJobStore> CreateStoreAsync()
    {
        var store = new InMemoryOutboxJobStore();
        await store.InitializeAsync(CancellationToken.None);
        return store;
    }

    private static OutboxJobRequest Request(
        string key,
        string jobType = "publish",
        JsonObject? payload = null,
        DateTimeOffset? availableAtUtc = null,
        DateTimeOffset? createdAtUtc = null,
        int maxAttempts = 3) =>
        new(
            key,
            jobType,
            "content_release",
            "release-1",
            payload ?? new JsonObject { ["key"] = key },
            availableAtUtc ?? Now,
            maxAttempts,
            createdAtUtc ?? Now);

    private sealed class RecordingHandler(string jobType) : IOutboxJobHandler
    {
        public string JobType { get; } = jobType;

        public List<Guid> HandledJobIds { get; } = [];

        public Task HandleAsync(OutboxJob job, CancellationToken cancellationToken)
        {
            HandledJobIds.Add(job.JobId);
            return Task.CompletedTask;
        }
    }

    private sealed class ThrowingHandler(string jobType) : IOutboxJobHandler
    {
        public string JobType { get; } = jobType;

        public Task HandleAsync(OutboxJob job, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("expected failure");
    }

    private sealed class CancellingHandler(
        string jobType,
        CancellationTokenSource cancellation) : IOutboxJobHandler
    {
        public string JobType { get; } = jobType;

        public Task HandleAsync(OutboxJob job, CancellationToken cancellationToken)
        {
            cancellation.Cancel();
            return Task.CompletedTask;
        }
    }

    private sealed class AdvancingHandler(
        string jobType,
        ManualTimeProvider clock,
        TimeSpan elapsed) : IOutboxJobHandler
    {
        public string JobType { get; } = jobType;

        public Task HandleAsync(OutboxJob job, CancellationToken cancellationToken)
        {
            clock.Advance(elapsed);
            return Task.CompletedTask;
        }
    }

    private sealed class ManualTimeProvider(DateTimeOffset nowUtc) : TimeProvider
    {
        private DateTimeOffset current = nowUtc;

        public override DateTimeOffset GetUtcNow() => current;

        public void Advance(TimeSpan elapsed) => current = current.Add(elapsed);
    }
}
