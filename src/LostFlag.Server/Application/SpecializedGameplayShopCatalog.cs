using System.Collections.ObjectModel;
using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.Json;
using LostFlag.Server.Storage;

namespace LostFlag.Server.Application;

/// <summary>
/// Raid and total-war rules recovered from the local Wiki snapshot. Native
/// product identities are retained where the Master provides them; other IDs
/// are explicit local restoration identities. Rescue uses local pricing.
/// </summary>
public sealed class SpecializedGameplayShopCatalog
{
    public const int RaidEventPointCategory = 201;
    public const int RaidPointCategory = 202;
    public const int TotalWarEventPointCategory = 301;
    public const int TotalWarPointCategory = 302;
    public const int TotalWarDustCategory = 303;
    public const int RescuePointCategory = 9;
    public const int ExpeditionCategory = 4;

    public const int RaidEventPointAssortmentType = 1031;
    public const int TotalWarEventPointAssortmentType = 1032;
    public const int TotalWarAnotherPointAssortmentType = 1033;
    public const int RaidPointAssortmentType = 7001;
    public const int TotalWarPointAssortmentType = 11001;
    public const int RescuePointAssortmentType = 1040;

    public const long LocalPrice = 500;
    public const int LocalLimit = 1;
    public const string PriceOrigin = "user-approved-local-compatibility";
    public const string IdentitySource = "Master/shop_pr_prizes;Master/shop_categories";
    public const string PriceReference = "launch-event-shops-wiki-v1:31008:5000-point-stock-1";

    private readonly IReadOnlyDictionary<int, SpecializedGameplayShopOffer> offersById;
    private readonly IReadOnlyDictionary<int, int[]> raidOfferIdsByPeriod;

    public SpecializedGameplayShopCatalog()
        : this(new ConfigurationBuilder().Build()) { }

