using Npgsql;

namespace LostFlag.Server.Storage;

internal sealed partial class PostgresExpeditionStore
{
    internal async Task<IReadOnlyList<ExpeditionRequestState>> ReadRunningResponseStatesAsync(
        long userId, CancellationToken cancellationToken)
    {
        // Response repair must not run ListAsync's expiry/capacity maintenance
        // after a successful settlement. One read keeps each row's run identity,
        // team and real deadline together without changing the operation receipt.
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            $"SELECT {StateColumns} FROM player_expeditions " +
            "WHERE user_id=@user_id AND status IN (30,50) ORDER BY position,auth_id;", connection);
        command.Parameters.AddWithValue("user_id", userId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var states = new List<ExpeditionRequestState>();
        while (await reader.ReadAsync(cancellationToken)) states.Add(ReadState(reader));
        return states;
    }
}
