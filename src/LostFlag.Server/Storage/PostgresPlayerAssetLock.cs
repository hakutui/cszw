using Npgsql;

namespace LostFlag.Server.Storage;

internal static class PostgresPlayerAssetLock
{
    private const long LockNamespace = 0x4C46415300000000L;

    public static async Task AcquireAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long userId,
        CancellationToken cancellationToken)
    {
        const string sql = "SELECT pg_advisory_xact_lock(@lock_key);";
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue(
            "lock_key",
            unchecked(LockNamespace ^ userId));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}
