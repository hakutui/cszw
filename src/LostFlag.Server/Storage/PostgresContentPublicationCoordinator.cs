using Npgsql;

namespace LostFlag.Server.Storage;

/// <summary>
/// Serializes changes to the published content release, event deployment,
/// and event-shop revision so cross-domain validation remains true through
/// the publication commit.
/// </summary>
internal static class PostgresContentPublicationCoordinator
{
    public static async Task AcquireAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(transaction);

        await using var command = new NpgsqlCommand(
            "SELECT pg_advisory_xact_lock(hashtext('lostflag:content-publication:mutate'));",
            connection,
            transaction);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}
