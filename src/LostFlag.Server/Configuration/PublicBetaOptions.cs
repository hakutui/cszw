namespace LostFlag.Server.Configuration;

/// <summary>
/// Runtime switches that are safe to expose only in the PublicBeta tier.
/// Formal remains the fail-closed production compatibility tier.
/// </summary>
public sealed class PublicBetaOptions
{
    public const string SectionName = "PublicBeta";

    public bool Enabled { get; init; }

    public string ReleaseManifestPath { get; init; } = "Content/release-manifest.json";

    // The PublicBeta release chain is intentionally explicit so protocol
    // responses and operational health data can expose the same values as the
    // release manifest.
    public string ProductVersion { get; init; } = "1.0.0";

    public string ClientVersion { get; init; } = "7.4.0";

    public string ResourceVersion { get; init; } = "1";

    public string TranslationRevision { get; init; } = "lf-p9e-zh-Hans-v1";

    public bool RequireResourceSnapshot { get; init; } = true;

    /// <summary>
    /// Prevents event and event-shop projections from falling back to
    /// independently published revisions before one complete content release
    /// is available. The canonical PublicBeta profile enables this gate;
    /// isolated compatibility profiles may leave it disabled.
    /// </summary>
    public bool RequirePublishedContentRelease { get; init; }

    public bool EventShopEnabled { get; init; }

    public bool IsFormalFailClosed() =>
        !Enabled &&
        !EventShopEnabled;
}
