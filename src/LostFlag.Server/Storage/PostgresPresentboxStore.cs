using LostFlag.Server.Application;
using Npgsql;

namespace LostFlag.Server.Storage;

internal sealed partial class PostgresPresentboxStore(
    IConfiguration configuration,
    PostgresPlayerAssetStore assetStore,
    EquipmentProtocolProjection equipmentProtocol,
    AlphaPlayableUnitCatalog? units = null,
    UnitSkillLevelUpCatalog? skills = null) : IPresentboxStore
{
    private sealed record PresentboxRow(PresentboxItem Item, string State);
    private sealed record ListSnapshot(bool Ascending, IReadOnlyList<int> SlotIds);

    private readonly string connectionString =
        configuration.GetConnectionString("LostFlag")
        ?? throw new InvalidOperationException("ConnectionStrings:LostFlag is required.");

    public string ProviderName => "Postgres";

    public async Task<IReadOnlyList<PresentboxItem>> ListHolidayLettersAsync(
        long userId, DateTimeOffset nowUtc, CancellationToken cancellationToken)
    {
        if (userId <= 0) throw new ArgumentOutOfRangeException(nameof(userId));
        const string sql = """
            SELECT slot_id, user_id, delivery_key, source_kind, source_id,
                   assortment_type, asset_id, amount, message, posted_at,
                   expires_at, state, received_at, loss_reason
            FROM player_present_inbox
            WHERE user_id = @user_id AND source_kind = 'holiday_letter'
              AND delivery_key LIKE 'holiday-letter:%'
              AND posted_at <= @now
              AND ((posted_at AT TIME ZONE 'UTC') + INTERVAL '30 years') AT TIME ZONE 'UTC' > @now
            ORDER BY posted_at DESC, slot_id DESC;
            """;
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("user_id", userId);
        command.Parameters.AddWithValue("now", nowUtc.ToUniversalTime());
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var letters = new List<PresentboxItem>();
        while (await reader.ReadAsync(cancellationToken)) letters.Add(ReadRow(reader).Item);
        return letters;
    }

    public async Task InitializeAsync(CancellationToken cancellationToken)
    {
        const string sql =
            """
            SELECT slot_id, user_id, delivery_key, delivery_fingerprint,
                   source_kind, source_id, assortment_type, asset_id, amount,
                   message, posted_at, expires_at, state, received_at,
                   received_operation_id, source_actor_id, created_at
            FROM player_present_inbox
            LIMIT 0;
            SELECT user_id, snapshot_id, is_ascending, slot_ids, created_at, expires_at
            FROM player_present_list_snapshots
            LIMIT 0;
            """;
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<PresentboxPage> ListAsync(
        long userId,
        int offset,
        bool ascending,
        string snapshotId,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken)
    {
        if (userId <= 0 ||
            offset < 0 ||
            string.IsNullOrWhiteSpace(snapshotId) ||
            snapshotId.Length > 160)
        {
            throw new ArgumentOutOfRangeException();
        }

        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await PostgresPlayerAssetLock.AcquireAsync(connection,transaction,userId,cancellationToken);
        await PostgresExpeditionStore.RefreshDrawingCapacityAsync(connection,transaction,userId,nowUtc,cancellationToken);
        await ExpirePendingAsync(
            connection,
            transaction,
            userId,
            nowUtc,
            slotIds: null,
            cancellationToken);
        var snapshot = await GetOrCreateListSnapshotAsync(
            connection,
            transaction,
            userId,
            snapshotId,
            offset,
            ascending,
            nowUtc,
            cancellationToken);

        var totalCount = await CountPendingInTransactionAsync(connection, transaction, userId, nowUtc, cancellationToken);

        var pageSlotIds = snapshot.SlotIds.ToArray();
        if (pageSlotIds.Length == 0)
        {
            await transaction.CommitAsync(cancellationToken);
            return new PresentboxPage([], totalCount);
        }

        var direction = snapshot.Ascending ? "ASC" : "DESC";
        var listSql =
            $"""
            SELECT slot_id, user_id, delivery_key, source_kind, source_id,
                   assortment_type, asset_id, amount, message, posted_at,
                   expires_at, state, received_at, loss_reason
            FROM player_present_inbox
            WHERE user_id = @user_id
              AND slot_id = ANY (@slot_ids)
              AND state = 'pending'
              AND posted_at <= @now
              AND expires_at > @now
            ORDER BY posted_at {direction}, slot_id {direction}
            ;
            """;
        await using var list = new NpgsqlCommand(listSql, connection, transaction);
        list.Parameters.AddWithValue("user_id", userId);
        list.Parameters.AddWithValue("slot_ids", pageSlotIds);
        list.Parameters.AddWithValue("now", nowUtc.ToUniversalTime());
        await using var reader = await list.ExecuteReaderAsync(cancellationToken);
        var items = new List<PresentboxItem>();
        while (await reader.ReadAsync(cancellationToken))
        {
            items.Add(ReadRow(reader).Item);
        }

        await reader.DisposeAsync();
        await transaction.CommitAsync(cancellationToken);
        return new PresentboxPage(items, totalCount);
    }

    public async Task<PresentboxDeliveryResult> DeliverAsync(
        PresentboxDeliveryCommand command,
        CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        PresentboxUnitRewardPolicy.Validate(command, units);
        if (command.AssortmentType == PresentboxUnitRewardPolicy.AssortmentType && skills is null)
            throw new ArgumentException("Character gifts require the skill catalog.", nameof(command));
        var result = await DeliverInTransactionAsync(
            connection,
            transaction,
            command,
            cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return result;
    }

    public async Task<IReadOnlyList<PresentboxItem>> DeliverBatchAsync(
        IReadOnlyList<PresentboxDeliveryCommand> commands,
        PresentboxBatchAuditCommand? audit,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(commands);
        if (commands.Count is < 1 or > 20)
        {
            throw new ArgumentOutOfRangeException(nameof(commands));
        }

        foreach (var delivery in commands)
        {
            PresentboxUnitRewardPolicy.Validate(delivery, units);
            if (delivery.AssortmentType == PresentboxUnitRewardPolicy.AssortmentType && skills is null)
                throw new ArgumentException("Character gifts require the skill catalog.", nameof(commands));
        }
        var normalizedAudit = audit is null
            ? null
            : PresentboxPolicy.NormalizeBatchAudit(audit);

        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var items = new List<PresentboxItem>(commands.Count);
        var created = false;
        // A multi-player batch must take the shared asset locks in one order.
        foreach (var userId in commands.Select(command => command.UserId).Distinct().Order())
            await PostgresPlayerAssetLock.AcquireAsync(connection, transaction, userId, cancellationToken);
        foreach (var command in commands)
        {
            var result = await DeliverInTransactionAsync(
                connection,
                transaction,
                command,
                cancellationToken);
            if (result.Status == PresentboxDeliveryStatus.Conflict || result.Item is null)
            {
                throw new InvalidOperationException(
                    "A present-box batch contains a conflicting delivery key.");
            }

            items.Add(result.Item);
            created |= result.Status == PresentboxDeliveryStatus.Created;
        }

        if (created && normalizedAudit is not null)
        {
            await PostgresAuditWriter.AppendAsync(
                connection,
                transaction,
                normalizedAudit.ActorId,
                normalizedAudit.Action,
                normalizedAudit.ObjectType,
                normalizedAudit.ObjectId,
                normalizedAudit.RequestId,
                normalizedAudit.Reason,
                normalizedAudit.BeforeSummary,
                normalizedAudit.AfterSummary,
                normalizedAudit.CreatedAtUtc,
                cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
        return items;
    }

    internal static Task<PresentboxDeliveryResult> DeliverInTransactionAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        PresentboxDeliveryCommand command,
        CancellationToken cancellationToken) =>
        DeliverInTransactionAsync(connection, transaction, command, cancellationToken, command.PostedAtUtc);

    internal static async Task<PresentboxDeliveryResult> DeliverInTransactionAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        PresentboxDeliveryCommand command,
        CancellationToken cancellationToken,
        DateTimeOffset deliveredAtUtc)
    {
        var normalized = PresentboxPolicy.NormalizeDelivery(command);
        var fingerprint = PresentboxPolicy.DeliveryFingerprint(normalized);
        var expiresAtUtc = PresentboxPolicy.ResolveExpiresAt(normalized);
        await PostgresPlayerAssetLock.AcquireAsync(connection, transaction, normalized.UserId, cancellationToken);
        await SetClockAsync(connection, transaction, deliveredAtUtc, cancellationToken);
        const string insertSql =
            """
            INSERT INTO player_present_inbox
                (user_id, delivery_key, delivery_fingerprint, source_kind,
                 source_id, assortment_type, asset_id, amount, message,
                 posted_at, expires_at, state, source_actor_id, created_at)
            VALUES
                (@user_id, @delivery_key, @delivery_fingerprint, @source_kind,
                 @source_id, @assortment_type, @asset_id, @amount, @message,
                 @posted_at, @expires_at, 'pending', @source_actor_id, @created_at)
            ON CONFLICT (user_id, delivery_key) DO NOTHING
            RETURNING slot_id;
            """;
        await using var insert = new NpgsqlCommand(insertSql, connection, transaction);
        AddDeliveryParameters(insert, normalized, fingerprint, expiresAtUtc);
        var inserted = await insert.ExecuteScalarAsync(cancellationToken);
        if (inserted is not null and not DBNull)
        {
            var item = await ReadBySlotAsync(
                connection,
                transaction,
                normalized.UserId,
                (int)inserted,
                cancellationToken)
                ?? throw new InvalidOperationException("Inserted present-box row could not be read.");
            if (normalized.AuditAction is not null)
            {
                await PostgresAuditWriter.AppendAsync(
                    connection,
                    transaction,
                    normalized.SourceActorId,
                    normalized.AuditAction,
                    "presentbox_delivery",
                    item.Item.SlotId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    normalized.AuditRequestId,
                    normalized.AuditReason,
                    null,
                    AuditSummary(item.Item),
                    normalized.PostedAtUtc,
                    cancellationToken);
            }

            return new PresentboxDeliveryResult(PresentboxDeliveryStatus.Created, item.Item);
        }

        const string replaySql =
            """
            SELECT slot_id, user_id, delivery_key, source_kind, source_id,
                   assortment_type, asset_id, amount, message, posted_at,
                   expires_at, state, received_at, loss_reason, delivery_fingerprint
            FROM player_present_inbox
            WHERE user_id = @user_id AND delivery_key = @delivery_key
            FOR UPDATE;
            """;
        await using var replay = new NpgsqlCommand(replaySql, connection, transaction);
        replay.Parameters.AddWithValue("user_id", normalized.UserId);
        replay.Parameters.AddWithValue("delivery_key", normalized.DeliveryKey);
        await using var replayReader = await replay.ExecuteReaderAsync(cancellationToken);
        if (!await replayReader.ReadAsync(cancellationToken))
        {
            throw new InvalidOperationException(
                "Present-box delivery disappeared after a uniqueness conflict.");
        }

        var existing = ReadRow(replayReader);
        var storedFingerprint = replayReader.GetString(14);
        await replayReader.DisposeAsync();
        return string.Equals(storedFingerprint, fingerprint, StringComparison.Ordinal)
            ? new PresentboxDeliveryResult(PresentboxDeliveryStatus.Replayed, existing.Item)
            : new PresentboxDeliveryResult(PresentboxDeliveryStatus.Conflict, null);
    }

    public async Task<PresentboxReceiveResult> ReceiveAsync(
        PresentboxReceiveCommand command,
        CancellationToken cancellationToken)
    {
        PresentboxPolicy.ValidateReceive(command);
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var claim = await PostgresPlayerOperationStore.ClaimAsync(
            connection,
            transaction,
            command.UserId,
            PresentboxPolicy.ReceiveOperationRoute,
            command.OperationId,
            command.RequestFingerprint,
            command.RequestedAtUtc,
            cancellationToken);
        switch (claim.Status)
        {
            case PostgresPlayerOperationClaimStatus.Replayed:
                var replay = await PrepareReceiveResultAsync(connection, transaction, command,
                    PresentboxReceiveStatus.Replayed, claim.ResponseJson!, cancellationToken);
                await transaction.CommitAsync(cancellationToken);
                return replay;
            case PostgresPlayerOperationClaimStatus.Conflict:
                await transaction.CommitAsync(cancellationToken);
                return new PresentboxReceiveResult(PresentboxReceiveStatus.Conflict, null);
            case PostgresPlayerOperationClaimStatus.InProgress:
                await transaction.CommitAsync(cancellationToken);
                return new PresentboxReceiveResult(
                    PresentboxReceiveStatus.OperationInProgress,
                    null);
            case PostgresPlayerOperationClaimStatus.Failed:
                throw new InvalidOperationException(
                    "Present-box receive has an unsupported stored failure.");
            case PostgresPlayerOperationClaimStatus.Started:
                break;
            default:
                throw new InvalidOperationException("Unknown present-box operation claim status.");
        }

        await PostgresPlayerAssetLock.AcquireAsync(
            connection,
            transaction,
            command.UserId,
            cancellationToken);
        await PostgresExpeditionStore.RefreshDrawingCapacityAsync(connection,transaction,
            command.UserId,command.RequestedAtUtc,cancellationToken);
        var rows = await ReadRequestedForUpdateAsync(
            connection,
            transaction,
            command.UserId,
            command.SlotIds,
            cancellationToken);
        var bySlotId = rows.ToDictionary(row => row.Item.SlotId);
        var received = new List<PresentboxItem>();
        var ignored = new List<int>();
        var expired = new List<int>();
        foreach (var slotId in command.SlotIds)
        {
            if (!bySlotId.TryGetValue(slotId, out var row) ||
                PresentboxPolicy.TruncateToProtocolSecond(row.Item.PostedAtUtc) > command.PostedTimeLatestUtc ||
                string.Equals(row.State, "received", StringComparison.Ordinal) || row.Item.LossReason == "capacity")
            {
                ignored.Add(slotId);
                continue;
            }

            if (string.Equals(row.State, "expired", StringComparison.Ordinal) ||
                row.Item.ExpiresAtUtc <= command.RequestedAtUtc)
            {
                expired.Add(slotId);
                continue;
            }

            received.Add(row.Item);
        }

        if (expired.Count > 0)
        {
            await ExpirePendingAsync(
                connection,
                transaction,
                command.UserId,
                command.RequestedAtUtc,
                expired,
                cancellationToken);
        }

        // Keep whole gifts pending when there are not enough available slots. Other
        // rewards can still be received, and a successful receipt remains replayable.
        var available = Math.Max(0, LostFlag.Server.Configuration.NativeHoldingCapGameSettingsProjectionPolicy.MaxNumEquipment
            - await PostgresEquipmentPresentbox.CountBackpackAsync(connection, transaction, command.UserId, cancellationToken));
        var deferred = new List<PresentboxItem>();
        foreach (var item in received.OrderBy(item => item.SlotId))
        {
            if (!PostgresEquipmentPresentbox.IsInstancePresent(item) &&
                !PresentboxPolicy.IsOrdinaryEquipment(item.AssortmentType,item.AssetId)) continue;
            if (item.Amount > available) deferred.Add(item);
            else available -= item.Amount;
        }
        var drawingSlots = await PostgresExpeditionPresentbox.AvailableAsync(
            connection,transaction,command.UserId,cancellationToken);
        // Preserve the player's submitted selection order for the last free slots.
        foreach(var item in received.Where(PostgresExpeditionPresentbox.IsInstancePresent))
        {
            if(drawingSlots == 0) deferred.Add(item);
            else drawingSlots--;
        }
        foreach (var item in deferred)
        {
            received.Remove(item);
            ignored.Add(item.SlotId);
        }
        var receivedEquipments = new List<PlayerEquipmentRecord>();
        if (received.Count > 0)
        {
            var ledgerEntries = received
                .Where(item => !PostgresEquipmentPresentbox.IsInstancePresent(item) &&
                    !PostgresExpeditionPresentbox.IsInstancePresent(item) &&
                    !PresentboxPolicy.IsOrdinaryEquipment(item.AssortmentType, item.AssetId) &&
                    item.AssortmentType != PresentboxUnitRewardPolicy.AssortmentType)
                .OrderBy(item => item.SlotId)
                .Select(item => new PlayerAssetLedgerEntry(
                    null,
                    command.UserId,
                    $"presentbox:{item.SlotId}",
                    "presentbox",
                    item.SlotId,
                    item.AssortmentType,
                    item.AssetId,
                    item.Amount,
                    command.RequestedAtUtc))
                .ToArray();
            var inserted = await assetStore.InsertLedgerEntriesInTransactionAsync(
                connection,
                transaction,
                ledgerEntries,
                ignoreDuplicates: false,
                cancellationToken);
            if (inserted != ledgerEntries.Length)
            {
                throw new InvalidOperationException(
                    "Present-box ledger entries were not inserted exactly once.");
            }

            foreach (var item in received.Where(PostgresEquipmentPresentbox.IsInstancePresent))
                receivedEquipments.Add(await PostgresEquipmentPresentbox.ReleaseAsync(connection,transaction,
                    command.UserId,item,command.RequestedAtUtc,cancellationToken));

            foreach (var item in received
                .Where(item => !PostgresEquipmentPresentbox.IsInstancePresent(item) &&
                    PresentboxPolicy.IsOrdinaryEquipment(item.AssortmentType, item.AssetId))
                .OrderBy(item => item.SlotId))
            {
                for (long index = 0; index < item.Amount; index++)
                {
                    receivedEquipments.Add(await PostgresPlayerEquipmentStore.InsertAsync(
                        connection,
                        transaction,
                        command.UserId,
                        checked((int)item.AssetId),
                        command.RequestedAtUtc,
                        cancellationToken));
                }
            }

            foreach(var item in received.Where(PostgresExpeditionPresentbox.IsInstancePresent))
                await PostgresExpeditionPresentbox.ReleaseAsync(connection,transaction,
                    command.UserId,item,command.RequestedAtUtc,cancellationToken);

            foreach (var item in received.Where(item => item.AssortmentType == PresentboxUnitRewardPolicy.AssortmentType))
                await GrantUnitAsync(connection, transaction, command.UserId, item, command.RequestedAtUtc, cancellationToken);

            await MarkReceivedAsync(
                connection,
                transaction,
                command.UserId,
                received.Select(item => item.SlotId).ToArray(),
                command.OperationId,
                command.RequestedAtUtc,
                cancellationToken);
        }

        var afterAssets = await assetStore.ReadInTransactionAsync(
            connection,
            transaction,
            command.UserId,
            lockForUpdate: false,
            cancellationToken);
        var response = PresentboxProtocolProjection.BuildReceive(received, ignored, expired, afterAssets);
        if (receivedEquipments.Count > 0)
            response["user_equipments"] = equipmentProtocol.Build(receivedEquipments);
        if(received.Any(PostgresExpeditionPresentbox.IsInstancePresent))
            response["__refresh_expedition_requests"] = true;
        if (received.Any(item => item.AssortmentType == PresentboxUnitRewardPolicy.AssortmentType))
        {
            // Economy lock already serializes ownership. Do not upgrade the player FK
            // lock while another operation waits for that same economy lock.
            var currentPlayer = await PostgresPlayerStore.ReadSnapshotInTransactionAsync(connection, transaction, command.UserId, cancellationToken);
            var currentSkills = await PostgresBattleSettlementStore.ReadUnitSkillsAsync(connection, transaction, command.UserId, false, cancellationToken);
            response["user_units"] = PlayerProtocolProjection.BuildUserUnits(currentPlayer, skillOverrides: currentSkills);
        }
        var responseJson = response.ToJsonString();
        // Read current badges and drawing projection while rollback is still
        // possible. Replays run the same reads in their transaction so their
        // current-count behavior is retained without a post-commit dependency.
        var result = await PrepareReceiveResultAsync(connection, transaction, command,
            PresentboxReceiveStatus.Completed, responseJson, cancellationToken);
        if (deferred.Count > 0 && received.Count == 0)
        {
            // Native ignored_slots leaves the gifts pending. Do not freeze an
            // empty success receipt: the identical request must work after sale.
            await transaction.RollbackAsync(cancellationToken);
            return result;
        }

        await PostgresPlayerOperationStore.CompleteAsync(
            connection,
            transaction,
            command.UserId,
            PresentboxPolicy.ReceiveOperationRoute,
            command.OperationId,
            command.RequestFingerprint,
            responseJson,
            command.RequestedAtUtc,
            cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return result;
    }

    private static async Task<PresentboxReceiveResult> PrepareReceiveResultAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, PresentboxReceiveCommand command,
        PresentboxReceiveStatus status, string responseJson, CancellationToken cancellationToken)
    {
        var body = System.Text.Json.Nodes.JsonNode.Parse(responseJson)!.AsObject();
        if (body["__refresh_expedition_requests"]?.GetValue<bool>() == true &&
            command.ExpeditionResponseFactory is { } project)
        {
            await PostgresPlayerAssetLock.AcquireAsync(connection, transaction, command.UserId, cancellationToken);
            await PostgresExpeditionStore.RefreshDrawingCapacityAsync(connection, transaction,
                command.UserId, command.RequestedAtUtc, cancellationToken);
            var states = await PostgresExpeditionStore.ReadActiveForUpdateAsync(
                connection, transaction, command.UserId, cancellationToken);
            body["user_expedition_requests"] = project(states);
            body.Remove("__refresh_expedition_requests");
            responseJson = body.ToJsonString();
        }
        var pendingCount = await CountPendingInTransactionAsync(connection, transaction,
            command.UserId, command.RequestedAtUtc, cancellationToken);
        var notices = await ReadUnreadLossNoticeIdsAsync(connection, transaction,
            command.UserId, command.RequestedAtUtc, cancellationToken);
        return new PresentboxReceiveResult(status, responseJson)
            { PendingCount = pendingCount, UnreadLossNoticeIds = notices };
    }

    private static async Task<IReadOnlyList<PresentboxRow>> ReadRequestedForUpdateAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long userId,
        IReadOnlyList<int> slotIds,
        CancellationToken cancellationToken)
    {
        const string sql =
            """
            SELECT slot_id, user_id, delivery_key, source_kind, source_id,
                   assortment_type, asset_id, amount, message, posted_at,
                   expires_at, state, received_at, loss_reason
            FROM player_present_inbox
            WHERE user_id = @user_id AND slot_id = ANY (@slot_ids)
            ORDER BY slot_id
            FOR UPDATE;
            """;
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("user_id", userId);
        command.Parameters.AddWithValue("slot_ids", slotIds.Order().ToArray());
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var result = new List<PresentboxRow>();
        while (await reader.ReadAsync(cancellationToken))
        {
            result.Add(ReadRow(reader));
        }

        return result;
    }

    private static async Task<ListSnapshot> GetOrCreateListSnapshotAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, long userId,
        string snapshotId, int offset, bool ascending, DateTimeOffset nowUtc, CancellationToken cancellationToken)
    {
        const string readSql = """
            SELECT slot_ids[(@offset::bigint+1):(@offset::bigint+100)]
            FROM player_present_list_snapshots WHERE user_id=@user AND snapshot_id=@snapshot
                AND is_ascending=@asc AND expires_at>@now;
            """;
        async Task<int[]?> ReadPage()
        {
            await using var q = new NpgsqlCommand(readSql,connection,transaction);
            q.Parameters.AddWithValue("user",userId); q.Parameters.AddWithValue("snapshot",snapshotId);
            q.Parameters.AddWithValue("asc",ascending); q.Parameters.AddWithValue("now",nowUtc); q.Parameters.AddWithValue("offset",offset);
            return await q.ExecuteScalarAsync(cancellationToken) as int[];
        }
        if (offset>0 && await ReadPage() is { } existing) return new(ascending,existing);
        var direction=ascending ? "ASC" : "DESC";
        var sql=$"""
            INSERT INTO player_present_list_snapshots(user_id,snapshot_id,is_ascending,slot_ids,created_at,expires_at)
            SELECT @user,@snapshot,@asc,ARRAY(SELECT slot_id FROM player_present_inbox
                WHERE user_id=@user AND state='pending' AND posted_at<=@now AND expires_at>@now
                ORDER BY posted_at {direction},slot_id {direction} LIMIT 9999),@now,@expires
            ON CONFLICT(user_id,snapshot_id) DO UPDATE SET is_ascending=EXCLUDED.is_ascending,
                slot_ids=EXCLUDED.slot_ids,created_at=EXCLUDED.created_at,expires_at=EXCLUDED.expires_at;
            """;
        await using var upsert=new NpgsqlCommand(sql,connection,transaction);
        upsert.Parameters.AddWithValue("user",userId); upsert.Parameters.AddWithValue("snapshot",snapshotId);
        upsert.Parameters.AddWithValue("asc",ascending); upsert.Parameters.AddWithValue("now",nowUtc);
        upsert.Parameters.AddWithValue("expires",nowUtc+PresentboxPolicy.ListSnapshotLifetime);
        await upsert.ExecuteNonQueryAsync(cancellationToken);
        return new(ascending,await ReadPage() ?? []);
    }

    private static async Task<PresentboxRow?> ReadBySlotAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long userId,
        int slotId,
        CancellationToken cancellationToken)
    {
        const string sql =
            """
            SELECT slot_id, user_id, delivery_key, source_kind, source_id,
                   assortment_type, asset_id, amount, message, posted_at,
                   expires_at, state, received_at, loss_reason
            FROM player_present_inbox
            WHERE user_id = @user_id AND slot_id = @slot_id;
            """;
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("user_id", userId);
        command.Parameters.AddWithValue("slot_id", slotId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadRow(reader) : null;
    }

    private static async Task DeleteExpiredListSnapshotsAsync(
        NpgsqlConnection connection,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken)
    {
        const string sql =
            """
            WITH expired AS (
                SELECT user_id, snapshot_id FROM player_present_list_snapshots
                WHERE expires_at <= @now
                ORDER BY expires_at, user_id, snapshot_id
                LIMIT 100 FOR UPDATE SKIP LOCKED
            )
            DELETE FROM player_present_list_snapshots s USING expired e
            WHERE s.user_id = e.user_id AND s.snapshot_id = e.snapshot_id;
            """;
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("now", nowUtc.ToUniversalTime());
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static PresentboxRow ReadRow(NpgsqlDataReader reader) =>
        new(
            new PresentboxItem(
                reader.GetInt32(0),
                reader.GetInt64(1),
                reader.GetString(2),
                reader.GetString(3),
                reader.GetInt64(4),
                reader.GetInt32(5),
                reader.GetInt64(6),
                reader.GetInt64(7),
                reader.GetString(8),
                reader.GetFieldValue<DateTimeOffset>(9),
                reader.GetFieldValue<DateTimeOffset>(10),
                reader.IsDBNull(12) ? null : reader.GetFieldValue<DateTimeOffset>(12),
                reader.IsDBNull(13) ? null : reader.GetString(13)),
            reader.GetString(11));

    private static async Task ExpirePendingAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long userId,
        DateTimeOffset nowUtc,
        IReadOnlyList<int>? slotIds,
        CancellationToken cancellationToken)
    {
        await SetClockAsync(connection, transaction, nowUtc, cancellationToken);
        var sql =
            """
            UPDATE player_present_inbox
            SET state = 'expired', loss_reason = 'expired'
            WHERE user_id = @user_id
              AND state = 'pending'
              AND expires_at <= @now
            """ + (slotIds is null ? ";" : " AND slot_id = ANY (@slot_ids);");
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("user_id", userId);
        command.Parameters.AddWithValue("now", nowUtc.ToUniversalTime());
        if (slotIds is not null)
        {
            command.Parameters.AddWithValue("slot_ids", slotIds.Order().ToArray());
        }

        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task MarkReceivedAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long userId,
        IReadOnlyList<int> slotIds,
        string operationId,
        DateTimeOffset receivedAtUtc,
        CancellationToken cancellationToken)
    {
        const string sql =
            """
            UPDATE player_present_inbox
            SET state = 'received',
                received_at = @received_at,
                received_operation_id = @received_operation_id
            WHERE user_id = @user_id
              AND state = 'pending'
              AND slot_id = ANY (@slot_ids);
            """;
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("received_at", receivedAtUtc.ToUniversalTime());
        command.Parameters.AddWithValue("received_operation_id", operationId);
        command.Parameters.AddWithValue("user_id", userId);
        command.Parameters.AddWithValue("slot_ids", slotIds.Order().ToArray());
        if (await command.ExecuteNonQueryAsync(cancellationToken) != slotIds.Count)
        {
            throw new InvalidOperationException(
                "Present-box rows were not marked received exactly once.");
        }
    }

    private static void AddDeliveryParameters(
        NpgsqlCommand command,
        PresentboxDeliveryCommand delivery,
        string fingerprint,
        DateTimeOffset expiresAtUtc)
    {
        command.Parameters.AddWithValue("user_id", delivery.UserId);
        command.Parameters.AddWithValue("delivery_key", delivery.DeliveryKey);
        command.Parameters.AddWithValue("delivery_fingerprint", fingerprint);
        command.Parameters.AddWithValue("source_kind", delivery.SourceKind);
        command.Parameters.AddWithValue("source_id", delivery.SourceId);
        command.Parameters.AddWithValue("assortment_type", delivery.AssortmentType);
        command.Parameters.AddWithValue("asset_id", delivery.AssetId);
        command.Parameters.AddWithValue("amount", delivery.Amount);
        command.Parameters.AddWithValue("message", delivery.Message);
        command.Parameters.AddWithValue("posted_at", delivery.PostedAtUtc);
        command.Parameters.AddWithValue("expires_at", expiresAtUtc);
        command.Parameters.Add("source_actor_id", NpgsqlTypes.NpgsqlDbType.Uuid).Value =
            delivery.SourceActorId is null ? DBNull.Value : delivery.SourceActorId.Value;
        command.Parameters.AddWithValue("created_at", delivery.PostedAtUtc);
    }

    private static string AuditSummary(PresentboxItem item) =>
        $"user_id={item.UserId};delivery_key={item.DeliveryKey};asset={item.AssortmentType}/{item.AssetId};amount={item.Amount}";

    private async Task<NpgsqlConnection> OpenAsync(CancellationToken cancellationToken)
    {
        var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        return connection;
    }
}
