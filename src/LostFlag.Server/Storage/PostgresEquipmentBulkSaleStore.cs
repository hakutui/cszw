using LostFlag.Server.Protocol;
using Npgsql;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace LostFlag.Server.Storage;

internal sealed partial class PostgresPlayerEquipmentStore
{
    private const string BulkSaleRoute = "equipment/bulk_sale";

    public async Task<string> PreviewBulkSaleAsync(PlayerEquipmentBulkSaleCommand command, int[] rarities, CancellationToken ct)
    {
        if (!EquipmentBulkSalePolicy.ValidRarities(rarities)) throw new ArgumentException("Invalid bulk sale rarities.");
        await using var connection = await OpenAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        await AuthorizeBulkSaleAsync(connection, transaction, command, ct);
        var snapshot = await ReadBulkSaleSnapshotAsync(connection, transaction, command, rarities, ct);
        var token = Guid.NewGuid().ToString("N");
        // At most one unconsumed preview per player; completed previews are durable sale receipts.
        await using var insert = new NpgsqlCommand("""
            DELETE FROM equipment_bulk_sale_previews WHERE user_id=@user_id AND completed_at IS NULL;
            INSERT INTO equipment_bulk_sale_previews
                (user_id,preview_token,snapshot_json,created_at,expires_at)
            VALUES (@user_id,@token,@snapshot,@now,@expiry);
            """, connection, transaction);
        insert.Parameters.AddWithValue("user_id", command.UserId);
        insert.Parameters.AddWithValue("token", token);
        insert.Parameters.AddWithValue("snapshot", JsonSerializer.Serialize(snapshot));
        insert.Parameters.AddWithValue("now", command.RequestedAtUtc);
        insert.Parameters.AddWithValue("expiry", command.RequestedAtUtc + EquipmentBulkSalePolicy.PreviewLifetime);
        await insert.ExecuteNonQueryAsync(ct);
        await transaction.CommitAsync(ct);
        return snapshot.Projection(token).ToJsonString();
    }

