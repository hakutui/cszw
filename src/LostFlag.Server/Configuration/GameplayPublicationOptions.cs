using System.Globalization;
using System.Numerics;

namespace LostFlag.Server.Configuration;

public enum GameplayMode
{
    Ruin,
    Raid,
    TotalWar,
    Rescue,
    Conquest
}

/// <summary>Real UTC publication window for the five optional gameplay modes.</summary>
public sealed class GameplayPublicationOptions
{
    public const string SectionName = "GameplayPublication";

    public bool EnforceWindow { get; set; }
    public DateTimeOffset StartsAtUtc { get; set; }
    public DateTimeOffset EndsAtUtc { get; set; }
    public bool EnableRuin { get; set; }
    // Ruins and their owned synonym inventory are permanent content on this server.
    // Keep the opt-in separate from timed Raid/Total War publication windows.
    public bool EnablePermanentRuin { get; set; }
    public bool EnableRaid { get; set; }
    public bool EnableTotalWar { get; set; }
    public bool EnableRescue { get; set; }
    // Opt-in permanent Rescue publication must not extend timed event calendars.
    public bool EnablePermanentRescue { get; set; }
    public bool EnableRescueCompatibility { get; set; }
    // Uses the native activity-ruin target directory; permanent ruins are excluded.
    public bool EnableRescueRuin { get; set; }
    public bool UseCompatiblePieceProfiles { get; set; } = true;
    public bool EnableConquest { get; set; }
    public int RaidId { get; set; } = 1;
    public int TotalWarId { get; set; } = 1;
    public bool EnableTotalWarMonthlyCalendar { get; set; }
    public bool EnableRaidMonthlyCalendar { get; set; }
    public DateTimeOffset RaidSequenceStartAtUtc { get; set; }
    /// <summary>Optional extended first battle deadline; later periods keep this monthly boundary.</summary>
    public DateTimeOffset? RaidFirstBattleEndAtUtc { get; set; }
    /// <summary>Optional first-period anchor for chronological recovered gameplay publication.</summary>
    public DateTimeOffset SequenceStartAtUtc { get; set; }
    public bool EnableTotalWarScorePhases { get; set; } = true;
    public string TotalWarPhase2Score { get; set; } = "20000000000000000";
    public string TotalWarPhase3Score { get; set; } = "40000000000000000";
    // Periods 1/2 keep their published targets; the next monthly period is 3.
    public string TotalWarFuturePhase2Score { get; set; } = "50000000000000000";
    public string TotalWarFuturePhase3Score { get; set; } = "100000000000000000";
    internal bool UsesTotalWarScorePhases => EnforceWindow && EnableTotalWarScorePhases;

    public bool HasValidTotalWarPhaseScores() => !UsesTotalWarScorePhases ||
        ValidPhaseScores(TotalWarPhase2Score, TotalWarPhase3Score) &&
        ValidPhaseScores(TotalWarFuturePhase2Score, TotalWarFuturePhase3Score);

    private static bool ValidPhaseScores(string secondValue, string thirdValue) =>
        BigInteger.TryParse(secondValue, NumberStyles.None, CultureInfo.InvariantCulture, out var second) &&
        BigInteger.TryParse(thirdValue, NumberStyles.None, CultureInfo.InvariantCulture, out var third) &&
        second > 0 && third > second && third < BigInteger.Pow(10, 36);

    internal BigInteger TotalWarPhaseScore(int phase, int totalWarId = 0) => phase switch
    {
        1 => BigInteger.Zero,
        2 => BigInteger.Parse((totalWarId > 0 ? totalWarId : TotalWarId) >= 3
            ? TotalWarFuturePhase2Score : TotalWarPhase2Score, CultureInfo.InvariantCulture),
        3 => BigInteger.Parse((totalWarId > 0 ? totalWarId : TotalWarId) >= 3
            ? TotalWarFuturePhase3Score : TotalWarPhase3Score, CultureInfo.InvariantCulture),
        _ => throw new ArgumentOutOfRangeException(nameof(phase))
    };

