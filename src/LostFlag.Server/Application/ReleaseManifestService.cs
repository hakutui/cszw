using System.Text.Json;
using System.Text.Json.Serialization;
using LostFlag.Server.Configuration;
using LostFlag.Server.Resources;
using Microsoft.Extensions.Options;

namespace LostFlag.Server.Application;

public sealed record ReleaseManifest(
    [property: JsonPropertyName("release_id")] string ReleaseId,
    [property: JsonPropertyName("server_contract")] string ServerContract,
    [property: JsonPropertyName("client_version")] string ClientVersion,
    [property: JsonPropertyName("resource_version")] string ResourceVersion,
    [property: JsonPropertyName("localization_version")] string LocalizationVersion,
    [property: JsonPropertyName("resource_override_package_count")] int ResourceOverridePackageCount,
    [property: JsonPropertyName("activities_version")] string ActivitiesVersion,
    [property: JsonPropertyName("generated_at")] DateTimeOffset GeneratedAt)
{
    // Project-owned semantic release version. The native compatibility
    // version remains the original 7.4.0 client contract.
    [JsonPropertyName("product_version")]
    public string ProductVersion { get; init; } = "1.0.0";

    // These semantic revisions identify the exact local client patch,
    // translated Master chain, and resource bundle. ClientVersion and
    // ResourceVersion remain the native 7.4.0 protocol values.
    [JsonPropertyName("client_revision")]
    public string? ClientRevision { get; init; }

    [JsonPropertyName("client_patch_revision")]
    public string? ClientPatchRevision { get; init; }

    [JsonPropertyName("master_revision")]
    public string? MasterRevision { get; init; }

    [JsonPropertyName("resource_revision")]
    public string? ResourceRevision { get; init; }

    [JsonIgnore]
    public string EffectiveClientRevision =>
        string.IsNullOrWhiteSpace(ClientRevision)
            ? ClientPatchRevision?.Trim() ?? string.Empty
            : ClientRevision.Trim();

    [JsonIgnore]
    public bool HasConsistentClientRevisionAliases =>
        string.IsNullOrWhiteSpace(ClientRevision) ||
        string.IsNullOrWhiteSpace(ClientPatchRevision) ||
        string.Equals(
            ClientRevision.Trim(),
            ClientPatchRevision.Trim(),
            StringComparison.Ordinal);

    // translation_revision is the public release-chain name. Keep accepting
    // localization_version while older candidate manifests are in circulation.
    [JsonPropertyName("translation_revision")]
    public string? TranslationRevision { get; init; }

    [JsonIgnore]
    public string EffectiveTranslationRevision =>
        string.IsNullOrWhiteSpace(TranslationRevision)
            ? LocalizationVersion
            : TranslationRevision;
}

public sealed class ReleaseManifestService
{
    private readonly ReleaseManifest? manifest;
    private readonly string? loadError;

    public ReleaseManifestService(
        IHostEnvironment environment,
        IOptions<PublicBetaOptions> options)
    {
        var configuredPath = options.Value.ReleaseManifestPath;
        if (string.IsNullOrWhiteSpace(configuredPath))
        {
            loadError = "PublicBeta:ReleaseManifestPath is empty.";
            return;
        }

        var path = Path.IsPathRooted(configuredPath)
            ? configuredPath
            : Path.Combine(environment.ContentRootPath, configuredPath);
        try
        {
            if (!File.Exists(path))
            {
                loadError = $"Release manifest was not found at '{configuredPath}'.";
                return;
            }

            manifest = JsonSerializer.Deserialize<ReleaseManifest>(
                File.ReadAllText(path),
                new JsonSerializerOptions(JsonSerializerDefaults.Web));
            if (manifest is null ||
                string.IsNullOrWhiteSpace(manifest.ReleaseId) ||
                string.IsNullOrWhiteSpace(manifest.ProductVersion) ||
                string.IsNullOrWhiteSpace(manifest.ServerContract) ||
                string.IsNullOrWhiteSpace(manifest.ClientVersion) ||
                string.IsNullOrWhiteSpace(manifest.ResourceVersion) ||
                string.IsNullOrWhiteSpace(manifest.EffectiveClientRevision) ||
                !manifest.HasConsistentClientRevisionAliases ||
                string.IsNullOrWhiteSpace(manifest.MasterRevision) ||
                string.IsNullOrWhiteSpace(manifest.ResourceRevision) ||
                string.IsNullOrWhiteSpace(manifest.EffectiveTranslationRevision) ||
                manifest.ResourceOverridePackageCount <= 0 ||
                string.IsNullOrWhiteSpace(manifest.ActivitiesVersion))
            {
                loadError = "Release manifest is missing required version fields.";
                manifest = null;
                return;
            }

            if (!string.Equals(manifest.ProductVersion, options.Value.ProductVersion, StringComparison.Ordinal) ||
                !string.Equals(manifest.ClientVersion, options.Value.ClientVersion, StringComparison.Ordinal) ||
                !string.Equals(manifest.ResourceVersion, options.Value.ResourceVersion, StringComparison.Ordinal) ||
                !string.Equals(
                    manifest.EffectiveTranslationRevision,
                    options.Value.TranslationRevision,
                    StringComparison.Ordinal))
            {
                loadError = "Release manifest version chain does not match PublicBeta configuration.";
                manifest = null;
            }
        }
        catch (Exception exception) when (exception is IOException or JsonException)
        {
            loadError = $"Release manifest could not be loaded: {exception.Message}";
        }
    }

    public ReleaseManifest? Current => manifest;

    public string? LoadError => loadError;

    public bool IsReady(
        PublicBetaOptions options,
        ResourceCatalog resources,
        ReleaseVersionRegistry releaseRegistry)
    {
        if (!options.Enabled)
        {
            return true;
        }

        return manifest is not null &&
               releaseRegistry.Initialized &&
               (!options.RequireResourceSnapshot ||
                resources.SnapshotLoaded &&
                resources.OverrideSnapshotLoaded &&
                resources.OverridePackageCount + resources.SkippedOptionalOverridePackageCount ==
                    manifest.ResourceOverridePackageCount);
    }
}
