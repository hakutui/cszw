using System.Text.Json;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Configuration;
using LostFlag.Server.Resources;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;
using Xunit.Sdk;

namespace LostFlag.Server.Tests;

public sealed class LaunchCandidateResourceBindingTests
{
    [Fact]
    public async Task CandidateBindingLoadsResourceCatalogAndReleaseManifest()
    {
        var candidateRoot = Environment.GetEnvironmentVariable(
            "LOSTFLAG_STAGE6_CANDIDATE_ROOT");
        if (string.IsNullOrWhiteSpace(candidateRoot))
        {
            throw SkipException.ForSkip(
                "Set LOSTFLAG_STAGE6_CANDIDATE_ROOT to run the LaunchCandidate resource binding check.");
        }

        var bindingPath = Path.Combine(candidateRoot, "reports", "resource-binding.json");
        using var bindingDocument = JsonDocument.Parse(File.ReadAllText(bindingPath));
        var binding = bindingDocument.RootElement;
        var environment = binding.GetProperty("env");
        var baseSnapshotPath = GetRequiredString(environment, "Resources__SnapshotPath");
        var baseContentRoot = GetRequiredString(environment, "Resources__ContentRoot");
        var overrideContentRoot = GetRequiredString(environment, "Resources__OverrideContentRoot");
        var overrideSnapshotPath = GetRequiredString(environment, "Resources__OverrideSnapshotPath");
        var releaseManifestPath = GetRequiredString(environment, "PublicBeta__ReleaseManifestPath");

        using var snapshotDocument = JsonDocument.Parse(File.ReadAllText(baseSnapshotPath));
        var archiveSha256 = GetRequiredString(snapshotDocument.RootElement, "archive_sha256");
        var voicePath = Environment.GetEnvironmentVariable("LOSTFLAG_VOICE_RELEASE_MANIFEST") ?? "";
        var gachaUiPath = Environment.GetEnvironmentVariable("LOSTFLAG_GACHA_UI_MANIFEST") ?? "";

        var resourceCatalog = new ResourceCatalog(
            new CandidateHostEnvironment(candidateRoot),
            Options.Create(new ResourceCatalogOptions
            {
                ContentRoot = baseContentRoot,
                SnapshotPath = baseSnapshotPath,
                OverrideContentRoot = overrideContentRoot,
                OverrideSnapshotPath = overrideSnapshotPath,
                RequireSnapshot = true,
                VerifyContentHashes = true,
                ExpectedAvailablePackages = 15663,
                ExpectedArchiveSha256 = archiveSha256,
                VoiceReleaseManifestPath = voicePath,
                VoiceReleaseManifestSha256 = string.IsNullOrEmpty(voicePath) ? "" :
                    File.ReadAllText(Path.Combine(Path.GetDirectoryName(voicePath)!, "voice-release.sha256")).Trim(),
                VoiceReleaseEnabled = true,
                GachaUiManifestPath = gachaUiPath,
                GachaUiManifestSha256 = string.IsNullOrEmpty(gachaUiPath) ? "" :
                    File.ReadAllText(Path.Combine(Path.GetDirectoryName(gachaUiPath)!, "resource-manifest.sha256")).Trim(),
                GachaUiEnabled = true
            }),
            NullLogger<ResourceCatalog>.Instance);

        resourceCatalog.Initialize();

        Assert.True(resourceCatalog.SnapshotLoaded);
        Assert.True(resourceCatalog.OverrideSnapshotLoaded);
        Assert.Equal(15663, resourceCatalog.AvailablePackageCount);
        Assert.Equal(772, resourceCatalog.OverridePackageCount);
        Assert.Equal(0, resourceCatalog.SkippedOptionalOverridePackageCount);
        Assert.Equal(772, resourceCatalog.GetAvailableOverridePackages().Count);

        var candidateManifest = JsonSerializer.Deserialize<ReleaseManifest>(
            File.ReadAllText(releaseManifestPath),
            new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.NotNull(candidateManifest);
        var manifest = candidateManifest!;

        Assert.Equal("7.4.0", manifest.ClientVersion);
        Assert.Equal(772, manifest.ResourceOverridePackageCount);
        Assert.False(string.IsNullOrWhiteSpace(manifest.ReleaseId));
        Assert.False(string.IsNullOrWhiteSpace(manifest.ResourceRevision));
        Assert.False(string.IsNullOrWhiteSpace(manifest.TranslationRevision));
        Assert.Equal(GetRequiredString(binding, "release_id"), manifest.ReleaseId);
        Assert.Equal(GetRequiredString(binding, "resource_revision"), manifest.ResourceRevision);
        Assert.Equal(772, binding.GetProperty("override_package_count").GetInt32());

        var publicBetaOptions = new PublicBetaOptions
        {
            Enabled = true,
            ReleaseManifestPath = releaseManifestPath,
            ProductVersion = manifest.ProductVersion,
            ClientVersion = manifest.ClientVersion,
            ResourceVersion = manifest.ResourceVersion,
            TranslationRevision = manifest.TranslationRevision!,
            RequireResourceSnapshot = true
        };
        var releaseManifestService = new ReleaseManifestService(
            new CandidateHostEnvironment(candidateRoot),
            Options.Create(publicBetaOptions));
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Storage:Provider"] = "InMemory"
            })
            .Build();
        var releaseRegistry = new ReleaseVersionRegistry(configuration, releaseManifestService);

