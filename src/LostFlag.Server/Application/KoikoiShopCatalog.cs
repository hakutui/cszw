using System.Text.Json;
using System.Text.Json.Serialization;

namespace LostFlag.Server.Application;

/// <summary>
/// A single customisation item on sale at the Koi-Koi parlour's 木札 counter.
/// Permanent customisation offers retain their historical ids; recurring
/// offers have a separate stable shop id and reward item id.
/// </summary>
public sealed record KoikoiShopOffer(
    long ItemId,
    int ItemCategory,
    int SortNo,
    string Name,
    string Description,
    long Price,
    int PlayerLimit,
    string PeriodStartTime,
    string PeriodEndTime,
    int Category = KoikoiShopCatalog.ShopCategory,
    int ResetType = 0,
    long RewardItemId = 0,
    KoikoiShopPeriod Period = KoikoiShopPeriod.Permanent,
    int RewardCount = 1)
{
    public long GrantedItemId => RewardItemId == 0 ? ItemId : RewardItemId;
}

/// <summary>
/// The permanent 木札 counter (<c>ShopCategoryData.Type.MiniGamePoint</c>, 105)
/// and the approved weekly/monthly offers, whose native category tabs require
/// corresponding live master publication windows.
/// </summary>
/// <remarks>
/// The permanent ledger sells only card backs. Backgrounds and BGM are unlocked by
/// the home customisation grants. Voices and the single card front are
/// omitted on purpose: their icons exist in neither the BASE nor the override
/// layer, so the client would render every one of those cells as a white block.
/// <para>
/// The ledger is embedded in the assembly rather than copied beside it, because a
/// dll-only deploy leaves a copied Content file stale — see the Koi-Koi master
/// registration in <c>Program.cs</c> for the same hazard.
/// </para>
/// </remarks>
public sealed class KoikoiShopCatalog
{
    public const string ResourceName = "LostFlag.KoikoiShopProducts";
    public const string SchemaVersion = "lostflag-koikoi-shop-product-ledger/v1";
    public const string RevisionId = "koikoi-shop-local/v2";

    /// <summary>
    /// <c>ShopCategoryData.Type.MiniGamePoint</c>. The master's shop_categories
    /// row 12001 runs until 2037, but its <c>period_start_time</c> shipped as
    /// 2020-07-01 — later than the compatibility clock (2019-12-30) — and the
    /// client's <c>ShopCategoryDataManager.GetInPeriod()</c> hid the tab outright,
    /// so none of these offers were reachable no matter what the server returned.
    /// The compatibility catalog uses an earlier start date to
    /// move that start to 2019-08-01, the earliest start among the permanent tabs
    /// in the same table. Recurring goods use 101/102; their category windows
    /// must be enabled in the client master separately. No 104/106 offers exist.
    /// </summary>
    public const int ShopCategory = 105;

    public const int ExpectedOfferCount = 6;

    /// <summary>Wiki 常設木札交換: 札柄 costs 10,000 木札.</summary>
    public const long OfferPrice = 10_000;

    /// <summary>Wiki 交換上限: one of each, ever.</summary>
    public const int OfferPlayerLimit = 1;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    private static readonly IReadOnlyDictionary<int, int> ExpectedCategoryCounts =
        new Dictionary<int, int>
        {
            [KoikoiMasterCatalog.CardBackCategory] = 6
        };

    private readonly Dictionary<long, KoikoiShopOffer> offersById;

    private KoikoiShopCatalog(IReadOnlyList<KoikoiShopOffer> offers)
    {
        Offers = offers;
        AllOffers = offers.Concat(KoikoiRecurringShopCatalog.Offers).ToArray();
        offersById = AllOffers.ToDictionary(offer => offer.ItemId);
    }

    /// <summary>Sale order, already sorted by <see cref="KoikoiShopOffer.SortNo"/>.</summary>
    public IReadOnlyList<KoikoiShopOffer> Offers { get; }

    /// <summary>Approved permanent ledger plus independently limited recurring goods.</summary>
    public IReadOnlyList<KoikoiShopOffer> AllOffers { get; }

    public bool TryGetOffer(long itemId, out KoikoiShopOffer offer) =>
        offersById.TryGetValue(itemId, out offer!);

    public static KoikoiShopCatalog LoadEmbedded(KoikoiMasterCatalog master)
    {
        ArgumentNullException.ThrowIfNull(master);
        using var stream = typeof(KoikoiShopCatalog).Assembly
            .GetManifestResourceStream(ResourceName)
            ?? throw new InvalidOperationException("The Koi-Koi shop product ledger is missing.");
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        return Load(buffer.ToArray(), master);
    }

