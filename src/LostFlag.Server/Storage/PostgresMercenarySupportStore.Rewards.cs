using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using Npgsql;

namespace LostFlag.Server.Storage;

internal sealed partial class PostgresMercenarySupportStore
{
    public async Task<MercenarySupportResult> ReceiveAsync(
        FriendSession session, string? operationId, CancellationToken cancellationToken)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await PostgresPlayerAssetLock.AcquireAsync(connection, transaction, session.UserId, cancellationToken);
        if (!await AuthorizeAsync(connection, transaction, session, locking: true, cancellationToken))
            return new(MercenarySupportStatus.Unauthorized);
        // Evaluate the short transport-replay window after waiting for the player's lock.
        var now = clock.GetUtcNow();
        const string fingerprint = "mercenary-receive-empty-body/v1";
        if (operationId is null)
        {
            await using var previous = new NpgsqlCommand("SELECT response_json::text FROM player_operations " +
                "WHERE user_id=@user AND route=@route AND operation_id LIKE 'legacy-receive:%' " +
                "AND state='completed' AND request_fingerprint=@fingerprint AND updated_at>=@since " +
                "ORDER BY updated_at DESC,operation_id DESC LIMIT 1;", connection, transaction);
            previous.Parameters.AddWithValue("user", session.UserId);
            previous.Parameters.AddWithValue("route", MercenaryRewardPolicy.ReceiveRoute);
            previous.Parameters.AddWithValue("fingerprint", fingerprint);
            previous.Parameters.AddWithValue("since", now.Subtract(MercenaryRewardPolicy.LegacyReplayWindow));
            if (await previous.ExecuteScalarAsync(cancellationToken) is string response)
            {
                await transaction.CommitAsync(cancellationToken);
                return new(MercenarySupportStatus.Replayed, response);
            }
            operationId = $"legacy-receive:{Guid.NewGuid():N}";
        }
        var claim = await PostgresPlayerOperationStore.ClaimAsync(connection, transaction, session.UserId,
            MercenaryRewardPolicy.ReceiveRoute, operationId, fingerprint, now, cancellationToken);
        if (claim.Status == PostgresPlayerOperationClaimStatus.Replayed)
        {
            await transaction.CommitAsync(cancellationToken);
            return new(MercenarySupportStatus.Replayed, claim.ResponseJson);
        }
        if (claim.Status != PostgresPlayerOperationClaimStatus.Started)
            return new(MercenarySupportStatus.Conflict);
        var rows = await ReadRowsAsync(connection, transaction, session.UserId, cancellationToken);
        var responseJson = await PostgresMercenaryRewards.CollectAsync(connection, transaction, session.UserId,
            $"mercenary-receive:{operationId}", now, assets,
            rewards =>
            {
                var body = MercenarySupportFlowService.BuildResponse(session.UserId, rows, saving: true);
                body["mercenary_rewards"] = rewards;
                return body.ToJsonString();
            }, cancellationToken);
        await PostgresPlayerOperationStore.CompleteAsync(connection, transaction, session.UserId,
            MercenaryRewardPolicy.ReceiveRoute, operationId, fingerprint, responseJson, now, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new(MercenarySupportStatus.Completed, responseJson);
    }
}
