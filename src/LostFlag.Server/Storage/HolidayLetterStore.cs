using LostFlag.Server.Application;
using Npgsql;
namespace LostFlag.Server.Storage;

public interface IHolidayLetterStore
{
    Task<PresentboxDeliveryResult?> DeliverAsync(long userId, HolidayLetterEvent holiday,
        DateTimeOffset now, CancellationToken ct);
}
public sealed class PostgresHolidayLetterStore(IConfiguration configuration, HolidayLetterCatalog catalog) : IHolidayLetterStore
{
    private readonly string connectionString = configuration.GetConnectionString("LostFlag")
        ?? throw new InvalidOperationException("PostgreSQL connection required.");
    public async Task<PresentboxDeliveryResult?> DeliverAsync(long userId, HolidayLetterEvent holiday,
        DateTimeOffset now, CancellationToken ct)
    {
        if (now < holiday.StartsAt || now >= holiday.EndsAt) return null;
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        await PostgresPlayerAssetLock.AcquireAsync(connection, transaction, userId, ct);
        // Account + event, never unit: changing the home selection cannot multiply rewards.
        await using var existing = new NpgsqlCommand(
            "SELECT 1 FROM player_present_inbox WHERE user_id=@user AND delivery_key=@key;", connection, transaction);
        existing.Parameters.AddWithValue("user", userId);
        existing.Parameters.AddWithValue("key", HolidayLetterCatalog.Key(holiday));
        if (await existing.ExecuteScalarAsync(ct) is not null)
        {
            await transaction.CommitAsync(ct);
            return null;
        }
        // Freeze the saved home unit, not the profile list or a stale request snapshot.
        await using var selection = new NpgsqlCommand(
            "SELECT favorite_unit_id FROM players WHERE user_id=@user AND is_created FOR SHARE;", connection, transaction);
        selection.Parameters.AddWithValue("user", userId);
        if (await selection.ExecuteScalarAsync(ct) is not int unitId)
        {
            await transaction.CommitAsync(ct);
            return null;
        }
        var result = await PostgresPresentboxStore.DeliverInTransactionAsync(connection, transaction,
            catalog.BuildDelivery(holiday, unitId, userId, now), ct);
        if (result.Status != PresentboxDeliveryStatus.Created) throw new InvalidOperationException("Holiday delivery conflict.");
        await transaction.CommitAsync(ct);
        return result;
    }
}
public sealed class InMemoryHolidayLetterStore(IPlayerStore players, IPresentboxStore inbox,
    HolidayLetterCatalog catalog) : IHolidayLetterStore
{
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly HashSet<(long UserId, string EventId)> delivered = [];
    public async Task<PresentboxDeliveryResult?> DeliverAsync(long userId, HolidayLetterEvent holiday,
        DateTimeOffset now, CancellationToken ct)
    {
        if (now < holiday.StartsAt || now >= holiday.EndsAt) return null;
        await gate.WaitAsync(ct);
        try
        {
            var key = (userId, holiday.Id);
            if (delivered.Contains(key)) return null;
            if (await players.GetByUserIdAsync(userId, ct) is not { IsCreated: true } player) return null;
            var result = await inbox.DeliverAsync(catalog.BuildDelivery(holiday, player.FavoriteUnitId, userId, now), ct);
            if (result.Status == PresentboxDeliveryStatus.Conflict) throw new InvalidOperationException("Holiday delivery conflict.");
            delivered.Add(key);
            return result;
        }
        finally { gate.Release(); }
    }
}
