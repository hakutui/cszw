using Npgsql;

namespace LostFlag.Server.Storage;

internal sealed partial class PostgresExpeditionStore
{
    internal const int DrawingCapacity = 5;

    // The caller holds the common player asset lock. Gifts are released only by
    // explicit present-box selection; an empty slot never promotes a hidden row.
    internal static async Task RefreshDrawingCapacityAsync(NpgsqlConnection connection,
        NpgsqlTransaction transaction, long userId, DateTimeOffset nowUtc, CancellationToken cancellationToken)
    {
        await RefreshAsync(connection, transaction, userId, nowUtc, cancellationToken);
    }

    private static Task RebalanceDrawingCapacityAsync(NpgsqlConnection connection,
        NpgsqlTransaction transaction, long userId, DateTimeOffset nowUtc,CancellationToken cancellationToken) =>
        PostgresExpeditionPresentbox.SyncAsync(connection,transaction,userId,nowUtc,cancellationToken);

    // Keep only a native window of expiry notices/empty-slot tombstones. The
    // latter are required because native UserData does not clear slots for [].
    // Do not LIMIT running trips: old seven-trip accounts must still settle.
    private const string VisibleStatePredicate = """
        NOT capacity_overflow AND (
            status IN (20,30,50) OR
            auth_id=@permanent_auth OR
            auth_id IN (SELECT DISTINCT ON (position) auth_id FROM player_expeditions
                WHERE user_id=@user_id AND status=40 AND NOT capacity_overflow AND is_expired
                ORDER BY position,auth_id DESC LIMIT 7) OR
            auth_id IN (SELECT DISTINCT ON (position) auth_id FROM player_expeditions
                WHERE user_id=@user_id AND status=40 AND NOT capacity_overflow AND NOT is_expired
                ORDER BY position,auth_id DESC LIMIT 7)
        ) AND status<>60
        """;
}
