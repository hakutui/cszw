namespace LostFlag.Server.Configuration;

// Retained native opening order, independently anchored from ordinary events
// and Total War. Combat is one local month; native assessment grace is retained.
internal static class RaidCalendar
{
    internal static readonly int[] EventGroups = [16, 20, 24, 28, 32, 36, 40, 44, 48, 52, 56, 60, 64, 68, 86, 90, 94];
    internal const int PeriodCount = 17;
    internal static RaidWindow Window(GameplayPublicationOptions options, int id)
    {
        if (id is < 1 or > PeriodCount) throw new ArgumentOutOfRangeException(nameof(id));
        var anchor = options.RaidSequenceStartAtUtc;
        var firstEnd = options.RaidFirstBattleEndAtUtc ?? anchor.AddMonths(1);
        DateTimeOffset MonthlyBoundary(int months) => firstEnd.ToOffset(TimeSpan.FromHours(8))
            .AddMonths(months).ToUniversalTime();
        var start = id == 1 ? anchor : options.RaidFirstBattleEndAtUtc.HasValue
            ? MonthlyBoundary(id - 2) : anchor.AddMonths(id - 1);
        var end = options.RaidFirstBattleEndAtUtc.HasValue ? MonthlyBoundary(id - 1) : anchor.AddMonths(id);
        return new(id, EventGroups[id - 1], start, end, end.AddDays(id == 17 ? 11 : 7));
    }
    internal static IReadOnlyList<RaidWindow> Visible(GameplayPublicationOptions options, DateTimeOffset now) =>
        Enumerable.Range(1, PeriodCount).Select(id => Window(options, id)).Where(w => w.IsVisible(now)).ToArray();
    internal static int CurrentId(GameplayPublicationOptions options, DateTimeOffset now) =>
        Enumerable.Range(1, PeriodCount).LastOrDefault(id => Window(options, id).Start <= now, 1);
}

internal sealed record RaidWindow(int Id, int EventGroupId, DateTimeOffset Start, DateTimeOffset BattleEnd, DateTimeOffset ExchangeEnd)
{
    internal bool IsCombat(DateTimeOffset now) => now >= Start && now < BattleEnd;
    internal bool IsGrace(DateTimeOffset now) => now >= BattleEnd && now < ExchangeEnd;
    internal bool IsVisible(DateTimeOffset now) => now >= Start && now < ExchangeEnd;
}
