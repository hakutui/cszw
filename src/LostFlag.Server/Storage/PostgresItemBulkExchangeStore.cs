using System.Text.Json;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Protocol;
using Npgsql;

namespace LostFlag.Server.Storage;

public sealed partial class PostgresPlayerAssetStore : IItemBulkExchangeStore
{
    private readonly bool warehouse193Enabled = configuration.GetValue<bool>("Warehouse193:Enabled");
    private readonly long[] warehouse193TestUsers = configuration.GetSection("Warehouse193:TestUserIds").Get<long[]>() ?? [];

    public async Task<JsonObject> PreviewExchangeAllAsync(ItemBulkExchangeIdentity identity, string requestId,
        UnitRankUpCatalog catalog, CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        await AuthorizeExchangeAllAsync(connection, transaction, identity, ct);
        RequireExchangeAllEnabled(identity);
        var now = await ExchangeClockAsync(connection, transaction, ct);
        var user = identity.Player.UserId;
        var operation = await PostgresPlayerOperationStore.ClaimAsync(connection, transaction, user,
            ItemBulkExchangePolicy.PreviewRoute, requestId, ItemBulkExchangePolicy.Revision, now, ct);
        ItemBulkExchangeQuote quote;
        if (operation.Status == PostgresPlayerOperationClaimStatus.Replayed)
            quote = JsonSerializer.Deserialize<ItemBulkExchangeQuote>(operation.ResponseJson!)!;
        else
        {
            if (operation.Status != PostgresPlayerOperationClaimStatus.Started) throw ExchangeConflict();
            var assets = await ReadInTransactionAsync(connection, transaction, user, true, ct);
            quote = new(requestId, now + ItemBulkExchangePolicy.Lifetime, ItemBulkExchangePolicy.Snapshot(catalog, assets));
            await PostgresPlayerOperationStore.CompleteAsync(connection, transaction, user, ItemBulkExchangePolicy.PreviewRoute,
                requestId, ItemBulkExchangePolicy.Revision, JsonSerializer.Serialize(quote), now, ct);
        }
        await transaction.CommitAsync(ct);
        return ItemBulkExchangePolicy.Preview(quote);
    }

    public async Task<JsonObject> ConfirmExchangeAllAsync(ItemBulkExchangeIdentity identity, string quoteId, string requestId,
        UnitRankUpCatalog catalog, CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        await AuthorizeExchangeAllAsync(connection, transaction, identity, ct);
        var user = identity.Player.UserId;
        var now = await ExchangeClockAsync(connection, transaction, ct);
        var fingerprint = ItemBulkExchangePolicy.Fingerprint(quoteId);
        var operation = await PostgresPlayerOperationStore.ClaimAsync(connection, transaction, user,
            ItemBulkExchangePolicy.ConfirmRoute, requestId, fingerprint, now, ct);
        if (operation.Status == PostgresPlayerOperationClaimStatus.Replayed)
        {
            var current = await ReadInTransactionAsync(connection, transaction, user, false, ct);
            await transaction.CommitAsync(ct);
            return ItemBulkExchangePolicy.WithCurrentInventory(operation.ResponseJson!, current, identity.Player, true);
        }
        if (operation.Status == PostgresPlayerOperationClaimStatus.Failed) throw ExchangeError(operation.ErrorCode!);
        if (operation.Status != PostgresPlayerOperationClaimStatus.Started) throw ExchangeConflict();
        async Task Fail(string code)
        {
            await PostgresPlayerOperationStore.FailAsync(connection, transaction, user, ItemBulkExchangePolicy.ConfirmRoute,
                requestId, fingerprint, "{}", code, now, ct);
            await transaction.CommitAsync(ct);
            throw ExchangeError(code);
        }
        // A quote itself can be spent only once, including retries with a different request ID.
        var settled = await PostgresPlayerOperationStore.ReadCompletedAsync(connection, transaction, user,
            ItemBulkExchangePolicy.SettlementRoute, quoteId, ItemBulkExchangePolicy.Revision, ct);
        var replayed = settled is not null;
        if (settled is null)
        {
            RequireExchangeAllEnabled(identity);
            var quoteJson = await PostgresPlayerOperationStore.ReadCompletedAsync(connection, transaction, user,
                ItemBulkExchangePolicy.PreviewRoute, quoteId, ItemBulkExchangePolicy.Revision, ct);
            var quote = quoteJson is null ? null : JsonSerializer.Deserialize<ItemBulkExchangeQuote>(quoteJson);
            if (quote is null || now >= quote.ExpiresAt) await Fail("item_exchange_all_refresh");
            var before = await ReadInTransactionAsync(connection, transaction, user, true, ct);
            var snapshot = ItemBulkExchangePolicy.Snapshot(catalog, before);
            if (!ItemBulkExchangePolicy.Same(quote!.Snapshot, snapshot)) await Fail("item_exchange_all_refresh");
            if (snapshot.Total == 0) await Fail("item_exchange_all_empty");
            var claim = await PostgresPlayerOperationStore.ClaimAsync(connection, transaction, user,
                ItemBulkExchangePolicy.SettlementRoute, quoteId, ItemBulkExchangePolicy.Revision, now, ct);
            if (claim.Status != PostgresPlayerOperationClaimStatus.Started) throw ExchangeConflict();
            settled = ItemBulkExchangePolicy.Receipt(quote).ToJsonString();
            var assetResult = await TransactInTransactionAsync(connection, transaction,
                new(user, "item_exchange_all:" + fingerprint, fingerprint, ItemBulkExchangePolicy.SourceKind,
                    UnitRankUpCatalog.CommonMaterialItemId, ItemBulkExchangePolicy.Mutations(snapshot), settled, now), ct);
            if (assetResult.Status != PlayerAssetTransactionStatus.Completed)
                throw new InvalidOperationException("Locked bulk exchange did not settle once.");
            await PostgresPlayerOperationStore.CompleteAsync(connection, transaction, user,
                ItemBulkExchangePolicy.SettlementRoute, quoteId, ItemBulkExchangePolicy.Revision, settled, now, ct);
        }
        await PostgresPlayerOperationStore.CompleteAsync(connection, transaction, user,
            ItemBulkExchangePolicy.ConfirmRoute, requestId, fingerprint, settled, now, ct);
        var after = await ReadInTransactionAsync(connection, transaction, user, false, ct);
        await transaction.CommitAsync(ct);
        return ItemBulkExchangePolicy.WithCurrentInventory(settled, after, identity.Player, replayed);
    }

