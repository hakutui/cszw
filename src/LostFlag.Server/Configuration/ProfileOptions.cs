namespace LostFlag.Server.Configuration;

/// <summary>
/// Explicit diagnostic gate for the evidence-capture boundary around player
/// profile editing requests. Capturing is intentionally separate from the
/// read-only self-profile projection and never authorizes a database write.
/// </summary>
public sealed class ProfileOptions
{
    public const string SectionName = "Profile";

    /// <summary>
    /// Enables local forensic artifacts for authenticated encrypted profile
    /// editing requests. The default remains disabled.
    /// </summary>
    public bool EnableDecryptedRequestCapture { get; init; }

    /// <summary>
    /// Enables the evidence-bounded native <c>/user/comment</c> write. This
    /// remains disabled until an isolated client capture proves the request
    /// and response contract. It is independent from profile-setting capture.
    /// </summary>
    public bool EnableCommentPersistence { get; init; }

    /// <summary>
    /// Enables the recovered native <c>/user/profile_setting</c> write in a
    /// ReleaseCandidate or PublicBeta runtime. This is separate from the
    /// legacy <c>/user/comment</c> field.
    /// </summary>
    public bool EnableProfileSettingPersistence { get; init; }

    /// <summary>
    /// PublicBeta permits every catalog avatar display, including promoted art,
    /// without granting the selected unit or changing its combat progression.
    /// </summary>
    public bool EnableAllProfileAvatarViewing { get; init; }

    /// <summary>
    /// Allows an isolated ReleaseCandidate capture run to continue after a
    /// real <c>/user/profile_setting</c> request has been recorded. The
    /// request remains capture-only and no profile-setting state is written;
    /// this exists solely to reach a subsequent client request (for example
    /// <c>/user/comment</c>) whose wire contract is being captured.
    /// </summary>
    public bool ContinueAfterProfileSettingCapture { get; init; }

    /// <summary>
    /// Native text-element limit for <c>update_comment</c>. Zero means that
    /// comment persistence is intentionally unconfigured and must stay closed.
    /// The value must come from an isolated client capture or equivalent
    /// first-party evidence; it is not inferred from Wiki or Master data.
    /// </summary>
    public int MaxCommentTextElements { get; init; }

    /// <summary>
    /// Local compatibility limit for the profile speaker line. Zero keeps the
    /// profile-setting write closed.
    /// </summary>
    public int MaxProfileSpeakerTextElements { get; init; }

    /// <summary>
    /// Local compatibility limit for the complete three-line profile comment.
    /// Zero keeps the profile-setting write closed.
    /// </summary>
    public int MaxProfileCommentTextElements { get; init; }

    /// <summary>
    /// Directory for profile capture artifacts, resolved relative to the
    /// application content root. It must remain outside the web root.
    /// </summary>
    public string DecryptedRequestCaptureDirectory { get; init; } =
        "diagnostics/profile-captures";

    /// <summary>
    /// Hard ceiling for one isolated capture directory. Captures are evidence,
    /// not an append-only service log, so the runtime fails closed when the
    /// directory reaches this limit.
    /// </summary>
    public int MaxCaptureArtifacts { get; init; } = 64;

    /// <summary>
    /// Formal runtimes must not carry any profile capture capability.
    /// </summary>
    public bool IsFormalFailClosed() =>
        !EnableDecryptedRequestCapture &&
        !EnableCommentPersistence &&
        !EnableProfileSettingPersistence &&
        !EnableAllProfileAvatarViewing &&
        !ContinueAfterProfileSettingCapture;
}
