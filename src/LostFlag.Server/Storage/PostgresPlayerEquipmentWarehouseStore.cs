using System.Text.Json;
using Npgsql;
using NpgsqlTypes;

namespace LostFlag.Server.Storage;

internal sealed class PostgresPlayerEquipmentWarehouseStore : IPlayerEquipmentWarehouseStore
{
    private const string StockRoute = "warehouse/stock";
    private const string TakeOutRoute = "warehouse/take_out";
    private readonly string connectionString;

    public PostgresPlayerEquipmentWarehouseStore(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        connectionString = configuration.GetConnectionString("LostFlag") ??
            throw new InvalidOperationException("ConnectionStrings:LostFlag is required.");
    }

    public async Task InitializeAsync(CancellationToken cancellationToken)
    {
        const string sql =
            """
            SELECT warehouse_id
            FROM player_equipments
            LIMIT 0;
            SELECT user_id, route, request_fingerprint, response_json,
                   requested_at, replay_until, completed_at
            FROM equipment_warehouse_transport_replays
            LIMIT 0;
            """;
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<PlayerEquipmentRecord>> GetWarehouseEquipmentsAsync(
        long userId,
        int warehouseId,
        CancellationToken cancellationToken)
    {
        if (userId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(userId));
        }

        if (warehouseId != PlayerEquipmentWarehousePolicy.DefaultWarehouseId)
        {
            throw new ArgumentOutOfRangeException(nameof(warehouseId));
        }

        await using var connection = await OpenAsync(cancellationToken);
        return await ReadEquipmentsAsync(
            connection,
            transaction: null,
            userId,
            warehouseId,
            lockForUpdate: false,
            cancellationToken);
    }