    public SpecializedGameplayShopCatalog(IConfiguration configuration, EquipmentProgressionCatalog? progression = null)
    {
        var offers = new List<SpecializedGameplayShopOffer>();
        var raidShops = LoadRaidWikiOffers();
        offers.AddRange(raidShops.Offers);
        offers.AddRange(LoadTotalWarWikiOffers());

        offers.AddRange(RescueOffers());
        offers.AddRange(CatalogInput.Read<SpecializedGameplayShopOffer[]>("additional-shop"));
        offers.AddRange(ExpeditionShopCatalog.Offers);

        // Empty by default. Pricing and publication require explicit operator configuration.
        // Bind explicitly: the native offer record has required nullable constructor
        // arguments, which configuration array binding otherwise silently skips.
        var supplements = configuration.GetSection("TotalWarPtShop:Offers").GetChildren()
            .Select(row => new SpecializedGameplayShopOffer(
                row.GetValue<int>("ShopItemId"), row.GetValue<int>("ShopCategory"),
                row.GetValue<int?>("RaidId"), row.GetValue<int?>("TotalWarId"),
                row.GetValue<int>("EquipmentId"), row.GetValue<long>("Price"), row.GetValue<int>("Limit"),
                row.GetValue("RewardType", 2501), row.GetValue("RewardAmount", 1),
                row.GetValue<int?>("RequiresItemId"), row["Label"], row.GetValue<bool>("SecondHalfOnly"),
                row.GetValue<bool>("ResetInSecondHalf"), row.GetValue<int?>("PaymentType"),
                row.GetValue<int>("PaymentItemId"), row.GetValue<int>("ResetType"))).ToArray();
        foreach (var offer in supplements)
            if (offer is null || offer.ShopItemId is < 980_000_000 or > 980_999_999 ||
                offer.ShopCategory != TotalWarEventPointCategory || offer.TotalWarId is null or < 1 or > 5 ||
                offer.RaidId is not null || offer.RewardType != 2501 || offer.RewardAmount != 1 ||
                offer.EquipmentId <= 0 || offer.Price is <= 0 or > int.MaxValue || offer.Limit != 1 ||
                offer.CurrencyType != TotalWarEventPointAssortmentType || offer.PaymentItemId != 0 ||
                offer.RequiresItemId is not null || offer.SecondHalfOnly || offer.ResetInSecondHalf || offer.ResetType != 0)
                throw new InvalidOperationException("Invalid Total War PT mirror supplement.");
        if (supplements.Select(o => o.ShopItemId).Distinct().Count() != supplements.Length)
            throw new InvalidOperationException("Total War PT supplement IDs must be unique.");
        if (supplements.Length > 0)
        {
            progression ??= EquipmentProgressionCatalog.LoadFromContentRoot(AppContext.BaseDirectory);
            foreach (var offer in supplements)
                if (progression.Equipments.SingleOrDefault(e => e.EquipmentId == offer.EquipmentId)?.Rarity is not (2 or 3))
                    throw new InvalidOperationException("Total War PT supplements require a verified silver or gold mirror.");
        }
        offers.AddRange(supplements);

        var raidSupplements = configuration.GetSection("RaidPtShop:Offers").GetChildren()
            .Select(row => new SpecializedGameplayShopOffer(row.GetValue<int>("ShopItemId"),
                row.GetValue<int>("ShopCategory"), row.GetValue<int?>("RaidId"), row.GetValue<int?>("TotalWarId"),
                row.GetValue<int>("EquipmentId"), row.GetValue<long>("Price"), row.GetValue<int>("Limit"),
                row.GetValue("RewardType", 2501), row.GetValue("RewardAmount", 1),
                row.GetValue<int?>("RequiresItemId"), row["Label"], row.GetValue<bool>("SecondHalfOnly"),
                row.GetValue<bool>("ResetInSecondHalf"), row.GetValue<int?>("PaymentType"),
                row.GetValue<int>("PaymentItemId"), row.GetValue<int>("ResetType"))).ToArray();
        if (raidSupplements.Any(o => o.ShopItemId is < 981_000_000 or > 981_999_999 ||
                o.ShopCategory != RaidEventPointCategory || o.RaidId is null or < 1 or > 17 ||
                o.TotalWarId is not null || o.RewardType != 2501 || o.RewardAmount != 1 ||
                o.Price is <= 0 or > int.MaxValue || o.Limit != 1 || o.CurrencyType != RaidEventPointAssortmentType ||
                o.PaymentItemId != 0 || o.RequiresItemId is not null || o.SecondHalfOnly || o.ResetInSecondHalf || o.ResetType != 0) ||
            raidSupplements.Select(o => o.ShopItemId).Distinct().Count() != raidSupplements.Length)
            throw new InvalidOperationException("Invalid Raid PT mirror supplement.");
        if (raidSupplements.Length > 0)
        {
            progression ??= EquipmentProgressionCatalog.LoadFromContentRoot(AppContext.BaseDirectory);
            foreach (var offer in raidSupplements)
                if (progression.Equipments.SingleOrDefault(e => e.EquipmentId == offer.EquipmentId)?.Rarity is not (2 or 3))
                    throw new InvalidOperationException("Raid PT supplements require a verified silver or gold mirror.");
        }
        offers.AddRange(raidSupplements);
        raidOfferIdsByPeriod = raidShops.Periods.ToDictionary(period => period.RaidId,
            period => period.OfferIds.Concat(raidSupplements.Where(o => o.RaidId == period.RaidId)
                .Select(o => o.ShopItemId)).ToArray());

        offersById = new ReadOnlyDictionary<int, SpecializedGameplayShopOffer>(offers.ToDictionary(item => item.ShopItemId));
        Offers = offers.AsReadOnly();
    }

    public IReadOnlyList<SpecializedGameplayShopOffer> Offers { get; }

