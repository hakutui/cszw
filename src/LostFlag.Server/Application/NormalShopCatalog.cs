using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using LostFlag.Server.Storage;

namespace LostFlag.Server.Application;

/// <summary>
/// Server-owned immutable local product rules. Master supplies item identity and
/// images; prices, assortment and limits remain the user-approved local policy.
/// </summary>
public sealed class NormalShopCatalog
{
    // Historical transaction/limit/daily-seed namespace. A data-format migration
    // must not reset player limits or change the meaning of stored operations.
    public const string Version = "alpha-v1";
    // Keep order receipts and daily assortment seeds in the historical namespace.
    // New daily limits must not collide with an old Monday weekly-limit row.
    public const string DailyLimitVersion = "alpha-v1-daily-180";
    public static string PurchaseLimitVersion(int category) =>
        category is NormalShopCategory or ItemShopCategory ? DailyLimitVersion : Version;
    public const int NormalShopCategory = 1;
    public const int DailyShopCategory = 2;
    public const int ItemShopCategory = 3;
    public const int MikujiShopCategory = 7;
    public const int OrdinaryCoinAssortmentType = 1101;
    public const int FreePreciousCoinAssortmentType = 1002;
    public const long FreePreciousCoinAssetId = 0;
    public const int ItemAssortmentType = 2201;
    public const int ExpeditionCompletionShopItemId = 830027;
    public const int RaidTicketJewelExchangeShopItemId = 831002;
    public const long RaidTicketItemId = 19000201;
    public const int HonorExchangeShopItemId = 810028;
    public const long HonorVesselItemId = 21_000_001;
    public const long HonorExperienceItemId = 21_000_002;
    public const long ExpeditionCompletionItemId = 14_000_002;
    public static readonly DateOnly LegacyNormalLimitScopeDate = new(2000, 1, 1);
    public static readonly TimeSpan TransportReplayWindow = TimeSpan.FromSeconds(15);

    public const string ProductLedgerRevision = "local-no-cash-shop-products/v1";
    public const string ProductLedgerRevisionV2 = "local-no-cash-shop-products/v2";
    public const string ProductLedgerRevisionV3 = "local-no-cash-shop-products/v3";
    internal const string ProductLedgerFileName = "normal-shop-products-local-v1.json";
    internal const string ProductLedgerV2FileName = "normal-shop-products-local-v2.json";
    internal const string ProductLedgerV3FileName = "normal-shop-products-local-v3.json";

    private readonly NormalShopProductLedger productLedger;
    private readonly IReadOnlyList<NormalShopOffer> normalOffers;
    private readonly IReadOnlyList<NormalShopOffer> dailyCandidates;
    private readonly IReadOnlyList<NormalShopOffer> itemOffers;
    private int? raidTicketPeriod = 2;

    public NormalShopCatalog(string productLedgerRevision = ProductLedgerRevision)
    {
        if (!IsSupportedProductLedgerRevision(productLedgerRevision))
        {
            throw new ArgumentOutOfRangeException(
                nameof(productLedgerRevision),
                "The normal-shop product revision is not supported.");
        }

        ProductRevision = productLedgerRevision;
        productLedger = NormalShopProductLedger.LoadEmbedded(productLedgerRevision);
        normalOffers = Array.AsReadOnly(productLedger.NormalOffers);
        // Keep the approved source ledger and historical purchase namespace;
        // the local daily vitality allowance is now ten times the source stock.
        dailyCandidates = Array.AsReadOnly(productLedger.DailyCandidates
            .Select(offer => offer with { PlayerLimit = checked(offer.PlayerLimit * 10) })
            .ToArray());
        itemOffers = normalOffers
            .Select((offer, index) => offer with
            {
                ShopItemId = productLedger.FreePreciousCoinOfferIdBase + index,
                ShopCategory = ItemShopCategory,
                Name = $"宝珠兑换：{offer.Name}",
                Description = $"使用免费宝珠兑换。{offer.Description}",
                OrdinaryCoinPrice = DivideRoundUp(
                    offer.OrdinaryCoinPrice,
                    productLedger.FreePreciousCoinDivisor),
                PaymentAssortmentType = FreePreciousCoinAssortmentType,
                PaymentAssetId = FreePreciousCoinAssetId
            })
            .Concat(CatalogInput.Read<NormalShopOffer[]>("item-shop-additions"))
            .ToArray();
        normalOffers = Array.AsReadOnly(normalOffers
            .Concat(CatalogInput.Read<NormalShopOffer[]>("normal-shop-additions")).ToArray());
    }

    public string ProductRevision { get; }

    public static bool IsSupportedProductLedgerRevision(string? productRevision) =>
        productRevision is ProductLedgerRevision or ProductLedgerRevisionV2 or ProductLedgerRevisionV3;

    public static NormalShopCatalog ForProductRevision(string productRevision) =>
        new(productRevision);

    internal static void ValidateDefinition() => _ = new NormalShopCatalog();

    public IReadOnlyList<NormalShopOffer> GetNormalOffers() =>
        normalOffers.Where(offer => offer.IsPublished &&
            offer.RewardItemId is not (30000032 or 30000042)).ToArray();

    public NormalShopCatalog ForRaidTickets(int? period) =>
        new(ProductRevision) { raidTicketPeriod = period };

