namespace LostFlag.Server.Configuration;

// Local publication rule: five recovered periods, a full calendar month of
// combat each, followed by seven days for assessment and exchange. No repeat.
internal static class TotalWarCalendar
{
    internal const int PeriodCount = 5;
    internal static DateTimeOffset Anchor(GameplayPublicationOptions options) =>
        options.SequenceStartAtUtc == default ? options.StartsAtUtc : options.SequenceStartAtUtc;

    internal static TotalWarWindow Window(GameplayPublicationOptions options, int id)
    {
        if (id is < 1 or > PeriodCount) throw new ArgumentOutOfRangeException(nameof(id));
        var anchor = Anchor(options);
        var end = anchor.AddMonths(id);
        return new(id, anchor.AddMonths(id - 1), end, end.AddDays(7));
    }

    internal static IReadOnlyList<TotalWarWindow> Visible(GameplayPublicationOptions options, DateTimeOffset now) =>
        Enumerable.Range(1, PeriodCount).Select(id => Window(options, id)).Where(w => w.IsVisible(now)).ToArray();

    // A resource transition at each monthly boundary and grace expiry keeps
    // ended-event client gates separate from the ordinary compatibility clock.
    internal static int ResourceEpoch(GameplayPublicationOptions options, DateTimeOffset now)
    {
        var anchor = Anchor(options);
        if (now < anchor) return 0;
        var epoch = 1;
        for (var month = 1; month <= PeriodCount; month++)
        {
            if (now >= anchor.AddMonths(month)) epoch++;
            if (now >= anchor.AddMonths(month).AddDays(7)) epoch++;
        }
        return epoch;
    }
}

internal sealed record TotalWarWindow(int Id, DateTimeOffset Start, DateTimeOffset BattleEnd, DateTimeOffset ExchangeEnd)
{
    internal bool IsCombat(DateTimeOffset now) => now >= Start && now < BattleEnd;
    internal bool IsGrace(DateTimeOffset now) => now >= BattleEnd && now < ExchangeEnd;
    internal bool IsVisible(DateTimeOffset now) => now >= Start && now < ExchangeEnd;
    internal int Phase(DateTimeOffset now) => now < Start.AddDays(7) ? 1 : now < Start.AddDays(14) ? 2 : 3;
}