    public async Task<string> SellBulkAsync(PlayerEquipmentBulkSaleCommand command, string token, CancellationToken ct)
    {
        if (token.Length != 32 || !Guid.TryParseExact(token, "N", out _)) throw RefreshBulkSale();
        await using var connection = await OpenAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        await AuthorizeBulkSaleAsync(connection, transaction, command, ct);
        var fingerprint = $"equipment-bulk-sale-v1:{token}";
        if (command.OperationId is not null)
        {
            var operation = await PostgresPlayerOperationStore.ClaimAsync(connection, transaction, command.UserId,
                BulkSaleRoute, command.OperationId, fingerprint, command.RequestedAtUtc, ct);
            if (operation.Status == PostgresPlayerOperationClaimStatus.Replayed)
            {
                await transaction.CommitAsync(ct);
                return MarkBulkSaleReplay(operation.ResponseJson!);
            }
            if (operation.Status != PostgresPlayerOperationClaimStatus.Started)
                throw new ProtocolException("equipment_bulk_sale_conflict", "一键出售操作冲突，请刷新预览后重试。");
        }
        string snapshotJson;
        string? completedResponse;
        DateTimeOffset expiry;
        await using (var query = new NpgsqlCommand("""
            SELECT snapshot_json,expires_at,response_json FROM equipment_bulk_sale_previews
            WHERE user_id=@user_id AND preview_token=@token FOR UPDATE;
            """, connection, transaction))
        {
            query.Parameters.AddWithValue("user_id", command.UserId);
            query.Parameters.AddWithValue("token", token);
            await using var reader = await query.ExecuteReaderAsync(ct);
            if (!await reader.ReadAsync(ct)) throw RefreshBulkSale();
            snapshotJson = reader.GetString(0);
            expiry = reader.GetFieldValue<DateTimeOffset>(1);
            completedResponse = reader.IsDBNull(2) ? null : reader.GetString(2);
        }
        if (completedResponse is not null)
        {
            await CompleteBulkOperationAsync(connection, transaction, command, fingerprint, completedResponse, ct);
            await transaction.CommitAsync(ct);
            return MarkBulkSaleReplay(completedResponse);
        }
        if (clock.GetUtcNow() >= expiry) throw RefreshBulkSale();
        var frozen = JsonSerializer.Deserialize<EquipmentBulkSaleSnapshot>(snapshotJson)
            ?? throw new InvalidOperationException("Invalid persisted equipment bulk preview.");
        var current = await ReadBulkSaleSnapshotAsync(connection, transaction, command, frozen.Rarities, ct);
        // Never broaden or silently shrink the approved selection after any inventory/master/usage change.
        if (!string.Equals(snapshotJson, JsonSerializer.Serialize(current), StringComparison.Ordinal)) throw RefreshBulkSale();
        if (current.Equipments.Length == 0 && current.Materials.Length == 0)
            throw new ProtocolException("equipment_bulk_sale_empty", "没有可出售的镜子或成长素材，请刷新预览。");

        var now = command.RequestedAtUtc;
        var saleId = Guid.NewGuid();
        var soldIds = current.Equipments.Select(item => item.Equipment.AuthId).ToArray();
        var soldSet = soldIds.ToHashSet();
        var active = await ReadEquipmentsAsync(connection, transaction, command.UserId, ct);
        var before = await assetStore.ReadInTransactionAsync(connection, transaction, command.UserId, true, ct);
        var mutations = new List<PlayerAssetMutation>
        {
            new(PlayerEquipmentSalePolicy.OrdinaryCoinAssortmentType, PlayerEquipmentSalePolicy.OrdinaryCoinAssetId, current.TotalCoin)
        };
        mutations.AddRange(current.Materials.Select(item =>
            new PlayerAssetMutation(PlayerAssetPolicy.GrowthEquipmentAssortmentType, item.EquipmentId, -(long)item.Num)));
        if (current.MikujiPoint > 0)
            mutations.Add(new(PlayerAssetPolicy.DustAssortmentType, 0, current.MikujiPoint));
        var after = PlayerAssetPolicy.ApplyMutations(before, PlayerAssetPolicy.SaleMutations(before, mutations));
        var settlement = new PlayerEquipmentSaleSettlement(saleId, command.UserId,
            current.Equipments.Select(item => item.Equipment).ToArray(),
            active.Where(item => !soldSet.Contains(item.AuthId)).ToArray(), current.TotalCoin, before, after, now)
        {
            MikujiPoint = current.MikujiPoint,
            SoldGrowthEquipments = current.Materials.Select(item => new PlayerEquipmentSaleGrowthLine(
                item.EquipmentId, item.Num, item.Num, 0, checked((long)item.Num * item.Price))).ToArray(),
            RemainingGrowthEquipments = after.GrowthEquipments.OrderBy(item => item.EquipmentId).Select(item =>
                new PlayerGrowthEquipmentRecord(checked((int)item.EquipmentId), item.Amount)).ToArray()
        };
        var body = JsonNode.Parse(command.ResponseFactory(settlement))!.AsObject();
        foreach (var pair in current.Projection(token)) body[pair.Key] = pair.Value?.DeepClone();
        body["total_ordinary_coin"] = after.OrdinaryCoin - before.OrdinaryCoin;
        body["total_mikuji_point"] = after.Dust - before.Dust;
        body["after_ordinary_coin"] = after.OrdinaryCoin;
        body["replayed"] = false;
        var response = await PostgresEquipmentPresetStore.RemoveEquipmentAsync(connection, transaction, command.UserId,
            soldIds, body.ToJsonString(), ct);
        ValidateResponseJson(response, "Equipment bulk sale");
        var assetKey = PlayerEquipmentSalePolicy.BuildAssetOperationKey(saleId);
        var result = await assetStore.TransactInTransactionAsync(connection, transaction, new PlayerAssetTransactionCommand(
            command.UserId, assetKey, fingerprint, PlayerEquipmentSalePolicy.SourceKind,
            soldIds.Length > 0 ? soldIds[0] : current.Materials[0].EquipmentId, mutations, response, now), ct);
        if (result.Status != PlayerAssetTransactionStatus.Completed || !AssetBalancesEqual(result.BeforeAssets, before) ||
            !AssetBalancesEqual(result.AfterAssets, after)) throw new InvalidOperationException("Bulk sale asset settlement mismatch.");
        // Reuse sale audit/FK and native sold-item projection without applying native request limits.
        var saleCommand = new PlayerEquipmentSaleCommand(command.UserId, command.AccessToken, command.SessionId,
            command.DeviceUuid, soldIds, fingerprint, now, _ => null, _ => response, null);
        await InsertSaleOrderAsync(connection, transaction, saleCommand, settlement, assetKey, response, ct, token);
        await MarkSoldAsync(connection, transaction, command.UserId, current.Equipments.Select(item =>
            (item.Equipment.AuthId, item.Price)).ToArray(), saleId, now, ct);
        await using (var update = new NpgsqlCommand("""
            UPDATE equipment_bulk_sale_previews SET response_json=@response,completed_at=@now
            WHERE user_id=@user_id AND preview_token=@token AND completed_at IS NULL;
            """, connection, transaction))
        {
            update.Parameters.AddWithValue("response", response);
            update.Parameters.AddWithValue("now", now);
            update.Parameters.AddWithValue("user_id", command.UserId);
            update.Parameters.AddWithValue("token", token);
            if (await update.ExecuteNonQueryAsync(ct) != 1) throw new InvalidOperationException("Bulk sale preview completion mismatch.");
        }
        await CompleteBulkOperationAsync(connection, transaction, command, fingerprint, response, ct);
        await transaction.CommitAsync(ct);
        return response;
    }

    private static async Task AuthorizeBulkSaleAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        PlayerEquipmentBulkSaleCommand command, CancellationToken ct)
    {
        await PostgresPlayerAssetLock.AcquireAsync(connection, transaction, command.UserId, ct);
        if (!await LockAuthorizedPlayerAsync(connection, transaction, command.UserId, command.AccessToken,
                command.SessionId, command.DeviceUuid, ct))
            throw new ProtocolException("unauthorized", "登录会话已失效，请重新登录。");
    }

    private static Task CompleteBulkOperationAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        PlayerEquipmentBulkSaleCommand command, string fingerprint, string response, CancellationToken ct) =>
        command.OperationId is null ? Task.CompletedTask : PostgresPlayerOperationStore.CompleteAsync(connection, transaction,
            command.UserId, BulkSaleRoute, command.OperationId, fingerprint, response, command.RequestedAtUtc, ct);

    private static ProtocolException RefreshBulkSale() => new("equipment_bulk_sale_refresh",
        "镜子、素材、编队或价格已变更，或预览已过期。请刷新预览后重新确认。");

    private static string MarkBulkSaleReplay(string response)
    {
        var body = JsonNode.Parse(response)!.AsObject();
        // CommonResponseDataBase is applied by native transport before the
        // callback can inspect replayed. Never send old absolute balances here.
        // Auth-id tombstones and sale statistics are safe to repeat.
        body.Remove("user_growth_equipments");
        body.Remove("user_status");
        body.Remove("updated_user_data");
        body["replayed"] = true;
        return body.ToJsonString();
    }

    private static async Task<EquipmentBulkSaleSnapshot> ReadBulkSaleSnapshotAsync(NpgsqlConnection connection,
        NpgsqlTransaction transaction, PlayerEquipmentBulkSaleCommand command, int[] rarities, CancellationToken ct)
    {
        IReadOnlyList<PlayerEquipmentRecord> equipments;
        await using (var query = new NpgsqlCommand("""
            SELECT auth_id,equipment_id,status,level,exp,extended_count,got_at,warehouse_id
            FROM player_equipments WHERE user_id=@user_id AND sold_at IS NULL AND consumed_at IS NULL
            ORDER BY auth_id FOR UPDATE;
            """, connection, transaction))
        {
            query.Parameters.AddWithValue("user_id", command.UserId);
            await using var reader = await query.ExecuteReaderAsync(ct);
            equipments = await ReadEquipmentRowsAsync(reader, ct);
        }
        var growth = await ReadGrowthEquipmentsAsync(connection, transaction, command.UserId, true, ct);
        var inUse = new HashSet<int>();
        await using (var query = new NpgsqlCommand($"""
            SELECT DISTINCT auth_id FROM ({PostgresEquipmentUsageGuard.Rows()}
            UNION ALL
            SELECT equipment_auth_id::bigint AS auth_id,1 AS usage,NULL::timestamptz AS expires_at
            FROM player_specialized_deck_equipments WHERE user_id=@user_id
            UNION ALL
            SELECT equipment_auth_id::bigint AS auth_id,1 AS usage,NULL::timestamptz AS expires_at
            FROM player_expedition_deck_equipments WHERE user_id=@user_id
            UNION ALL
            SELECT COALESCE(gear.value->>'auth_id',gear.value->>'AuthId')::bigint AS auth_id,
                1 AS usage,NULL::timestamptz AS expires_at
            FROM player_totalwar_stage_deck_infos retained
            JOIN player_totalwar_stages stage USING(user_id,totalwar_id,event_phase,stage_id)
            CROSS JOIN LATERAL jsonb_array_elements(COALESCE(retained.deck_json->'positions','[]'::jsonb)) position(value)
            CROSS JOIN LATERAL jsonb_array_elements(COALESCE(position.value->'equipments','[]'::jsonb)) gear(value)
            WHERE retained.user_id=@user_id AND retained.deck_type=1 AND stage.status=50
                AND retained.deck_json ? 'positions'
                AND NOT jsonb_path_exists(retained.deck_json,
                    '$.positions[*].equipments[*] ? (!exists(@.auth_id) && !exists(@.AuthId))')
            UNION ALL
            SELECT COALESCE(gear.value->>'auth_id',gear.value->>'AuthId')::bigint AS auth_id,
                1 AS usage,NULL::timestamptz AS expires_at
            FROM player_totalwar_stage_deck_infos retained
            JOIN player_totalwar_stages stage USING(user_id,totalwar_id,event_phase,stage_id)
            JOIN player_totalwar_battles battle ON battle.user_id=retained.user_id
                AND battle.totalwar_id=retained.totalwar_id AND battle.event_phase<=retained.event_phase
                AND battle.outcome='finished' AND battle.completed_at IS NOT NULL
                AND md5(COALESCE(battle.result_json->'stage_deck',battle.result_json->'ranking_deck')::text)=md5(retained.deck_json::text)
                AND COALESCE(battle.result_json->'stage_deck',battle.result_json->'ranking_deck')=retained.deck_json
            CROSS JOIN LATERAL jsonb_array_elements(
                CASE jsonb_typeof(battle.deck_json) WHEN 'object' THEN jsonb_build_array(battle.deck_json)
                    WHEN 'array' THEN battle.deck_json ELSE '[]'::jsonb END) deck(value)
            CROSS JOIN LATERAL jsonb_array_elements(
                COALESCE(deck.value->'positions',deck.value->'Positions','[]'::jsonb)) position(value)
            CROSS JOIN LATERAL jsonb_array_elements(
                COALESCE(position.value->'equipments',position.value->'Equipments','[]'::jsonb)) gear(value)
            WHERE retained.user_id=@user_id AND retained.deck_type=1 AND stage.status=50
                AND (NOT retained.deck_json ? 'positions' OR jsonb_path_exists(retained.deck_json,
                    '$.positions[*].equipments[*] ? (!exists(@.auth_id) && !exists(@.AuthId))'))) all_usage;
            """, connection, transaction))
        {
            query.Parameters.AddWithValue("user_id", command.UserId);
            PostgresEquipmentUsageGuard.BindTime(query, command.RequestedAtUtc);
            await using var reader = await query.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct)) if (!reader.IsDBNull(0)) inUse.Add(checked((int)reader.GetInt64(0)));
        }
        return EquipmentBulkSalePolicy.Select(rarities, equipments, growth, inUse, command.MasterResolver);
    }
}
