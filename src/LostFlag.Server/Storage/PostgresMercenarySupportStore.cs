using System.Data;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using Npgsql;

namespace LostFlag.Server.Storage;

internal sealed partial class PostgresMercenarySupportStore : IMercenarySupportStore, IMercenaryRewardStore
{
    private readonly string connectionString;
    private readonly AlphaPlayableUnitCatalog unitCatalog;
    private readonly PostgresPlayerAssetStore assets;
    private readonly TimeProvider clock;

    public PostgresMercenarySupportStore(IConfiguration configuration, AlphaPlayableUnitCatalog unitCatalog,
        PostgresPlayerAssetStore? assets = null, TimeProvider? clock = null)
    {
        connectionString = configuration.GetConnectionString("LostFlag")
            ?? throw new InvalidOperationException("ConnectionStrings:LostFlag is required.");
        this.unitCatalog = unitCatalog;
        this.assets = assets ?? new PostgresPlayerAssetStore(configuration);
        this.clock = clock ?? TimeProvider.System;
    }

    public async Task<IReadOnlyList<MercenarySupportRecord>?> ReadAsync(FriendSession session, CancellationToken cancellationToken)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken);
        if (!await AuthorizeAsync(connection, transaction, session, locking: false, cancellationToken)) return null;
        var rows = await ReadRowsAsync(connection, transaction, session.UserId, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return rows;
    }

    public async Task<MercenarySupportResult> SaveAsync(
        MercenarySupportCommand command, Func<IReadOnlyList<MercenarySupportRecord>, string> responseFactory,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(responseFactory);
        if (!MercenarySupportPolicy.TryNormalize(command.Selections, out var selections) ||
            !string.Equals(command.RequestFingerprint, MercenarySupportPolicy.Fingerprint(selections), StringComparison.Ordinal))
            return new(MercenarySupportStatus.InvalidSelection);
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        // Same asset lock as sale/stock/cultivation; validation and replacement cannot race them.
        await PostgresPlayerAssetLock.AcquireAsync(connection, transaction, command.Session.UserId, cancellationToken);
        if (!await AuthorizeAsync(connection, transaction, command.Session, locking: true, cancellationToken))
            return new(MercenarySupportStatus.Unauthorized);
        var claim = await PostgresPlayerOperationStore.ClaimAsync(connection, transaction, command.Session.UserId,
            MercenarySupportPolicy.Route, command.OperationId, command.RequestFingerprint, command.RequestedAtUtc, cancellationToken);
        if (claim.Status == PostgresPlayerOperationClaimStatus.Replayed)
        {
            await transaction.CommitAsync(cancellationToken);
            return new(MercenarySupportStatus.Replayed, claim.ResponseJson);
        }
        if (claim.Status != PostgresPlayerOperationClaimStatus.Started) return new(MercenarySupportStatus.Conflict);
        var validation = await ValidateOwnershipAsync(connection, transaction, command.Session.UserId, selections, cancellationToken);
        if (validation.Status != MercenarySupportStatus.Completed) return validation;
        var previous = await ReadRowsAsync(connection, transaction, command.Session.UserId, cancellationToken);
        var retained = previous.Where(row => selections.Any(selection => SameSelection(row, selection))).ToArray();
        var removed = previous.Except(retained).Select(row => row.MercenaryId).ToArray();
        if (removed.Length > 0)
        {
            await using var delete = new NpgsqlCommand(
                "DELETE FROM player_mercenary_supports WHERE user_id = @user_id AND mercenary_id = ANY(@slots);",
                connection, transaction);
            delete.Parameters.AddWithValue("user_id", command.Session.UserId);
            delete.Parameters.AddWithValue("slots", removed);
            await delete.ExecuteNonQueryAsync(cancellationToken);
        }
        // Delete all changed slots first, so swapping two occupied units/gears respects UNIQUE constraints.
        foreach (var selection in selections.Where(selection => !retained.Any(row => row.MercenaryId == selection.MercenaryId)))
        {
            await using var insert = new NpgsqlCommand(
                "INSERT INTO player_mercenary_supports(user_id,mercenary_id,unit_id,revision,updated_at) " +
                "VALUES(@user_id,@slot,@unit_id,@revision,@updated_at);", connection, transaction);
            insert.Parameters.AddWithValue("user_id", command.Session.UserId);
            insert.Parameters.AddWithValue("slot", selection.MercenaryId);
            insert.Parameters.AddWithValue("unit_id", selection.UnitId);
            insert.Parameters.AddWithValue("revision", MercenarySupportPolicy.Revision);
            insert.Parameters.AddWithValue("updated_at", command.RequestedAtUtc.ToUniversalTime());
            await insert.ExecuteNonQueryAsync(cancellationToken);
            foreach (var gear in selection.Equipments)
            {
                await using var insertGear = new NpgsqlCommand(
                    "INSERT INTO player_mercenary_support_equipments(user_id,mercenary_id,slot,equipment_auth_id) " +
                    "VALUES(@user_id,@mercenary_id,@slot,@auth_id);", connection, transaction);
                insertGear.Parameters.AddWithValue("user_id", command.Session.UserId);
                insertGear.Parameters.AddWithValue("mercenary_id", selection.MercenaryId);
                insertGear.Parameters.AddWithValue("slot", gear.Slot);
                insertGear.Parameters.AddWithValue("auth_id", gear.AuthId);
                await insertGear.ExecuteNonQueryAsync(cancellationToken);
            }
        }
        var rows = await ReadRowsAsync(connection, transaction, command.Session.UserId, cancellationToken);
        var response = await PostgresMercenaryRewards.CollectAsync(connection, transaction, command.Session.UserId,
            $"mercenary-start:{command.OperationId}", clock.GetUtcNow(), assets,
            rewards =>
            {
                if (JsonNode.Parse(responseFactory(rows)) is not JsonObject body)
                    throw new InvalidOperationException("支援配置响应快照无效。");
                body["mercenary_rewards"] = rewards;
                return body.ToJsonString();
            }, cancellationToken);
        await PostgresPlayerOperationStore.CompleteAsync(connection, transaction, command.Session.UserId,
            MercenarySupportPolicy.Route, command.OperationId, command.RequestFingerprint, response, command.RequestedAtUtc, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new(MercenarySupportStatus.Completed, response);
        // All unsuccessful paths dispose the transaction without committing either selection or operation.
    }

    private async Task<MercenarySupportResult> ValidateOwnershipAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, long userId,
        IReadOnlyList<MercenarySupportSelection> selections, CancellationToken cancellationToken)
    {
        foreach (var selection in selections.OrderBy(selection => selection.UnitId))
        {
            if (!unitCatalog.TryGetUnit(selection.UnitId, out _)) return new(MercenarySupportStatus.InvalidSelection);
            await using var unit = new NpgsqlCommand(
                "SELECT unit_rank FROM player_units WHERE user_id = @user_id AND unit_id = @unit_id FOR UPDATE;",
                connection, transaction);
            unit.Parameters.AddWithValue("user_id", userId);
            unit.Parameters.AddWithValue("unit_id", selection.UnitId);
            var rank = await unit.ExecuteScalarAsync(cancellationToken);
            if (rank is not int unitRank) return new(MercenarySupportStatus.UnitNotOwned);
            if (!UnitRankEquipmentSlotPolicy.TryGetAllowedSlotCount(unitCatalog, selection.UnitId, unitRank, out var slotCount))
                return new(MercenarySupportStatus.InvalidSelection);
            if (selection.Equipments.FirstOrDefault(gear => gear.Slot > slotCount) is { } rejected)
                return new(MercenarySupportStatus.EquipmentSlotLocked, SlotRejection:
                    new(userId, selection.MercenaryId, selection.UnitId, unitRank, slotCount,
                        rejected.Slot, rejected.AuthId));
        }
        foreach (var gear in selections.SelectMany(selection => selection.Equipments).OrderBy(gear => gear.AuthId))
        {
            await using var query = new NpgsqlCommand(
                "SELECT warehouse_id FROM player_equipments WHERE user_id = @user_id AND auth_id = @auth_id " +
                "AND sold_at IS NULL AND consumed_at IS NULL AND consumed_by_enhancement_id IS NULL " +
                "AND consumed_by_enhancement_v2_id IS NULL AND consumed_by_extension_id IS NULL FOR UPDATE;",
                connection, transaction);
            query.Parameters.AddWithValue("user_id", userId);
            query.Parameters.AddWithValue("auth_id", gear.AuthId);
            var warehouse = await query.ExecuteScalarAsync(cancellationToken);
            if (warehouse is null) return new(MercenarySupportStatus.EquipmentNotOwned);
            if (warehouse is not DBNull) return new(MercenarySupportStatus.EquipmentInWarehouse);
        }
        return new(MercenarySupportStatus.Completed);
    }

    private static bool SameSelection(MercenarySupportRecord row, MercenarySupportSelection selection) =>
        row.MercenaryId == selection.MercenaryId && row.UnitId == selection.UnitId &&
        row.Equipments.SequenceEqual(selection.Equipments);

    private static async Task<bool> AuthorizeAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        FriendSession session, bool locking, CancellationToken cancellationToken)
    {
        if (session.UserId <= 0 || string.IsNullOrWhiteSpace(session.AccessToken) ||
            string.IsNullOrWhiteSpace(session.SessionId) || string.IsNullOrWhiteSpace(session.DeviceUuid)) return false;
        await using var query = new NpgsqlCommand(
            "SELECT 1 FROM players WHERE user_id = @user_id AND access_token = @token " +
            "AND session_id = @session AND device_uuid = @uuid AND is_created" + (locking ? " FOR UPDATE;" : ";"),
            connection, transaction);
        query.Parameters.AddWithValue("user_id", session.UserId);
        query.Parameters.AddWithValue("token", session.AccessToken);
        query.Parameters.AddWithValue("session", session.SessionId);
        query.Parameters.AddWithValue("uuid", session.DeviceUuid);
        return await query.ExecuteScalarAsync(cancellationToken) is not null;
    }

    private static async Task<IReadOnlyList<MercenarySupportRecord>> ReadRowsAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, long userId, CancellationToken cancellationToken)
    {
        await using var query = new NpgsqlCommand(
            "SELECT s.mercenary_id,s.auth_id,s.unit_id,e.slot,e.equipment_auth_id FROM player_mercenary_supports s " +
            "LEFT JOIN player_mercenary_support_equipments e ON e.user_id=s.user_id AND e.mercenary_id=s.mercenary_id " +
            "WHERE s.user_id=@user_id ORDER BY s.mercenary_id,e.slot;", connection, transaction);
        query.Parameters.AddWithValue("user_id", userId);
        await using var reader = await query.ExecuteReaderAsync(cancellationToken);
        var rows = new Dictionary<int, (int AuthId, int UnitId, List<PlayerDeckEquipmentRecord> Gear)>();
        while (await reader.ReadAsync(cancellationToken))
        {
            var slot = reader.GetInt32(0);
            if (!rows.TryGetValue(slot, out var row))
            {
                row = (reader.GetInt32(1), reader.GetInt32(2), []);
                rows.Add(slot, row);
            }
            if (!reader.IsDBNull(3)) row.Gear.Add(new PlayerDeckEquipmentRecord(reader.GetInt32(3), reader.GetInt32(4)));
        }
        return rows.OrderBy(pair => pair.Key).Select(pair =>
            new MercenarySupportRecord(pair.Key, pair.Value.AuthId, pair.Value.UnitId, pair.Value.Gear.ToArray())).ToArray();
    }
}