    internal int TotalWarScorePhase(BigInteger score, int storedPhase, int totalWarId = 0) =>
        Math.Max(storedPhase, score >= TotalWarPhaseScore(3, totalWarId) ? 3
            : score >= TotalWarPhaseScore(2, totalWarId) ? 2 : 1);

    public int TotalWarPhase(DateTimeOffset nowUtc) => !EnforceWindow || nowUtc < StartsAtUtc.AddDays(7)
        ? 1 : nowUtc < StartsAtUtc.AddDays(14) ? 2 : 3;

    public DateTimeOffset TotalWarPhaseStartsAt(int phase) => StartsAtUtc.AddDays((phase - 1) * 7);

    internal GameplayPublicationOptions ForRaidPeriod(int id)
    {
        if (!EnableRaidMonthlyCalendar) return this;
        var result = (GameplayPublicationOptions)MemberwiseClone();
        var window = RaidCalendar.Window(this, id);
        result.StartsAtUtc = window.Start;
        result.EndsAtUtc = window.BattleEnd;
        result.EnableRaidMonthlyCalendar = false;
        return result;
    }

    public bool HasValidRaidCalendar() => !EnableRaidMonthlyCalendar ||
        EnforceWindow && RaidSequenceStartAtUtc != default && RaidSequenceStartAtUtc.Offset == TimeSpan.Zero &&
        (RaidFirstBattleEndAtUtc is null || RaidFirstBattleEndAtUtc.Value.Offset == TimeSpan.Zero &&
            RaidFirstBattleEndAtUtc.Value >= RaidSequenceStartAtUtc.AddMonths(1));

    internal GameplayPublicationOptions ForTotalWarPeriod(int id)
    {
        if (!EnableTotalWarMonthlyCalendar) return this;
        var result = (GameplayPublicationOptions)MemberwiseClone();
        var window = TotalWarCalendar.Window(this, id);
        result.StartsAtUtc = window.Start;
        result.EndsAtUtc = window.BattleEnd;
        result.EnableTotalWarMonthlyCalendar = false;
        return result;
    }

    public bool HasOneMonthWindow() =>
        !EnforceWindow ||
        StartsAtUtc != default && StartsAtUtc.Offset == TimeSpan.Zero &&
        EndsAtUtc.Offset == TimeSpan.Zero && EndsAtUtc == StartsAtUtc.AddMonths(1);

    public bool IsPublished(GameplayMode mode, DateTimeOffset nowUtc)
    {
        if (!EnforceWindow)
            return false;
        if (mode == GameplayMode.Ruin && EnablePermanentRuin)
            return EnableRuin;
        if (mode == GameplayMode.Rescue && EnablePermanentRescue)
            return EnableRescue;
        if (mode == GameplayMode.Raid && EnableRaidMonthlyCalendar)
            return EnableRaid && RaidCalendar.Visible(this, nowUtc).Count > 0;
        if (mode == GameplayMode.TotalWar && EnableTotalWarMonthlyCalendar)
            return EnableTotalWar && TotalWarCalendar.Visible(this, nowUtc).Count > 0;
        if (nowUtc < StartsAtUtc || nowUtc >= EndsAtUtc)
            return false;
        return mode switch
        {
            GameplayMode.Ruin => EnableRuin,
            GameplayMode.Raid => EnableRaid,
            GameplayMode.TotalWar => EnableTotalWar,
            GameplayMode.Rescue => EnableRescue,
            GameplayMode.Conquest => EnableConquest,
            _ => false
        };
    }

    // Existing direct APIs predate publication. Keep their behavior when no window has been
    // configured; a configured window gates both UI publication and gameplay operations.
    public bool AllowsRequest(GameplayMode mode, DateTimeOffset nowUtc) =>
        !EnforceWindow || IsPublished(mode, nowUtc);
}
