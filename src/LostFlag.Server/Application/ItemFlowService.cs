using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;

namespace LostFlag.Server.Application;

/// <summary>
/// Inventory item flows. <c>/item/sale</c> converts bag items into ordinary coin at
/// the Master price; <c>/item/exchange</c> converts a selected unit's exclusive
/// awakening material into generic material at the native inventory's 1:1 rate.
/// </summary>
public sealed partial class ItemFlowService(
    ItemSaleCatalog catalog,
    UnitRankUpCatalog rankUpCatalog,
    IPlayerAssetTransactionStore assets,
    TimeProvider timeProvider)
{
    public const string SourceKind = "item_sale_master_57701_local_v1";
    public const string LocalRuleRevision = "lostflag-item-sale-master-57701/v1";
    private const string ExchangeSourceKind = "item_exchange_unit_material_v2";
    // A v1 receipt records the opposite conversion and must conflict on reuse.
    private const string ExchangeRuleRevision = "lostflag-item-exchange-unit-material/v2";
    private const int MaximumExchangeQuantity = int.MaxValue;

    // Domain keys only. WebApiHelper injects user_id and uuid into every body, so
    // ProtocolBodyGuard excludes both from the shape check; user_id is still read
    // back below as an identity receipt, which keeps it effectively required.
    private static readonly HashSet<string> SaleRequestKeys = ["item_id", "num"];

    public async Task<FlowResponse> SellAsync(
        ProtocolRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var player = RequireSession(request);
        if (ProtocolBodyGuard.DomainKeyCount(request.Body) != SaleRequestKeys.Count ||
            ProtocolBodyGuard.HasUnexpectedKey(request.Body, SaleRequestKeys.Contains))
        {
            throw InvalidSaleRequest();
        }

        RequireBodyIdentity(request, player);
        var itemId = RequireInt(request.Body, "item_id");
        var quantity = RequireInt(request.Body, "num");
        if (itemId <= 0 || quantity <= 0 || quantity > ItemSaleCatalog.MaximumSaleQuantity)
        {
            throw InvalidSaleRequest();
        }

        var price = catalog.Find(itemId)
            ?? throw new ProtocolException(
                "item_sale_not_for_sale",
                "这件道具无法出售。");

        var coin = price.SalePrice * quantity;
        var mutations = new List<PlayerAssetMutation>(2)
        {
            new(ItemSaleCatalog.ItemAssortmentType, itemId, -quantity)
        };
        // Master ships one sellable item priced at 0 (2011701). A zero delta is
        // rejected by PlayerAssetPolicy.ValidateTransaction, so the credit is
        // emitted only when the sale actually pays out.
        if (coin > 0)
        {
            mutations.Add(new PlayerAssetMutation(
                ItemSaleCatalog.OrdinaryCoinAssortmentType,
                ItemSaleCatalog.OrdinaryCoinAssetId,
                coin));
        }

        var result = await assets.TransactAsync(
            new PlayerAssetTransactionCommand(
                player.UserId,
                BuildOperationKey(request),
                BuildRequestFingerprint(itemId, quantity),
                SourceKind,
                itemId,
                mutations,
                "{}",
                timeProvider.GetUtcNow())
            {
                ResponseFactory = after =>
                {
                    var body = BuildSaleResponse(itemId, quantity, coin);
                    body["user_items"] = PlayerProtocolProjection.BuildUserItems(player, after, [itemId]);
                    return body.ToJsonString();
                }
            },
            cancellationToken);

        return result.Status switch
        {
            PlayerAssetTransactionStatus.Completed or PlayerAssetTransactionStatus.Replayed =>
                new FlowResponse(ParseResponse(result.ResponseJson), player),
            PlayerAssetTransactionStatus.InsufficientBalance =>
                throw new ProtocolException(
                    "item_sale_insufficient",
                    "持有数量不足，无法出售。"),
            PlayerAssetTransactionStatus.Conflict =>
                throw new ProtocolException(
                    "item_sale_operation_conflict",
                    "该操作编号已被另一次出售占用。"),
            _ => throw new ProtocolException(
                "item_sale_failed",
                "出售处理失败，请稍后再试。")
        };
    }

    public async Task<FlowResponse> ExchangeAsync(
        ProtocolRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var player = RequireSession(request);
        if (ProtocolBodyGuard.DomainKeyCount(request.Body) != SaleRequestKeys.Count ||
            ProtocolBodyGuard.HasUnexpectedKey(request.Body, SaleRequestKeys.Contains))
        {
            throw InvalidExchangeRequest();
        }

        RequireBodyIdentity(request, player);
        var itemId = RequireInt(request.Body, "item_id", InvalidExchangeRequest);
        var quantity = RequireInt(request.Body, "num", InvalidExchangeRequest);
        if (itemId <= 0 || quantity <= 0 || quantity > MaximumExchangeQuantity)
        {
            throw InvalidExchangeRequest();
        }

        if (!rankUpCatalog.Units.Any(unit => unit.SegmentItemId == itemId))
        {
            throw new ProtocolException(
                "item_exchange_invalid_target",
                "请选择有效的角色专属御魂。");
        }

        var mutations = new[]
        {
            // The inventory passes the selected source item. The separate
            // character rank-up flow owns generic-to-unit material exchange.
            new PlayerAssetMutation(
                UnitRankUpCatalog.ItemAssortmentType,
                itemId,
                -quantity),
            new PlayerAssetMutation(
                UnitRankUpCatalog.ItemAssortmentType,
                UnitRankUpCatalog.CommonMaterialItemId,
                quantity)
        };
        var result = await assets.TransactAsync(
            new PlayerAssetTransactionCommand(
                player.UserId,
                BuildExchangeOperationKey(request),
                BuildExchangeRequestFingerprint(itemId, quantity),
                ExchangeSourceKind,
                itemId,
                mutations,
                "{}",
                timeProvider.GetUtcNow())
            {
                ResponseFactory = after => BuildExchangeResponse(itemId, quantity, player, after).ToJsonString()
            },
            cancellationToken);

        return result.Status switch
        {
            PlayerAssetTransactionStatus.Completed or PlayerAssetTransactionStatus.Replayed =>
                new FlowResponse(ParseResponse(result.ResponseJson), player),
            PlayerAssetTransactionStatus.InsufficientBalance =>
                throw new ProtocolException(
                    "item_exchange_insufficient",
                    "角色专属御魂不足，无法兑换。"),
            PlayerAssetTransactionStatus.Conflict =>
                throw new ProtocolException(
                    "item_exchange_operation_conflict",
                    "该操作编号已被另一次兑换占用。"),
            _ => throw new ProtocolException(
                "item_exchange_failed",
                "兑换处理失败，请稍后再试。")
        };
    }

    private static JsonObject BuildExchangeResponse(
        int itemId,
        int quantity,
        PlayerRecord player,
        PlayerAssetBalances after)
    {
        var commonAfter = CountItem(after, UnitRankUpCatalog.CommonMaterialItemId);
        var sourceAfter = CountItem(after, itemId);
        return new JsonObject
        {
            ["before_user_items"] = BuildItemAmounts(
                (UnitRankUpCatalog.CommonMaterialItemId, commonAfter - quantity),
                (itemId, sourceAfter + quantity)),
            ["user_items"] = PlayerProtocolProjection.BuildUserItems(
                player,
                after,
                [UnitRankUpCatalog.CommonMaterialItemId, itemId]),
            ["exchanged_from"] = new JsonObject
            {
                ["item_id"] = itemId.ToString(CultureInfo.InvariantCulture),
                ["num"] = quantity.ToString(CultureInfo.InvariantCulture)
            },
            ["exchanged_to"] = new JsonObject
            {
                ["item_id"] = UnitRankUpCatalog.CommonMaterialItemId.ToString(CultureInfo.InvariantCulture),
                ["num"] = quantity.ToString(CultureInfo.InvariantCulture)
            }
        };
    }

    private static JsonArray BuildItemAmounts(params (int ItemId, long Amount)[] items) =>
        new(
            items
                .DistinctBy(item => item.ItemId)
                .OrderBy(item => item.ItemId)
                .Select(item => (JsonNode)new JsonObject
                {
                    ["item_id"] = item.ItemId.ToString(CultureInfo.InvariantCulture),
                    ["item_num"] = item.Amount.ToString(CultureInfo.InvariantCulture)
                })
                .ToArray());

    private static long CountItem(PlayerAssetBalances assets, int itemId) =>
        assets.Items.Where(item => item.ItemId == itemId).Sum(item => item.Amount);

    private static JsonObject BuildSaleResponse(int itemId, int quantity, long coin) =>
        new()
        {
            ["sales"] = new JsonArray
            {
                new JsonObject
                {
                    ["any_type"] = ItemSaleCatalog.OrdinaryCoinAssortmentType
                        .ToString(CultureInfo.InvariantCulture),
                    ["any_id"] = ItemSaleCatalog.OrdinaryCoinAssetId
                        .ToString(CultureInfo.InvariantCulture),
                    ["any_num"] = coin.ToString(CultureInfo.InvariantCulture),
                    ["added_num"] = "0",
                    ["posted_num"] = "0",
                    ["discarded_num"] = "0"
                }
            },
            ["sold_items"] = new JsonArray
            {
                new JsonObject
                {
                    ["item_id"] = itemId.ToString(CultureInfo.InvariantCulture),
                    ["num"] = quantity.ToString(CultureInfo.InvariantCulture)
                }
            }
        };

    private static PlayerRecord RequireSession(ProtocolRequest request) =>
        request.Player is not null && !string.IsNullOrWhiteSpace(request.Header.SessionId)
            ? request.Player
            : throw new ProtocolException("unauthorized", "需要有效的登录会话。");

    private static void RequireBodyIdentity(ProtocolRequest request, PlayerRecord player)
    {
        var userId = RequireLong(request.Body, "user_id");
        if (userId != player.UserId)
        {
            throw new ProtocolException(
                "item_user_mismatch",
                "不能处理其他玩家的道具。");
        }
    }

    /// <summary>
    /// The native client never sends X-LF-Operation-Id, so every real sale gets a
    /// fresh key and repeat sales of the same item are never collapsed into one.
    /// Callers that do send the header — probes and integration tests — opt into
    /// replay protection for that key.
    ///
    /// The header is allowed to be 128 characters (PlayerOperationIdPolicy.MaxLength),
    /// which is also the ceiling PlayerAssetPolicy.ValidateTransaction puts on the
    /// operation key, so the raw value cannot be prefixed and passed through — the
    /// transaction would throw ArgumentException and surface as a 500. Hashing keeps
    /// the key a fixed 45 characters while staying one-to-one with the header.
    /// </summary>
    private static string BuildOperationKey(ProtocolRequest request) =>
        request.OperationId is { Length: > 0 } operationId
            ? $"item_sale:op:{Digest(operationId)[..32]}"
            : $"item_sale:{Guid.NewGuid():N}";

    private static string BuildRequestFingerprint(int itemId, int quantity) =>
        $"{LocalRuleRevision}:sale:{Digest(string.Create(CultureInfo.InvariantCulture, $"{itemId}:{quantity}"))}";

    private static string BuildExchangeOperationKey(ProtocolRequest request) =>
        request.OperationId is { Length: > 0 } operationId
            ? $"item_exchange:op:{Digest(operationId)[..32]}"
            : $"item_exchange:{Guid.NewGuid():N}";

    private static string BuildExchangeRequestFingerprint(int itemId, int quantity) =>
        $"{ExchangeRuleRevision}:{Digest(string.Create(CultureInfo.InvariantCulture, $"{itemId}:{quantity}"))}";

    private static string Digest(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    private static JsonObject ParseResponse(string? responseJson) =>
        responseJson is null
            ? new JsonObject()
            : JsonNode.Parse(responseJson) as JsonObject
              ?? throw new ProtocolException(
                  "item_sale_failed",
                  "出售处理失败，请稍后再试。");

    private static ProtocolException InvalidSaleRequest() =>
        new("invalid_item_sale_body", "出售请求的内容无效。");

    private static ProtocolException InvalidExchangeRequest() =>
        new("invalid_item_exchange_body", "兑换请求的内容无效。");

    private static int RequireInt(
        JsonObject body,
        string propertyName,
        Func<ProtocolException>? invalidRequest = null)
    {
        var invalid = invalidRequest ?? InvalidSaleRequest;
        var value = RequireLong(body, propertyName, invalid);
        if (value is < int.MinValue or > int.MaxValue)
        {
            throw invalid();
        }

        return (int)value;
    }

    private static long RequireLong(
        JsonObject body,
        string propertyName,
        Func<ProtocolException>? invalidRequest = null)
    {
        var invalid = invalidRequest ?? InvalidSaleRequest;
        if (body[propertyName] is JsonValue value)
        {
            if (value.TryGetValue<long>(out var integer))
            {
                return integer;
            }

            if (value.TryGetValue<string>(out var text) &&
                long.TryParse(
                    text,
                    NumberStyles.None,
                    CultureInfo.InvariantCulture,
                    out integer))
            {
                return integer;
            }
        }

        throw invalid();
    }
}
