namespace LostFlag.Server.Application;

public static class GameBusinessCalendar
{
    private static readonly TimeSpan JapanStandardOffset = TimeSpan.FromHours(9);
    // The original game reset at JST 05:00; this is the only place the offset lives.
    public static readonly TimeSpan DailyResetOffset = TimeSpan.FromHours(5);
    public static int DailyResetTimeSeconds => (int)DailyResetOffset.TotalSeconds;

    public static DateOnly GetBusinessDate(DateTimeOffset timestamp)
    {
        var japanTime = timestamp.ToUniversalTime().ToOffset(JapanStandardOffset);
        return DateOnly.FromDateTime((japanTime - DailyResetOffset).DateTime);
    }

    public static DateOnly GetWeekStart(DateOnly businessDate)
    {
        var daysSinceMonday = ((int)businessDate.DayOfWeek - (int)DayOfWeek.Monday + 7) % 7;
        return businessDate.AddDays(-daysSinceMonday);
    }
}
