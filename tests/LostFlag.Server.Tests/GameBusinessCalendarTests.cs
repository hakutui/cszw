using LostFlag.Server.Application;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class GameBusinessCalendarTests
{
    [Fact]
    public void BusinessDateChangesAtTokyoFiveInTheMorning()
    {
        var beforeReset = new DateTimeOffset(2026, 8, 26, 19, 59, 59, TimeSpan.Zero);
        var atReset = new DateTimeOffset(2026, 8, 26, 20, 0, 0, TimeSpan.Zero);

        Assert.Equal(new DateOnly(2026, 8, 26),
            GameBusinessCalendar.GetBusinessDate(beforeReset));
        Assert.Equal(new DateOnly(2026, 8, 27),
            GameBusinessCalendar.GetBusinessDate(atReset));
    }

    [Fact]
    public void BusinessDateIsIndependentOfTheInputOffset()
    {
        var utc = new DateTimeOffset(2026, 8, 26, 20, 0, 0, TimeSpan.Zero);
        var sameInstant = utc.ToOffset(TimeSpan.FromHours(-7));

        Assert.Equal(
            GameBusinessCalendar.GetBusinessDate(utc),
            GameBusinessCalendar.GetBusinessDate(sameInstant));
    }

    [Fact]
    public void UtcFiveAmBoundaryBelongsToTheCurrentBusinessDate()
    {
        var utc = new DateTimeOffset(2026, 9, 11, 20, 0, 0, TimeSpan.Zero);

        Assert.Equal(new DateOnly(2026, 9, 12), GameBusinessCalendar.GetBusinessDate(utc));
    }

    [Theory]
    [InlineData(2026, 8, 24, 2026, 8, 24)]
    [InlineData(2026, 8, 30, 2026, 8, 24)]
    [InlineData(2026, 8, 31, 2026, 8, 31)]
    public void WeekStartsOnMonday(
        int year,
        int month,
        int day,
        int expectedYear,
        int expectedMonth,
        int expectedDay)
    {
        Assert.Equal(
            new DateOnly(expectedYear, expectedMonth, expectedDay),
            GameBusinessCalendar.GetWeekStart(new DateOnly(year, month, day)));
    }

    [Fact]
    public void ShopLimitScopeUsesDayForDailyAndWeekForNormalOffers()
    {
        var businessDate = new DateOnly(2026, 8, 30);

        Assert.Equal(
            new DateOnly(2026, 8, 24),
            NormalShopCatalog.GetPurchaseLimitScopeDate(
                NormalShopCatalog.NormalShopCategory,
                businessDate));
        Assert.Equal(
            businessDate,
            NormalShopCatalog.GetPurchaseLimitScopeDate(
                NormalShopCatalog.DailyShopCategory,
                businessDate));
    }
}
