using Npgsql;

namespace LostFlag.Server.Storage;

public sealed partial class PostgresContentReleaseStore
{
    private readonly SemaphoreSlim activationGate = new(1, 1);
    private readonly bool useDatabaseClock = timeProvider == TimeProvider.System;
    private const string ScheduleColumns =
        "revision_id, starts_at, ends_at, scheduled_at, scheduled_by, activated_at, cancelled_at, cancelled_by, activity_only, activated_revision_id";

    public async Task<ContentReleaseScheduledResolution> ReadPublishedResolutionAsync(
        Func<DateTimeOffset> utcNow, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            "SELECT " + string.Join(", ", RevisionColumns.Split(',').Select(c => "c." + c.Trim())) +
            ", clock.now, EXISTS (SELECT 1 FROM content_release_schedules s WHERE COALESCE(s.activated_revision_id, s.revision_id) = c.revision_id " +
            "AND s.activated_at IS NOT NULL AND s.cancelled_at IS NULL AND s.ends_at <= clock.now) FROM (SELECT " +
            (useDatabaseClock ? "clock_timestamp()" : "@now") +
            " AS now) clock LEFT JOIN content_release_revisions c ON c.content_state = 40;", connection);
        command.Parameters.AddWithValue("now", utcNow());
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        var current = reader.IsDBNull(0) ? null : ReadRevision(reader);
        var now = reader.GetFieldValue<DateTimeOffset>(26);
        now = current?.PublishedAtUtc > now ? current.PublishedAtUtc.Value : now;
        return new(current, now, reader.GetBoolean(27));
    }

    public async Task<IReadOnlyList<ContentReleaseSchedule>> ListSchedulesAsync(CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            $"SELECT {ScheduleColumns} FROM content_release_schedules ORDER BY starts_at;", connection);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var result = new List<ContentReleaseSchedule>();
        while (await reader.ReadAsync(cancellationToken)) result.Add(ReadSchedule(reader));
        return result;
    }

    public async Task<ContentReleaseSchedule> ScheduleAsync(
        ContentReleaseSchedule schedule,
        Func<ContentReleaseRevision, CancellationToken, Task> validatePrecommitAsync,
        CancellationToken cancellationToken)
    {
        schedule.Validate();
        ArgumentNullException.ThrowIfNull(validatePrecommitAsync);
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await PostgresContentPublicationCoordinator.AcquireAsync(connection, transaction, cancellationToken);
        var target = await ReadAsync(connection, transaction, schedule.RevisionId, true, cancellationToken)
            ?? throw new ContentReleaseNotFoundException(schedule.RevisionId);
        _ = target.Publish(schedule.ScheduledBy, schedule.StartsAtUtc);
        if (!schedule.ActivityOnly)
            ContentReleaseSchedulePolicy.RequireUnchangedBaseline(
                await ReadPublishedAsync(connection, transaction, false, cancellationToken), target);
        await using (var overlap = new NpgsqlCommand(
            "SELECT EXISTS (SELECT 1 FROM content_release_schedules WHERE revision_id = @revision OR " +
            "(cancelled_at IS NULL AND starts_at < @ends AND @starts < ends_at));", connection, transaction))
        {
            overlap.Parameters.AddWithValue("revision", schedule.RevisionId);
            overlap.Parameters.AddWithValue("starts", schedule.StartsAtUtc);
            overlap.Parameters.AddWithValue("ends", schedule.EndsAtUtc);
            if ((bool)(await overlap.ExecuteScalarAsync(cancellationToken))!)
                throw new ContentReleaseScheduleConflictException();
        }
        await validatePrecommitAsync(target, cancellationToken);
        if (useDatabaseClock && await ReadDatabaseTimeAsync(connection, transaction, cancellationToken) >= schedule.StartsAtUtc)
            throw new ContentReleaseScheduleConflictException();
        await using (var insert = new NpgsqlCommand(
            "INSERT INTO content_release_schedules (revision_id, starts_at, ends_at, scheduled_at, scheduled_by, activity_only) " +
            "VALUES (@revision, @starts, @ends, @scheduled, @actor, @activity_only);", connection, transaction))
        {
            insert.Parameters.AddWithValue("revision", schedule.RevisionId);
            insert.Parameters.AddWithValue("starts", schedule.StartsAtUtc);
            insert.Parameters.AddWithValue("ends", schedule.EndsAtUtc);
            insert.Parameters.AddWithValue("scheduled", schedule.ScheduledAtUtc);
            insert.Parameters.AddWithValue("actor", schedule.ScheduledBy);
            insert.Parameters.AddWithValue("activity_only", schedule.ActivityOnly);
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
        return schedule;
    }

    public async Task<ContentReleaseSchedule> CancelScheduleAsync(
        Guid revisionId, string cancelledBy, DateTimeOffset cancelledAtUtc,
        CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await PostgresContentPublicationCoordinator.AcquireAsync(connection, transaction, cancellationToken);
        ContentReleaseSchedule schedule;
        await using (var select = new NpgsqlCommand(
            $"SELECT {ScheduleColumns} FROM content_release_schedules WHERE revision_id = @revision FOR UPDATE;",
            connection, transaction))
        {
            select.Parameters.AddWithValue("revision", revisionId);
            await using var reader = await select.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken)) throw new ContentReleaseNotFoundException(revisionId);
            schedule = ReadSchedule(reader);
        }
        InMemoryContentReleaseStore.ValidateCancellation(schedule, cancelledBy, cancelledAtUtc);
        await using var update = new NpgsqlCommand(
            "UPDATE content_release_schedules SET cancelled_at = @at, cancelled_by = @actor WHERE revision_id = @revision;",
            connection, transaction);
        update.Parameters.AddWithValue("revision", revisionId);
        update.Parameters.AddWithValue("at", cancelledAtUtc);
        update.Parameters.AddWithValue("actor", cancelledBy);
        await update.ExecuteNonQueryAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return schedule with { CancelledAtUtc = cancelledAtUtc, CancelledBy = cancelledBy };
    }

    public async Task<ContentReleaseScheduledResolution> ResolveScheduledAsync(
        Func<DateTimeOffset> utcNow,
        Func<ContentReleaseRevision, DateTimeOffset, CancellationToken, Task> validatePrecommitAsync,
        CancellationToken cancellationToken)
    {
        // One statement observes both publication and pending schedules in the same MVCC snapshot.
        // Most game requests never take the global mutation lock.
        var sampledAt = utcNow();
        await using (var readConnection = await OpenAsync(cancellationToken))
        await using (var read = new NpgsqlCommand(
            "SELECT " + string.Join(", ", RevisionColumns.Split(',').Select(c => "c." + c.Trim())) +
            ", EXISTS (SELECT 1 FROM content_release_schedules s WHERE s.activated_at IS NULL " +
            "AND s.cancelled_at IS NULL AND s.starts_at <= GREATEST(clock.now, COALESCE(c.published_at, clock.now)) " +
            "AND GREATEST(clock.now, COALESCE(c.published_at, clock.now)) < s.ends_at), " +
            "EXISTS (SELECT 1 FROM content_release_schedules s WHERE COALESCE(s.activated_revision_id, s.revision_id) = c.revision_id " +
            "AND s.activated_at IS NOT NULL AND s.cancelled_at IS NULL AND s.ends_at <= clock.now), clock.now " +
            "FROM (SELECT " + (useDatabaseClock ? "clock_timestamp()" : "@now") +
            " AS now) clock LEFT JOIN content_release_revisions c ON c.content_state = 40;", readConnection))
        {
            read.Parameters.AddWithValue("now", sampledAt);
            await using var reader = await read.ExecuteReaderAsync(cancellationToken);
            await reader.ReadAsync(cancellationToken);
            var current = reader.IsDBNull(0) ? null : ReadRevision(reader);
            sampledAt = reader.GetFieldValue<DateTimeOffset>(28);
            if (!reader.GetBoolean(26))
            {
                // A worker may have committed just after sampling the clock.
                var selectedAt = current?.PublishedAtUtc > sampledAt ? current.PublishedAtUtc.Value : sampledAt;
                return new(current, selectedAt, reader.GetBoolean(27));
            }
        }
        // Waiting requests must not occupy pool connections needed by dependency validation.
        await activationGate.WaitAsync(cancellationToken);
        try
        {
            return await ActivateDueAsync(utcNow, validatePrecommitAsync, cancellationToken);
        }
        finally { activationGate.Release(); }
    }

    private async Task<ContentReleaseScheduledResolution> ActivateDueAsync(
        Func<DateTimeOffset> utcNow,
        Func<ContentReleaseRevision, DateTimeOffset, CancellationToken, Task> validatePrecommitAsync,
        CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await PostgresContentPublicationCoordinator.AcquireAsync(connection, transaction, cancellationToken);
        // Sample after acquiring the shared lock so a waiting request cannot publish an expired period.
        var now = useDatabaseClock
            ? await ReadDatabaseTimeAsync(connection, transaction, cancellationToken) : utcNow();
        ContentReleaseSchedule? schedule = null;
        await using (var select = new NpgsqlCommand(
            $"SELECT {ScheduleColumns} FROM content_release_schedules " +
            "WHERE activated_at IS NULL AND cancelled_at IS NULL AND starts_at <= @now AND @now < ends_at " +
            "ORDER BY starts_at DESC LIMIT 1 FOR UPDATE;", connection, transaction))
        {
            select.Parameters.AddWithValue("now", now);
            await using var reader = await select.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken)) schedule = ReadSchedule(reader);
        }
        ContentReleaseRevision? published;
        var activityExpired = false;
        if (schedule is not null)
        {
            var target = await ReadAsync(connection, transaction, schedule.RevisionId, true, cancellationToken)
                ?? throw new ContentReleaseNotFoundException(schedule.RevisionId);
            var current = await ReadPublishedAsync(connection, transaction, true, cancellationToken);
            IReadOnlyList<ContentReleaseRevision>? composition = null;
            if (schedule.ActivityOnly && current is not null)
            {
                composition = ContentReleaseSchedulePolicy.ComposeActivityPublication(target, current, now);
                target = composition[^1];
            }
            else
            {
                ContentReleaseSchedulePolicy.RequireUnchangedBaseline(current, target);
            }
            await validatePrecommitAsync(target, now, cancellationToken);
            now = useDatabaseClock
                ? await ReadDatabaseTimeAsync(connection, transaction, cancellationToken) : utcNow();
            if (now >= schedule.EndsAtUtc) throw new ContentReleaseScheduleConflictException();
            published = target.Publish("content-schedule", now);
            if (composition is not null)
            {
                await InsertRevisionAsync(connection, transaction, composition[0], cancellationToken);
                for (var i = 1; i < composition.Count; i++)
                    await UpdateAsync(connection, transaction, composition[i - 1].State,
                        composition[i], cancellationToken);
            }
            await PublishInTransactionAsync(connection, transaction, target, published, "content-schedule", now, cancellationToken);
            await using var update = new NpgsqlCommand(
                "UPDATE content_release_schedules SET activated_at = @now, activated_revision_id = @activated_revision " +
                "WHERE revision_id = @revision;",
                connection, transaction);
            update.Parameters.AddWithValue("now", now);
            update.Parameters.AddWithValue("revision", schedule.RevisionId);
            update.Parameters.AddWithValue("activated_revision", published.RevisionId);
            await update.ExecuteNonQueryAsync(cancellationToken);
        }
        else
        {
            published = await ReadPublishedAsync(connection, transaction, false, cancellationToken);
            activityExpired = published is not null && await IsExpiredScheduledReleaseAsync(
                connection, transaction, published.RevisionId, now, cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
        return new(published, now, activityExpired);
    }

    private static async Task<bool> IsExpiredScheduledReleaseAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid revisionId,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            "SELECT EXISTS (SELECT 1 FROM content_release_schedules " +
            "WHERE COALESCE(activated_revision_id, revision_id) = @revision AND activated_at IS NOT NULL " +
            "AND cancelled_at IS NULL AND ends_at <= @now);",
            connection, transaction);
        command.Parameters.AddWithValue("revision", revisionId);
        command.Parameters.AddWithValue("now", now);
        return (bool)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    private static ContentReleaseSchedule ReadSchedule(NpgsqlDataReader reader) => new(
        reader.GetGuid(0), reader.GetFieldValue<DateTimeOffset>(1), reader.GetFieldValue<DateTimeOffset>(2),
        reader.GetFieldValue<DateTimeOffset>(3), reader.GetString(4),
        reader.IsDBNull(5) ? null : reader.GetFieldValue<DateTimeOffset>(5),
        reader.IsDBNull(6) ? null : reader.GetFieldValue<DateTimeOffset>(6),
        reader.IsDBNull(7) ? null : reader.GetString(7),
        reader.GetBoolean(8),
        reader.IsDBNull(9) ? null : reader.GetGuid(9));

    private static async Task<DateTimeOffset> ReadDatabaseTimeAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand("SELECT clock_timestamp();", connection, transaction);
        var value = (DateTime)(await command.ExecuteScalarAsync(ct))!;
        return new DateTimeOffset(DateTime.SpecifyKind(value, DateTimeKind.Utc));
    }
}
