namespace LostFlag.Server.Configuration;

/// <summary>
/// Bounds and runtime conditions for the non-persistent player-rank
/// compatibility projection. Rank 2 exists only to expose the native level
/// page's EXP-item selector during its isolated capture or preview-bound
/// compatibility slice.
/// </summary>
public static class CompatibilityPlayerRankPolicy
{
    public const int DefaultRank = 1;

    public const int ExpCaptureProjectionRank = 2;

    public const int MinimumRank = DefaultRank;

    public const int MaximumRank = ExpCaptureProjectionRank;

    public static bool IsAllowed(
        int rank,
        RuntimeTier runtimeTier,
        bool enableDecryptedRequestCapture,
        bool enableSkillLevelUp,
        bool enableExpItemUse) =>
        rank == DefaultRank ||
        rank == ExpCaptureProjectionRank &&
        runtimeTier == RuntimeTier.ReleaseCandidate &&
        enableDecryptedRequestCapture != enableExpItemUse &&
        !enableSkillLevelUp;
}