    public IReadOnlyList<NormalShopOffer> GetItemOffers() =>
        itemOffers.Where(offer => offer.IsPublished &&
            offer.ShopItemId is not (830025 or 830026) &&
            (offer.ShopItemId != RaidTicketJewelExchangeShopItemId || raidTicketPeriod.HasValue))
        .Select(offer => offer.ShopItemId == RaidTicketJewelExchangeShopItemId
            ? offer with
            {
                ShopItemId = 831000 + raidTicketPeriod!.Value,
                RewardItemId = 19_000_001 + Configuration.RaidCalendar.EventGroups[raidTicketPeriod.Value - 1] * 10,
                ImagePath = $"Item/{19_000_001 + Configuration.RaidCalendar.EventGroups[raidTicketPeriod.Value - 1] * 10:D8}/itm{19_000_001 + Configuration.RaidCalendar.EventGroups[raidTicketPeriod.Value - 1] * 10:D8}.png"
            } : offer).ToArray();

    public NormalShopOffer? FindNormalOffer(int shopItemId) =>
        GetNormalOffers().SingleOrDefault(offer => offer.ShopItemId == shopItemId);

    public NormalShopOffer? FindItemOffer(int shopItemId) =>
        GetItemOffers().SingleOrDefault(offer => offer.ShopItemId == shopItemId);

    public NormalShopOffer? FindDailyCandidate(int shopItemId) =>
        dailyCandidates.SingleOrDefault(offer => offer.ShopItemId == shopItemId);

    public IReadOnlyList<NormalShopOffer> GetMikujiOffers() => MikujiOffers;
    public NormalShopOffer? FindMikujiOffer(int shopItemId) =>
        MikujiOffers.SingleOrDefault(offer => offer.ShopItemId == shopItemId);

    private static readonly Lazy<IReadOnlyList<NormalShopOffer>> Mikuji = new(() =>
        Array.AsReadOnly(CatalogInput.Read<NormalShopOffer[]>("mikuji-shop")));
    private static IReadOnlyList<NormalShopOffer> MikujiOffers => Mikuji.Value;

    public static DateOnly GetPurchaseLimitScopeDate(
        int shopCategory,
        DateOnly businessDate) =>
        shopCategory == MikujiShopCategory
            ? new DateOnly(businessDate.Year, businessDate.Month, 1)
            : businessDate;

    public IReadOnlyList<NormalShopOffer> CreateDailyOfferSet(
        long playerSeed,
        DateOnly serverDate)
        => CreateDailyOfferSet(playerSeed, serverDate, refreshSequence: 0);

    public IReadOnlyList<NormalShopOffer> CreateDailyOfferSet(
        long playerSeed,
        DateOnly serverDate,
        int refreshSequence)
    {
        if (refreshSequence < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(refreshSequence));
        }

        var published = dailyCandidates.Where(offer => offer.IsPublished).ToArray();
        if (published.Length <= productLedger.DailyOfferCount)
        {
            return published;
        }

        // Keep the original daily seed stable and rotate the window by one
        // candidate per manual refresh. Hashing the sequence itself can repeat
        // the same two-item set, which makes a valid refresh look like a no-op.
        var seed = $"{Version}:{playerSeed}:{serverDate:yyyyMMdd}";
        var seedBytes = SHA256.HashData(Encoding.UTF8.GetBytes(seed));
        var baseStart = (int)(BitConverter.ToUInt32(seedBytes, 0) % (uint)published.Length);
        var start = (baseStart + refreshSequence) % published.Length;
        return Enumerable.Range(0, productLedger.DailyOfferCount)
            .Select(offset => published[(start + offset) % published.Length])
            .OrderBy(offer => offer.SortNo)
            .ToArray();
    }

    public PlayerAssetTransactionCommand CreateAssetTransaction(
        long userId,
        NormalShopOffer offer,
        int purchaseNum,
        Guid orderId,
        JsonObject responseSnapshot,
        DateTimeOffset requestedAtUtc)
    {
        ArgumentNullException.ThrowIfNull(offer);
        ArgumentNullException.ThrowIfNull(responseSnapshot);
        if (purchaseNum <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(purchaseNum));
        }

        var cost = checked(offer.OrdinaryCoinPrice * purchaseNum);
        var rewardAmount = checked(offer.RewardAmount * purchaseNum);
        return new PlayerAssetTransactionCommand(
            userId,
            $"normal-shop:{Version}:{orderId:N}",
            $"normal-shop:{Version}:{offer.ShopCategory}:{offer.ShopItemId}:{purchaseNum}",
            "normal_shop",
            offer.ShopItemId,
            [
                new PlayerAssetMutation(
                    offer.PaymentAssortmentType,
                    offer.PaymentAssetId,
                    -cost),
                new PlayerAssetMutation(offer.RewardAssortmentType, offer.RewardItemId, rewardAmount)
            ],
            responseSnapshot.ToJsonString(),
            requestedAtUtc);
    }

    internal static long DivideRoundUp(long value, int divisor)
    {
        if (value <= 0 || divisor <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(value));
        }

        return value / divisor + (value % divisor == 0 ? 0 : 1);
    }
}

public sealed record NormalShopOffer(
    int ShopItemId,
    int ShopCategory,
    string Name,
    string Description,
    string ImagePath,
    long OrdinaryCoinPrice,
    long RewardItemId,
    long RewardAmount,
    int PlayerLimit,
    int SortNo,
    bool IsPublished,
    int PaymentAssortmentType = NormalShopCatalog.OrdinaryCoinAssortmentType,
    long PaymentAssetId = 0,
    int RewardAssortmentType = NormalShopCatalog.ItemAssortmentType);