    internal static KoikoiShopCatalog Load(ReadOnlySpan<byte> bytes, KoikoiMasterCatalog master)
    {
        ArgumentNullException.ThrowIfNull(master);
        var document = JsonSerializer.Deserialize<LedgerDocument>(bytes, JsonOptions)
            ?? throw new InvalidOperationException("The Koi-Koi shop product ledger is empty.");
        Validate(document, master);
        return new KoikoiShopCatalog(
            document.Offers
                .Select(offer => new KoikoiShopOffer(
                    offer.ItemId,
                    offer.ItemCategory,
                    offer.SortNo,
                    offer.Name,
                    offer.Description,
                    offer.Price,
                    offer.PlayerLimit,
                    offer.PeriodStartTime,
                    offer.PeriodEndTime))
                .ToArray());
    }

    /// <summary>
    /// Cross-checks the ledger against the Koi-Koi master rather than against a
    /// hash. The ledger is embedded, so it cannot drift on its own; what it can
    /// drift from is the master that decides which item ids exist and what
    /// category each one belongs to, and that is what this verifies.
    /// </summary>
    private static void Validate(LedgerDocument document, KoikoiMasterCatalog master)
    {
        if (document.SchemaVersion != SchemaVersion ||
            document.RevisionId != RevisionId ||
            document.RuleOrigin != "user-approved-local-compatibility" ||
            document.SourceMaster != KoikoiMasterCatalog.LedgerId ||
            document.ShopCategory != ShopCategory ||
            document.PaymentAssortmentType != KoikoiMasterCatalog.MinigamePointAssortmentType ||
            document.RewardAssortmentType != KoikoiMasterCatalog.ItemAssortmentType ||
            document.DefaultPrice != OfferPrice ||
            document.DefaultPlayerLimit != OfferPlayerLimit ||
            document.OfferCount != ExpectedOfferCount ||
            document.Offers is not { Length: ExpectedOfferCount } offers)
        {
            throw new InvalidOperationException(
                "The Koi-Koi shop product ledger does not preserve the approved local product scope.");
        }

        var seen = new HashSet<long>(offers.Length);
        var counts = new Dictionary<int, int>();
        for (var index = 0; index < offers.Length; index++)
        {
            var offer = offers[index];
            if (offer is null || offer.SortNo != index + 1 || offer.ItemId <= 0 ||
                !seen.Add(offer.ItemId) ||
                offer.Price != OfferPrice || offer.PlayerLimit != OfferPlayerLimit ||
                string.IsNullOrWhiteSpace(offer.Name) ||
                string.IsNullOrWhiteSpace(offer.Description) ||
                string.IsNullOrWhiteSpace(offer.PeriodStartTime) ||
                string.IsNullOrWhiteSpace(offer.PeriodEndTime) ||
                !ExpectedCategoryCounts.ContainsKey(offer.ItemCategory) ||
                master.GetItemCategory(offer.ItemId) != offer.ItemCategory)
            {
                throw new InvalidOperationException(
                    "The Koi-Koi shop product ledger no longer agrees with the Koi-Koi master catalog.");
            }

            counts[offer.ItemCategory] = counts.GetValueOrDefault(offer.ItemCategory) + 1;
        }

        if (counts.Count != ExpectedCategoryCounts.Count ||
            ExpectedCategoryCounts.Any(expected =>
                counts.GetValueOrDefault(expected.Key) != expected.Value))
        {
            throw new InvalidOperationException(
                "The Koi-Koi shop product ledger publishes a different customisation scope than approved.");
        }
    }

    private sealed class LedgerDocument
    {
        public string SchemaVersion { get; init; } = string.Empty;
        public string RevisionId { get; init; } = string.Empty;
        public string RuleOrigin { get; init; } = string.Empty;
        public string PriceReference { get; init; } = string.Empty;
        public string SourceMaster { get; init; } = string.Empty;
        public int ShopCategory { get; init; }
        public int PaymentAssortmentType { get; init; }
        public int RewardAssortmentType { get; init; }
        public long DefaultPrice { get; init; }
        public int DefaultPlayerLimit { get; init; }
        public int OfferCount { get; init; }
        public OfferDocument[] Offers { get; init; } = [];
    }

    private sealed class OfferDocument
    {
        public long ItemId { get; init; }
        public int ItemCategory { get; init; }
        public int SortNo { get; init; }
        public string Name { get; init; } = string.Empty;
        public string Description { get; init; } = string.Empty;
        public long Price { get; init; }
        public int PlayerLimit { get; init; }
        public string PeriodStartTime { get; init; } = string.Empty;
        public string PeriodEndTime { get; init; } = string.Empty;
    }
}