    public async Task<PlayerEquipmentWarehouseResult> MoveAsync(
        PlayerEquipmentWarehouseCommand command,
        CancellationToken cancellationToken)
    {
        PlayerEquipmentWarehousePolicy.Validate(command);
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        try
        {
            var route = command.TakeOut ? TakeOutRoute : StockRoute;
            PostgresPlayerOperationClaim? operation = null;
            if (command.OperationId is not null)
            {
                operation = await PostgresPlayerOperationStore.ClaimAsync(
                    connection,
                    transaction,
                    command.UserId,
                    route,
                    command.OperationId,
                    command.RequestFingerprint,
                    command.RequestedAtUtc,
                    cancellationToken);
            }

            await PostgresPlayerAssetLock.AcquireAsync(
                connection,
                transaction,
                command.UserId,
                cancellationToken);
            if (!await LockAuthorizedPlayerAsync(
                    connection,
                    transaction,
                    command,
                    cancellationToken))
            {
                await transaction.RollbackAsync(cancellationToken);
                return new PlayerEquipmentWarehouseResult(
                    PlayerEquipmentWarehouseStatus.Unauthorized,
                    null);
            }

            if (operation is not null)
            {
                switch (operation.Status)
                {
                    case PostgresPlayerOperationClaimStatus.Replayed:
                        await transaction.CommitAsync(cancellationToken);
                        return new PlayerEquipmentWarehouseResult(
                            PlayerEquipmentWarehouseStatus.Replayed,
                            operation.ResponseJson);
                    case PostgresPlayerOperationClaimStatus.Failed
                        when PlayerEquipmentWarehousePolicy.TryGetFailureStatus(
                            operation.ErrorCode,
                            out var failureStatus):
                        await transaction.CommitAsync(cancellationToken);
                        return new PlayerEquipmentWarehouseResult(
                            failureStatus,
                            operation.ResponseJson);
                    case PostgresPlayerOperationClaimStatus.Conflict:
                        await transaction.CommitAsync(cancellationToken);
                        return new PlayerEquipmentWarehouseResult(
                            PlayerEquipmentWarehouseStatus.Conflict,
                            null);
                    case PostgresPlayerOperationClaimStatus.InProgress:
                        await transaction.CommitAsync(cancellationToken);
                        return new PlayerEquipmentWarehouseResult(
                            PlayerEquipmentWarehouseStatus.OperationInProgress,
                            null);
                    case PostgresPlayerOperationClaimStatus.Started:
                        break;
                    default:
                        throw new InvalidOperationException(
                            "The equipment warehouse operation claim has an invalid state.");
                }
            }
            else
            {
                var replay = await FindTransportReplayAsync(
                    connection,
                    transaction,
                    command.UserId,
                    route,
                    command.RequestFingerprint,
                    command.RequestedAtUtc,
                    cancellationToken);
                if (replay is not null)
                {
                    await transaction.CommitAsync(cancellationToken);
                    return new PlayerEquipmentWarehouseResult(
                        PlayerEquipmentWarehouseStatus.Replayed,
                        replay);
                }
            }

            var selected = await LockSelectedEquipmentsAsync(
                connection,
                transaction,
                command.UserId,
                command.AuthIds,
                cancellationToken);
            if (selected.Count != command.AuthIds.Count)
            {
                return await FinishFailureAsync(
                    connection,
                    transaction,
                    command,
                    route,
                    PlayerEquipmentWarehouseStatus.NotOwned,
                    cancellationToken);
            }

            if (command.TakeOut && selected.Any(equipment =>
                    equipment.WarehouseId != command.WarehouseId))
            {
                return await FinishFailureAsync(
                    connection,
                    transaction,
                    command,
                    route,
                    PlayerEquipmentWarehouseStatus.NotStored,
                    cancellationToken);
            }

            if (!command.TakeOut && selected.Any(equipment => equipment.WarehouseId is not null))
            {
                return await FinishFailureAsync(
                    connection,
                    transaction,
                    command,
                    route,
                    PlayerEquipmentWarehouseStatus.AlreadyStored,
                    cancellationToken);
            }

            if (!command.TakeOut && await AnyEquipmentIsEquippedAsync(
                    connection,
                    transaction,
                    command.UserId,
                    command.AuthIds,
                    command.RequestedAtUtc,
                    cancellationToken))
            {
                return await FinishFailureAsync(
                    connection,
                    transaction,
                    command,
                    route,
                    PlayerEquipmentWarehouseStatus.Equipped,
                    cancellationToken);
            }

            await UpdateWarehouseAsync(
                connection,
                transaction,
                command,
                cancellationToken);
            var warehouseEquipments = await ReadEquipmentsAsync(
                connection,
                transaction,
                command.UserId,
                command.WarehouseId,
                lockForUpdate: false,
                cancellationToken);
            var userEquipments = await ReadEquipmentsAsync(
                connection,
                transaction,
                command.UserId,
                warehouseId: null,
                lockForUpdate: false,
                cancellationToken);
            var responseJson = command.ResponseFactory(
                new PlayerEquipmentWarehouseSnapshot(
                    command.UserId,
                    command.WarehouseId,
                    warehouseEquipments,
                    userEquipments));
            if (!command.TakeOut)
                responseJson = await PostgresEquipmentPresetStore.RemoveEquipmentAsync(
                    connection, transaction, command.UserId, command.AuthIds, responseJson, cancellationToken);
            ValidateResponseJson(responseJson);
            if (command.OperationId is not null)
            {
                await PostgresPlayerOperationStore.CompleteAsync(
                    connection,
                    transaction,
                    command.UserId,
                    route,
                    command.OperationId,
                    command.RequestFingerprint,
                    responseJson,
                    command.RequestedAtUtc,
                    cancellationToken);
            }
            else
            {
                await ReplaceTransportReplayAsync(
                    connection,
                    transaction,
                    command.UserId,
                    route,
                    command.RequestFingerprint,
                    responseJson,
                    command.RequestedAtUtc,
                    cancellationToken);
            }

            await transaction.CommitAsync(cancellationToken);
            return new PlayerEquipmentWarehouseResult(
                PlayerEquipmentWarehouseStatus.Completed,
                responseJson);
        }
        catch
        {
            await transaction.RollbackAsync(CancellationToken.None);
            throw;
        }
    }

