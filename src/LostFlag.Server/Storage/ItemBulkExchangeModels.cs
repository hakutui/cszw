using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Protocol;

namespace LostFlag.Server.Storage;

public sealed record ItemBulkExchangeIdentity(PlayerRecord Player, string AccessToken, string SessionId,
    string DeviceUuid, int ClientVersion);

public interface IItemBulkExchangeStore
{
    Task<JsonObject> PreviewExchangeAllAsync(ItemBulkExchangeIdentity identity, string requestId,
        UnitRankUpCatalog catalog, CancellationToken ct);
    Task<JsonObject> ConfirmExchangeAllAsync(ItemBulkExchangeIdentity identity, string quoteId, string requestId,
        UnitRankUpCatalog catalog, CancellationToken ct);
    Task<JsonObject> ExchangeAllStatusAsync(ItemBulkExchangeIdentity identity, string quoteId, string requestId,
        CancellationToken ct);
}

internal sealed record ItemBulkExchangeSnapshot(int[] EligibleIds, PlayerAssetItemBalance[] Inventory,
    PlayerAssetItemBalance[] Lines, long CommonBefore, long Total);
internal sealed record ItemBulkExchangeQuote(string QuoteId, DateTimeOffset ExpiresAt,
    ItemBulkExchangeSnapshot Snapshot);

internal static class ItemBulkExchangePolicy
{
    internal const string SourceKind = "item_exchange_all_v1";
    internal const string Revision = "exclusive-material-all-1to1/v1";
    internal const int MaximumSources = 1024;
    internal const string PreviewRoute = "item/exchange_all/preview";
    internal const string ConfirmRoute = "item/exchange_all/confirm";
    internal const string SettlementRoute = "item/exchange_all/settlement";
    internal static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);

    internal static ItemBulkExchangeSnapshot Snapshot(UnitRankUpCatalog catalog, PlayerAssetBalances assets)
    {
        var ids = catalog.Units.Select(u => u.SegmentItemId)
            .Where(id => id > 0 && id != UnitRankUpCatalog.CommonMaterialItemId).Distinct().Order().ToArray();
        if (ids.Length > MaximumSources) throw new InvalidOperationException("Exclusive material catalog exceeds supported bound.");
        var inventory = assets.Items.GroupBy(i => i.ItemId)
            .Select(g => new PlayerAssetItemBalance(g.Key, g.Sum(i => i.Amount)))
            .Where(i => i.Amount > 0).OrderBy(i => i.ItemId).ToArray();
        var lines = inventory.Where(i => i.ItemId <= int.MaxValue && ids.Contains((int)i.ItemId)).ToArray();
        var common = inventory.SingleOrDefault(i => i.ItemId == UnitRankUpCatalog.CommonMaterialItemId)?.Amount ?? 0;
        var total = lines.Sum(i => i.Amount);
        if (total > int.MaxValue || common > int.MaxValue - total)
            throw new ProtocolException("item_exchange_all_capacity", "兑换后的通用御魂超过可持有数量，请先使用部分御魂。");
        return new(ids, inventory, lines, common, total);
    }

    internal static bool Same(ItemBulkExchangeSnapshot a, ItemBulkExchangeSnapshot b) =>
        a.EligibleIds.SequenceEqual(b.EligibleIds) && a.Inventory.SequenceEqual(b.Inventory) &&
        a.Lines.SequenceEqual(b.Lines) && a.CommonBefore == b.CommonBefore && a.Total == b.Total;

    internal static PlayerAssetMutation[] Mutations(ItemBulkExchangeSnapshot snapshot) =>
        snapshot.Lines.Select(i => new PlayerAssetMutation(2201, i.ItemId, -i.Amount))
            .Append(new PlayerAssetMutation(2201, UnitRankUpCatalog.CommonMaterialItemId, snapshot.Total)).ToArray();

    internal static string Fingerprint(string quoteId) => Convert.ToHexString(
        SHA256.HashData(Encoding.UTF8.GetBytes(Revision + ":" + quoteId))).ToLowerInvariant();

    internal static JsonObject Preview(ItemBulkExchangeQuote quote) => new()
    {
        ["quote_id"] = quote.QuoteId, ["expires_at"] = quote.ExpiresAt.ToUnixTimeSeconds(),
        ["can_exchange"] = quote.Snapshot.Total > 0, ["total_num"] = quote.Snapshot.Total,
        ["source_count"] = quote.Snapshot.Lines.Length,
        ["common_before"] = quote.Snapshot.CommonBefore,
        ["common_after"] = quote.Snapshot.CommonBefore + quote.Snapshot.Total,
        ["lines"] = Lines(quote.Snapshot.Lines)
    };

    internal static JsonArray Lines(IEnumerable<PlayerAssetItemBalance> items) => new(items.Select(i => (JsonNode)new JsonObject
    {
        ["item_id"] = i.ItemId.ToString(CultureInfo.InvariantCulture),
        ["num"] = i.Amount.ToString(CultureInfo.InvariantCulture)
    }).ToArray());

    internal static JsonObject Receipt(ItemBulkExchangeQuote quote) => new()
    {
        ["quote_id"] = quote.QuoteId, ["status"] = "completed", ["total_num"] = quote.Snapshot.Total,
        ["source_count"] = quote.Snapshot.Lines.Length,
        ["exchanged_from"] = Lines(quote.Snapshot.Lines),
        ["exchanged_to"] = new JsonObject
        {
            ["item_id"] = UnitRankUpCatalog.CommonMaterialItemId.ToString(CultureInfo.InvariantCulture),
            ["num"] = quote.Snapshot.Total.ToString(CultureInfo.InvariantCulture)
        }
    };

    internal static JsonObject WithCurrentInventory(string receipt, PlayerAssetBalances current, PlayerRecord player, bool replayed)
    {
        var body = JsonNode.Parse(receipt)!.AsObject();
        var ids = body["exchanged_from"]!.AsArray().Select(i => long.Parse(i!["item_id"]!.GetValue<string>(), CultureInfo.InvariantCulture))
            .Append(UnitRankUpCatalog.CommonMaterialItemId);
        body["user_items"] = PlayerProtocolProjection.BuildUserItems(player, current, ids);
        body["replayed"] = replayed;
        return body;
    }
}
