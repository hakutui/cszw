using System.Text.Json;
using System.Text.Json.Serialization;

namespace LostFlag.Server.Application;

/// <summary>
/// The sale prices the native 7.4.0 client shows in the inventory sell window.
/// Every row is a verbatim copy of a Master <c>items</c> row whose
/// <c>is_not_for_sale</c> is 0 — 29 of the 1285 items ship that way, and no item
/// carries a price without also being sellable, so membership in this ledger is
/// the whole authorisation rule: an item that is absent cannot be sold.
///
/// The ledger is embedded in the assembly rather than copied beside it, because a
/// dll-only deploy leaves a copied Content file stale — see
/// <see cref="KoikoiShopCatalog"/> for the same hazard.
/// </summary>
public sealed class ItemSaleCatalog
{
    public const string ResourceName = "LostFlag.ItemSalePrices";
    public const string SchemaVersion = "lostflag-item-sale-price-ledger/v1";
    public const string RevisionId = "item-sale-master-57701/v1";
    public const int ExpectedItemCount = 29;

    /// <summary>The coin wallet every sale credits: assortment 1101, asset id 0.</summary>
    public const int OrdinaryCoinAssortmentType = 1101;
    public const long OrdinaryCoinAssetId = 0;

    /// <summary>The bag wallet every sale debits: assortment 2201, asset id = item id.</summary>
    public const int ItemAssortmentType = 2201;

    /// <summary>
    /// Sale requests use a positive Int32 quantity. All embedded Master prices
    /// multiplied by this bound fit in the Int64 coin credit.
    /// </summary>
    public const int MaximumSaleQuantity = int.MaxValue;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    private readonly IReadOnlyDictionary<int, ItemSalePrice> pricesByItemId;

    private ItemSaleCatalog(IReadOnlyDictionary<int, ItemSalePrice> pricesByItemId)
    {
        this.pricesByItemId = pricesByItemId;
    }

    public int Count => pricesByItemId.Count;

    public IEnumerable<ItemSalePrice> Prices => pricesByItemId.Values;

    public static ItemSaleCatalog LoadEmbedded()
    {
        using var stream = typeof(ItemSaleCatalog).Assembly
            .GetManifestResourceStream(ResourceName)
            ?? throw new InvalidOperationException(
                "The item sale price ledger is missing from the assembly.");
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        return Load(buffer.ToArray());
    }

    internal static ItemSaleCatalog Load(byte[] payload)
    {
        ArgumentNullException.ThrowIfNull(payload);
        var document = JsonSerializer.Deserialize<LedgerDocument>(payload, JsonOptions)
            ?? throw new InvalidOperationException(
                "The item sale price ledger could not be parsed.");
        Validate(document);
        return new ItemSaleCatalog(
            document.Items.ToDictionary(item => item.ItemId, item => new ItemSalePrice(
                item.ItemId,
                item.Name,
                item.ItemCategory,
                item.ItemViewType,
                item.SalePrice)));
    }

    /// <summary>
    /// Returns the Master price row, or null when the item is not sellable. A null
    /// result covers both "the client asked for an unknown id" and "the client asked
    /// for one of the 1256 items Master marks is_not_for_sale" — both are refusals.
    /// </summary>
    public ItemSalePrice? Find(int itemId) =>
        pricesByItemId.TryGetValue(itemId, out var price) ? price : null;

    private static void Validate(LedgerDocument document)
    {
        if (!string.Equals(document.SchemaVersion, SchemaVersion, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                "The item sale price ledger declares an unexpected schema version.");
        }

        if (!string.Equals(document.RevisionId, RevisionId, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                "The item sale price ledger declares an unexpected revision id.");
        }

        if (document.Items.Count != ExpectedItemCount)
        {
            throw new InvalidOperationException(
                "The item sale price ledger does not carry the expected item count.");
        }

        var seen = new HashSet<int>();
        foreach (var item in document.Items)
        {
            if (item.ItemId <= 0 || !seen.Add(item.ItemId))
            {
                throw new InvalidOperationException(
                    "The item sale price ledger carries an invalid or duplicated item id.");
            }

            if (string.IsNullOrWhiteSpace(item.Name))
            {
                throw new InvalidOperationException(
                    "The item sale price ledger carries an item without a name.");
            }

            if (item.ItemCategory <= 0 || item.ItemViewType < 0)
            {
                throw new InvalidOperationException(
                    "The item sale price ledger carries an invalid Master classification.");
            }

            // Master ships exactly one sellable item priced at 0 (2011701). Selling it
            // yields no coin, so the flow emits a single debit rather than a credit —
            // a zero delta is rejected by the asset transaction policy.
            if (item.SalePrice < 0)
            {
                throw new InvalidOperationException(
                    "The item sale price ledger carries a negative sale price.");
            }
        }
    }

    private sealed record LedgerDocument(
        string SchemaVersion,
        string RevisionId,
        string Source,
        IReadOnlyList<LedgerItem> Items);

    private sealed record LedgerItem(
        int ItemId,
        string Name,
        int ItemCategory,
        int ItemViewType,
        long SalePrice);
}

/// <summary>A single sellable Master item row.</summary>
public sealed record ItemSalePrice(
    int ItemId,
    string Name,
    int ItemCategory,
    int ItemViewType,
    long SalePrice);
