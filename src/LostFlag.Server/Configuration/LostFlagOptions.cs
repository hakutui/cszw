using System.ComponentModel.DataAnnotations;

namespace LostFlag.Server.Configuration;

public sealed class LostFlagOptions
{
    public const string SectionName = "LostFlag";

    public bool NumericBattleCompatibilityEnabled { get; init; }

    public long NumericBattleCompatibilityUserId { get; init; }

    [Required]
    public string AppVersion { get; init; } = "7.4.0";

    [Required]
    public string ResourceVersion { get; init; } = "7.4.0-local";

    [Required]
    public string ApiServer { get; init; } = "http://127.0.0.1:8080/api0000";

    [Required]
    public string ResourceServer { get; init; } = "http://127.0.0.1:8080/resources/";

    public DateTimeOffset CompatibilityServerTime { get; init; } =
        new(2026, 4, 23, 13, 59, 59, TimeSpan.FromHours(9));

    /// <summary>
    /// Optional real UTC origin used only when the persistent compatibility
    /// clock anchor is created for the first time. Once PostgreSQL has an
    /// anchor row, that row remains authoritative across process restarts.
    /// </summary>
    public DateTimeOffset? CompatibilityClockOriginUtc { get; init; }

    [Range(0, int.MaxValue)]
    public int ServerTimeType { get; init; } = 2;

    /// <summary>
    /// Compatibility-only player rank projected into the native user_status
    /// DTO. The 7.4.0 level page uses this value as the unit-level cap. Keep
    /// the default at rank 1; rank 2 is reserved for the isolated LF-P4J
    /// EXP-item capture runtime and does not implement rank progression.
    /// </summary>
    [Range(
        CompatibilityPlayerRankPolicy.MinimumRank,
        CompatibilityPlayerRankPolicy.MaximumRank)]
    public int CompatibilityPlayerRank { get; init; } =
        CompatibilityPlayerRankPolicy.DefaultRank;

    public bool AllowPlaintext { get; init; }

    public bool RequireSessionId { get; init; } = true;

    public TutorialRunMode TutorialMode { get; init; } = TutorialRunMode.Restoration;

    public int InitialIntroductionCheckpoint => TutorialMode switch
    {
        TutorialRunMode.Restoration => TutorialProgression.RestorationInitialCheckpoint,
        TutorialRunMode.CompatibilitySkip => TutorialProgression.CompatibilityInitialCheckpoint,
        _ => throw new InvalidOperationException($"Unsupported tutorial mode {TutorialMode}.")
    };

    // The 7.4.0 client treats numeric zero as the existing/login branch and a
    // nonzero numeric code as requiring first-user creation. Derive this value
    // from the same mode as the checkpoint so the two states cannot drift.
    public string NewUserAuthCode => TutorialMode switch
    {
        TutorialRunMode.Restoration => "1",
        TutorialRunMode.CompatibilitySkip => "0",
        _ => throw new InvalidOperationException($"Unsupported tutorial mode {TutorialMode}.")
    };

    public string ExistingUserAuthCode { get; init; } = "0";
}

public enum TutorialRunMode
{
    Restoration,
    CompatibilitySkip
}

public static class TutorialProgression
{
    public const int RestorationInitialCheckpoint = 0;

    public const int CompatibilityInitialCheckpoint = 20;

    public const int FirstCapturedPostNameCheckpoint = 2;

    public const int CreateUserGamePhase = 0;

    public const int UserNameRegistrationGamePhase = 10;

    public const int FinishAllTutorialGamePhase = 30;

    public static int ResolveGamePhase(int introductionCheckpoint)
    {
        if (introductionCheckpoint < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(introductionCheckpoint));
        }

        // The 7.4.0 client does not use introduction_checkpoint for
        // IsMainTutorialFinished. It reads UserData._gamePhase (+0x94) and
        // returns true when game_phase > 19; user_status.game_phase is surfaced
        // by UserStatusResponseData (+0xA8). Checkpoint 2 is the first captured
        // post-name transition, while checkpoint 20 is only this service's local
        // compatibility publication/unlock boundary. Keep the intermediate
        // state at the client's named UserNameRegistration phase and retain the
        // established compatibility value 30 only for completed saves.
        if (introductionCheckpoint >= CompatibilityInitialCheckpoint)
        {
            return FinishAllTutorialGamePhase;
        }

        return introductionCheckpoint >= FirstCapturedPostNameCheckpoint
            ? UserNameRegistrationGamePhase
            : CreateUserGamePhase;
    }

    public static bool RequiresCreationBootstrap(
        TutorialRunMode mode,
        bool isCreated,
        int introductionCheckpoint)
    {
        if (mode == TutorialRunMode.CompatibilitySkip)
        {
            return false;
        }

        // The nonzero auth code is a one-time creation decision, not a tutorial
        // resume flag. Replaying /user/create for an already-created save makes
        // the 7.4.0 client return to its name-registration callback after the
        // generic package checkpoint, leaving the fade layer permanently black.
        // Existing partial saves use /user/login, whose common response already
        // rehydrates user_status before preload/tutorial scene dispatch.
        // A persisted completed checkpoint wins over a stale/missing creation
        // flag so a compatibility save is never sent through creation.
        return !isCreated &&
               introductionCheckpoint < CompatibilityInitialCheckpoint;
    }

    public static bool CanAcceptClientTransition(
        TutorialRunMode mode,
        int currentCheckpoint,
        int requestedCheckpoint)
    {
        if (requestedCheckpoint < 0)
        {
            return false;
        }

        if (requestedCheckpoint <= currentCheckpoint)
        {
            return true;
        }

        // A persisted completed checkpoint identifies an existing compatibility
        // save. Never break those accounts when the deployment default changes.
        if (currentCheckpoint >= CompatibilityInitialCheckpoint ||
            mode == TutorialRunMode.CompatibilitySkip)
        {
            return true;
        }

        // The client may skip from checkpoint 7 to 9 after a battle.
        // Other early checkpoints advance only along the allowed edges.
        return (currentCheckpoint == 0 && requestedCheckpoint == 2) ||
               (currentCheckpoint <= 2 && requestedCheckpoint == 3) ||
               (currentCheckpoint == 7 && requestedCheckpoint == 9) ||
               (requestedCheckpoint is >= 4 and <= 7 &&
                requestedCheckpoint == currentCheckpoint + 1) ||
               (currentCheckpoint is >= 7 and <= 19 &&
                requestedCheckpoint == currentCheckpoint + 1);
    }

    public static bool CanAcceptClientFinishTransition(
        TutorialRunMode mode,
        int currentCheckpoint,
        int requestedCheckpoint)
    {
        if (requestedCheckpoint < 0)
        {
            return false;
        }

        // Complete native Restoration runs have now produced two exact finish
        // edges. A cache-miss run advances the generic package checkpoints
        // through 19 before submitting introduction_finish 20. A cache-warm
        // run skips those empty package confirmations and submits the same
        // finish directly from checkpoint 9. Keep both observed edges separate
        // from generic checkpoint transitions; every other early or wider
        // finish jump remains fail-closed. CompatibilitySkip and persisted
        // completed saves retain their prior finish/replay behavior.
        return currentCheckpoint >= CompatibilityInitialCheckpoint ||
               mode == TutorialRunMode.CompatibilitySkip ||
               ((currentCheckpoint == 9 ||
                 currentCheckpoint == CompatibilityInitialCheckpoint - 1) &&
                requestedCheckpoint == CompatibilityInitialCheckpoint);
    }
}
