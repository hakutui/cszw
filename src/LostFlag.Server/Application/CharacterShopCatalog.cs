using LostFlag.Server.Storage;

namespace LostFlag.Server.Application;

/// <summary>Server-owned offers; empty configuration publishes no characters.</summary>
public sealed class CharacterShopCatalog
{
    public const int UnitType = 2102;
    public const int FirstOfferId = 970_000_000;
    public const int LastOfferId = 970_999_999;
    public const string SectionName = "CharacterShop";
    public IReadOnlyList<CharacterShopOffer> Offers { get; }

    public CharacterShopCatalog(IConfiguration configuration, AlphaPlayableUnitCatalog units)
        : this(TubeJadeShopCatalog.WithOffers(configuration.GetSection(SectionName).Get<CharacterShopOptions>() ?? new(),
            configuration, units), units) { }

    internal CharacterShopCatalog(CharacterShopOptions options, AlphaPlayableUnitCatalog units)
    {
        var offers = options.Offers ?? [];
        if (offers.Any(o => o is null))
            throw new InvalidOperationException("Character shop offers cannot contain null entries.");
        if (offers.Select(o => o.Id).Distinct().Count() != offers.Length)
            throw new InvalidOperationException("Character shop offer IDs must be unique.");
        foreach (var offer in offers)
        {
            units.TryGetUnit(offer.UnitId, out var unit);
            var validCurrency = offer.Category switch
            {
                1 => JourneyTokenShop.RecommendedPayment(offer),
                3 => offer.PaymentType is 1002 or 1101 && offer.PaymentId == 0,
                4 => offer.PaymentType == 5000 && offer.PaymentId == 0,
                5 => (offer.PaymentType == 9102 && offer.PaymentId == 0) ||
                     (offer.PaymentType == 2201 && offer.PaymentId > 0),
                8 => offer.PaymentType == TubeJadePolicy.CurrencyType && offer.PaymentId == 0 &&
                     TubeJadeShopCatalog.IsApproved(offer),
                201 => offer.PaymentType == 1031 && offer.PaymentId == 0,
                301 => offer.PaymentType == 1032 && offer.PaymentId == 0,
                _ => false
            };
            if (!IsCharacterOfferId(offer.Id) || !validCurrency || offer.Price <= 0 ||
                offer.Price > int.MaxValue || offer.SortNo < 0 ||
                (offer.Category == 5 ? offer.EventGroupId <= 0 : offer.EventGroupId != 0) ||
                (offer.Category == 301 ? offer.TotalWarId is < 1 or > 5 : offer.TotalWarId != 0) ||
                (offer.Category == 201 ? offer.RaidId is < 1 or > 17 : offer.RaidId != 0) ||
                unit is null || (offer.Category is 5 or 201 or 301 && IsExcludedFromPt(unit)) ||
                string.IsNullOrWhiteSpace(offer.Name) || offer.Name.Length > 120 ||
                offer.Description is null || offer.ImagePath is null ||
                offer.Description.Length > 1000 || offer.ImagePath.Length > 300 ||
                offer.ImagePath.Contains(":", StringComparison.Ordinal) ||
                offer.ImagePath.Contains("..", StringComparison.Ordinal) ||
                offer.ImagePath.StartsWith('/') || offer.ImagePath.Any(ch => ch == (char)92) ||
                offer.StartsAtUtc >= offer.EndsAtUtc)
                throw new InvalidOperationException($"Invalid character shop offer {offer.Id}.");
        }
        Offers = Array.AsReadOnly(options.Enabled ? offers.ToArray() : []);
    }

    public static bool IsCharacterOfferId(int id) => id is >= FirstOfferId and <= LastOfferId;
    // Product-owner exclusions apply to every card of these character identities.
    internal static bool IsExcludedFromPt(AlphaPlayableUnit unit) =>
        unit.ApprovedChineseName.Split('[', 2)[0] is "命" or "哈克奥罗" or "子守呗" or "哈克" or "轮回";
    public CharacterShopOffer? Find(int id) => Offers.SingleOrDefault(o => o.Id == id);
}

public sealed class CharacterShopOptions
{
    public bool Enabled { get; set; }
    public CharacterShopOffer[] Offers { get; set; } = [];
}

public sealed record CharacterShopOffer
{
    public int Id { get; init; }
    public int Category { get; init; }
    public int UnitId { get; init; }
    public int EventGroupId { get; init; }
    public int TotalWarId { get; init; }
    public int RaidId { get; init; }
    public int PaymentType { get; init; }
    public long PaymentId { get; init; }
    public long Price { get; init; }
    public int SortNo { get; init; }
    public string Name { get; init; } = string.Empty;
    public string Description { get; init; } = string.Empty;
    // Empty uses the native character icon; overrides must name a bundled Sprite.
    public string ImagePath { get; init; } = string.Empty;
    public DateTimeOffset StartsAtUtc { get; init; } = DateTimeOffset.Parse("2018-01-01T00:00:00Z");
    public DateTimeOffset EndsAtUtc { get; init; } = DateTimeOffset.Parse("2037-12-31T14:59:59Z");
    public bool AvailableAt(DateTimeOffset now) => now >= StartsAtUtc && now < EndsAtUtc;
}
