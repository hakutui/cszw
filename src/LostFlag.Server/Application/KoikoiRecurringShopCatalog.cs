using System.Globalization;

namespace LostFlag.Server.Application;

public enum KoikoiShopPeriod { Permanent, Weekly, Monthly }

/// <summary>User-approved additions; the six-item permanent ledger remains unchanged.</summary>
public static class KoikoiRecurringShopCatalog
{
    public const long WeeklyStaminaOfferId = 960101001;
    public const long MonthlyHeavenOfferId = 960102001;
    public const long MonthlyEarthOfferId = 960102002;
    public const long MonthlyHeartOfferId = 960102003;

    public static IReadOnlyList<KoikoiShopOffer> Offers { get; } =
        Array.AsReadOnly(CatalogInput.Read<KoikoiShopOffer[]>("recurring-shop"));

    /// <summary>Beijing 05:00; Monday weekly and first-of-month monthly reset.</summary>
    public static DateTimeOffset PeriodStart(KoikoiShopPeriod period, DateTimeOffset instant)
    {
        var businessDay = ShopBusinessCalendar.GetBusinessDate(instant).ToDateTime(TimeOnly.MinValue);
        var date = period switch
        {
            KoikoiShopPeriod.Weekly => businessDay.AddDays(-((int)businessDay.DayOfWeek + 6) % 7),
            KoikoiShopPeriod.Monthly => new DateTime(businessDay.Year, businessDay.Month, 1),
            _ => throw new ArgumentOutOfRangeException(nameof(period))
        };
        return new DateTimeOffset(date.AddHours(5), TimeSpan.FromHours(8));
    }

    public static DateTimeOffset PeriodEnd(KoikoiShopPeriod period, DateTimeOffset periodStart) => period switch
    {
        KoikoiShopPeriod.Weekly => periodStart.AddDays(7),
        KoikoiShopPeriod.Monthly => periodStart.AddMonths(1),
        _ => throw new ArgumentOutOfRangeException(nameof(period))
    };

    public static string PurchaseKey(long user, KoikoiShopOffer offer, DateTimeOffset periodStart, long purchased) =>
        $"koikoi-periodic-shop:v1:{user}:{offer.ItemId}:{periodStart.ToString("yyyyMMdd", CultureInfo.InvariantCulture)}:{purchased}";
}
