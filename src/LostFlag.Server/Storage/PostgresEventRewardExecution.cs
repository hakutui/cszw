using Npgsql;
using LostFlag.Server.Application;

namespace LostFlag.Server.Storage;

internal static class PostgresEventRewardExecution
{
    public static async Task<(EventReleaseDeployment Deployment, DateTimeOffset At)?> AuthorizeRetrospectiveClosingAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, EventReleaseDeployment expected,
        LaunchEventLoginBonus bonus, TimeProvider clock, CancellationToken ct)
    {
        if (expected.EventGroupId != 93 || bonus.Id != 93003) return null;
        await using var command = new NpgsqlCommand("""
            SELECT d.starts_at,d.ends_at,d.published_at,d.retired_at
            FROM event_release_deployments d JOIN event_release_revisions r USING(revision_id)
            JOIN content_release_revisions cr ON cr.activity_revision=d.revision_id::text
            JOIN content_release_schedules s ON COALESCE(s.activated_revision_id,s.revision_id)=cr.revision_id
            WHERE d.deployment_id=@id AND d.revision_id=@revision AND d.event_group_id=93
              AND d.retired_at IS NULL
              AND r.content_state=40 AND r.resource_evidence_reference IS NOT NULL
              AND r.protocol_evidence_reference IS NOT NULL
              AND cr.published_at IS NOT NULL AND cr.published_at < d.ends_at
              AND cr.mission_revision=@mission AND cr.reward_revision=@reward
              AND s.activated_at IS NOT NULL AND s.cancelled_at IS NULL
              AND s.starts_at=d.starts_at AND s.ends_at=d.ends_at
              AND s.activated_at >= s.starts_at AND s.activated_at < s.ends_at
              AND ((cr.content_state=40 AND cr.retired_at IS NULL)
                OR (cr.content_state=50 AND cr.retired_at>=d.ends_at
                  AND cr.state_changed_by='content-schedule'
                  AND EXISTS (SELECT 1 FROM content_release_schedules successor
                    JOIN content_release_revisions next ON next.revision_id=
                      COALESCE(successor.activated_revision_id,successor.revision_id)
                    WHERE successor.activated_at=cr.retired_at AND successor.cancelled_at IS NULL
                      AND next.published_at=cr.retired_at AND next.content_state IN(40,50))))
            FOR SHARE OF d,r,cr,s;
            """, connection, transaction);
        command.Parameters.AddWithValue("id", expected.DeploymentId);
        command.Parameters.AddWithValue("revision", expected.RevisionId);
        command.Parameters.AddWithValue("mission", LaunchEventMissionCatalog.ReleaseRevision);
        command.Parameters.AddWithValue("reward", RewardReleaseCatalog.LaunchRevision);
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return null;
        var actual = expected with { StartsAtUtc=reader.GetFieldValue<DateTimeOffset>(0),
            EndsAtUtc=reader.GetFieldValue<DateTimeOffset>(1), PublishedAtUtc=reader.GetFieldValue<DateTimeOffset>(2),
            RetiredAtUtc=reader.IsDBNull(3) ? null : reader.GetFieldValue<DateTimeOffset>(3) };
        await reader.CloseAsync();
        var now = await ReadNowAsync(connection, transaction, clock, ct);
        return bonus.IsAvailableAt(actual, now) ? (actual, now) : null;
    }

    public static async Task<DateTimeOffset?> AuthorizeAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Guid deploymentId,
        Guid? revisionId, int eventGroupId, Guid? contentReleaseRevisionId,
        TimeProvider clock, CancellationToken ct)
    {
        await using var deployment = new NpgsqlCommand(
            "SELECT revision_id,starts_at,ends_at,retired_at FROM event_release_deployments " +
            "WHERE deployment_id=@id AND event_group_id=@group FOR SHARE;", connection, transaction);
        deployment.Parameters.AddWithValue("id", deploymentId);
        deployment.Parameters.AddWithValue("group", eventGroupId);
        await using var reader = await deployment.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return null;
        var actualRevisionId = reader.GetGuid(0);
        var startsAt = reader.GetFieldValue<DateTimeOffset>(1);
        var endsAt = reader.GetFieldValue<DateTimeOffset>(2);
        var retiredAt = reader.IsDBNull(3) ? (DateTimeOffset?)null : reader.GetFieldValue<DateTimeOffset>(3);
        await reader.CloseAsync();
        var now = await ReadNowAsync(connection, transaction, clock, ct);
        if (revisionId is { } expected && expected != actualRevisionId ||
            now < startsAt || now >= endsAt || retiredAt is { } retired && now >= retired)
            return null;

        if (contentReleaseRevisionId is { } contentRevision)
        {
            await using var expired = new NpgsqlCommand(
                "SELECT EXISTS (SELECT 1 FROM content_release_schedules " +
                "WHERE COALESCE(activated_revision_id, revision_id)=@revision " +
                "AND activated_at IS NOT NULL AND cancelled_at IS NULL AND ends_at<=@now);", connection, transaction);
            expired.Parameters.AddWithValue("revision", contentRevision);
            expired.Parameters.AddWithValue("now", now);
            if (await expired.ExecuteScalarAsync(ct) is true) return null;
        }
        return now;
    }

    private static async Task<DateTimeOffset> ReadNowAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, TimeProvider clock, CancellationToken ct)
    {
        if (clock != TimeProvider.System) return clock.GetUtcNow().ToUniversalTime();
        await using var command = new NpgsqlCommand("SELECT clock_timestamp();", connection, transaction);
        var value = await command.ExecuteScalarAsync(ct)
            ?? throw new InvalidOperationException("PostgreSQL did not return its current time.");
        return value switch
        {
            DateTime date => new DateTimeOffset(DateTime.SpecifyKind(date, DateTimeKind.Utc)),
            DateTimeOffset offset => offset.ToUniversalTime(),
            _ => throw new InvalidOperationException("PostgreSQL returned an unsupported clock type.")
        };
    }
}