    public async Task<JsonObject> ExchangeAllStatusAsync(ItemBulkExchangeIdentity identity, string quoteId, string requestId,
        CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        await AuthorizeExchangeAllAsync(connection, transaction, identity, ct);
        await using var query = new NpgsqlCommand("""
            SELECT request_fingerprint,state,response_json,error_code FROM player_operations
            WHERE user_id=@user AND route=@route AND operation_id=@request;
            """, connection, transaction);
        query.Parameters.AddWithValue("user", identity.Player.UserId);
        query.Parameters.AddWithValue("route", ItemBulkExchangePolicy.ConfirmRoute);
        query.Parameters.AddWithValue("request", requestId);
        string? response = null;
        var body = new JsonObject { ["status"] = "not_committed", ["quote_id"] = quoteId };
        await using (var reader = await query.ExecuteReaderAsync(ct))
        {
            if (await reader.ReadAsync(ct))
            {
                if (reader.GetString(0) != ItemBulkExchangePolicy.Fingerprint(quoteId)) throw ExchangeConflict();
                body["status"] = reader.GetString(1);
                if (reader.GetString(1) == "completed") response = reader.GetString(2);
                else if (!reader.IsDBNull(3)) body["error_code"] = reader.GetString(3);
            }
        }
        if (response is not null)
        {
            var current = await ReadInTransactionAsync(connection, transaction, identity.Player.UserId, false, ct);
            body = ItemBulkExchangePolicy.WithCurrentInventory(response, current, identity.Player, true);
        }
        await transaction.CommitAsync(ct);
        return body;
    }

    private void RequireExchangeAllEnabled(ItemBulkExchangeIdentity identity)
    {
        if (!warehouse193Enabled && !warehouse193TestUsers.Contains(identity.Player.UserId))
            throw new ProtocolException("warehouse193_disabled", "一键仓库操作暂未开放。");
    }

    private static async Task AuthorizeExchangeAllAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        ItemBulkExchangeIdentity identity, CancellationToken ct)
    {
        if (identity.ClientVersion < 216)
            throw new ProtocolException("warehouse193_update_required", "请升级至1.9.3后使用一键仓库操作。");
        await PostgresPlayerAssetLock.AcquireAsync(connection, transaction, identity.Player.UserId, ct);
        await using var query = new NpgsqlCommand("""
            SELECT 1 FROM players WHERE user_id=@user AND access_token=@token
              AND session_id=@session AND device_uuid=@device FOR UPDATE;
            """, connection, transaction);
        query.Parameters.AddWithValue("user", identity.Player.UserId);
        query.Parameters.AddWithValue("token", identity.AccessToken);
        query.Parameters.AddWithValue("session", identity.SessionId);
        query.Parameters.AddWithValue("device", identity.DeviceUuid);
        if (await query.ExecuteScalarAsync(ct) is null)
            throw new ProtocolException("unauthorized", "登录会话已失效，请重新登录。");
    }

    private static async Task<DateTimeOffset> ExchangeClockAsync(NpgsqlConnection c, NpgsqlTransaction t, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand("SELECT clock_timestamp();", c, t);
        return new DateTimeOffset((DateTime)(await command.ExecuteScalarAsync(ct))!);
    }

    private static ProtocolException ExchangeConflict() => new("item_exchange_all_conflict", "操作编号已用于另一笔兑换，请重新确认。");
    private static ProtocolException ExchangeError(string code) => new(code, code switch
    {
        "item_exchange_all_refresh" => "库存已变化或预览已过期，请重新确认全部御魂数量。",
        "item_exchange_all_empty" => "没有可兑换的专属御魂。",
        _ => "兑换未完成，请重新确认。"
    });
}
