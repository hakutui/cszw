using LostFlag.Server.Application;

namespace LostFlag.Server.Storage;

internal static class PresentboxUnitRewardPolicy
{
    public const int AssortmentType = 2102;
    public static bool IsUnit(int type, long id) => type == AssortmentType && id is > 0 and <= int.MaxValue;

    public static void Validate(PresentboxDeliveryCommand delivery, AlphaPlayableUnitCatalog? catalog)
    {
        if (delivery.AssortmentType != AssortmentType) return;
        if (delivery.Amount != 1 || !IsUnit(delivery.AssortmentType, delivery.AssetId) ||
            catalog is null || !catalog.TryGetUnit((int)delivery.AssetId, out var unit) || unit is null)
            throw new ArgumentException("Unsupported present-box character reward.", nameof(delivery));
    }
}
