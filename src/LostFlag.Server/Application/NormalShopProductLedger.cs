using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace LostFlag.Server.Application;

/// <summary>
/// Immutable definition of the approved local offers. The historical storage
/// namespace is independent of this file's schema/revision and is intentionally retained.
/// </summary>
internal sealed class NormalShopProductLedger
{
    private const string V1ExpectedSha256 =
        "5295ba77b3b3586d93b5feb7bd22bf8d5074b324c1ca6567e6c3add9b7ad9b0c";
    // The v2 pin is deliberately independent from the v1 historical ledger.
    // Its value is filled from the immutable release artifact, never from runtime config.
    private const string V2ExpectedSha256 =
        "39c742d563d9b644dc313d890b81058ac050c951114f6487b1f2d8f2e4f47426";
    // The v3 catalog binds each item to its client-facing icon and price.
    private const string V3ExpectedSha256 =
        "5bb16312e616491525b40e6712e5cda7dbff31ac2ec6cf35462c5f94770e89b0";
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    public string SchemaVersion { get; init; } = string.Empty;
    public string RevisionId { get; init; } = string.Empty;
    public string StorageVersion { get; init; } = string.Empty;
    public string RuleOrigin { get; init; } = string.Empty;
    public string CatalogVersion { get; init; } = string.Empty;
    public string PolicyReference { get; init; } = string.Empty;
    public int DailyOfferCount { get; init; }
    public int FreePreciousCoinDivisor { get; init; }
    public int FreePreciousCoinOfferIdBase { get; init; }
    public NormalShopOffer[] NormalOffers { get; init; } = [];
    public NormalShopOffer[] DailyCandidates { get; init; } = [];

    internal static NormalShopProductLedger LoadEmbedded(
        string productRevision = NormalShopCatalog.ProductLedgerRevision)
    {
        var resourceName = productRevision switch
        {
            NormalShopCatalog.ProductLedgerRevision => "LostFlag.NormalShopProducts",
            NormalShopCatalog.ProductLedgerRevisionV2 => "LostFlag.NormalShopProductsV2",
            NormalShopCatalog.ProductLedgerRevisionV3 => "LostFlag.NormalShopProductsV3",
            _ => throw new ArgumentOutOfRangeException(
                nameof(productRevision),
                "The normal-shop product revision is not supported.")
        };
        using var stream = typeof(NormalShopProductLedger).Assembly
            .GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException("The immutable normal-shop product ledger is missing.");
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        return Load(buffer.ToArray(), productRevision);
    }

    internal static NormalShopProductLedger Load(ReadOnlySpan<byte> bytes) =>
        Load(bytes, NormalShopCatalog.ProductLedgerRevision);

    internal static NormalShopProductLedger Load(
        ReadOnlySpan<byte> bytes,
        string productRevision)
    {
        var expectedSha256 = productRevision switch
        {
            NormalShopCatalog.ProductLedgerRevision => V1ExpectedSha256,
            NormalShopCatalog.ProductLedgerRevisionV2 => V2ExpectedSha256,
            NormalShopCatalog.ProductLedgerRevisionV3 => V3ExpectedSha256,
            _ => throw new ArgumentOutOfRangeException(
                nameof(productRevision),
                "The normal-shop product revision is not supported.")
        };
        if (!string.Equals(
                Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(),
                expectedSha256,
                StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                "The normal-shop product ledger differs from its approved immutable revision.");
        }

        var ledger = JsonSerializer.Deserialize<NormalShopProductLedger>(bytes, JsonOptions)
            ?? throw new InvalidOperationException("The normal-shop product ledger is empty.");
        ledger.Validate(productRevision);
        return ledger;
    }

    private void Validate(string productRevision)
    {
        var expected = productRevision switch
        {
            NormalShopCatalog.ProductLedgerRevision => (
                CatalogVersion: "catalog-v1",
                PolicyReference: "pricing-v1",
                Divisor: 10),
            NormalShopCatalog.ProductLedgerRevisionV2 => (
                CatalogVersion: "catalog-v2",
                PolicyReference: "pricing-v2",
                Divisor: 2),
            NormalShopCatalog.ProductLedgerRevisionV3 => (
                CatalogVersion: "catalog-v3",
                PolicyReference: "pricing-v3",
                Divisor: 100),
            _ => throw new ArgumentOutOfRangeException(nameof(productRevision))
        };
        if (SchemaVersion != "lostflag-normal-shop-product-ledger/v1" ||
            RevisionId != productRevision ||
            StorageVersion != NormalShopCatalog.Version ||
            RuleOrigin != "user-approved-local-compatibility" ||
            CatalogVersion != expected.CatalogVersion ||
            PolicyReference != expected.PolicyReference ||
            DailyOfferCount != 2 || FreePreciousCoinDivisor != expected.Divisor ||
            FreePreciousCoinOfferIdBase != 830001 ||
            NormalOffers is not { Length: 26 } || DailyCandidates is not { Length: 3 } ||
            !ValidOffers(NormalOffers, NormalShopCatalog.NormalShopCategory, 810001) ||
            !ValidOffers(DailyCandidates, NormalShopCatalog.DailyShopCategory, 820001) ||
            NormalOffers.Concat(DailyCandidates).Select(offer => offer.RewardItemId).Distinct().Count() != 29)
        {
            throw new InvalidOperationException(
                "The normal-shop product ledger does not preserve the approved local product scope.");
        }
    }

    private static bool ValidOffers(NormalShopOffer[] offers, int category, int firstId) =>
        offers.Select((offer, index) => offer is not null &&
            offer.ShopItemId == firstId + index && offer.ShopCategory == category &&
            offer.SortNo == index + 1 && offer.IsPublished &&
            !string.IsNullOrWhiteSpace(offer.Name) &&
            !string.IsNullOrWhiteSpace(offer.Description) &&
            !string.IsNullOrWhiteSpace(offer.ImagePath) &&
            offer.OrdinaryCoinPrice > 0 && offer.RewardItemId > 0 &&
            offer.RewardAmount > 0 && offer.PlayerLimit > 0 &&
            offer.PaymentAssortmentType == NormalShopCatalog.OrdinaryCoinAssortmentType &&
            offer.PaymentAssetId == 0).All(valid => valid);
}
