using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using LostFlag.Server.Configuration;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Microsoft.Extensions.Options;
using Npgsql;

namespace LostFlag.Server.Application;

internal sealed class RuinKeyShopService(
    IConfiguration configuration,
    RuinKeyShopCatalog catalog,
    IOptions<GameplayPublicationOptions> publication,
    TimeProvider clock,
    PostgresPlayerAssetStore? assets = null)
{
    private const string PurchaseRoute = "ruin/shop_buy_item";
    private readonly string connectionString = configuration.GetConnectionString("LostFlag") ?? string.Empty;

    public Task<JsonObject> ListAsync(FriendSession session, JsonObject body,
        DateTimeOffset now, CancellationToken ct) => ExecuteAsync(session, body, null, false, now, ct);

    public Task<JsonObject> BuyAsync(FriendSession session, JsonObject body, string? operationId,
        DateTimeOffset now, CancellationToken ct) => ExecuteAsync(session, body, operationId, true, now, ct);

    private async Task<JsonObject> ExecuteAsync(FriendSession session, JsonObject body,
        string? operationId, bool buying, DateTimeOffset now, CancellationToken ct)
    {
        if (assets is null)
            throw Error("ruin_shop_storage_unavailable", "Ruin key exchanges require PostgreSQL storage.");
        var shopItemId = buying ? Number(body, "shop_item_id") : 0;
        var purchaseNum = buying ? Number(body, "purchase_num") : 0;
        var common = shopItemId == RuinCommonKeyShopCatalog.OfferId;
        var category = common ? RuinCommonKeyShopCatalog.Category : RuinKeyShopCatalog.ShopCategory;
        if (buying && (Number(body, "shop_category") != category || purchaseNum > 100))
            throw Error("invalid_ruin_shop_body", "The event category and at most 100 purchases are required.");
        if (buying && operationId is not null && (string.IsNullOrWhiteSpace(operationId) || operationId.Length > 128 ||
                operationId.Any(ch => !char.IsAsciiLetterOrDigit(ch) && ch is not ('.' or '_' or ':' or '-'))))
            throw Error("missing_operation_id", "A valid shop operation ID is required.");

        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        await PostgresPlayerAssetLock.AcquireAsync(connection, transaction, session.UserId, ct);
        await PostgresExpeditionDeckStore.AuthorizeAsync(connection, transaction, session, ct);
        now = clock.GetUtcNow();
        var fingerprint = Digest($"ruin-key-shop-local-v1:{category}:{shopItemId}:{purchaseNum}");
        if (buying)
        {
            operationId = await PostgresNativeGameplayOperation.ResolveAsync(connection, transaction,
                session, "ruin", "shop_buy_item", operationId, fingerprint, now, ct);
            var claim = await PostgresPlayerOperationStore.ClaimAsync(connection, transaction,
                session.UserId, PurchaseRoute, operationId, fingerprint, now, ct);
            if (claim.Status == PostgresPlayerOperationClaimStatus.Replayed)
            {
                var replay = ShopPurchaseResponseCompatibility.EnsureShopItem(JsonNode.Parse(claim.ResponseJson!)!.AsObject());
                await ShopPurchaseResponseCompatibility.RefreshStaminaAsync(replay, connection, transaction, session.UserId, now, ct);
                await transaction.CommitAsync(ct);
                return replay;
            }
            if (claim.Status == PostgresPlayerOperationClaimStatus.Failed)
            {
                var failure = JsonNode.Parse(claim.ResponseJson!)!.AsObject();
                throw Error(claim.ErrorCode!, failure["mes"]!.GetValue<string>());
            }
            if (claim.Status != PostgresPlayerOperationClaimStatus.Started)
                throw Error(claim.Status == PostgresPlayerOperationClaimStatus.Conflict
                    ? "shop_request_conflict" : "shop_operation_in_progress", "The shop operation cannot be reused.");
            await transaction.SaveAsync("ruin_shop_mutation", ct);
        }

        try
        {
            if (!publication.Value.AllowsRequest(GameplayMode.Ruin, clock.GetUtcNow()) || now >= RuinExplorationClock.PermanentEnd)
                throw Error("gameplay_not_published", "The Ruin key shop is currently closed.");
            var purchases = await ReadPurchasesAsync(connection, transaction, session.UserId, now, ct);
            if (!buying)
            {
                var list = BuildList(purchases);
                if (body["shop_categories"] is JsonArray requested && requested.Any(node =>
                        node?.ToString() == RuinCommonKeyShopCatalog.Category.ToString(CultureInfo.InvariantCulture)))
                {
                    var bought = purchases.GetValueOrDefault(RuinCommonKeyShopCatalog.OfferId);
                    list["shop"] = new JsonObject
                    {
                        ["items"] = new JsonArray(RuinCommonKeyShopCatalog.Item(bought)),
                        ["user_limit_items"] = new JsonArray(RuinCommonKeyShopCatalog.Limit(bought)),
                        ["enable_item_ids"] = bought < RuinCommonKeyShopCatalog.MonthlyLimit
                            ? new JsonArray(RuinCommonKeyShopCatalog.OfferId.ToString(CultureInfo.InvariantCulture)) : new JsonArray()
                    };
                    list["user_deposit_amount"] = PlayerProtocolProjection.BuildUserDepositAmount(
                        await assets.ReadInTransactionAsync(connection, transaction, session.UserId, false, ct));
                }
                list["user_events"] = await ReadEventProgressAsync(connection, transaction, session.UserId, ct);
                await transaction.CommitAsync(ct);
                return list;
            }

            var offer = catalog.Offers.SingleOrDefault(item => item.ShopItemId == shopItemId);
            if (!common && offer is null)
                throw Error("shop_item_not_available", "The item is not an available Ruin key exchange.");
            var alreadyPurchased = purchases.GetValueOrDefault(shopItemId);
            var limit = common ? RuinCommonKeyShopCatalog.MonthlyLimit : offer!.AccountLimit;
            if (purchaseNum > limit - alreadyPurchased)
                throw Error("shop_purchase_limit", common ? "本月通用钥匙购买次数已达上限。" : "该活动钥匙兑换次数已达上限。");
            var cost = checked((long)(common ? RuinCommonKeyShopCatalog.Price : offer!.Price) * purchaseNum);
            if (!common)
            {
                await using var spend = new NpgsqlCommand("""
                UPDATE player_event_progress SET event_point=event_point-@cost,updated_at=@now
                WHERE user_id=@user AND event_group_id=@group AND event_point>=@cost;
                """, connection, transaction);
                spend.Parameters.AddWithValue("user", session.UserId);
                spend.Parameters.AddWithValue("group", offer!.EventGroupId);
                spend.Parameters.AddWithValue("cost", cost);
                spend.Parameters.AddWithValue("now", now);
                if (await spend.ExecuteNonQueryAsync(ct) != 1)
                    throw Error("shop_insufficient_point", "There are insufficient points in this event group.");
            }

            var operationDigest = Digest(PurchaseRoute + ":" + operationId);
            var movements = new List<PlayerAssetMutation>
            {
                new(RuinKeyShopCatalog.KeyAssortmentType, common ? RuinCommonKeyShopCatalog.ItemId : offer!.ItemId, purchaseNum)
            };
            if (common)
            {
                var before = await assets.ReadInTransactionAsync(connection, transaction, session.UserId, false, ct);
                var free = Math.Min(before.FreeCoin, cost);
                var paid = cost - free;
                if (before.PaidCoin < paid)
                    throw Error("shop_insufficient_coin", "宝珠不足，无法购买通用钥匙。");
                if (free > 0) movements.Add(new(1002, 0, -free));
                if (paid > 0) movements.Add(new(PlayerAssetPolicy.PaidPreciousCoinAssortmentType, 0, -paid));
            }
            try
            {
                var grant = await assets.TransactInTransactionAsync(connection, transaction,
                    new(session.UserId, "ruin-key-shop-grant:" + operationDigest, fingerprint, "ruin_key_shop", shopItemId,
                        movements, "{}", now), ct);
                if (grant.Status != PlayerAssetTransactionStatus.Completed)
                    throw Error("shop_asset_limit", "The inventory cannot accept this key exchange.");
            }
            catch (OverflowException)
            {
                throw Error("shop_asset_limit", "The inventory cannot accept this key exchange.");
            }
            if (!common)
            {
                await using var debit = new NpgsqlCommand("""
                INSERT INTO player_asset_ledger(user_id,source_key,source_kind,source_id,assortment_type,asset_id,delta,created_at)
                VALUES(@user,@key,'ruin_key_shop',@offer,1030,@group,-@cost,@now);
                """, connection, transaction);
                debit.Parameters.AddWithValue("user", session.UserId);
                debit.Parameters.AddWithValue("key", "ruin-key-shop-debit:" + operationDigest);
                debit.Parameters.AddWithValue("offer", offer!.ShopItemId);
                debit.Parameters.AddWithValue("group", offer.EventGroupId);
                debit.Parameters.AddWithValue("cost", cost);
                debit.Parameters.AddWithValue("now", now);
                await debit.ExecuteNonQueryAsync(ct);
            }

            var balances = await assets.ReadInTransactionAsync(connection, transaction, session.UserId, false, ct);
            var response = ShopPurchaseResponseCompatibility.EnsureShopItem(new JsonObject
            {
                ["shop_item"] = common ? RuinCommonKeyShopCatalog.Item(alreadyPurchased + purchaseNum) : null,
                ["daily_item"] = null,
                ["event_item"] = common ? null : offer!.ToNativeItem(),
                ["shop_category"] = category.ToString(CultureInfo.InvariantCulture),
                ["purchase_num"] = purchaseNum.ToString(CultureInfo.InvariantCulture),
                ["user_limit_items"] = new JsonArray(common ? RuinCommonKeyShopCatalog.Limit(checked(alreadyPurchased + purchaseNum))
                    : LimitItem(offer!, checked(alreadyPurchased + purchaseNum))),
                ["user_deposit_amount"] = PlayerProtocolProjection.BuildUserDepositAmount(balances),
                ["user_items"] = PlayerProtocolProjection.BuildUserItems(balances),
                ["user_equipments"] = new JsonArray(),
                ["user_growth_equipments"] = PlayerGrowthEquipmentProtocolProjection.Build(balances.GrowthEquipments
                    .Select(item => new PlayerGrowthEquipmentRecord(checked((int)item.EquipmentId), item.Amount)).ToArray()),
                ["user_events"] = await ReadEventProgressAsync(connection, transaction, session.UserId, ct)
            });
            var player = await PostgresPlayerStore.ReadInTransactionAsync(connection, transaction, session.UserId, ct);
            if (player is not null) response["user_status"] = PlayerProtocolProjection.BuildUserStatus(player, now, assets: balances);
            await ShopPurchaseResponseCompatibility.RefreshStaminaAsync(response, connection, transaction, session.UserId, now, ct);
            await PostgresPlayerOperationStore.CompleteAsync(connection, transaction, session.UserId,
                PurchaseRoute, operationId!, fingerprint, response.ToJsonString(), now, ct);
            await transaction.CommitAsync(ct);
            return response;
        }
        catch (ProtocolException exception) when (buying)
        {
            await transaction.RollbackAsync("ruin_shop_mutation", ct);
            var failure = new JsonObject { ["code"] = exception.Code, ["mes"] = exception.Message };
            await PostgresPlayerOperationStore.FailAsync(connection, transaction, session.UserId,
                PurchaseRoute, operationId!, fingerprint, failure.ToJsonString(), exception.Code, now, ct);
            await transaction.CommitAsync(ct);
            throw;
        }
    }

    private JsonObject BuildList(IReadOnlyDictionary<int, int> purchases) => new()
    {
        ["shop"] = EmptySection(),
        ["daily_shop"] = EmptySection(),
        ["event_shop"] = new JsonObject
        {
            ["items"] = new JsonArray(catalog.Offers.Select(offer => (JsonNode)offer.ToNativeItem()).ToArray()),
            ["user_limit_items"] = new JsonArray(catalog.Offers.Select(offer =>
                (JsonNode)LimitItem(offer, purchases.GetValueOrDefault(offer.ShopItemId))).ToArray()),
            ["enable_item_ids"] = new JsonArray(catalog.Offers
                .Where(offer => purchases.GetValueOrDefault(offer.ShopItemId) < offer!.AccountLimit)
                .Select(offer => (JsonNode)offer.ShopItemId.ToString(CultureInfo.InvariantCulture)).ToArray())
        }
    };

    private static JsonObject EmptySection() => new()
    {
        ["items"] = new JsonArray(), ["user_limit_items"] = new JsonArray(), ["enable_item_ids"] = new JsonArray()
    };

    private static JsonObject LimitItem(RuinKeyShopOffer offer, int count) => new()
    {
        ["event_shop_item_id"] = offer.ShopItemId.ToString(CultureInfo.InvariantCulture),
        ["count"] = count.ToString(CultureInfo.InvariantCulture)
    };

    internal static async Task<Dictionary<int, int>> ReadPurchasesAsync(NpgsqlConnection connection,
        NpgsqlTransaction transaction, long userId, DateTimeOffset now, CancellationToken ct)
    {
        // Event keys retain their lifetime counts; ordinary and bulk common
        // keys share the same exact business-month projection.
        await using var command = new NpgsqlCommand("""
            SELECT shop_item_id, SUM(CASE WHEN kind='ruin_event' THEN purchase_count
                ELSE commerce_shop_count_window(user_id,route,kind,event_key,shop_item_id,@month_start,@month_end)
                END)::integer
            FROM commerce_shop_purchase_totals
            WHERE user_id=@user AND route=@route AND kind IN ('ruin_event','ruin_monthly')
            GROUP BY shop_item_id;
            """, connection, transaction);
        command.Parameters.AddWithValue("user", userId);
        command.Parameters.AddWithValue("route", PurchaseRoute);
        command.Parameters.AddWithValue("month_start", RuinCommonKeyShopCatalog.MonthStart(now));
        command.Parameters.AddWithValue("month_end", RuinCommonKeyShopCatalog.MonthEnd(now));
        var result = new Dictionary<int, int>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) result.Add(reader.GetInt32(0), reader.GetInt32(1));
        return result;
    }

    private async Task<JsonArray> ReadEventProgressAsync(NpgsqlConnection connection,
        NpgsqlTransaction transaction, long userId, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand("""
            SELECT event_group_id,event_point,total_event_point FROM player_event_progress
            WHERE user_id=@user AND event_group_id=ANY(@groups);
            """, connection, transaction);
        command.Parameters.AddWithValue("user", userId);
        command.Parameters.AddWithValue("groups", catalog.Offers.Select(offer => offer.EventGroupId).Distinct().ToArray());
        var balances = new Dictionary<int, (long Point, long Total)>();
        await using (var reader = await command.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct)) balances.Add(reader.GetInt32(0), (reader.GetInt64(1), reader.GetInt64(2)));
        return new JsonArray(catalog.Offers.Select(offer => offer.EventGroupId).Distinct().Select(group =>
        {
            var balance = balances.GetValueOrDefault(group);
            return (JsonNode)new JsonObject
            {
                ["event_group_id"] = group.ToString(CultureInfo.InvariantCulture),
                ["status"] = EventProgressProtocolProjection.ActiveCompatibilityStatus,
                ["event_point"] = balance.Point.ToString(CultureInfo.InvariantCulture),
                ["total_event_point"] = balance.Total.ToString(CultureInfo.InvariantCulture)
            };
        }).ToArray());
    }

    private static int Number(JsonObject body, string key)
    {
        if (body[key] is JsonValue value && ((value.TryGetValue<int>(out var number) && number > 0) ||
                value.TryGetValue<string>(out var text) && int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out number) && number > 0))
            return number;
        throw Error("invalid_ruin_shop_body", $"A positive {key} is required.");
    }

    private static string Digest(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    private static ProtocolException Error(string code, string message) => new(code, message);
}
