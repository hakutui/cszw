using Npgsql;

namespace LostFlag.Server.Storage;

internal static class PostgresAuditWriter
{
    public static async Task AppendAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid? actorId,
        string action,
        string objectType,
        string objectId,
        string? requestId,
        string? reason,
        string? beforeSummary,
        string? afterSummary,
        DateTimeOffset createdAtUtc,
        CancellationToken cancellationToken)
    {
        const string sql =
            """
            INSERT INTO audit_events
                (actor_id, action, object_type, object_id, request_id, reason,
                 before_summary, after_summary, created_at)
            VALUES
                (@actor_id, @action, @object_type, @object_id, @request_id, @reason,
                 @before_summary, @after_summary, @created_at);
            """;
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.Add("actor_id", NpgsqlTypes.NpgsqlDbType.Uuid).Value =
            actorId is null ? DBNull.Value : actorId.Value;
        command.Parameters.AddWithValue("action", action);
        command.Parameters.AddWithValue("object_type", objectType);
        command.Parameters.AddWithValue("object_id", objectId);
        command.Parameters.AddWithValue("request_id", (object?)requestId ?? DBNull.Value);
        command.Parameters.AddWithValue("reason", (object?)reason ?? DBNull.Value);
        command.Parameters.AddWithValue(
            "before_summary",
            (object?)beforeSummary ?? DBNull.Value);
        command.Parameters.AddWithValue(
            "after_summary",
            (object?)afterSummary ?? DBNull.Value);
        command.Parameters.AddWithValue("created_at", createdAtUtc.ToUniversalTime());
        if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
        {
            throw new InvalidOperationException("audit_event_not_created");
        }
    }
}