        await releaseRegistry.InitializeAsync(CancellationToken.None);

        Assert.True(releaseManifestService.IsReady(
            publicBetaOptions,
            resourceCatalog,
            releaseRegistry));
        List<ResourcePackage>? voicePackages = null;
        if (!string.IsNullOrEmpty(voicePath))
        {
            using var voice = JsonDocument.Parse(File.ReadAllText(voicePath));
            voicePackages = voice.RootElement.GetProperty("packages").Deserialize<List<ResourcePackage>>()!;
            Assert.Equal(voicePackages.Count, resourceCatalog.VoiceReleasePackageCount);
            Assert.Equal(voice.RootElement.GetProperty("release_id").GetString(), resourceCatalog.ActiveVoiceReleaseId);
            foreach (var package in voicePackages)
            {
                Assert.True(resourceCatalog.TryGetStaticFile(package.RemotePath, out var file));
                Assert.Equal(package.FileHash, file.Package.FileHash);
            }
        }

        List<ResourcePackage>? gachaPackages = null;
        if (!string.IsNullOrEmpty(gachaUiPath))
        {
            using var gachaUi = JsonDocument.Parse(File.ReadAllText(gachaUiPath));
            gachaPackages = gachaUi.RootElement.GetProperty("resources").Deserialize<List<ResourcePackage>>()!;
            var expectedIds = new[] { "30002", "30003", "30008", "30009", "30011", "30012", "30019", "30020" };
            if (gachaUi.RootElement.GetProperty("scope").GetString() == "bounded_nine_gacha_ui_release")
                expectedIds = ["30001", .. expectedIds];
            Assert.Equal(expectedIds, gachaPackages.Select(p => p.FileName["Gacha_".Length..]).OrderBy(id => id));
            Assert.Equal(expectedIds.Length, resourceCatalog.GachaUiPackageCount);
            foreach (var package in gachaPackages)
            {
                Assert.True(resourceCatalog.TryGetStaticFile(package.RemotePath, out var file));
                var bytes = File.ReadAllBytes(file.AbsolutePath);
                Assert.Equal(package.FileSize, bytes.LongLength);
                Assert.Equal(package.FileHash,
                    Convert.ToHexString(System.Security.Cryptography.SHA512.HashData(bytes)).ToLowerInvariant());
            }
        }

        if (voicePackages is not null || gachaPackages is not null)
        {
            var service = new ResourcePackageService(resourceCatalog, Options.Create(new ResourceCatalogOptions()),
                Options.Create(publicBetaOptions), releaseManifestService, NullLogger<ResourcePackageService>.Instance);
            var response = service.BuildResponse(new JsonObject { ["package_type_ids"] = new JsonArray("1"),
                ["package_versions"] = new JsonObject() });
            var returned = response["packages"]!.AsArray().Select(p => p!["file_name"]!.GetValue<string>()).ToArray();
            if (voicePackages is not null)
            {
                Assert.All(voicePackages, p => Assert.Contains(p.FileName, returned));
            }
            if (gachaPackages is not null)
            {
                Assert.All(gachaPackages, p => Assert.Equal(1, returned.Count(name => name == p.FileName)));
            }
            Assert.Equal(returned.Length, returned.Distinct(StringComparer.Ordinal).Count());
        }
    }

    private static string GetRequiredString(JsonElement element, string propertyName)
    {
        var value = element.GetProperty(propertyName).GetString();
        return !string.IsNullOrWhiteSpace(value)
            ? value
            : throw new InvalidOperationException(
                $"'{propertyName}' must be a non-empty string.");
    }

    private sealed class CandidateHostEnvironment(string contentRootPath) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = Environments.Development;

        public string ApplicationName { get; set; } = "LostFlag.Server.Tests";

        public string ContentRootPath { get; set; } = contentRootPath;

        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
