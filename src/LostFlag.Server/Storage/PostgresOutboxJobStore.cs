using System.Text.Json.Nodes;
using Npgsql;
using NpgsqlTypes;

namespace LostFlag.Server.Storage;

public sealed class PostgresOutboxJobStore(IConfiguration configuration) : IOutboxJobStore
{
    private const string JobColumns =
        "job_id, job_key, job_type, aggregate_type, aggregate_id, payload, job_state, " +
        "available_at, attempt_count, max_attempts, lease_owner, lease_token, lease_expires_at, " +
        "completed_at, dead_at, last_error, created_at, updated_at";

    private readonly string connectionString =
        configuration.GetConnectionString("LostFlag")
        ?? throw new InvalidOperationException("ConnectionStrings:LostFlag is required.");

    public string ProviderName => "Postgres";

    public async Task InitializeAsync(CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            $"SELECT {JobColumns} FROM outbox_jobs LIMIT 0;",
            connection);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<OutboxJob> EnqueueAsync(
        OutboxJobRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var job = await EnqueueInTransactionAsync(
            connection,
            transaction,
            request,
            cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return job;
    }

    internal static async Task<OutboxJob> EnqueueInTransactionAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        OutboxJobRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(transaction);
        ArgumentNullException.ThrowIfNull(request);
        var candidate = request.Copy();
        const string sql =
            """
            INSERT INTO outbox_jobs (
                job_id, job_key, job_type, aggregate_type, aggregate_id, payload,
                job_state, available_at, attempt_count, max_attempts,
                lease_owner, lease_token, lease_expires_at,
                completed_at, dead_at, last_error, created_at, updated_at)
            VALUES (
                @job_id, @job_key, @job_type, @aggregate_type, @aggregate_id, @payload,
                10, @available_at, 0, @max_attempts,
                NULL, NULL, NULL, NULL, NULL, NULL, @created_at, @created_at)
            ON CONFLICT (job_key) DO NOTHING
            RETURNING job_id, job_key, job_type, aggregate_type, aggregate_id, payload, job_state,
                      available_at, attempt_count, max_attempts, lease_owner, lease_token,
                      lease_expires_at, completed_at, dead_at, last_error, created_at, updated_at;
            """;
        await using (var command = new NpgsqlCommand(sql, connection, transaction))
        {
            AddRequestParameters(command, candidate, Guid.NewGuid());
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken))
            {
                return ReadJob(reader);
            }
        }

        var existing = await ReadByKeyAsync(
            connection,
            transaction,
            candidate.JobKey,
            cancellationToken) ?? throw new InvalidOperationException(
            "An outbox job conflict was reported but the existing row could not be read.");
        if (!HasSameSemantics(existing, candidate))
        {
            throw new OutboxJobConflictException(candidate.JobKey);
        }

        return existing;
    }

    public async Task<IReadOnlyList<OutboxJob>> LeaseDueAsync(
        string workerId,
        IReadOnlyCollection<string> supportedTypes,
        DateTimeOffset nowUtc,
        TimeSpan leaseDuration,
        int batchSize,
        CancellationToken cancellationToken)
    {
        var normalizedWorkerId = OutboxJobValidation.RequiredText(
            workerId,
            nameof(workerId),
            OutboxJobLimits.MaxWorkerIdLength);
        ArgumentNullException.ThrowIfNull(supportedTypes);
        var normalizedTypes = supportedTypes
            .Select(type => OutboxJobValidation.RequiredText(
                type,
                nameof(supportedTypes),
                OutboxJobLimits.MaxJobTypeLength))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        nowUtc = OutboxJobValidation.Utc(nowUtc, nameof(nowUtc));
        leaseDuration = OutboxJobValidation.LeaseDuration(leaseDuration);
        batchSize = OutboxJobValidation.BatchSize(batchSize);
        if (normalizedTypes.Length == 0)
        {
            return [];
        }

        var leaseExpiresAtUtc = nowUtc.Add(leaseDuration);
        var leaseToken = Guid.NewGuid();
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await ExpireFinalAttemptsAsync(connection, transaction, nowUtc, cancellationToken);
        const string sql =
            """
            WITH due AS (
                SELECT job_id
                FROM outbox_jobs
                WHERE job_type = ANY(@supported_types)
                  AND available_at <= @now
                  AND attempt_count < max_attempts
                  AND (
                      job_state = 10 OR
                      (job_state = 20 AND lease_expires_at <= @now))
                ORDER BY available_at, created_at, job_id
                FOR UPDATE SKIP LOCKED
                LIMIT @batch_size)
            UPDATE outbox_jobs AS job
            SET job_state = 20,
                attempt_count = job.attempt_count + 1,
                lease_owner = @lease_owner,
                lease_token = @lease_token,
                lease_expires_at = @lease_expires_at,
                updated_at = @now
            FROM due
            WHERE job.job_id = due.job_id
            RETURNING job.job_id, job.job_key, job.job_type, job.aggregate_type,
                      job.aggregate_id, job.payload, job.job_state, job.available_at,
                      job.attempt_count, job.max_attempts, job.lease_owner,
                      job.lease_token, job.lease_expires_at, job.completed_at,
                      job.dead_at, job.last_error, job.created_at, job.updated_at;
            """;
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.Add("supported_types", NpgsqlDbType.Array | NpgsqlDbType.Text).Value = normalizedTypes;
        command.Parameters.AddWithValue("now", nowUtc);
        command.Parameters.AddWithValue("batch_size", batchSize);
        command.Parameters.Add("lease_owner", NpgsqlDbType.Text).Value = normalizedWorkerId;
        command.Parameters.AddWithValue("lease_token", leaseToken);
        command.Parameters.AddWithValue("lease_expires_at", leaseExpiresAtUtc);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var jobs = new List<OutboxJob>();
        while (await reader.ReadAsync(cancellationToken))
        {
            jobs.Add(ReadJob(reader));
        }

        await reader.DisposeAsync();
        await transaction.CommitAsync(cancellationToken);
        return jobs
            .OrderBy(job => job.AvailableAtUtc)
            .ThenBy(job => job.CreatedAtUtc)
            .ThenBy(job => job.JobId)
            .ToArray();
    }

    public async Task<OutboxJob?> CompleteAsync(
        Guid jobId,
        string workerId,
        Guid leaseToken,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken)
    {
        ValidateLeaseTransition(jobId, workerId, leaseToken, ref nowUtc, out var normalizedWorkerId);
        const string sql =
            """
            UPDATE outbox_jobs
            SET job_state = 30,
                lease_owner = NULL,
                lease_token = NULL,
                lease_expires_at = NULL,
                completed_at = @now,
                updated_at = @now
            WHERE job_id = @job_id
              AND job_state = 20
              AND lease_owner = @lease_owner
              AND lease_token = @lease_token
              AND updated_at <= @now
              AND lease_expires_at > @now
            RETURNING job_id, job_key, job_type, aggregate_type, aggregate_id, payload,
                      job_state, available_at, attempt_count, max_attempts, lease_owner,
                      lease_token, lease_expires_at, completed_at, dead_at, last_error,
                      created_at, updated_at;
            """;
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        AddLeaseTransitionParameters(command, jobId, normalizedWorkerId, leaseToken, nowUtc);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadJob(reader) : null;
    }

    public async Task<OutboxJob?> FailAsync(
        Guid jobId,
        string workerId,
        Guid leaseToken,
        DateTimeOffset nowUtc,
        DateTimeOffset nextAvailableAtUtc,
        string error,
        CancellationToken cancellationToken)
    {
        ValidateLeaseTransition(jobId, workerId, leaseToken, ref nowUtc, out var normalizedWorkerId);
        nextAvailableAtUtc = OutboxJobValidation.Utc(nextAvailableAtUtc, nameof(nextAvailableAtUtc));
        if (nextAvailableAtUtc < nowUtc)
        {
            throw new ArgumentException(
                "The next availability time cannot be before the failure time.",
                nameof(nextAvailableAtUtc));
        }

        var normalizedError = OutboxJobValidation.RequiredText(
            error,
            nameof(error),
            OutboxJobLimits.MaxErrorLength);
        const string sql =
            """
            UPDATE outbox_jobs
            SET job_state = CASE WHEN attempt_count >= max_attempts THEN 40 ELSE 10 END,
                available_at = CASE
                    WHEN attempt_count >= max_attempts THEN available_at
                    ELSE @next_available_at
                END,
                lease_owner = NULL,
                lease_token = NULL,
                lease_expires_at = NULL,
                dead_at = CASE WHEN attempt_count >= max_attempts THEN @now ELSE NULL END,
                last_error = @error,
                updated_at = @now
            WHERE job_id = @job_id
              AND job_state = 20
              AND lease_owner = @lease_owner
              AND lease_token = @lease_token
              AND updated_at <= @now
              AND lease_expires_at > @now
            RETURNING job_id, job_key, job_type, aggregate_type, aggregate_id, payload,
                      job_state, available_at, attempt_count, max_attempts, lease_owner,
                      lease_token, lease_expires_at, completed_at, dead_at, last_error,
                      created_at, updated_at;
            """;
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        AddLeaseTransitionParameters(command, jobId, normalizedWorkerId, leaseToken, nowUtc);
        command.Parameters.AddWithValue("next_available_at", nextAvailableAtUtc);
        command.Parameters.Add("error", NpgsqlDbType.Text).Value = normalizedError;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadJob(reader) : null;
    }

    private static async Task ExpireFinalAttemptsAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken)
    {
        const string sql =
            """
            UPDATE outbox_jobs
            SET job_state = 40,
                lease_owner = NULL,
                lease_token = NULL,
                lease_expires_at = NULL,
                dead_at = @now,
                last_error = COALESCE(last_error, 'Lease expired after the final attempt.'),
                updated_at = @now
            WHERE job_state = 20
              AND lease_expires_at <= @now
              AND attempt_count >= max_attempts;
            """;
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("now", nowUtc);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<OutboxJob?> ReadByKeyAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        string jobKey,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            $"SELECT {JobColumns} FROM outbox_jobs WHERE job_key = @job_key;",
            connection,
            transaction);
        command.Parameters.Add("job_key", NpgsqlDbType.Text).Value = jobKey;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadJob(reader) : null;
    }

    private async Task<NpgsqlConnection> OpenAsync(CancellationToken cancellationToken)
    {
        var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        return connection;
    }

    private static void AddRequestParameters(
        NpgsqlCommand command,
        OutboxJobRequest request,
        Guid jobId)
    {
        command.Parameters.AddWithValue("job_id", jobId);
        command.Parameters.Add("job_key", NpgsqlDbType.Text).Value = request.JobKey;
        command.Parameters.Add("job_type", NpgsqlDbType.Text).Value = request.JobType;
        command.Parameters.Add("aggregate_type", NpgsqlDbType.Text).Value = request.AggregateType;
        command.Parameters.Add("aggregate_id", NpgsqlDbType.Text).Value = request.AggregateId;
        command.Parameters.Add("payload", NpgsqlDbType.Jsonb).Value = request.Payload.ToJsonString();
        command.Parameters.AddWithValue("available_at", request.AvailableAtUtc);
        command.Parameters.AddWithValue("max_attempts", request.MaxAttempts);
        command.Parameters.AddWithValue("created_at", request.CreatedAtUtc);
    }

    private static void AddLeaseTransitionParameters(
        NpgsqlCommand command,
        Guid jobId,
        string workerId,
        Guid leaseToken,
        DateTimeOffset nowUtc)
    {
        command.Parameters.AddWithValue("job_id", jobId);
        command.Parameters.Add("lease_owner", NpgsqlDbType.Text).Value = workerId;
        command.Parameters.AddWithValue("lease_token", leaseToken);
        command.Parameters.AddWithValue("now", nowUtc);
    }

    private static void ValidateLeaseTransition(
        Guid jobId,
        string workerId,
        Guid leaseToken,
        ref DateTimeOffset nowUtc,
        out string normalizedWorkerId)
    {
        OutboxJobValidation.JobId(jobId, nameof(jobId));
        normalizedWorkerId = OutboxJobValidation.RequiredText(
            workerId,
            nameof(workerId),
            OutboxJobLimits.MaxWorkerIdLength);
        OutboxJobValidation.LeaseToken(leaseToken);
        nowUtc = OutboxJobValidation.Utc(nowUtc, nameof(nowUtc));
    }

    private static bool HasSameSemantics(OutboxJob existing, OutboxJobRequest request) =>
        string.Equals(existing.JobType, request.JobType, StringComparison.Ordinal) &&
        string.Equals(existing.AggregateType, request.AggregateType, StringComparison.Ordinal) &&
        string.Equals(existing.AggregateId, request.AggregateId, StringComparison.Ordinal) &&
        JsonNode.DeepEquals(existing.Payload, request.Payload) &&
        existing.AvailableAtUtc == request.AvailableAtUtc &&
        existing.MaxAttempts == request.MaxAttempts &&
        existing.CreatedAtUtc == request.CreatedAtUtc;

    private static OutboxJob ReadJob(NpgsqlDataReader reader) =>
        new(
            reader.GetGuid(0),
            reader.GetString(1),
            reader.GetString(2),
            reader.GetString(3),
            reader.GetString(4),
            JsonNode.Parse(reader.GetString(5))?.AsObject()
            ?? throw new InvalidDataException("Outbox payload must be a JSON object."),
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
            reader.GetFieldValue<DateTimeOffset>(17));
}
