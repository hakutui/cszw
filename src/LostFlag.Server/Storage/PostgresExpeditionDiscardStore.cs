using Npgsql;

namespace LostFlag.Server.Storage;

internal sealed partial class PostgresExpeditionStore
{
    public async Task<string> DiscardAsync(ExpeditionDiscardCommand command, CancellationToken cancellationToken)
    {
        var key = ExpeditionDiscardPolicy.OperationKey(command);
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await PostgresPlayerAssetLock.AcquireAsync(connection, transaction, command.UserId, cancellationToken);
        await LockUserAsync(connection, transaction, command.UserId, cancellationToken);
        if (command.Session is { } session)
        {
            if (session.UserId != command.UserId)
                throw new LostFlag.Server.Protocol.ProtocolException("unauthorized", "登录状态已失效，请重新登录。");
            await PostgresExpeditionDeckStore.AuthorizeAsync(connection, transaction, session, cancellationToken);
        }

        await using (var replay = new NpgsqlCommand(
            "SELECT auth_id,response_json FROM player_expedition_discard_operations " +
            "WHERE user_id=@user_id AND operation_key=@key;", connection, transaction))
        {
            replay.Parameters.AddWithValue("user_id", command.UserId);
            replay.Parameters.AddWithValue("key", key);
            await using var reader = await replay.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken))
            {
                if (reader.GetInt64(0) != command.AuthId)
                    throw new ExpeditionStateException("expedition_discard_operation_conflict", "此操作已用于其他绘马，请重新选择。");
                return reader.GetString(1);
            }
        }
        await RefreshAsync(connection, transaction, command.UserId, command.DiscardedAtUtc, cancellationToken);
        var existing = await ReadForUpdateAsync(connection, transaction, command.UserId, command.AuthId, cancellationToken);
        ExpeditionRequestState discarded;
        string response;
        if (existing?.Status == ExpeditionLifecycleStatus.Discarded)
        {
            discarded = existing;
            await using var replay = new NpgsqlCommand(
                "SELECT response_json FROM player_expedition_discard_operations " +
                "WHERE user_id=@user_id AND run_id=@run_id ORDER BY created_at LIMIT 1;", connection, transaction);
            replay.Parameters.AddWithValue("user_id", command.UserId);
            replay.Parameters.AddWithValue("run_id", existing.RunId);
            response = await replay.ExecuteScalarAsync(cancellationToken) as string
                ?? throw new ExpeditionStateException("expedition_offer_expired", "该绘马已因委托过期而废弃，请刷新远征列表。");
        }
        else
        {
            discarded = ExpeditionDiscardPolicy.Apply(existing, command);
            if (existing?.Status == ExpeditionLifecycleStatus.Before)
            {
                await using var update = new NpgsqlCommand(
                    "UPDATE player_expeditions SET status=40,is_expired=FALSE,reduced_time=0,updated_at=@now " +
                    "WHERE user_id=@user_id AND auth_id=@auth_id;",
                    connection, transaction);
                update.Parameters.AddWithValue("user_id", command.UserId);
                update.Parameters.AddWithValue("auth_id", command.AuthId);
                update.Parameters.AddWithValue("now", command.DiscardedAtUtc.ToUniversalTime());
                await update.ExecuteNonQueryAsync(cancellationToken);
            }
            else
            {
                // A projected permanent Before offer has no row, or follows a claimed
                // run. Materialize a new discarded offer, never a fake claimed result.
                await using var insert = new NpgsqlCommand(
                    """
                    INSERT INTO player_expeditions(user_id,auth_id,run_id,request_revision,reward_revision,
                        status,position,event_id,request_id,deck_id,strength,order_available_at,received_at,
                        end_at,duration_seconds,reduced_time,is_expired,deck_json,accept_fingerprint,updated_at)
                    VALUES(@user_id,@auth_id,@run_id,@request_revision,NULL,40,@position,@event_id,@request_id,
                        0,0,@order_available_at,@received_at,@end_at,@duration_seconds,0,FALSE,'[]',NULL,@updated_at)
                    ON CONFLICT(user_id,auth_id) DO UPDATE SET run_id=EXCLUDED.run_id,
                        request_revision=EXCLUDED.request_revision,reward_revision=NULL,status=40,deck_id=0,strength=0,
                        order_available_at=EXCLUDED.order_available_at,received_at=EXCLUDED.received_at,
                        end_at=EXCLUDED.end_at,duration_seconds=EXCLUDED.duration_seconds,reduced_time=0,
                        is_expired=FALSE,deck_json='[]',accept_fingerprint=NULL,finish_fingerprint=NULL,
                        finish_response_json=NULL,claimed_at=NULL,updated_at=EXCLUDED.updated_at;
                    """, connection, transaction);
                AddStateParameters(insert, discarded);
                await insert.ExecuteNonQueryAsync(cancellationToken);
            }
            await RefreshAsync(connection, transaction, command.UserId, command.DiscardedAtUtc.ToUniversalTime(), cancellationToken);
            var requests = await ReadActiveForUpdateAsync(connection, transaction, command.UserId, cancellationToken);
            response = command.ResponseFactory(requests);
        }
        await using (var save = new NpgsqlCommand(
            "INSERT INTO player_expedition_discard_operations(user_id,operation_key,auth_id,run_id,response_json,created_at) " +
            "VALUES(@user_id,@key,@auth_id,@run_id,@response,@now);", connection, transaction))
        {
            save.Parameters.AddWithValue("user_id", command.UserId);
            save.Parameters.AddWithValue("key", key);
            save.Parameters.AddWithValue("auth_id", command.AuthId);
            save.Parameters.AddWithValue("run_id", discarded.RunId);
            save.Parameters.AddWithValue("response", response);
            save.Parameters.AddWithValue("now", command.DiscardedAtUtc.ToUniversalTime());
            await save.ExecuteNonQueryAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
        return response;
    }
}
