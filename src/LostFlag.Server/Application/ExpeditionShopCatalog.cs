namespace LostFlag.Server.Application;

internal static class ExpeditionShopCatalog
{
    internal const int LetterItemId = 30000020;
    internal static IReadOnlyList<SpecializedGameplayShopOffer> Offers { get; } = Build();

    internal static DateTimeOffset DayStart(DateTimeOffset now) =>
        ShopBusinessCalendar.GetNextResetUtc(ShopBusinessCalendar.GetBusinessDate(now).AddDays(-1));

    internal static string Description(SpecializedGameplayShopOffer offer)
    {
        if (offer.CurrencyType == 5000)
            return $"使用远征点兑换，每个需要{offer.Price}点。" + (offer.ResetType == 1
                ? $"每日限购{offer.Limit}个，北京时间早上5点重置购买次数。"
                : "不限购买次数。");
        return $"使用远征礼状兑换，每个需要{offer.Price}枚，不消耗远征点。" + (offer.Limit > 0
            ? "本档永久限购1个，购买后解锁下一档，限购次数不会每日重置。"
            : "完成四档镜子兑换后开放，不限购买次数。");
    }

    private static IReadOnlyList<SpecializedGameplayShopOffer> Build()
    {
        var offers = CatalogInput.Read<SpecializedGameplayShopOffer[]>("expedition-shop");
        if (offers.Any(o => o.ShopCategory != SpecializedGameplayShopCatalog.ExpeditionCategory ||
                o.Price <= 0 || o.Limit < 0 || o.RewardAmount <= 0) ||
            offers.Select(o => o.ShopItemId).Distinct().Count() != offers.Length)
            throw new InvalidDataException("Invalid expedition offers.");
        return Array.AsReadOnly(offers);
    }
}
