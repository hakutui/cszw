using LostFlag.Server.Storage;

namespace LostFlag.Server.Application;

/// <summary>Approved first/second anniversary roster, excluding 12001 and 11801.</summary>
internal static class TubeJadeShopCatalog
{
    internal static IReadOnlyList<int> UnitIds { get; } =
        Array.AsReadOnly(CatalogInput.Read<int[]>("tube-jade-roster"));
    internal static int OfferId(int unitId) => 970800000 + unitId;
    internal static bool IsApproved(CharacterShopOffer offer) => UnitIds.Contains(offer.UnitId) &&
        offer.Id == OfferId(offer.UnitId) && offer.Price == TubeJadePolicy.ExchangePrice;

    internal static CharacterShopOptions WithOffers(CharacterShopOptions existing,
        IConfiguration configuration, AlphaPlayableUnitCatalog units)
    {
        var activation = configuration.GetSection("TubeJade").Get<TubeJadeOptions>() ?? new();
        _ = new TubeJadePolicy(activation); // Invalid activation fails startup rather than opening by accident.
        if (!activation.Enabled && activation.TestUserIds.Length == 0) return existing;
        var offers = UnitIds.Select((id, index) => {
            if (!units.TryGetUnit(id, out var unit) || unit is null) throw new InvalidOperationException($"Missing tube jade unit {id}.");
            return new CharacterShopOffer {
                Id = OfferId(id), UnitId = id, Category = TubeJadePolicy.Category,
                PaymentType = TubeJadePolicy.CurrencyType, Price = TubeJadePolicy.ExchangePrice,
                Name = unit.ApprovedChineseName, SortNo = index,
                Description = "使用2000合缘管玉兑换一名未拥有角色。", StartsAtUtc = activation.StartsAtUtc!.Value
            };
        });
        return new() { Enabled = true, Offers = (existing.Enabled ? existing.Offers : []).Concat(offers).ToArray() };
    }
}
