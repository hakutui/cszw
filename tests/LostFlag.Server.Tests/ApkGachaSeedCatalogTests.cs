using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Configuration;
using LostFlag.Server.Resources;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class ApkGachaSeedCatalogTests
{
    // Identities from client-1.8.6-20261015-r3 APK seed manifest; bytes remain APK-owned.
    private static readonly int[] SeedIds = [30019, 30020, 90005, 90007, 90009, 90011, 90013, 90015,
        90020, 90025, 90030, 30157, 30163, 30180, 30211, 30226, 30248, 30254, 30269, 30273,
        30294, 30301, 30314, 30320, 30337, 30343, 30366, 30394, 30420, 30434, 30443, 30455,
        30466, 30481, 30488, 30505, 30511, 30531, 30535, 90018, 90019, 90023, 90024, 90028,
        90029, 30081, 30106, 30108, 30122];

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void All49ApkNamesAreFilteredAfterBaseAndOverrideMerge(bool withOverrides)
    {
        using var fixture = new Fixture();
        var packages = SeedIds.Select(id => Fixture.Package($"Gacha_{id}", $"Android/Gacha/{id}")).ToList();
        packages.AddRange(Fixture.UnprotectedPackages());
        fixture.Snapshot(packages);
        if (withOverrides) fixture.Overrides(packages);
        var catalog = fixture.Catalog();

        Assert.Equal(49, catalog.ApkGachaSeedPackageNames.Count);
        Assert.Equal(49 + Fixture.UnprotectedPackages().Length, catalog.GetAvailablePackages().Count);
        Assert.All(SeedIds, id =>
        {
            Assert.Contains($"Gacha_{id}", catalog.ApkGachaSeedPackageNames);
            Assert.True(catalog.IsApkGachaSeedPathAvailable($"Android/Gacha/{id}"));
            Assert.Contains(catalog.GetAvailablePackages(), package => package.FileName == $"Gacha_{id}");
        });
        Assert.Equal(Fixture.UnprotectedPackages().Select(package => package.FileName).Order(),
            catalog.GetDownloadPackages(false).Select(package => package.FileName).Order());
        Assert.Equal(withOverrides ? Fixture.UnprotectedPackages().Length : 0, catalog.GetDownloadPackages(true).Count);
        Assert.All(new[] { false, true }, onlyOverrides =>
            Assert.DoesNotContain(catalog.GetDownloadPackages(onlyOverrides), package =>
                catalog.ApkGachaSeedPackageNames.Contains(package.FileName)));
    }

    [Fact]
    public void GachaUiOverlayCannotReintroduceSeedNamesAndOtherArtRemainsDownloadable()
    {
        using var fixture = new Fixture();
        fixture.Snapshot(Fixture.UnprotectedPackages());
        fixture.GachaUi();
        var catalog = fixture.Catalog(withGachaUi: true);
        Assert.Equal(8, catalog.GachaUiPackageCount);
        foreach (var onlyOverrides in new[] { false, true })
        {
            var names = catalog.GetDownloadPackages(onlyOverrides).Select(package => package.FileName).ToArray();
            Assert.DoesNotContain("Gacha_30019", names);
            Assert.DoesNotContain("Gacha_30020", names);
            Assert.Contains("Gacha_30002", names);
            Assert.Contains("Gacha_30012", names);
        }
        Assert.Contains(catalog.GetDownloadPackages(false), package => package.FilePath == "Master");
    }

    [Fact]
    public void ManifestNeedsNoPackageEntitiesAndNeverRegistersDownloadsOrStaticFiles()
    {
        using var fixture = new Fixture();
        var catalog = fixture.Catalog();
        Assert.Equal(49, catalog.ApkGachaSeedPackageNames.Count);
        Assert.Empty(catalog.GetAvailablePackages());
        Assert.Empty(catalog.GetDownloadPackages(false));
        Assert.Empty(catalog.GetDownloadPackages(true));
        Assert.All(SeedIds, id =>
        {
            Assert.True(catalog.IsApkGachaSeedPathAvailable($"Android/Gacha/{id}"));
            Assert.False(catalog.TryGetStaticFile($"Android/Gacha/{id}/Gacha_{id}_2026101502.pack", out _));
            Assert.False(catalog.TryGetStaticFile($"Gacha/{id}/Gacha_{id}.pack", out _));
            Assert.False(catalog.TryGetStaticFile($"lostflag-gacha-seed/Gacha/{id}/Gacha_{id}.pack", out _));
        });
        Assert.False(catalog.IsApkGachaSeedPathAvailable(null));
        Assert.False(catalog.IsApkGachaSeedPathAvailable("Android/Gacha/30019/"));
        Assert.False(catalog.IsApkGachaSeedPathAvailable("Android/Gacha/300190"));
        Assert.False(catalog.IsApkGachaSeedPathAvailable("android/Gacha/30019"));
    }

    [Fact]
    public void UnconfiguredCatalogPreservesExistingBehavior()
    {
        using var fixture = new Fixture();
        fixture.Snapshot([Fixture.Package("Gacha_30019", "Android/Gacha/30019")]);
        var catalog = fixture.Catalog(configured: false);
        Assert.Empty(catalog.ApkGachaSeedPackageNames);
        Assert.False(catalog.IsApkGachaSeedPathAvailable("Android/Gacha/30019"));
        Assert.Equal("Gacha_30019", Assert.Single(catalog.GetDownloadPackages(false)).FileName);
    }

    [Theory]
    [InlineData(false, "1.8.5")]
    [InlineData(true, "1.8.5")]
    [InlineData(false, "1.8.6")]
    [InlineData(true, "1.8.6")]
    public void OnDemandDiffNeverOffersSeedArtForEitherClientVersion(bool publicBeta, string productVersion)
    {
        using var fixture = new Fixture();
        var packages = SeedIds.Select(id => Fixture.Package($"Gacha_{id}", $"Android/Gacha/{id}"))
            .Concat(Fixture.UnprotectedPackages()).ToArray();
        fixture.Snapshot(packages);
        fixture.Overrides(packages);
        var catalog = fixture.Catalog();
        var beta = Options.Create(new PublicBetaOptions
        {
            Enabled = publicBeta, ProductVersion = productVersion,
            ReleaseManifestPath = Path.Combine(fixture.Root, "missing-release.json")
        });
        var service = new ResourcePackageService(catalog, Options.Create(new ResourceCatalogOptions()), beta,
            new ReleaseManifestService(new Host(fixture.Root), beta), NullLogger<ResourcePackageService>.Instance);
        var request = new JsonObject
        {
            ["package_type_ids"] = new JsonArray(new JsonObject { ["type"] = "1" }),
            ["package_versions"] = new JsonObject()
        };
        var result = service.BuildResponse(request)["packages"]!.AsArray();
        Assert.Equal(Fixture.UnprotectedPackages().Select(package => package.FileName).Order(),
            result.Select(package => package!["file_name"]!.GetValue<string>()).Order());
    }

    [Theory]
    [InlineData("digest")]
    [InlineData("schema")]
    [InlineData("count")]
    [InlineData("duplicate")]
    [InlineData("pool")]
    [InlineData("name")]
    [InlineData("version")]
    [InlineData("hash")]
    [InlineData("size")]
    [InlineData("size_type")]
    [InlineData("pool_type")]
    [InlineData("count_type")]
    [InlineData("cache_path")]
    [InlineData("asset_path")]
    [InlineData("version_key")]
    [InlineData("null_entry")]
    [InlineData("resources")]
    [InlineData("duplicate_property")]
    public void InvalidManifestIsRejectedBeforeDownloadProjection(string defect)
    {
        using var fixture = new Fixture();
        var resources = fixture.Document["resources"]!.AsArray();
        var first = resources[0]!.AsObject();
        switch (defect)
        {
            case "schema": fixture.Document["schema_version"] = "unknown"; break;
            case "count": fixture.Document["package_count"] = 48; break;
            case "duplicate": resources[1] = first.DeepClone(); break;
            case "pool": first["pool_id"] = -1; break;
            case "name": first["file_name"] = "Master_30019"; break;
            case "version": first["package_version"] = "+2026101502"; break;
            case "hash": first["file_hash"] = new string('x', 128); break;
            case "size": first["file_size"] = 0; break;
            case "size_type": first["file_size"] = "1"; break;
            case "pool_type": first["pool_id"] = "30019"; break;
            case "count_type": fixture.Document["package_count"] = "49"; break;
            case "cache_path": first["cache_relative_path"] = "../Gacha_30019.pack"; break;
            case "asset_path": first["apk_asset_path"] = "Android/Gacha/30019.pack"; break;
            case "version_key": first["package_versions_key"] = "Gacha_30020"; break;
            case "null_entry": resources[0] = null; break;
            case "resources": fixture.Document["resources"] = null; break;
        }
        fixture.Save();
        if (defect == "digest") fixture.Digest = new string('0', 64);
        if (defect == "duplicate_property")
        {
            File.WriteAllText(fixture.Manifest, File.ReadAllText(fixture.Manifest)
                .Replace("\"package_count\":49", "\"package_count\":49,\"package_count\":49", StringComparison.Ordinal));
            fixture.UpdateDigest();
        }
        Assert.Throws<InvalidDataException>(() => fixture.Catalog());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void IncompleteConfigurationIsRejected(bool missingPath)
    {
        using var fixture = new Fixture();
        Assert.Throws<InvalidOperationException>(() => fixture.Catalog(missingPath: missingPath, missingDigest: !missingPath));
    }

    private sealed class Fixture : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "lf-apk-gacha-seed-" + Guid.NewGuid().ToString("N"));
        public string Manifest => Path.Combine(Root, "apk-seed.json");
        public string Digest { get; set; } = string.Empty;
        public JsonObject Document { get; }
        private bool hasOverrides;
        private string uiDigest = string.Empty;
        public Fixture()
        {
            Directory.CreateDirectory(Root);
            Document = new JsonObject
            {
                ["schema_version"] = "lostflag-apk-gacha-seed-candidate/v1", ["package_count"] = SeedIds.Length,
                ["resources"] = new JsonArray(SeedIds.Select(id => (JsonNode)new JsonObject
                {
                    ["pool_id"] = id, ["file_name"] = $"Gacha_{id}", ["package_version"] = "2026101502",
                    ["file_hash"] = new string('a', 128), ["file_size"] = 1,
                    ["cache_relative_path"] = $"Gacha/{id}/Gacha_{id}.pack",
                    ["package_versions_key"] = $"Gacha_{id}",
                    ["apk_asset_path"] = $"lostflag-gacha-seed/Gacha/{id}/Gacha_{id}.pack"
                }).ToArray())
            };
            Save();
            Snapshot([]);
        }
        public void Save()
        {
            File.WriteAllText(Manifest, Document.ToJsonString());
            UpdateDigest();
        }
        public void UpdateDigest() => Digest = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(Manifest)));
        public static ResourcePackage Package(string name, string path, string version = "1") => new()
        {
            FileName = name, FilePath = path, PackageVersion = version, PackageType = "1", PackageId = "0",
            FileHash = Convert.ToHexString(SHA512.HashData(new byte[] { 1 })).ToLowerInvariant(), FileSize = 1,
            RemotePath = $"{path}/{name}_{version}.pack", StoragePath = $"{name}.pack",
            ArchiveMember = $"jp.aquaplus.utawarelf/files/dl/{name}.pack"
        };
        public static ResourcePackage[] UnprotectedPackages() =>
        [
            Package("gacha_data", "Master"), Package("Gacha_99999", "Android/Gacha/99999"),
            Package("Gacha_300190", "Android/Gacha/300190"),
            Package("Gacha_30019_extra", "Android/Gacha/30019"),
            Package("gacha_30019", "Android/Gacha/30019")
        ];
        public void Snapshot(IEnumerable<ResourcePackage> values)
        {
            var packages = values.ToArray();
            File.WriteAllText(Path.Combine(Root, "snapshot.json"), JsonSerializer.Serialize(new
            {
                format_version = 1, archive_sha256 = new string('a', 64),
                counts = new { manifest_entries = packages.Length, archive_pack_entries = packages.Length,
                    verified_packages = packages.Length, missing_packages = 0, unmatched_packages = 0 }, packages
            }));
        }
        public void Overrides(IEnumerable<ResourcePackage> basis)
        {
            var packages = basis.Select(package => Package(package.FileName, package.FilePath, "2")).ToArray();
            Directory.CreateDirectory(Path.Combine(Root, "overrides"));
            foreach (var package in packages) File.WriteAllBytes(Path.Combine(Root, "overrides", package.StoragePath), [1]);
            File.WriteAllText(Path.Combine(Root, "overrides.json"), JsonSerializer.Serialize(new { format_version = 1, packages }));
            hasOverrides = true;
        }
        public void GachaUi()
        {
            var packages = LaunchGachaUiRelease.PoolIds.Select(id => new ResourcePackage
            {
                FileName = $"Gacha_{id}", FilePath = $"Android/Gacha/{id}", PackageVersion = "60000",
                PackageType = "1", PackageId = "0", FileSize = 1,
                FileHash = Convert.ToHexString(SHA512.HashData(new byte[] { 1 })).ToLowerInvariant(),
                StoragePath = $"Gacha/{id}/Gacha_{id}.pack", RemotePath = $"Android/Gacha/{id}/Gacha_{id}_60000.pack"
            }).ToArray();
            foreach (var package in packages)
            {
                var path = Path.Combine(Root, package.StoragePath);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllBytes(path, [1]);
            }
            var pathToManifest = Path.Combine(Root, "ui.json");
            File.WriteAllText(pathToManifest, JsonSerializer.Serialize(new
            {
                format_version = 1, scope = "bounded_offline_eight_gacha_ui_bundle_builder",
                provenance = "local_chinese_synthetic_not_official_art", resources = packages
            }));
            uiDigest = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(pathToManifest)));
        }
        public ResourceCatalog Catalog(bool configured = true, bool withGachaUi = false,
            bool missingPath = false, bool missingDigest = false)
        {
            var catalog = new ResourceCatalog(new Host(Root), Options.Create(new ResourceCatalogOptions
            {
                ContentRoot = Root, SnapshotPath = Path.Combine(Root, "snapshot.json"), RequireSnapshot = true,
                AllowMissingPackages = true,
                ApkGachaSeedManifestPath = configured && !missingPath ? Manifest : string.Empty,
                ApkGachaSeedManifestSha256 = configured && !missingDigest ? Digest : string.Empty,
                OverrideContentRoot = hasOverrides ? Path.Combine(Root, "overrides") : string.Empty,
                OverrideSnapshotPath = hasOverrides ? Path.Combine(Root, "overrides.json") : string.Empty,
                GachaUiEnabled = withGachaUi, GachaUiManifestPath = Path.Combine(Root, "ui.json"),
                GachaUiManifestSha256 = uiDigest
            }), NullLogger<ResourceCatalog>.Instance);
            catalog.Initialize();
            return catalog;
        }
        public void Dispose() => Directory.Delete(Root, true);
    }

    private sealed class Host(string root) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = Environments.Development;
        public string ApplicationName { get; set; } = "LostFlag.Server.Tests";
        public string ContentRootPath { get; set; } = root;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