    private static async Task<bool> LockAuthorizedPlayerAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        PlayerEquipmentWarehouseCommand command,
        CancellationToken cancellationToken)
    {
        const string sql =
            """
            SELECT 1
            FROM players
            WHERE user_id = @user_id
              AND access_token = @access_token
              AND session_id = @session_id
              AND device_uuid = @device_uuid
            FOR UPDATE;
            """;
        await using var query = new NpgsqlCommand(sql, connection, transaction);
        query.Parameters.AddWithValue("user_id", command.UserId);
        query.Parameters.AddWithValue("access_token", command.AccessToken);
        query.Parameters.AddWithValue("session_id", command.SessionId);
        query.Parameters.AddWithValue("device_uuid", command.DeviceUuid);
        return await query.ExecuteScalarAsync(cancellationToken) is not null;
    }

    private static async Task<IReadOnlyList<PlayerEquipmentRecord>> LockSelectedEquipmentsAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long userId,
        IReadOnlyList<int> authIds,
        CancellationToken cancellationToken) =>
        await ReadSelectedEquipmentsAsync(
            connection,
            transaction,
            userId,
            authIds,
            lockForUpdate: true,
            cancellationToken);

    private static async Task<IReadOnlyList<PlayerEquipmentRecord>> ReadSelectedEquipmentsAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long userId,
        IReadOnlyList<int> authIds,
        bool lockForUpdate,
        CancellationToken cancellationToken)
    {
        var sql =
            """
            SELECT auth_id, equipment_id, status, level, exp, extended_count, got_at,
                   warehouse_id
            FROM player_equipments
            WHERE user_id = @user_id
              AND auth_id = ANY(@auth_ids)
              AND sold_at IS NULL
              AND consumed_at IS NULL
            ORDER BY auth_id
            """ + (lockForUpdate ? " FOR UPDATE;" : ";");
        await using var query = new NpgsqlCommand(sql, connection, transaction);
        query.Parameters.AddWithValue("user_id", userId);
        query.Parameters.AddWithValue("auth_ids", authIds.ToArray());
        await using var reader = await query.ExecuteReaderAsync(cancellationToken);
        return await ReadRowsAsync(reader, cancellationToken);
    }

    private static async Task<IReadOnlyList<PlayerEquipmentRecord>> ReadEquipmentsAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction? transaction,
        long userId,
        int? warehouseId,
        bool lockForUpdate,
        CancellationToken cancellationToken)
    {
        var sql =
            """
            SELECT auth_id, equipment_id, status, level, exp, extended_count, got_at,
                   warehouse_id
            FROM player_equipments
            WHERE user_id = @user_id
              AND sold_at IS NULL
              AND consumed_at IS NULL
              AND warehouse_id IS NOT DISTINCT FROM @warehouse_id
            ORDER BY auth_id
            """ + (lockForUpdate ? " FOR UPDATE;" : ";");
        await using var query = new NpgsqlCommand(sql, connection, transaction);
        query.Parameters.AddWithValue("user_id", userId);
        query.Parameters.Add("warehouse_id", NpgsqlDbType.Integer).Value =
            (object?)warehouseId ?? DBNull.Value;
        await using var reader = await query.ExecuteReaderAsync(cancellationToken);
        return await ReadRowsAsync(reader, cancellationToken);
    }

    private static async Task<IReadOnlyList<PlayerEquipmentRecord>> ReadRowsAsync(
        NpgsqlDataReader reader,
        CancellationToken cancellationToken)
    {
        var result = new List<PlayerEquipmentRecord>();
        while (await reader.ReadAsync(cancellationToken))
        {
            result.Add(new PlayerEquipmentRecord(
                reader.GetInt32(0),
                reader.GetInt32(1),
                reader.GetInt32(2),
                reader.GetInt32(3),
                reader.GetInt32(4),
                reader.GetInt32(5),
                reader.GetFieldValue<DateTimeOffset>(6),
                reader.IsDBNull(7) ? null : reader.GetInt32(7)));
        }

        return result;
    }

    private static async Task<bool> AnyEquipmentIsEquippedAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long userId,
        IReadOnlyList<int> authIds,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var sql = $"SELECT {PostgresEquipmentUsageGuard.ExistsForAny()};";
        await using var query = new NpgsqlCommand(sql, connection, transaction);
        query.Parameters.AddWithValue("user_id", userId);
        query.Parameters.AddWithValue("auth_ids", authIds.ToArray());
        PostgresEquipmentUsageGuard.BindTime(query, now);
        return (bool)(await query.ExecuteScalarAsync(cancellationToken)
            ?? throw new InvalidOperationException("Equipment usage query returned no value."));
    }

    private static async Task UpdateWarehouseAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        PlayerEquipmentWarehouseCommand command,
        CancellationToken cancellationToken)
    {
        const string sql =
            """
            UPDATE player_equipments
            SET warehouse_id = @target_warehouse_id,
                updated_at = @updated_at
            WHERE user_id = @user_id
              AND auth_id = ANY(@auth_ids)
              AND sold_at IS NULL
              AND consumed_at IS NULL
              AND warehouse_id IS NOT DISTINCT FROM @current_warehouse_id;
            """;
        await using var update = new NpgsqlCommand(sql, connection, transaction);
        update.Parameters.Add("target_warehouse_id", NpgsqlDbType.Integer).Value =
            command.TakeOut ? DBNull.Value : command.WarehouseId;
        update.Parameters.AddWithValue("updated_at", command.RequestedAtUtc.ToUniversalTime());
        update.Parameters.AddWithValue("user_id", command.UserId);
        update.Parameters.AddWithValue("auth_ids", command.AuthIds.ToArray());
        update.Parameters.Add("current_warehouse_id", NpgsqlDbType.Integer).Value =
            command.TakeOut ? command.WarehouseId : DBNull.Value;
        if (await update.ExecuteNonQueryAsync(cancellationToken) != command.AuthIds.Count)
        {
            throw new InvalidOperationException(
                "The selected equipment set changed while its warehouse location was updated.");
        }
    }

    private static async Task<string?> FindTransportReplayAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long userId,
        string route,
        string requestFingerprint,
        DateTimeOffset requestedAtUtc,
        CancellationToken cancellationToken)
    {
        const string sql =
            """
            SELECT response_json
            FROM equipment_warehouse_transport_replays
            WHERE user_id = @user_id
              AND route = @route
              AND request_fingerprint = @request_fingerprint
              AND requested_at <= @requested_at + @replay_window
              AND replay_until >= @requested_at
            FOR UPDATE;
            """;
        await using var query = new NpgsqlCommand(sql, connection, transaction);
        query.Parameters.AddWithValue("user_id", userId);
        query.Parameters.AddWithValue("route", route);
        query.Parameters.AddWithValue("request_fingerprint", requestFingerprint);
        query.Parameters.AddWithValue("requested_at", requestedAtUtc.ToUniversalTime());
        query.Parameters.AddWithValue(
            "replay_window",
            PlayerEquipmentWarehousePolicy.TransportReplayWindow);
        return await query.ExecuteScalarAsync(cancellationToken) as string;
    }

    private static async Task ReplaceTransportReplayAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long userId,
        string route,
        string requestFingerprint,
        string responseJson,
        DateTimeOffset requestedAtUtc,
        CancellationToken cancellationToken)
    {
        const string sql =
            """
            WITH invalidated AS (
                DELETE FROM equipment_warehouse_transport_replays
                WHERE user_id = @user_id
            )
            INSERT INTO equipment_warehouse_transport_replays
                (user_id, route, request_fingerprint, response_json,
                 requested_at, replay_until, completed_at)
            VALUES
                (@user_id, @route, @request_fingerprint, @response_json,
                 @requested_at, @replay_until, @completed_at)
            ;
            """;
        var requestedAt = requestedAtUtc.ToUniversalTime();
        await using var insert = new NpgsqlCommand(sql, connection, transaction);
        insert.Parameters.AddWithValue("user_id", userId);
        insert.Parameters.AddWithValue("route", route);
        insert.Parameters.AddWithValue("request_fingerprint", requestFingerprint);
        insert.Parameters.AddWithValue("response_json", responseJson);
        insert.Parameters.AddWithValue("requested_at", requestedAt);
        insert.Parameters.AddWithValue(
            "replay_until",
            requestedAt + PlayerEquipmentWarehousePolicy.TransportReplayWindow);
        insert.Parameters.AddWithValue("completed_at", requestedAt);
        if (await insert.ExecuteNonQueryAsync(cancellationToken) != 1)
        {
            throw new InvalidOperationException("The warehouse transport replay was not stored.");
        }
    }

    private static async Task<PlayerEquipmentWarehouseResult> FinishFailureAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        PlayerEquipmentWarehouseCommand command,
        string route,
        PlayerEquipmentWarehouseStatus status,
        CancellationToken cancellationToken)
    {
        var responseJson = PlayerEquipmentWarehousePolicy.BuildFailureResponse(status);
        if (command.OperationId is null)
        {
            await transaction.RollbackAsync(cancellationToken);
        }
        else
        {
            var failure = PlayerEquipmentWarehousePolicy.GetFailure(status);
            await PostgresPlayerOperationStore.FailAsync(
                connection,
                transaction,
                command.UserId,
                route,
                command.OperationId,
                command.RequestFingerprint,
                responseJson,
                failure.Code,
                command.RequestedAtUtc,
                cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }

        return new PlayerEquipmentWarehouseResult(status, responseJson);
    }

    private static void ValidateResponseJson(string responseJson)
    {
        if (string.IsNullOrWhiteSpace(responseJson))
        {
            throw new InvalidOperationException("Warehouse operation produced an empty response snapshot.");
        }

        using var document = JsonDocument.Parse(responseJson);
        if (document.RootElement.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidOperationException(
                "Warehouse operation response snapshot must be an object.");
        }
    }

    private async Task<NpgsqlConnection> OpenAsync(CancellationToken cancellationToken)
    {
        var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        return connection;
    }
}
