using System.ComponentModel.DataAnnotations;

namespace LostFlag.Server.Configuration;

public sealed class ResourceCatalogOptions
{
    public const string SectionName = "Resources";

    [Required]
    public string ContentRoot { get; init; } = "resources/content";

    [Required]
    public string SnapshotPath { get; init; } = "resources/resource-snapshot.json";

    public string OverrideContentRoot { get; init; } = string.Empty;

    public string OverrideSnapshotPath { get; init; } = string.Empty;

    // Optional content, independently switchable without changing ContentRelease.
    public string VoiceReleaseManifestPath { get; init; } = string.Empty;
    public string VoiceReleaseManifestSha256 { get; init; } = string.Empty;
    public bool VoiceReleaseEnabled { get; init; }

    public string GachaUiManifestPath { get; init; } = string.Empty;
    public string GachaUiManifestSha256 { get; init; } = string.Empty;
    public bool GachaUiEnabled { get; init; }

    // APK-owned gacha identities are dependency evidence, never downloadable packages.
    public string ApkGachaSeedManifestPath { get; init; } = string.Empty;
    public string ApkGachaSeedManifestSha256 { get; init; } = string.Empty;

    public string TotalWarCalendarManifestPath { get; init; } = string.Empty;
    public string TotalWarCalendarManifestSha256 { get; init; } = string.Empty;

    public bool RequireSnapshot { get; init; }

    public string ExpectedArchiveSha256 { get; init; } = string.Empty;

    [Range(-1, int.MaxValue)]
    public int ExpectedAvailablePackages { get; init; } = -1;

    public bool VerifyContentHashes { get; init; }

    // Catalog-only deployments (the public server) ship the snapshot manifest
    // without the unchanged base packages. When enabled, a base package that
    // is missing or fails verification stays in the catalog — versions and
    // override chains keep working — but its file is not published and
    // download requests for it fall through to the endpoint's normal 404.
    // Overrides and optional voice/gacha overlays still require their files.
    public bool AllowMissingPackages { get; init; }

    public bool RequireNativeCombatClosure { get; init; }

    [Range(0, int.MaxValue)]
    public int DownloadUrlEncryptStartVersion { get; init; } = int.MaxValue;

    public bool HasOverride =>
        !string.IsNullOrWhiteSpace(OverrideContentRoot) &&
        !string.IsNullOrWhiteSpace(OverrideSnapshotPath);

    public bool HasValidOverrideConfiguration =>
        string.IsNullOrWhiteSpace(OverrideContentRoot) ==
        string.IsNullOrWhiteSpace(OverrideSnapshotPath);
}
