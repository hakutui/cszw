namespace LostFlag.Server.Application;

/// <summary>
/// The local shop refresh follows Beijing time at 05:00. Other game systems
/// keep the recovered original calendar unless their own policy says otherwise.
/// </summary>
public static class ShopBusinessCalendar
{
    private static readonly TimeSpan BeijingOffset = TimeSpan.FromHours(8);

    public static readonly TimeSpan DailyResetOffset = TimeSpan.FromHours(5);

    public static DateTimeOffset GetNextResetUtc(DateOnly businessDate) =>
        new DateTimeOffset(businessDate.AddDays(1).ToDateTime(new TimeOnly(5, 0)), BeijingOffset)
            .ToUniversalTime();

    public static DateOnly GetBusinessDate(DateTimeOffset timestamp)
    {
        var beijingTime = timestamp.ToUniversalTime().ToOffset(BeijingOffset);
        return DateOnly.FromDateTime((beijingTime - DailyResetOffset).DateTime);
    }
}
