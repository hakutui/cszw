using System.Text.Json.Nodes;
using LostFlag.Server.Storage;
using Microsoft.Extensions.Configuration;
using Npgsql;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class PostgresContentReleaseOutboxStoreTests
{
    private static readonly DateTimeOffset Now = new(2026, 8, 27, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task MigrationsInitializeBothStoresAndPublishLifecycleWritesTransactionalOutboxJobs()
    {
        await using var scope = await PostgresContentReleaseOutboxScope.CreateAsync();
        var first = await CreateProtocolVerifiedAsync(scope.ContentStore, "release-a", Now);

        await Assert.ThrowsAsync<ContentReleaseInvalidStateTransitionException>(() =>
            scope.ContentStore.AdvanceAsync(
                first.RevisionId,
                ContentReleaseState.ProtocolVerified,
                "operator",
                Now.AddMinutes(4),
                null,
                new ContentReleaseEvidence("protocol/too-early", Now.AddMinutes(4)),
                CancellationToken.None));

        var firstPublishedAt = Now.AddMinutes(5);
        var firstPublished = await scope.ContentStore.PublishAsync(
            first.RevisionId,
            "publisher",
            firstPublishedAt,
            CancellationToken.None);
        var second = await CreateProtocolVerifiedAsync(scope.ContentStore, "release-b", Now.AddMinutes(6));
        var replacementAt = Now.AddMinutes(11);
        var secondPublished = await scope.ContentStore.PublishAsync(
            second.RevisionId,
            "publisher",
            replacementAt,
            CancellationToken.None);

        var retiredFirst = await scope.ContentStore.GetAsync(first.RevisionId, CancellationToken.None);
        var current = await scope.ContentStore.GetPublishedAsync(CancellationToken.None);
        Assert.Equal(ContentReleaseState.Published, firstPublished.State);
        Assert.Equal(ContentReleaseState.Retired, retiredFirst!.State);
        Assert.Equal(replacementAt, retiredFirst.RetiredAtUtc);
        Assert.Equal(secondPublished.RevisionId, current!.RevisionId);

        var lifecycleJobs = await scope.ReadJobsAsync(CancellationToken.None);
        var expectedLifecycleJobs = new[]
            {
                (first.RevisionId, ContentReleaseJobTypes.Published),
                (first.RevisionId, ContentReleaseJobTypes.Retired),
                (second.RevisionId, ContentReleaseJobTypes.Published)
            }
            .OrderBy(item => item.Item1)
            .ThenBy(item => item.Item2, StringComparer.Ordinal);
        Assert.Equal(
            expectedLifecycleJobs,
            lifecycleJobs
                .Select(job => (Guid.Parse(job.AggregateId), job.JobType))
                .OrderBy(item => item.Item1)
                .ThenBy(item => item.JobType, StringComparer.Ordinal));

        await Assert.ThrowsAsync<ContentReleaseIdConflictException>(() =>
            scope.ContentStore.CreateRollbackDraftAsync(
                first.RevisionId,
                first.Snapshot.ReleaseId,
                "rollback-operator",
                replacementAt.AddMinutes(1),
                CancellationToken.None));
        var rollback = await scope.ContentStore.CreateRollbackDraftAsync(
            first.RevisionId,
            "release-a-rollback",
            "rollback-operator",
            replacementAt.AddMinutes(1),
            CancellationToken.None);
        Assert.NotEqual(first.RevisionId, rollback.RevisionId);
        Assert.Equal(first.RevisionId, rollback.BasedOnRevisionId);
        Assert.Equal("release-a-rollback", rollback.Snapshot.ReleaseId);
        Assert.Equal(ContentReleaseState.Draft, rollback.State);
    }

    [Fact]
    public async Task OutboxReplaysConflictsLeasesConcurrentlyRetriesAndEventuallyDies()
    {
        await using var scope = await PostgresContentReleaseOutboxScope.CreateAsync();
        var replayAvailableAt = Now.AddHours(1);
        var replayRequest = Request(
            "replay-key",
            availableAtUtc: replayAvailableAt,
            createdAtUtc: Now,
            payload: new JsonObject { ["id"] = 7, ["nested"] = new JsonObject { ["value"] = "v1" } });
        var first = await scope.OutboxStore.EnqueueAsync(replayRequest, CancellationToken.None);
        var replay = await scope.OutboxStore.EnqueueAsync(
            Request(
                "replay-key",
                availableAtUtc: replayAvailableAt,
                createdAtUtc: Now,
                payload: new JsonObject { ["nested"] = new JsonObject { ["value"] = "v1" }, ["id"] = 7 }),
            CancellationToken.None);
        Assert.Equal(first.JobId, replay.JobId);
        await Assert.ThrowsAsync<OutboxJobConflictException>(() => scope.OutboxStore.EnqueueAsync(
            Request("replay-key", maxAttempts: 2),
            CancellationToken.None));

        var rebuiltStore = new PostgresOutboxJobStore(scope.Configuration);
        await rebuiltStore.InitializeAsync(CancellationToken.None);
        var rebuiltReplay = await rebuiltStore.EnqueueAsync(replayRequest, CancellationToken.None);
        Assert.Equal(first.JobId, rebuiltReplay.JobId);

        var concurrentJob = await scope.OutboxStore.EnqueueAsync(
            Request("concurrent-lease", availableAtUtc: Now.AddMinutes(1), createdAtUtc: Now),
            CancellationToken.None);
        var concurrentStore = new PostgresOutboxJobStore(scope.Configuration);
        var leases = await Task.WhenAll(
            scope.OutboxStore.LeaseDueAsync(
                "worker-a",
                ["publish"],
                Now.AddMinutes(1),
                TimeSpan.FromMinutes(1),
                1,
                CancellationToken.None),
            concurrentStore.LeaseDueAsync(
                "worker-b",
                ["publish"],
                Now.AddMinutes(1),
                TimeSpan.FromMinutes(1),
                1,
                CancellationToken.None));
        var leased = Assert.Single(leases.SelectMany(items => items));
        Assert.Equal(concurrentJob.JobId, leased.JobId);
        Assert.Contains(leased.LeaseOwner, new[] { "worker-a", "worker-b" });
        var completed = await scope.OutboxStore.CompleteAsync(
            concurrentJob.JobId,
            leased.LeaseOwner!,
            leased.LeaseToken!.Value,
            Now.AddMinutes(1),
            CancellationToken.None);
        Assert.Equal(OutboxJobState.Completed, completed!.JobState);

        var retryJob = await scope.OutboxStore.EnqueueAsync(
            Request("retry-to-dead", availableAtUtc: Now.AddMinutes(2), createdAtUtc: Now, maxAttempts: 2),
            CancellationToken.None);
        var firstLease = Assert.Single(await scope.OutboxStore.LeaseDueAsync(
            "retry-worker",
            ["publish"],
            Now.AddMinutes(2),
            TimeSpan.FromMinutes(1),
            1,
            CancellationToken.None));
        Assert.Equal(retryJob.JobId, firstLease.JobId);
        var retryAt = Now.AddMinutes(3);
        var pending = await scope.OutboxStore.FailAsync(
            retryJob.JobId,
            "retry-worker",
            firstLease.LeaseToken!.Value,
            Now.AddMinutes(2),
            retryAt,
            "first failure",
            CancellationToken.None);
        Assert.Equal(OutboxJobState.Pending, pending!.JobState);
        Assert.Equal(1, pending.AttemptCount);

        var secondLease = Assert.Single(await rebuiltStore.LeaseDueAsync(
            "retry-worker",
            ["publish"],
            retryAt,
            TimeSpan.FromMinutes(1),
            1,
            CancellationToken.None));
        Assert.Equal(retryJob.JobId, secondLease.JobId);
        var dead = await rebuiltStore.FailAsync(
            retryJob.JobId,
            "retry-worker",
            secondLease.LeaseToken!.Value,
            retryAt,
            retryAt.AddMinutes(1),
            "second failure",
            CancellationToken.None);
        Assert.Equal(OutboxJobState.Dead, dead!.JobState);
        Assert.Equal(2, dead.AttemptCount);
        Assert.Equal(retryAt, dead.DeadAtUtc);
        Assert.Equal("second failure", dead.LastError);
    }

    [Fact]
    public async Task DirectPublishedInsertIsRejectedAndLeavesNoReleaseRow()
    {
        await using var scope = await PostgresContentReleaseOutboxScope.CreateAsync();
        const string releaseId = "direct-published-insert";

        var rejected = await Assert.ThrowsAsync<PostgresException>(() =>
            scope.InsertPublishedRevisionAsync(releaseId, CancellationToken.None));

        Assert.Contains("must be inserted as drafts", rejected.MessageText, StringComparison.Ordinal);
        Assert.False(await scope.ReleaseExistsAsync(releaseId, CancellationToken.None));
    }

    [Fact]
    public async Task DirectRollbackInsertMustCopyItsReleasedSourceSnapshot()
    {
        await using var scope = await PostgresContentReleaseOutboxScope.CreateAsync();
        var source = await CreateProtocolVerifiedAsync(scope.ContentStore, "rollback-source", Now);
        await scope.ContentStore.PublishAsync(
            source.RevisionId,
            "publisher",
            Now.AddMinutes(5),
            CancellationToken.None);
        const string forgedReleaseId = "forged-rollback";

        var rejected = await Assert.ThrowsAsync<PostgresException>(() =>
            scope.InsertRollbackDraftAsync(
                source.RevisionId,
                forgedReleaseId,
                "different-client",
                CancellationToken.None));

        Assert.Contains("must copy a published or retired snapshot", rejected.MessageText, StringComparison.Ordinal);
        Assert.False(await scope.ReleaseExistsAsync(forgedReleaseId, CancellationToken.None));
    }

    [Fact]
    public async Task DirectRetirementCannotRewriteTheOriginalPublicationTime()
    {
        await using var scope = await PostgresContentReleaseOutboxScope.CreateAsync();
        var source = await CreateProtocolVerifiedAsync(scope.ContentStore, "publication-time", Now);
        var publishedAt = Now.AddMinutes(5);
        await scope.ContentStore.PublishAsync(
            source.RevisionId,
            "publisher",
            publishedAt,
            CancellationToken.None);

        var rejected = await Assert.ThrowsAsync<PostgresException>(() =>
            scope.RetireWithRewrittenPublicationTimeAsync(
                source.RevisionId,
                publishedAt.AddMinutes(-1),
                publishedAt.AddMinutes(1),
                CancellationToken.None));

        Assert.Contains("published time is immutable", rejected.MessageText, StringComparison.Ordinal);
        var persisted = await scope.ContentStore.GetAsync(source.RevisionId, CancellationToken.None);
        Assert.Equal(ContentReleaseState.Published, persisted!.State);
        Assert.Equal(publishedAt, persisted.PublishedAtUtc);
        Assert.Null(persisted.RetiredAtUtc);
    }

    [Fact]
    public async Task DirectPendingToCompletedOutboxTransitionIsRejected()
    {
        await using var scope = await PostgresContentReleaseOutboxScope.CreateAsync();
        var pending = await scope.OutboxStore.EnqueueAsync(
            Request("direct-completion"),
            CancellationToken.None);

        var rejected = await Assert.ThrowsAsync<PostgresException>(() =>
            scope.CompletePendingJobDirectlyAsync(
                pending.JobId,
                Now.AddMinutes(1),
                CancellationToken.None));

        Assert.Contains("invalid outbox job state transition", rejected.MessageText, StringComparison.Ordinal);
        var persisted = Assert.Single(
            await scope.ReadJobsAsync(CancellationToken.None),
            job => job.JobId == pending.JobId);
        Assert.Equal(OutboxJobState.Pending, persisted.JobState);
        Assert.Equal(0, persisted.AttemptCount);
        Assert.Null(persisted.CompletedAtUtc);
    }

    [Fact]
    public async Task PublicationFailureRollsBackContentAndItsLifecycleOutboxWrites()
    {
        await using var scope = await PostgresContentReleaseOutboxScope.CreateAsync();
        var first = await CreateProtocolVerifiedAsync(scope.ContentStore, "release-a", Now);
        await scope.ContentStore.PublishAsync(
            first.RevisionId,
            "publisher",
            Now.AddMinutes(5),
            CancellationToken.None);
        var second = await CreateProtocolVerifiedAsync(scope.ContentStore, "release-b", Now.AddMinutes(6));

        await scope.OutboxStore.EnqueueAsync(
            Request(
                LifecycleJobKey(second.RevisionId, ContentReleaseState.Published),
                jobType: "conflicting-type",
                aggregateId: second.RevisionId.ToString("D"),
                availableAtUtc: Now.AddMinutes(11),
                createdAtUtc: Now.AddMinutes(11)),
            CancellationToken.None);

        await Assert.ThrowsAsync<OutboxJobConflictException>(() => scope.ContentStore.PublishAsync(
            second.RevisionId,
            "publisher",
            Now.AddMinutes(11),
            CancellationToken.None));

        var reloadedContentStore = new PostgresContentReleaseStore(scope.Configuration);
        await reloadedContentStore.InitializeAsync(CancellationToken.None);
        var persistedFirst = await reloadedContentStore.GetAsync(first.RevisionId, CancellationToken.None);
        var persistedSecond = await reloadedContentStore.GetAsync(second.RevisionId, CancellationToken.None);
        var current = await reloadedContentStore.GetPublishedAsync(CancellationToken.None);
        Assert.Equal(ContentReleaseState.Published, persistedFirst!.State);
        Assert.Equal(ContentReleaseState.ProtocolVerified, persistedSecond!.State);
        Assert.Equal(first.RevisionId, current!.RevisionId);

        var jobs = await scope.ReadJobsAsync(CancellationToken.None);
        Assert.Single(jobs, job => job.JobType == ContentReleaseJobTypes.Published && job.AggregateId == first.RevisionId.ToString("D"));
        Assert.DoesNotContain(jobs, job => job.JobType == ContentReleaseJobTypes.Retired && job.AggregateId == first.RevisionId.ToString("D"));
        Assert.Single(jobs, job => job.JobKey == LifecycleJobKey(second.RevisionId, ContentReleaseState.Published));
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

    private static OutboxJobRequest Request(
        string jobKey,
        string jobType = "publish",
        string aggregateId = "release-1",
        JsonObject? payload = null,
        DateTimeOffset? availableAtUtc = null,
        DateTimeOffset? createdAtUtc = null,
        int maxAttempts = 3) =>
        new(
            jobKey,
            jobType,
            "content_release",
            aggregateId,
            payload ?? new JsonObject { ["job_key"] = jobKey },
            availableAtUtc ?? Now,
            maxAttempts,
            createdAtUtc ?? Now);

    private static string LifecycleJobKey(Guid revisionId, ContentReleaseState state) =>
        $"content-release:{revisionId:D}:{state.ToString().ToLowerInvariant()}";

    private sealed class PostgresContentReleaseOutboxScope : IAsyncDisposable
    {
        private readonly string schemaName;
        private readonly string schemaConnectionString;
        private readonly string scopedConnectionString;

        private PostgresContentReleaseOutboxScope(
            string schemaName,
            string schemaConnectionString,
            IConfiguration configuration,
            PostgresContentReleaseStore contentStore,
            PostgresOutboxJobStore outboxStore)
        {
            this.schemaName = schemaName;
            this.schemaConnectionString = schemaConnectionString;
            scopedConnectionString = configuration.GetConnectionString("LostFlag")!;
            Configuration = configuration;
            ContentStore = contentStore;
            OutboxStore = outboxStore;
        }

        public IConfiguration Configuration { get; }

        public PostgresContentReleaseStore ContentStore { get; }

        public PostgresOutboxJobStore OutboxStore { get; }

        public static async Task<PostgresContentReleaseOutboxScope> CreateAsync()
        {
            var schemaConnectionString = PostgresTestEnvironment.RequireConnectionString();
            var schemaName = $"lostflag_content_release_outbox_{Guid.NewGuid():N}";
            try
            {
                await using var connection = new NpgsqlConnection(schemaConnectionString);
                await connection.OpenAsync();
                await using var command = new NpgsqlCommand($"CREATE SCHEMA \"{schemaName}\";", connection);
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
                var contentStore = new PostgresContentReleaseStore(configuration);
                var outboxStore = new PostgresOutboxJobStore(configuration);
                var scope = new PostgresContentReleaseOutboxScope(
                    schemaName,
                    schemaConnectionString,
                    configuration,
                    contentStore,
                    outboxStore);
                await PostgresTestEnvironment.MigrateAsync(configuration, CancellationToken.None);
                await contentStore.InitializeAsync(CancellationToken.None);
                await outboxStore.InitializeAsync(CancellationToken.None);
                return scope;
            }
            catch
            {
                await DropSchemaAsync(schemaConnectionString, schemaName);
                throw;
            }
        }

        public async Task<IReadOnlyList<OutboxJob>> ReadJobsAsync(CancellationToken cancellationToken)
        {
            const string sql =
                """
                SELECT job_id, job_key, job_type, aggregate_type, aggregate_id, payload, job_state,
                       available_at, attempt_count, max_attempts, lease_owner, lease_token, lease_expires_at,
                       completed_at, dead_at, last_error, created_at, updated_at
                FROM outbox_jobs
                ORDER BY created_at, job_id;
                """;
            await using var connection = new NpgsqlConnection(scopedConnectionString);
            await connection.OpenAsync(cancellationToken);
            await using var command = new NpgsqlCommand(sql, connection);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            var jobs = new List<OutboxJob>();
            while (await reader.ReadAsync(cancellationToken))
            {
                jobs.Add(new OutboxJob(
                    reader.GetGuid(0),
                    reader.GetString(1),
                    reader.GetString(2),
                    reader.GetString(3),
                    reader.GetString(4),
                    JsonNode.Parse(reader.GetString(5))!.AsObject(),
                    (OutboxJobState)reader.GetInt32(6),
                    reader.GetFieldValue<DateTimeOffset>(7),
                    reader.GetInt32(8),
                    reader.GetInt32(9),
                    reader.IsDBNull(10) ? null : reader.GetString(10),
                    reader.IsDBNull(11) ? null : reader.GetGuid(11),
                    reader.IsDBNull(12) ? null : reader.GetFieldValue<DateTimeOffset>(12),
                    reader.IsDBNull(13) ? null : reader.GetFieldValue<DateTimeOffset>(13),
                    reader.IsDBNull(14) ? null : reader.GetFieldValue<DateTimeOffset>(14),
                    reader.IsDBNull(15) ? null : reader.GetString(15),
                    reader.GetFieldValue<DateTimeOffset>(16),
                    reader.GetFieldValue<DateTimeOffset>(17)));
            }

            return jobs;
        }

        public async Task InsertPublishedRevisionAsync(
            string releaseId,
            CancellationToken cancellationToken)
        {
            const string sql =
                """
                INSERT INTO content_release_revisions (
                    revision_id, release_id, based_on_revision_id, content_state,
                    client_revision, master_revision, resource_revision, translation_revision,
                    activity_revision, gacha_revision, shop_revision, mission_revision, reward_revision,
                    resource_evidence_reference, resource_evidence_verified_at,
                    protocol_evidence_reference, protocol_evidence_verified_at,
                    created_at, created_by, state_changed_at, state_changed_by, published_at, retired_at)
                VALUES (
                    @revision_id, @release_id, NULL, 40,
                    'client', 'master', 'resource', 'translation',
                    'activity', 'gacha', 'shop', 'mission', 'reward',
                    'resources/direct', @occurred_at,
                    'protocol/direct', @occurred_at,
                    @created_at, 'operator', @occurred_at, 'publisher', @occurred_at, NULL);
                """;
            var createdAt = Now.AddHours(2);
            var occurredAt = createdAt.AddMinutes(1);
            await using var connection = new NpgsqlConnection(scopedConnectionString);
            await connection.OpenAsync(cancellationToken);
            await using var command = new NpgsqlCommand(sql, connection);
            command.Parameters.AddWithValue("revision_id", Guid.NewGuid());
            command.Parameters.AddWithValue("release_id", releaseId);
            command.Parameters.AddWithValue("created_at", createdAt);
            command.Parameters.AddWithValue("occurred_at", occurredAt);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        public async Task InsertRollbackDraftAsync(
            Guid sourceRevisionId,
            string releaseId,
            string clientRevision,
            CancellationToken cancellationToken)
        {
            const string sql =
                """
                INSERT INTO content_release_revisions (
                    revision_id, release_id, based_on_revision_id, content_state,
                    client_revision, master_revision, resource_revision, translation_revision,
                    activity_revision, gacha_revision, shop_revision, mission_revision, reward_revision,
                    resource_evidence_reference, resource_evidence_verified_at,
                    protocol_evidence_reference, protocol_evidence_verified_at,
                    created_at, created_by, state_changed_at, state_changed_by, published_at, retired_at)
                VALUES (
                    @revision_id, @release_id, @source_revision_id, 0,
                    @client_revision, 'master-1', 'resource-1', 'translation-1',
                    'activity-1', 'gacha-1', 'shop-1', 'mission-1', 'reward-1',
                    NULL, NULL, NULL, NULL,
                    @created_at, 'rollback-operator', @created_at, 'rollback-operator', NULL, NULL);
                """;
            await using var connection = new NpgsqlConnection(scopedConnectionString);
            await connection.OpenAsync(cancellationToken);
            await using var command = new NpgsqlCommand(sql, connection);
            command.Parameters.AddWithValue("revision_id", Guid.NewGuid());
            command.Parameters.AddWithValue("release_id", releaseId);
            command.Parameters.AddWithValue("source_revision_id", sourceRevisionId);
            command.Parameters.AddWithValue("client_revision", clientRevision);
            command.Parameters.AddWithValue("created_at", Now.AddMinutes(6));
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        public async Task RetireWithRewrittenPublicationTimeAsync(
            Guid revisionId,
            DateTimeOffset rewrittenPublishedAtUtc,
            DateTimeOffset retiredAtUtc,
            CancellationToken cancellationToken)
        {
            const string sql =
                """
                UPDATE content_release_revisions
                SET content_state = 50,
                    state_changed_at = @retired_at,
                    state_changed_by = 'direct-operator',
                    published_at = @rewritten_published_at,
                    retired_at = @retired_at
                WHERE revision_id = @revision_id;
                """;
            await using var connection = new NpgsqlConnection(scopedConnectionString);
            await connection.OpenAsync(cancellationToken);
            await using var command = new NpgsqlCommand(sql, connection);
            command.Parameters.AddWithValue("revision_id", revisionId);
            command.Parameters.AddWithValue("rewritten_published_at", rewrittenPublishedAtUtc);
            command.Parameters.AddWithValue("retired_at", retiredAtUtc);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        public async Task CompletePendingJobDirectlyAsync(
            Guid jobId,
            DateTimeOffset completedAtUtc,
            CancellationToken cancellationToken)
        {
            const string sql =
                """
                UPDATE outbox_jobs
                SET job_state = 30,
                    attempt_count = 1,
                    completed_at = @completed_at,
                    updated_at = @completed_at
                WHERE job_id = @job_id;
                """;
            await using var connection = new NpgsqlConnection(scopedConnectionString);
            await connection.OpenAsync(cancellationToken);
            await using var command = new NpgsqlCommand(sql, connection);
            command.Parameters.AddWithValue("job_id", jobId);
            command.Parameters.AddWithValue("completed_at", completedAtUtc);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        public async Task<bool> ReleaseExistsAsync(string releaseId, CancellationToken cancellationToken)
        {
            await using var connection = new NpgsqlConnection(scopedConnectionString);
            await connection.OpenAsync(cancellationToken);
            await using var command = new NpgsqlCommand(
                "SELECT EXISTS (SELECT 1 FROM content_release_revisions WHERE release_id = @release_id);",
                connection);
            command.Parameters.AddWithValue("release_id", releaseId);
            return (bool)(await command.ExecuteScalarAsync(cancellationToken))!;
        }

        public async ValueTask DisposeAsync()
        {
            await DropSchemaAsync(schemaConnectionString, schemaName);
        }

        private static async Task DropSchemaAsync(string connectionString, string exactSchemaName)
        {
            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(
                $"DROP SCHEMA IF EXISTS \"{exactSchemaName}\" CASCADE;",
                connection);
            await command.ExecuteNonQueryAsync();
        }
    }
}