    private static RaidWikiDocument LoadRaidWikiOffers()
    {
        using var stream = typeof(SpecializedGameplayShopCatalog).Assembly.GetManifestResourceStream("LostFlag.RaidWikiShops")
            ?? throw new InvalidDataException("Raid Wiki shop data is missing.");
        var document = JsonSerializer.Deserialize<RaidWikiDocument>(stream, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
            ?? throw new InvalidDataException("Raid Wiki shop data is invalid.");
        var offers = document.Offers.ToDictionary(offer => offer.ShopItemId);
        if (document.Revision != "raid-wiki-shops-20261019/v1" || document.Offers.Length != 648 ||
            document.UnresolvedRows.Length != 34 || document.Periods.Length != 17 ||
            !document.Periods.Select(period => period.RaidId).Order().SequenceEqual(Enumerable.Range(1, 17)) ||
            document.Offers.Any(offer => offer.RaidId is not (>= 1 and <= 17) || offer.TotalWarId is not null ||
                offer.ShopCategory is not (201 or 202) || offer.Price <= 0 || offer.Limit < 0 || offer.RewardAmount < 1) ||
            document.Periods.Any(period => period.OfferIds.Length == 0 ||
                period.OfferIds.Distinct().Count() != period.OfferIds.Length ||
                period.SourceRowCount != period.OfferIds.Length + document.UnresolvedRows.Count(row => row.RaidId == period.RaidId) ||
                period.OfferIds.Any(id => !offers.ContainsKey(id)) ||
                period.OfferIds.Select(id => offers[id]).Any(offer => offer.RequiresItemId is { } required &&
                    (!period.OfferIds.Contains(required) || offers[required].Limit <= 0))) ||
            document.UnresolvedRows.Any(row => row.RaidId is < 1 or > 17 || row.ShopCategory != 201 ||
                row.Price <= 0 || row.Limit != 8 || string.IsNullOrWhiteSpace(row.SourceRow)) ||
            document.Periods.Sum(period => period.SourceRowCount) != 690)
            throw new InvalidDataException("Raid Wiki shop data differs from its verified source.");
        // Apply only to recovered native shelves, before operator-added PT
        // mirrors/characters are appended. Keep product IDs and purchase counts.
        return document with { Offers = document.Offers.Select(offer =>
        {
            if (offer.Limit > 0) offer = offer with { Limit = checked(offer.Limit * 10) };
            return ActivityRecruitmentTicketPolicy.IsPoolTicket(offer.RewardType, offer.EquipmentId)
                ? offer with { EquipmentId = checked((int)NormalGachaAlphaPolicy.UniversalTicketItemId), Label = "通用招募券" }
                : offer;
        }).ToArray() };
    }

    private sealed record RaidWikiDocument(string Revision, SpecializedGameplayShopOffer[] Offers,
        RaidWikiPeriod[] Periods, RaidWikiUnresolvedRow[] UnresolvedRows);
    private sealed record RaidWikiPeriod(int RaidId, int SourceRowCount, int[] OfferIds);
    private sealed record RaidWikiUnresolvedRow(int RaidId, int ShopCategory, long Price, int Limit, string SourceRow);

    private static IReadOnlyList<SpecializedGameplayShopOffer> LoadTotalWarWikiOffers()
    {
        using var stream = typeof(SpecializedGameplayShopCatalog).Assembly.GetManifestResourceStream("LostFlag.TotalWarWikiShops")
            ?? throw new InvalidDataException("Total War Wiki shop data is missing.");
        var document = JsonSerializer.Deserialize<WikiDocument>(stream, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
        if (document.Revision != "totalwar-wiki-shops-20261008/v1" || document.Offers.Length != 478 ||
            document.UnresolvedRows.Length != 8 || document.Offers.Select(o => o.ShopItemId).Distinct().Count() != 478 ||
            document.Offers.Any(o => o.TotalWarId is < 1 or > 5 || o.RaidId is not null ||
                o.ShopCategory is not (301 or 302 or 303) || o.Price <= 0 || o.Limit < 0 || o.RewardAmount < 1))
            throw new InvalidDataException("Total War Wiki shop data differs from its verified source.");
        // Local exchange limits retain the recovered product IDs so existing
        // purchase counts and tier prerequisites continue to apply.
        return Array.AsReadOnly(document.Offers.Select(offer =>
        {
            if (offer.RewardType == 2201 && offer.Limit > 0 &&
                offer.EquipmentId is 4_000_803 or 4_000_903 or 4_001_003 or 4_001_603)
                offer = offer with { Limit = checked(offer.Limit * 10) };
            return ActivityRecruitmentTicketPolicy.IsPoolTicket(offer.RewardType, offer.EquipmentId)
                ? offer with { EquipmentId = checked((int)NormalGachaAlphaPolicy.UniversalTicketItemId), Label = "通用招募券" }
                : offer;
        }).ToArray());
    }

    private sealed record WikiDocument(string Revision, SpecializedGameplayShopOffer[] Offers, string[] UnresolvedRows);

    public IReadOnlyList<SpecializedGameplayShopOffer> ForRaid(int raidId) =>
        raidOfferIdsByPeriod.TryGetValue(raidId, out var ids)
            ? ids.Select(id => offersById[id] with { RaidId = raidId }).ToArray()
            : [];

    public IReadOnlyList<SpecializedGameplayShopOffer> ForTotalWar(int totalWarId) =>
        Offers.Where(item => item.TotalWarId == totalWarId).ToArray();

    internal static IReadOnlyList<SpecializedGameplayShopOffer> RescueOffers() =>
        OrderRescueOffers(CatalogInput.Read<SpecializedGameplayShopOffer[]>("rescue-shop"));

    internal static IReadOnlyList<SpecializedGameplayShopOffer> OrderRescueOffers(IEnumerable<SpecializedGameplayShopOffer> input)
    {
        var offers = input.OrderBy(o => o.SortNo ?? o.ShopItemId).ToArray();
        if (offers.Any(o => o.ShopCategory != RescuePointCategory || o.Price <= 0 || o.Limit < 0 ||
                o.RewardAmount <= 0) || offers.Select(o => o.ShopItemId).Distinct().Count() != offers.Length)
            throw new InvalidDataException("Invalid rescue offers.");
        return Array.AsReadOnly(offers);
    }

    public IReadOnlyList<SpecializedGameplayShopOffer> ForRescue() =>
        Offers.Where(item => item.ShopCategory == RescuePointCategory)
            .OrderBy(item => item.SortNo ?? item.ShopItemId).ToArray();

    public IReadOnlyList<SpecializedGameplayShopOffer> ForExpedition() =>
        Offers.Where(item => item.ShopCategory == ExpeditionCategory).ToArray();

    public bool TryGet(int shopItemId, out SpecializedGameplayShopOffer offer) =>
        offersById.TryGetValue(shopItemId, out offer!);

    public static int CurrencyForCategory(int category) => category switch
    {
        RaidEventPointCategory => RaidEventPointAssortmentType,
        RaidPointCategory => RaidPointAssortmentType,
        TotalWarEventPointCategory => TotalWarEventPointAssortmentType,
        TotalWarPointCategory => TotalWarPointAssortmentType,
        TotalWarDustCategory => TotalWarAnotherPointAssortmentType,
        RescuePointCategory => RescuePointAssortmentType,
        ExpeditionCategory => 5000,
        _ => throw new ArgumentOutOfRangeException(nameof(category))
    };

}

public sealed record SpecializedGameplayShopOffer(
    int ShopItemId,
    int ShopCategory,
    int? RaidId,
    int? TotalWarId,
    int EquipmentId,
    long Price,
    int Limit,
    int RewardType = 2501,
    int RewardAmount = 1,
    int? RequiresItemId = null,
    string? Label = null,
    bool SecondHalfOnly = false,
    bool ResetInSecondHalf = false,
    int? PaymentType = null,
    int PaymentItemId = 0,
    int ResetType = 0,
    int? SortNo = null)
{
    public int CurrencyType => PaymentType ?? SpecializedGameplayShopCatalog.CurrencyForCategory(ShopCategory);

    public JsonObject ToNativeItem(int purchasedCount = 0, string? name = null, string? description = null,
        string? imagePath = null, int eventGroupId = 0) => new()
    {
        ["id"] = ShopItemId.ToString(CultureInfo.InvariantCulture),
        ["name"] = name ?? Label ?? EquipmentId.ToString(CultureInfo.InvariantCulture),
        ["description"] = description ?? string.Empty,
        ["shop_category"] = ShopCategory.ToString(CultureInfo.InvariantCulture),
        ["sale_type"] = "1",
        ["raid_id"] = RaidId?.ToString(CultureInfo.InvariantCulture) ?? "0",
        ["totalwar_id"] = TotalWarId?.ToString(CultureInfo.InvariantCulture) ?? "0",
        ["event_group_id"] = eventGroupId.ToString(CultureInfo.InvariantCulture),
        ["sort_no"] = ShopItemSortPolicy.ForWire(SortNo ?? ShopItemId, RewardType),
        ["image_path"] = imagePath ?? string.Empty,
        ["use_item_type"] = CurrencyType.ToString(CultureInfo.InvariantCulture),
        // ShopHelper.GetHaveValue resolves contribution currencies by event group,
        // while incense/dust read the current native mode status directly.
        ["use_item_id"] = (CurrencyType is 1031 or 1032 ? eventGroupId : PaymentItemId)
            .ToString(CultureInfo.InvariantCulture),
        ["use_item_price"] = Price.ToString(CultureInfo.InvariantCulture),
        ["sale_any_type"] = RewardType.ToString(CultureInfo.InvariantCulture),
        ["sale_any_id"] = EquipmentId.ToString(CultureInfo.InvariantCulture),
        ["sale_any_num"] = RewardAmount.ToString(CultureInfo.InvariantCulture),
        ["limit_count"] = Limit.ToString(CultureInfo.InvariantCulture),
        ["reset_type"] = ResetType.ToString(CultureInfo.InvariantCulture),
        ["public_period_view_type"] = "0",
        ["period_start_time"] = "2018-01-01 00:00:00",
        ["period_end_time"] = "2037-12-31 23:59:59",
        ["purchase_count"] = purchasedCount.ToString(CultureInfo.InvariantCulture)
    };
}
