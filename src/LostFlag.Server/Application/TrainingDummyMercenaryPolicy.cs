using System.Text.Json.Nodes;
using LostFlag.Server.Storage;
using Npgsql;

namespace LostFlag.Server.Application;

// Practice grants no borrower growth, support cooldown or owner reward. The
// selected support must still belong to a visible owner and match current gear.
internal static class TrainingDummyMercenaryPolicy
{
    public static async Task ValidateAsync(JsonArray positions, long borrower,
        IConfiguration? configuration, AlphaPlayableUnitCatalog units, CancellationToken ct)
    {
        var guests = GameplayMercenarySelection.Nested(positions, borrower);
        if (guests.Count == 0) return;
        if (guests.Count != 1 || configuration is null ||
            !string.Equals(configuration["Storage:Provider"], "Postgres", StringComparison.OrdinalIgnoreCase))
            throw GameplayMercenarySelection.Invalid("training_guest_backend");
        await using var connection = new NpgsqlConnection(configuration.GetConnectionString("LostFlag"));
        await connection.OpenAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        await GameplayMercenarySelection.LockAsync(connection, transaction, borrower, guests, ct);
        var guest = guests[0];
        _ = await PostgresMercenaryBorrowSnapshotLoader.LoadAsync(connection, transaction, borrower,
            new(guest.OwnerUserId, guest.MercenaryId, guest.AuthId,
                PostgresMercenaryBorrowSnapshotLoader.Revision), guest.UnitId, units, ct)
            ?? throw GameplayMercenarySelection.Invalid("training_guest_snapshot_missing");
        await transaction.CommitAsync(ct);
    }
}
