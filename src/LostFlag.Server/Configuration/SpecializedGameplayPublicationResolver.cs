namespace LostFlag.Server.Configuration;

/// <summary>Maps a published monthly window to the recovered event period for that month.</summary>
internal static class SpecializedGameplayPublicationResolver
{
    public static int CurrentRaidId(GameplayPublicationOptions options, DateTimeOffset nowUtc,
        IReadOnlyList<int> availableIds) => ResolveId(GameplayMode.Raid, options, nowUtc, availableIds);

    public static int CurrentTotalWarId(GameplayPublicationOptions options, DateTimeOffset nowUtc,
        IReadOnlyList<int> availableIds) => ResolveId(GameplayMode.TotalWar, options, nowUtc, availableIds);

    public static int ResolveId(GameplayMode mode, GameplayPublicationOptions options, DateTimeOffset nowUtc,
        IReadOnlyList<int> availableIds)
    {
        var configured = mode == GameplayMode.Raid ? options.RaidId : options.TotalWarId;
        if (mode == GameplayMode.Raid && options.EnforceWindow && options.EnableRaidMonthlyCalendar)
            return RaidCalendar.CurrentId(options, nowUtc);
        // Raid publication is paused at its explicit configuration while Total War
        // advances independently. Callers supply Total War ids in recovered date order.
        if (!options.EnforceWindow || mode == GameplayMode.Raid)
            return configured;

        var ordered = availableIds.ToArray();
        if (ordered.Length == 0)
            throw new InvalidOperationException($"No recovered {mode} periods are available.");
        var anchor = options.SequenceStartAtUtc == default ? options.StartsAtUtc : options.SequenceStartAtUtc;
        var period = 0;
        while (period + 1 < ordered.Length && anchor.AddMonths(period + 1) <= nowUtc)
            period++;
        return ordered[Math.Clamp(period, 0, ordered.Length - 1)];
    }

    public static bool IsCurrent(GameplayMode mode, int id, GameplayPublicationOptions options,
        DateTimeOffset nowUtc, IReadOnlyList<int> availableIds) =>
        id == ResolveId(mode, options, nowUtc, availableIds);
}
