using Npgsql;

namespace LostFlag.Server.Storage;

internal enum PostgresPlayerOperationClaimStatus
{
    Started,
    Replayed,
    Failed,
    Conflict,
    InProgress
}

internal sealed record PostgresPlayerOperationClaim(
    PostgresPlayerOperationClaimStatus Status,
    string? ResponseJson,
    string? ErrorCode);

internal static class PostgresPlayerOperationStore
{
    // Used only for a known pre-upgrade identity after all its requested rewards
    // are already claimed. Never creates an operation or authorizes a new grant.
    public static async Task<string?> ReadCompletedAsync(NpgsqlConnection connection,
        NpgsqlTransaction transaction, long userId, string route, string operationId,
        string fingerprint, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand("""
            SELECT response_json FROM player_operations
            WHERE user_id=@user AND route=@route AND operation_id=@operation
              AND request_fingerprint=@fingerprint AND state='completed';
            """, connection, transaction);
        command.Parameters.AddWithValue("user", userId);
        command.Parameters.AddWithValue("route", route);
        command.Parameters.AddWithValue("operation", operationId);
        command.Parameters.AddWithValue("fingerprint", fingerprint);
        return OperationResponseRetentionPolicy.RequireAvailable(await command.ExecuteScalarAsync(ct) as string);
    }

