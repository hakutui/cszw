using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Npgsql;

namespace LostFlag.Server.Application;

// Called under the account's asset lock, in the same transaction as listing/buying.
// Old retention runs could remove stock facts while keeping the operation identity
// and the specialized_shop debit ledger. Restore only cryptographically verified
// facts; never reissue an item or change a currency balance.
internal static class SpecializedGameplayShopPurchaseHistory
{
    private const string Route = "specialized/totalwar_shop_buy_item";

    internal static string Fingerprint(int eventId, int itemId, int quantity) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            $"specialized-shop-local-v1:{eventId}:{itemId}:{quantity}")));

    // Normalize only the native business-rejection predicate; the response
    // keeps the original reason and message for the player.
    internal static string NativeStockRejectionCode(ProtocolException error) =>
        error.Code == "shop_purchase_history_unavailable" ? "shop_asset_limit" : error.Code;

    internal static int RecoverQuantity(SpecializedGameplayShopOffer? offer, long? itemId,
        long? debit, string fingerprint)
    {
        if (offer?.TotalWarId is not { } eventId || itemId != offer.ShopItemId ||
            offer.Price <= 0 || debit is null or >= 0 or long.MinValue)
            throw Unverifiable();
        var cost = -debit.Value;
        var quantity = cost / offer.Price;
        if (cost % offer.Price != 0 || quantity is <= 0 or > int.MaxValue ||
            !string.Equals(Fingerprint(eventId, offer.ShopItemId, (int)quantity),
                fingerprint, StringComparison.Ordinal))
            throw Unverifiable();
        return (int)quantity;
    }

    internal static async Task RestoreAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        long userId, SpecializedGameplayShopCatalog catalog, CancellationToken ct)
    {
        await using var query = new NpgsqlCommand("""
            SELECT operation.operation_id,operation.request_fingerprint,operation.completed_at,
                debit.source_id,debit.delta
            FROM player_operations operation
            LEFT JOIN player_asset_ledger debit ON debit.user_id=operation.user_id
                AND debit.source_key=@route||':'||operation.operation_id||':debit'
                AND debit.source_kind='specialized_shop'
            WHERE operation.user_id=@user AND operation.route=@route AND operation.state='completed'
                AND operation.response_json=@expired
                AND NOT EXISTS (SELECT 1 FROM commerce_shop_purchase_lines fact
                    WHERE fact.user_id=operation.user_id AND fact.source_route=operation.route
                        AND fact.operation_id=operation.operation_id);
            """, connection, transaction);
        query.Parameters.AddWithValue("user", userId);
        query.Parameters.AddWithValue("route", Route);
        query.Parameters.AddWithValue("expired", OperationResponseRetentionPolicy.ExpiredResponse);
        var operations = new List<string>();
        var events = new List<string>();
        var items = new List<int>();
        var quantities = new List<int>();
        var times = new List<DateTimeOffset>();
        await using (var reader = await query.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
            {
                long? itemId = reader.IsDBNull(3) ? null : reader.GetInt64(3);
                SpecializedGameplayShopOffer? offer = null;
                if (itemId is > 0 and <= int.MaxValue && catalog.TryGet((int)itemId.Value, out var known))
                    offer = known;
                var quantity = RecoverQuantity(offer, itemId,
                    reader.IsDBNull(4) ? null : reader.GetInt64(4), reader.GetString(1));
                if (reader.IsDBNull(2)) throw Unverifiable();
                operations.Add(reader.GetString(0));
                events.Add(offer!.TotalWarId!.Value.ToString(CultureInfo.InvariantCulture));
                items.Add(offer.ShopItemId);
                quantities.Add(quantity);
                times.Add(reader.GetFieldValue<DateTimeOffset>(2));
            }
        }
        if (operations.Count == 0) return;
        // Validate every fact before writing any, then insert once. The primary
        // key makes repeated login/list requests idempotent, including concurrency.
        await using var insert = new NpgsqlCommand("""
            INSERT INTO commerce_shop_purchase_lines
                (user_id,source_route,operation_id,line_no,route,kind,event_key,
                 shop_item_id,purchase_num,counted_at)
            SELECT @user,@route,operation_id,1,@route,'specialized',event_key,
                shop_item_id,purchase_num,counted_at
            FROM unnest(@operations::text[],@events::text[],@items::integer[],
                @quantities::integer[],@times::timestamptz[])
                AS recovered(operation_id,event_key,shop_item_id,purchase_num,counted_at)
            ON CONFLICT(user_id,source_route,operation_id,line_no) DO NOTHING;
            """, connection, transaction);
        insert.Parameters.AddWithValue("user", userId);
        insert.Parameters.AddWithValue("route", Route);
        insert.Parameters.AddWithValue("operations", operations.ToArray());
        insert.Parameters.AddWithValue("events", events.ToArray());
        insert.Parameters.AddWithValue("items", items.ToArray());
        insert.Parameters.AddWithValue("quantities", quantities.ToArray());
        insert.Parameters.AddWithValue("times", times.ToArray());
        await insert.ExecuteNonQueryAsync(ct);
    }

    private static ProtocolException Unverifiable() => new("shop_purchase_history_unavailable",
        "商店历史购买记录暂时无法核验，请联系客服处理；不会扣款或发放商品。");
}
