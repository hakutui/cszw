using System.Text.Json;
using System.Text.Json.Nodes;
using LostFlag.Server.Protocol;

namespace LostFlag.Server.Storage;

internal sealed record TreasureBulkLine(int Id, long Count);
internal sealed record TreasureBulkSnapshot(TreasureBulkLine[] Inventory, TreasureDefinition[] Definitions)
{
    public long Total => Inventory.Sum(i => i.Count);
}
internal sealed record TreasureBulkQuote(string Id, DateTimeOffset ExpiresAt, TreasureBulkSnapshot Snapshot);
internal sealed record TreasureBulkJob(string Id, string QuoteId, TreasureBulkSnapshot Snapshot,
    TreasureBulkLine[] Remaining, long OpenedCount, int NextSequence, string State);
internal sealed record TreasureBulkBatch(int Sequence, int TreasureId, int Count, TreasureOpenResult Draw, string? Receipt);

internal static class TreasureBulkPolicy
{
    internal const string Revision = "warehouse-all-sealed-containers/v1";
    internal const string PreviewRoute = "treasure/open_all/preview";
    internal const string ConfirmRoute = "treasure/open_all/confirm";
    internal static TreasureBulkSnapshot Snapshot(RecoveredTreasureCatalog catalog, PlayerAssetBalances assets)
    {
        var inventory = assets.RuinAssets.Where(a => a.AssortmentType == 10201 && a.Amount > 0)
            .Select(a => new TreasureBulkLine(checked((int)a.AssetId), a.Amount)).OrderBy(a => a.Id).ToArray();
        if (inventory.Any(i => !catalog.HasTreasure(i.Id)))
            throw new ProtocolException("treasure_bulk_unknown", "存在暂不支持的封壳，请稍后再合开。");
        return new(inventory, inventory.Select(i => catalog.Resolve(i.Id)).ToArray());
    }
    internal static bool Same(TreasureBulkSnapshot a, TreasureBulkSnapshot b) =>
        JsonSerializer.Serialize(a) == JsonSerializer.Serialize(b);
    internal static JsonObject Preview(TreasureBulkQuote quote) => new()
    {
        ["quote_id"] = quote.Id, ["expires_at"] = quote.ExpiresAt.ToUnixTimeSeconds(),
        ["can_open"] = quote.Snapshot.Total > 0, ["total_count"] = quote.Snapshot.Total,
        ["batch_limit"] = PostgresRuinInventoryMutationStore.MaxTreasureOpenCount,
        ["lines"] = Lines(quote.Snapshot.Inventory)
    };
    internal static JsonArray Lines(IEnumerable<TreasureBulkLine> lines) => new(lines.Select(l => (JsonNode)new JsonObject
    { ["treasure_id"] = l.Id, ["num"] = l.Count }).ToArray());
    internal static JsonObject Progress(TreasureBulkJob job) => new()
    {
        ["job_id"] = job.Id, ["quote_id"] = job.QuoteId, ["status"] = job.State,
        ["total_count"] = job.Snapshot.Total, ["opened_count"] = job.OpenedCount,
        ["remaining_count"] = job.Snapshot.Total - job.OpenedCount, ["next_sequence"] = job.NextSequence,
        ["batch_limit"] = PostgresRuinInventoryMutationStore.MaxTreasureOpenCount,
        ["remaining"] = Lines(job.Remaining.Where(i => i.Count > 0))
    };
}