    public static async Task<PostgresPlayerOperationClaim> ClaimAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long userId,
        string route,
        string operationId,
        string requestFingerprint,
        DateTimeOffset requestedAtUtc,
        CancellationToken cancellationToken,
        bool retryFailedOperation = false)
    {
        Validate(userId, route, operationId, requestFingerprint);

        const string insertSql =
            """
            INSERT INTO player_operations
                (user_id, route, operation_id, request_fingerprint, state,
                 created_at, updated_at)
            VALUES
                (@user_id, @route, @operation_id, @request_fingerprint, 'pending',
                 @requested_at, @requested_at)
            ON CONFLICT (user_id, route, operation_id) DO NOTHING;
            """;
        await using var insert = new NpgsqlCommand(insertSql, connection, transaction);
        AddIdentityParameters(insert, userId, route, operationId);
        insert.Parameters.AddWithValue("request_fingerprint", requestFingerprint);
        insert.Parameters.AddWithValue("requested_at", requestedAtUtc.ToUniversalTime());
        if (await insert.ExecuteNonQueryAsync(cancellationToken) == 1)
        {
            return new PostgresPlayerOperationClaim(
                PostgresPlayerOperationClaimStatus.Started,
                null,
                null);
        }

        const string readSql =
            """
            SELECT request_fingerprint, state, response_json, error_code
            FROM player_operations
            WHERE user_id = @user_id
              AND route = @route
              AND operation_id = @operation_id
            FOR UPDATE;
            """;
        await using var read = new NpgsqlCommand(readSql, connection, transaction);
        AddIdentityParameters(read, userId, route, operationId);
        string storedFingerprint;
        string state;
        string? responseJson;
        string? errorCode;
        await using (var reader = await read.ExecuteReaderAsync(cancellationToken))
        {
            if (!await reader.ReadAsync(cancellationToken))
            {
                throw new InvalidOperationException(
                    "The player operation row disappeared after a uniqueness conflict.");
            }

            storedFingerprint = reader.GetString(0);
            state = reader.GetString(1);
            responseJson = reader.IsDBNull(2) ? null : reader.GetString(2);
            errorCode = reader.IsDBNull(3) ? null : reader.GetString(3);
        }

        if (!string.Equals(storedFingerprint, requestFingerprint, StringComparison.Ordinal))
        {
            return new PostgresPlayerOperationClaim(
                PostgresPlayerOperationClaimStatus.Conflict,
                null,
                null);
        }

        if (state == "failed" && retryFailedOperation)
        {
            const string retrySql =
                "UPDATE player_operations SET state = 'pending', response_json = NULL, error_code = NULL, updated_at = @requested_at, completed_at = NULL WHERE user_id = @user_id AND route = @route AND operation_id = @operation_id AND request_fingerprint = @request_fingerprint AND state = 'failed';";
            await using var retry = new NpgsqlCommand(retrySql, connection, transaction);
            AddIdentityParameters(retry, userId, route, operationId);
            retry.Parameters.AddWithValue("request_fingerprint", requestFingerprint);
            retry.Parameters.AddWithValue("requested_at", requestedAtUtc.ToUniversalTime());
            if (await retry.ExecuteNonQueryAsync(cancellationToken) != 1)
            {
                throw new InvalidOperationException(
                    "The failed player operation could not be reopened for a legacy retry.");
            }

            return new PostgresPlayerOperationClaim(
                PostgresPlayerOperationClaimStatus.Started,
                null,
                null);
        }

        return state switch
        {
            "completed" when responseJson is not null =>
                new PostgresPlayerOperationClaim(
                    PostgresPlayerOperationClaimStatus.Replayed,
                    OperationResponseRetentionPolicy.RequireAvailable(responseJson),
                    null),
            "failed" when responseJson is not null && errorCode is not null =>
                new PostgresPlayerOperationClaim(
                    PostgresPlayerOperationClaimStatus.Failed,
                    responseJson,
                    errorCode),
            "pending" => new PostgresPlayerOperationClaim(
                PostgresPlayerOperationClaimStatus.InProgress,
                null,
                null),
            _ => throw new InvalidOperationException(
                "The player operation row has an invalid persisted state.")
        };
    }

    public static Task CompleteAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long userId,
        string route,
        string operationId,
        string requestFingerprint,
        string responseJson,
        DateTimeOffset completedAtUtc,
        CancellationToken cancellationToken) =>
        FinishAsync(
            connection,
            transaction,
            userId,
            route,
            operationId,
            requestFingerprint,
            state: "completed",
            responseJson,
            errorCode: null,
            completedAtUtc,
            cancellationToken);

    public static Task FailAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long userId,
        string route,
        string operationId,
        string requestFingerprint,
        string responseJson,
        string errorCode,
        DateTimeOffset completedAtUtc,
        CancellationToken cancellationToken) =>
        FinishAsync(
            connection,
            transaction,
            userId,
            route,
            operationId,
            requestFingerprint,
            state: "failed",
            responseJson,
            errorCode,
            completedAtUtc,
            cancellationToken);

    private static async Task FinishAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long userId,
        string route,
        string operationId,
        string requestFingerprint,
        string state,
        string responseJson,
        string? errorCode,
        DateTimeOffset completedAtUtc,
        CancellationToken cancellationToken)
    {
        Validate(userId, route, operationId, requestFingerprint);
        if (string.IsNullOrWhiteSpace(responseJson))
        {
            throw new ArgumentException("A player operation response snapshot is required.");
        }

        if (state == "failed" && string.IsNullOrWhiteSpace(errorCode))
        {
            throw new ArgumentException("A failed player operation requires an error code.");
        }

        const string sql =
            """
            UPDATE player_operations
            SET state = @state,
                response_json = @response_json,
                error_code = @error_code,
                updated_at = @completed_at,
                completed_at = @completed_at
            WHERE user_id = @user_id
              AND route = @route
              AND operation_id = @operation_id
              AND request_fingerprint = @request_fingerprint
              AND state = 'pending';
            """;
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        AddIdentityParameters(command, userId, route, operationId);
        command.Parameters.AddWithValue("request_fingerprint", requestFingerprint);
        command.Parameters.AddWithValue("state", state);
        command.Parameters.AddWithValue("response_json", responseJson);
        command.Parameters.AddWithValue("error_code", (object?)errorCode ?? DBNull.Value);
        command.Parameters.AddWithValue("completed_at", completedAtUtc.ToUniversalTime());
        if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
        {
            throw new InvalidOperationException(
                "The pending player operation could not be completed atomically.");
        }
    }

    private static void AddIdentityParameters(
        NpgsqlCommand command,
        long userId,
        string route,
        string operationId)
    {
        command.Parameters.AddWithValue("user_id", userId);
        command.Parameters.AddWithValue("route", route);
        command.Parameters.AddWithValue("operation_id", operationId);
    }

    private static void Validate(
        long userId,
        string route,
        string operationId,
        string requestFingerprint)
    {
        if (userId <= 0 ||
            string.IsNullOrWhiteSpace(route) ||
            route.Length > 160 ||
            !PlayerOperationIdPolicy.IsValid(operationId) ||
            string.IsNullOrWhiteSpace(requestFingerprint) ||
            requestFingerprint.Length > 128)
        {
            throw new ArgumentException("The player operation identity is invalid.");
        }
    }
}
