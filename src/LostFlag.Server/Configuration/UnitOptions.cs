namespace LostFlag.Server.Configuration;

/// <summary>
/// Explicit diagnostic and compatibility gates for unit progression recovery.
/// Capture and the narrow, evidence-bounded mutations remain disabled unless
/// independently enabled in an allowed non-formal runtime.
/// </summary>
public sealed class UnitOptions
{
    public const string SectionName = "Unit";

    /// <summary>
    /// Enables local diagnostic artifacts for authenticated encrypted unit
    /// progression requests. Disabled by default because artifacts contain
    /// decrypted gameplay request bodies.
    /// </summary>
    public bool EnableDecryptedRequestCapture { get; init; }

    /// <summary>
    /// Enables the two evidence-bounded local skill-level-up compatibility
    /// slices. This is intentionally separate from decrypted request capture:
    /// mutation may be tested without retaining plaintext request artifacts.
    /// </summary>
    public bool EnableSkillLevelUp { get; init; }

    /// <summary>
    /// Enables the versioned local EXP-item progression transaction for owned
    /// units and the four client-exposed EXP books. It remains disabled by
    /// default outside explicitly configured compatibility runtimes.
    /// </summary>
    public bool EnableExpItemUse { get; init; }

    /// <summary>
    /// Enables an isolated ReleaseCandidate-only capture boundary for the
    /// native rank-up request. This flag authorizes diagnostic evidence only;
    /// it does not enable a rank mutation, material debit, or success response.
    /// </summary>
    public bool EnableRankUpCapture { get; init; }

    /// <summary>
    /// Projects the two diagnostic game-setting rows needed for the native
    /// Rank page to render a clickable preview. It is valid only alongside
    /// the capture-only gate and never authorizes a database mutation.
    /// </summary>
    public bool EnableRankUpCaptureUiProjection { get; init; }

    /// <summary>
    /// Enables the versioned local Rank/awakening transaction for all 245
    /// resource-complete playable units.
    /// </summary>
    public bool EnableRankUp { get; init; }

    /// <summary>
    /// Enables an isolated capture-only boundary for the native promotion
    /// request. This records encrypted client evidence only; it never applies
    /// promotion materials or changes a player unit.
    /// </summary>
    public bool EnablePromotionCapture { get; init; }

    /// <summary>
    /// Enables the one ReleaseCandidate-only Minagi Promotion compatibility
    /// transaction. This is deliberately separate from request capture and
    /// remains disabled by default.
    /// </summary>
    public bool EnablePromotion { get; init; }

    /// <summary>
    /// Isolated client-parser probe for the captured skill-level-up response.
    /// The default canonical shape is the only publishable value; non-default
    /// values exist solely to narrow the 1055 client parser failure in a
    /// separate ReleaseCandidate runtime and must not be enabled in Formal.
    /// </summary>
    public string SkillLevelUpResponseProbe { get; init; } = "canonical";

    /// <summary>
    /// Directory for diagnostic unit request artifacts, resolved relative to
    /// the application content root. It must remain outside the web root.
    /// </summary>
    public string DecryptedRequestCaptureDirectory { get; init; } =
        "diagnostics/unit-captures";

    public bool IsFormalFailClosed(
        int compatibilityPlayerRank = CompatibilityPlayerRankPolicy.DefaultRank) =>
        !EnableDecryptedRequestCapture &&
        !EnableSkillLevelUp &&
        !EnableExpItemUse &&
        !EnableRankUpCapture &&
        !EnableRankUpCaptureUiProjection &&
        !EnableRankUp &&
        !EnablePromotionCapture &&
        !EnablePromotion &&
        IsCanonicalSkillLevelUpResponseProbe() &&
        compatibilityPlayerRank == CompatibilityPlayerRankPolicy.DefaultRank;

    /// <summary>
    /// Keeps the older broad unit-capture probes separate from the stricter
    /// rank-up evidence gate.
    /// </summary>
    public bool IsCaptureEnabled(string operation) =>
        operation switch
        {
            "skill_level_up" or "use_exp_items" => EnableDecryptedRequestCapture,
            "rank_up" => EnableRankUpCapture,
            "promotion" => EnablePromotionCapture,
            _ => false
        };

    /// <summary>
    /// Formal deployments may not carry a noncanonical parser experiment,
    /// even while the skill mutation itself remains disabled.
    /// </summary>
    public bool IsCanonicalSkillLevelUpResponseProbe() =>
        string.IsNullOrWhiteSpace(SkillLevelUpResponseProbe) ||
        string.Equals(
            SkillLevelUpResponseProbe.Trim(),
            "canonical",
            StringComparison.OrdinalIgnoreCase);
}
