using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using LostFlag.Server.Configuration;
using LostFlag.Server.Application;
using LostFlag.Server.Resources;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class ResourceCatalogValidationTests
{
    [Fact]
    public void InitializeLoadsSnapshotWhenConfiguredExpectationsMatch()
    {
        using var fixture = new ResourceCatalogFixture();
        fixture.WriteSnapshot();

        var catalog = fixture.CreateCatalog(
            expectedArchiveSha256: fixture.ArchiveSha256.ToUpperInvariant(),
            expectedAvailablePackages: 1,
            verifyContentHashes: true);

        catalog.Initialize();

        Assert.True(catalog.SnapshotLoaded);
        Assert.True(catalog.ContentHashesVerified);
        Assert.Equal(fixture.ArchiveSha256, catalog.ArchiveSha256);
        Assert.Equal(1, catalog.AvailablePackageCount);
    }

    [Theory]
    [InlineData(PackageDefect.Missing, false, "missing or has an unexpected length")]
    [InlineData(PackageDefect.LengthMismatch, false, "missing or has an unexpected length")]
    [InlineData(PackageDefect.HashMismatch, true, "unexpected SHA-512")]
    public void InitializeRejectsDefectiveNonVoicePackage(
        PackageDefect defect,
        bool verifyContentHashes,
        string expectedFailure)
    {
        using var fixture = new ResourceCatalogFixture();
        fixture.WriteSnapshot();
        fixture.ApplyCatalogPackageDefect(defect);
        var catalog = fixture.CreateCatalog(verifyContentHashes: verifyContentHashes);

        var exception = Assert.Throws<InvalidOperationException>(catalog.Initialize);

        Assert.Contains(expectedFailure, exception.Message);
    }

    [Theory]
    [InlineData(PackageDefect.Missing, false)]
    [InlineData(PackageDefect.LengthMismatch, false)]
    [InlineData(PackageDefect.HashMismatch, true)]
    public void InitializeExcludesDefectiveOptionalUnitVoicePackage(
        PackageDefect defect,
        bool verifyContentHashes)
    {
        using var fixture = new ResourceCatalogFixture();
        fixture.WriteSnapshotWithOptionalUnitVoicePackage(defect);
        var catalog = fixture.CreateCatalog(
            expectedAvailablePackages: 2,
            verifyContentHashes: verifyContentHashes);

        catalog.Initialize();

        Assert.True(catalog.SnapshotLoaded);
        Assert.Equal(1, catalog.AvailablePackageCount);
        Assert.Equal(1, catalog.SkippedOptionalPackageCount);
        Assert.False(catalog.TryGetStaticFile(fixture.OptionalUnitVoiceRemotePath, out _));
        Assert.False(catalog.IsSourcePackageAvailable(fixture.OptionalUnitVoiceRemotePath));
    }

    [Theory]
    [InlineData(OptionalUnitVoiceDescriptorDefect.Hash)]
    [InlineData(OptionalUnitVoiceDescriptorDefect.Size)]
    [InlineData(OptionalUnitVoiceDescriptorDefect.Version)]
    public void InitializeSkipsMalformedOptionalBaseAndAllowsLaterValidVoiceCollision(
        OptionalUnitVoiceDescriptorDefect defect)
    {
        using var fixture = new ResourceCatalogFixture();
        fixture.WriteSnapshotWithMalformedOptionalUnitVoiceAndValidLaterCollision(defect);
        var catalog = fixture.CreateCatalog(
            expectedAvailablePackages: 3,
            verifyContentHashes: true);

        catalog.Initialize();

        Assert.Equal(2, catalog.AvailablePackageCount);
        Assert.Equal(1, catalog.SkippedOptionalPackageCount);
        Assert.Equal(3, catalog.AvailablePackageCount + catalog.SkippedOptionalPackageCount);
        Assert.Single(catalog.GetAvailablePackages(), package =>
            package.FileName == fixture.OptionalUnitVoicePackageName);
        Assert.True(catalog.TryGetStaticFile(fixture.OptionalUnitVoiceRemotePath, out _));
        Assert.True(catalog.IsSourcePackageAvailable(fixture.OptionalUnitVoiceRemotePath));
        Assert.True(catalog.TryGetStaticFile("Android/Test/catalog-test_1.pack", out var core));
        Assert.Equal("catalog-test", core.Package.FileName);
    }

    [Fact]
    public void MissingOptionalVoiceDuplicateBeforeValidSiblingKeepsBaseCountAndSourceAvailability()
    {
        using var fixture = new ResourceCatalogFixture();
        fixture.WriteSnapshotWithMissingOptionalUnitVoiceAndValidLaterCollision();
        var catalog = fixture.CreateCatalog(
            expectedAvailablePackages: 3,
            verifyContentHashes: true);

        catalog.Initialize();

        Assert.Equal(2, catalog.AvailablePackageCount);
        Assert.Equal(1, catalog.SkippedOptionalPackageCount);
        Assert.Equal(3, catalog.AvailablePackageCount + catalog.SkippedOptionalPackageCount);
        Assert.Single(catalog.GetAvailablePackages(), package =>
            package.FileName == fixture.OptionalUnitVoicePackageName);
        Assert.True(catalog.IsSourcePackageAvailable(fixture.OptionalUnitVoiceRemotePath));
        Assert.True(catalog.TryGetStaticFile(fixture.OptionalUnitVoiceRemotePath, out _));
    }

    [Theory]
    [InlineData(OptionalUnitVoiceDescriptorDefect.Hash)]
    [InlineData(OptionalUnitVoiceDescriptorDefect.Size)]
    [InlineData(OptionalUnitVoiceDescriptorDefect.Version)]
    public void InitializeRejectsMalformedRequiredPackageDescriptor(
        OptionalUnitVoiceDescriptorDefect defect)
    {
        using var fixture = new ResourceCatalogFixture();
        fixture.WriteSnapshot();
        fixture.ApplyCatalogPackageDescriptorDefect(defect);
        var catalog = fixture.CreateCatalog();

        var exception = Assert.Throws<InvalidOperationException>(catalog.Initialize);

        Assert.Contains("Invalid package 'catalog-test'", exception.Message);
    }

    [Fact]
    public void InitializeRejectsSnapshotWithMismatchedExpectedArchiveSha256()
    {
        using var fixture = new ResourceCatalogFixture();
        fixture.WriteSnapshot();
        var catalog = fixture.CreateCatalog(
            expectedArchiveSha256: new string('c', 64));

        var exception = Assert.Throws<InvalidOperationException>(catalog.Initialize);

        Assert.Contains("does not match the configured expectation", exception.Message);
    }

    [Fact]
    public void InitializeRejectsSnapshotWithMismatchedExpectedAvailablePackages()
    {
        using var fixture = new ResourceCatalogFixture();
        fixture.WriteSnapshot();
        var catalog = fixture.CreateCatalog(expectedAvailablePackages: 2);

        var exception = Assert.Throws<InvalidOperationException>(catalog.Initialize);

        Assert.Contains("declares 1 packages, but 2 are expected", exception.Message);
    }

    [Fact]
    public void InitializeRejectsSnapshotWithoutCounts()
    {
        using var fixture = new ResourceCatalogFixture();
        fixture.WriteSnapshot(includeCounts: false);
        var catalog = fixture.CreateCatalog();

        var exception = Assert.Throws<InvalidOperationException>(catalog.Initialize);

        Assert.Contains("must include a counts object", exception.Message);
    }

    [Fact]
    public void InitializeRejectsSnapshotWithoutPackages()
    {
        using var fixture = new ResourceCatalogFixture();
        fixture.WriteSnapshot(includePackages: false);
        var catalog = fixture.CreateCatalog();

        var exception = Assert.Throws<InvalidOperationException>(catalog.Initialize);

        Assert.Contains("must include a packages array", exception.Message);
    }

    [Fact]
    public void InitializeRejectsStoragePathCollidingWithEarlierRemotePath()
    {
        using var fixture = new ResourceCatalogFixture();
        fixture.WriteSnapshotWithAliasCollision(storagePathCollidesWithEarlierRemotePath: true);
        var catalog = fixture.CreateCatalog();

        var exception = Assert.Throws<InvalidOperationException>(catalog.Initialize);

        Assert.Contains("Duplicate", exception.Message);
    }

    [Fact]
    public void InitializeRejectsRemotePathCollidingWithEarlierStoragePath()
    {
        using var fixture = new ResourceCatalogFixture();
        fixture.WriteSnapshotWithAliasCollision(storagePathCollidesWithEarlierRemotePath: false);
        var catalog = fixture.CreateCatalog();

        var exception = Assert.Throws<InvalidOperationException>(catalog.Initialize);

        Assert.Contains("Duplicate", exception.Message);
    }

    [Fact]
    public void InitializeAllowsMissingSnapshotForDevelopment()
    {
        using var fixture = new ResourceCatalogFixture();
        var catalog = fixture.CreateCatalog(requireSnapshot: false);

        catalog.Initialize();

        Assert.False(catalog.SnapshotLoaded);
        Assert.Empty(catalog.GetAvailablePackages());
        Assert.Equal(string.Empty, catalog.ArchiveSha256);
    }

    [Fact]
    public void InitializeReplacesExistingPackageWithVerifiedHigherVersionOverride()
    {
        using var fixture = new ResourceCatalogFixture();
        fixture.WriteSnapshot();
        fixture.WriteOverrideSnapshot();
        var catalog = fixture.CreateCatalog(useOverride: true);

        catalog.Initialize();

        var package = Assert.Single(catalog.GetAvailablePackages());
        Assert.Equal(
            package.FileName,
            Assert.Single(catalog.GetAvailableOverridePackages()).FileName);
        Assert.True(catalog.OverrideSnapshotLoaded);
        Assert.Equal(1, catalog.OverridePackageCount);
        Assert.Equal("2", package.PackageVersion);
        Assert.True(catalog.TryGetStaticFile(
            "Android/Test/catalog-test_2.pack",
            out var resource));
        Assert.Equal(fixture.OverridePackagePath, resource.AbsolutePath);
        Assert.False(catalog.TryGetStaticFile("Android/Test/catalog-test_1.pack", out _));
    }

    [Theory]
    [InlineData(PackageDefect.Missing)]
    [InlineData(PackageDefect.LengthMismatch)]
    [InlineData(PackageDefect.HashMismatch)]
    public void DefectiveOptionalUnitVoiceOverrideKeepsValidBasePackage(PackageDefect defect)
    {
        using var fixture = new ResourceCatalogFixture();
        fixture.WriteSnapshot(includeOptionalUnitVoicePackage: true);
        fixture.WriteOptionalUnitVoiceOverrideSnapshot(defect);
        var catalog = fixture.CreateCatalog(
            expectedAvailablePackages: 2,
            verifyContentHashes: true,
            useOverride: true);

        catalog.Initialize();

        Assert.Equal(2, catalog.AvailablePackageCount);
        Assert.Equal(0, catalog.SkippedOptionalPackageCount);
        Assert.Equal(0, catalog.OverridePackageCount);
        Assert.Equal(1, catalog.SkippedOptionalOverridePackageCount);
        Assert.Empty(catalog.GetAvailableOverridePackages());
        Assert.True(catalog.TryGetStaticFile(fixture.OptionalUnitVoiceRemotePath, out var resource));
        Assert.StartsWith(
            fixture.ContentRoot,
            resource.AbsolutePath,
            StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(OptionalUnitVoiceDescriptorDefect.Hash)]
    [InlineData(OptionalUnitVoiceDescriptorDefect.Size)]
    [InlineData(OptionalUnitVoiceDescriptorDefect.Version)]
    public void MalformedOptionalUnitVoiceOverrideKeepsValidBasePackage(
        OptionalUnitVoiceDescriptorDefect defect)
    {
        using var fixture = new ResourceCatalogFixture();
        fixture.WriteSnapshot(includeOptionalUnitVoicePackage: true);
        fixture.WriteOptionalUnitVoiceOverrideSnapshot();
        fixture.ApplyOptionalUnitVoiceOverrideDescriptorDefect(defect);
        var catalog = fixture.CreateCatalog(
            expectedAvailablePackages: 2,
            verifyContentHashes: true,
            useOverride: true);

        catalog.Initialize();

        Assert.Equal(2, catalog.AvailablePackageCount);
        Assert.Equal(0, catalog.SkippedOptionalPackageCount);
        Assert.Equal(0, catalog.OverridePackageCount);
        Assert.Equal(1, catalog.SkippedOptionalOverridePackageCount);
        Assert.Equal(
            1,
            catalog.OverridePackageCount + catalog.SkippedOptionalOverridePackageCount);
        Assert.True(catalog.IsSourcePackageAvailable(fixture.OptionalUnitVoiceRemotePath));
        Assert.True(catalog.TryGetStaticFile(fixture.OptionalUnitVoiceRemotePath, out _));
        Assert.False(catalog.TryGetStaticFile(fixture.OptionalUnitVoiceOverrideRemotePath, out _));
    }

    [Theory]
    [InlineData(OptionalUnitVoiceDescriptorDefect.Hash)]
    [InlineData(OptionalUnitVoiceDescriptorDefect.Size)]
    [InlineData(OptionalUnitVoiceDescriptorDefect.Version)]
    public void MalformedOptionalBaseAndOverrideDoNotPublishVoiceOrBlockCorePackage(
        OptionalUnitVoiceDescriptorDefect defect)
    {
        using var fixture = new ResourceCatalogFixture();
        fixture.WriteSnapshot(includeOptionalUnitVoicePackage: true);
        fixture.ApplyOptionalUnitVoiceBaseDescriptorDefect(defect);
        fixture.WriteOptionalUnitVoiceOverrideSnapshot();
        fixture.ApplyOptionalUnitVoiceOverrideDescriptorDefect(defect);
        var catalog = fixture.CreateCatalog(
            expectedAvailablePackages: 2,
            verifyContentHashes: true,
            useOverride: true);

        catalog.Initialize();

        Assert.Equal(1, catalog.AvailablePackageCount);
        Assert.Equal(1, catalog.SkippedOptionalPackageCount);
        Assert.Equal(2, catalog.AvailablePackageCount + catalog.SkippedOptionalPackageCount);
        Assert.Equal(0, catalog.OverridePackageCount);
        Assert.Equal(1, catalog.SkippedOptionalOverridePackageCount);
        Assert.Equal(
            1,
            catalog.OverridePackageCount + catalog.SkippedOptionalOverridePackageCount);
        Assert.False(catalog.IsSourcePackageAvailable(fixture.OptionalUnitVoiceRemotePath));
        Assert.False(catalog.TryGetStaticFile(fixture.OptionalUnitVoiceRemotePath, out _));
        Assert.True(catalog.TryGetStaticFile("Android/Test/catalog-test_1.pack", out var core));
        Assert.Equal("catalog-test", core.Package.FileName);
    }

    [Fact]
    public void ValidOptionalUnitVoiceOverrideCanReplaceMissingBasePackage()
    {
        using var fixture = new ResourceCatalogFixture();
        fixture.WriteSnapshotWithOptionalUnitVoicePackage(PackageDefect.Missing);
        fixture.WriteOptionalUnitVoiceOverrideSnapshot();
        var catalog = fixture.CreateCatalog(
            expectedAvailablePackages: 2,
            verifyContentHashes: true,
            useOverride: true);

        catalog.Initialize();

        Assert.Equal(2, catalog.AvailablePackageCount);
        Assert.Equal(0, catalog.SkippedOptionalPackageCount);
        Assert.Equal(1, catalog.OverridePackageCount);
        Assert.Equal(0, catalog.SkippedOptionalOverridePackageCount);
        Assert.True(catalog.TryGetStaticFile(
            fixture.OptionalUnitVoiceOverrideRemotePath,
            out var resource));
        Assert.StartsWith(
            fixture.OverrideContentRoot,
            resource.AbsolutePath,
            StringComparison.OrdinalIgnoreCase);
        Assert.False(catalog.TryGetStaticFile(fixture.OptionalUnitVoiceRemotePath, out _));
        Assert.True(catalog.IsSourcePackageAvailable(fixture.OptionalUnitVoiceRemotePath));
    }

    [Fact]
    public async Task PublicBetaReleaseRemainsReadyWhenOptionalVoiceOverrideIsSkipped()
    {
        using var fixture = new ResourceCatalogFixture();
        fixture.WriteSnapshot(includeOptionalUnitVoicePackage: true);
        fixture.WriteOptionalUnitVoiceOverrideSnapshot(PackageDefect.Missing);
        fixture.WriteReleaseManifest(resourceOverridePackageCount: 1);
        var catalog = fixture.CreateCatalog(
            expectedAvailablePackages: 2,
            verifyContentHashes: true,
            useOverride: true);
        catalog.Initialize();
        var publicBeta = Options.Create(new PublicBetaOptions
        {
            Enabled = true,
            ReleaseManifestPath = fixture.ReleaseManifestPath,
            ProductVersion = "1.0.0",
            ClientVersion = "7.4.0",
            ResourceVersion = "1",
            TranslationRevision = "lf-test-translation",
            RequireResourceSnapshot = true
        });
        var manifest = new ReleaseManifestService(
            new TestHostEnvironment { ContentRootPath = fixture.Root },
            publicBeta);
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Storage:Provider"] = "InMemory"
            })
            .Build();
        var registry = new ReleaseVersionRegistry(configuration, manifest);
        await registry.InitializeAsync(CancellationToken.None);

        Assert.True(manifest.IsReady(publicBeta.Value, catalog, registry));
    }

    [Fact]
    public void RepositoryTutorial091OverrideResolvesToThe28907Payload()
    {
        var projectRoot = FindProjectRoot();
        var localizedRoot = Path.Combine(
            projectRoot,
            "src",
            "LostFlag.Server",
            "Content",
            "localized-resources",
            "zh-Hans",
            "lf-p9e-zh-Hans-v1");
        var overrideManifest = JsonNode.Parse(File.ReadAllText(
            Path.Combine(localizedRoot, "resource-overrides.json")))!
            .AsObject();
        var target = overrideManifest["packages"]!
            .AsArray()
            .Select(node => node!.AsObject())
            .Single(package =>
                package["file_name"]!.GetValue<string>() == "Panel_Tutorial_091");

        using var fixture = new ResourceCatalogFixture();
        fixture.WriteSnapshotForOverride(target);
        fixture.WriteFilteredOverrideSnapshot(target);
        var catalog = fixture.CreateCatalog(
            useOverride: true,
            overrideContentRoot: localizedRoot);

        catalog.Initialize();

        var package = Assert.Single(catalog.GetAvailablePackages());
        Assert.Equal("Panel_Tutorial_091", package.FileName);
        Assert.Equal("28907", package.PackageVersion);
        Assert.Equal(
            "Android/Panel/Tutorial/091/Panel_Tutorial_091_28907.pack",
            package.RemotePath);
        Assert.True(catalog.TryGetStaticFile(package.RemotePath, out var resource));
        Assert.Equal(
            Path.GetFullPath(Path.Combine(
                localizedRoot,
                "Panel",
                "Tutorial",
                "091",
                "Panel_Tutorial_091_28907.pack")),
            resource.AbsolutePath);
    }

    [Fact]
    public void InitializeRejectsOverrideThatDoesNotIncreasePackageVersion()
    {
        using var fixture = new ResourceCatalogFixture();
        fixture.WriteSnapshot();
        fixture.WriteOverrideSnapshot(packageVersion: "1");
        var catalog = fixture.CreateCatalog(useOverride: true);

        var exception = Assert.Throws<InvalidOperationException>(catalog.Initialize);

        Assert.Contains("increase its version", exception.Message);
    }

    [Fact]
    public void PublicBetaResourceDiffNeverFallsBackToTheBaseCatalog()
    {
        using var fixture = new ResourceCatalogFixture();
        fixture.WriteSnapshot(includeUnmodifiedBasePackage: true);
        fixture.WriteOverrideSnapshot();
        var catalog = fixture.CreateCatalog(useOverride: true);
        catalog.Initialize();

        var publicBeta = Options.Create(new PublicBetaOptions
        {
            Enabled = true,
            ResourceVersion = "1",
            ReleaseManifestPath = Path.Combine(fixture.Root, "missing-release.json")
        });
        var releaseManifest = new ReleaseManifestService(
            new TestHostEnvironment { ContentRootPath = fixture.Root },
            publicBeta);
        var service = new ResourcePackageService(
            catalog,
            Options.Create(new ResourceCatalogOptions()),
            publicBeta,
            releaseManifest,
            NullLogger<ResourcePackageService>.Instance);
        var request = new JsonObject
        {
            ["package_type_ids"] = new JsonArray
            {
                new JsonObject { ["type"] = "1" }
            },
            ["package_versions"] = new JsonObject()
        };

        var missingPackages = service.BuildResponse(request)["packages"]!.AsArray();
        var missingPackage = Assert.Single(missingPackages)!.AsObject();
        Assert.Equal("catalog-test", missingPackage["file_name"]!.GetValue<string>());
        Assert.Equal("2", missingPackage["package_version"]!.GetValue<string>());

        request["package_versions"] = new JsonObject
        {
            ["catalog-test"] = new JsonObject
            {
                ["package_version"] = "2",
                ["file_hash"] = fixture.OverridePackageHash
            }
        };
        Assert.Empty(service.BuildResponse(request)["packages"]!.AsArray());

        request["package_versions"] = new JsonObject
        {
            ["catalog-test"] = new JsonObject
            {
                ["package_version"] = "2",
                ["file_hash"] = new string('0', fixture.OverridePackageHash.Length)
            }
        };
        Assert.Single(service.BuildResponse(request)["packages"]!.AsArray());

        // The verified 7.4.0 client reports scalar package versions. Preserve
        // that native shape while using hashes when a newer client supplies one.
        request["package_versions"] = new JsonObject { ["catalog-test"] = "2" };
        Assert.Empty(service.BuildResponse(request)["packages"]!.AsArray());
    }

    private sealed class ResourceCatalogFixture : IDisposable
    {
        private static readonly byte[] PackageBytes = Encoding.UTF8.GetBytes("catalog-test-pack");
        private static readonly byte[] OptionalUnitVoicePackageBytes =
            Encoding.UTF8.GetBytes("optional-unit-voice-pack");
        private const string OptionalUnitVoiceFileName = "Sound_Voice_0000801";
        private const string OptionalUnitVoiceFilePath = "Android/Sound/Voice/0000801";
        private const string OptionalUnitVoiceStoragePath =
            "opaque/Sound_Voice_0000801.pack";

        public ResourceCatalogFixture()
        {
            Root = Path.Combine(
                Path.GetTempPath(),
                "lost-flag-catalog-tests",
                Guid.NewGuid().ToString("N"));
            ContentRoot = Path.Combine(Root, "content");
            SnapshotPath = Path.Combine(Root, "resource-snapshot.json");
            OverrideContentRoot = Path.Combine(Root, "override-content");
            OverrideSnapshotPath = Path.Combine(Root, "resource-overrides.json");
            ReleaseManifestPath = Path.Combine(Root, "release-manifest.json");
            ArchiveSha256 = new string('a', 64);
            Directory.CreateDirectory(ContentRoot);
            Directory.CreateDirectory(OverrideContentRoot);
            Directory.CreateDirectory(Path.Combine(ContentRoot, "opaque"));
            File.WriteAllBytes(
                Path.Combine(ContentRoot, "opaque", "catalog-test.pack"),
                PackageBytes);
        }

        public string Root { get; }

        public string ContentRoot { get; }

        public string SnapshotPath { get; }

        public string OverrideContentRoot { get; }

        public string OverrideSnapshotPath { get; }

        public string ReleaseManifestPath { get; }

        public string OverridePackagePath =>
            Path.Combine(OverrideContentRoot, "catalog-test.pack");

        public string OverridePackageHash { get; private set; } = string.Empty;

        public string ArchiveSha256 { get; }

        public string OptionalUnitVoiceRemotePath =>
            $"{OptionalUnitVoiceFilePath}/{OptionalUnitVoiceFileName}_1.pack";

        public string OptionalUnitVoicePackageName => OptionalUnitVoiceFileName;

        public string OptionalUnitVoiceOverrideRemotePath =>
            $"{OptionalUnitVoiceFilePath}/{OptionalUnitVoiceFileName}_2.pack";

        public ResourceCatalog CreateCatalog(
            string expectedArchiveSha256 = "",
            int expectedAvailablePackages = -1,
            bool requireSnapshot = true,
            bool verifyContentHashes = false,
            bool useOverride = false,
            string? overrideContentRoot = null)
        {
            var environment = new TestHostEnvironment
            {
                ContentRootPath = Root
            };
            var options = Options.Create(
                new ResourceCatalogOptions
                {
                    ContentRoot = ContentRoot,
                    SnapshotPath = SnapshotPath,
                    OverrideContentRoot = useOverride
                        ? overrideContentRoot ?? OverrideContentRoot
                        : string.Empty,
                    OverrideSnapshotPath = useOverride ? OverrideSnapshotPath : string.Empty,
                    RequireSnapshot = requireSnapshot,
                    ExpectedArchiveSha256 = expectedArchiveSha256,
                    ExpectedAvailablePackages = expectedAvailablePackages,
                    VerifyContentHashes = verifyContentHashes
                });

            return new ResourceCatalog(
                environment,
                options,
                NullLogger<ResourceCatalog>.Instance);
        }

        public void WriteOverrideSnapshot(string packageVersion = "2")
        {
            var bytes = Encoding.UTF8.GetBytes("localized-catalog-test-pack");
            OverridePackageHash = Convert.ToHexString(SHA512.HashData(bytes))
                .ToLowerInvariant();
            File.WriteAllBytes(OverridePackagePath, bytes);
            File.WriteAllText(
                OverrideSnapshotPath,
                new JsonObject
                {
                    ["format_version"] = 1,
                    ["packages"] = new JsonArray
                    {
                        new JsonObject
                        {
                            ["file_name"] = "catalog-test",
                            ["package_version"] = packageVersion,
                            ["file_path"] = "Android/Test",
                            ["file_hash"] = OverridePackageHash,
                            ["file_size"] = bytes.Length,
                            ["package_type"] = "1",
                            ["package_id"] = "0",
                            ["remote_path"] =
                                $"Android/Test/catalog-test_{packageVersion}.pack",
                            ["storage_path"] = "catalog-test.pack"
                        }
                    }
                }.ToJsonString());
        }

        public void WriteOptionalUnitVoiceOverrideSnapshot(PackageDefect? defect = null)
        {
            const string storagePath = "optional-unit-voice.pack";
            var bytes = Encoding.UTF8.GetBytes("localized-optional-unit-voice-pack");
            var absolutePath = Path.Combine(OverrideContentRoot, storagePath);
            File.WriteAllBytes(absolutePath, bytes);
            File.WriteAllText(
                OverrideSnapshotPath,
                new JsonObject
                {
                    ["format_version"] = 1,
                    ["packages"] = new JsonArray
                    {
                        CreatePackage(
                            OptionalUnitVoiceFileName,
                            OptionalUnitVoiceFilePath,
                            OptionalUnitVoiceOverrideRemotePath,
                            storagePath,
                            bytes,
                            packageVersion: "2")
                    }
                }.ToJsonString());

            if (defect is not null)
            {
                ApplyPackageDefect(absolutePath, bytes, defect.Value, pathIsAbsolute: true);
            }
        }

        public void WriteReleaseManifest(int resourceOverridePackageCount)
        {
            File.WriteAllText(
                ReleaseManifestPath,
                new JsonObject
                {
                    ["release_id"] = "lf-test-optional-unit-voice",
                    ["product_version"] = "1.0.0",
                    ["server_contract"] = "lf-test-contract",
                    ["client_version"] = "7.4.0",
                    ["client_revision"] = "lf-test-client",
                    ["master_revision"] = "lf-test-master",
                    ["resource_version"] = "1",
                    ["resource_revision"] = "lf-test-resource",
                    ["translation_revision"] = "lf-test-translation",
                    ["localization_version"] = "lf-test-translation",
                    ["resource_override_package_count"] = resourceOverridePackageCount,
                    ["activities_version"] = "lf-test-activities",
                    ["generated_at"] = "2026-09-05T00:00:00Z"
                }.ToJsonString());
        }

        public void WriteSnapshotForOverride(JsonObject overridePackage)
        {
            var fileName = overridePackage["file_name"]!.GetValue<string>();
            var overrideVersion = long.Parse(
                overridePackage["package_version"]!.GetValue<string>(),
                System.Globalization.CultureInfo.InvariantCulture);
            var storagePath = $"opaque/{fileName}.pack";
            WritePackage(storagePath, PackageBytes);
            File.WriteAllText(
                SnapshotPath,
                new JsonObject
                {
                    ["format_version"] = 1,
                    ["archive_sha256"] = ArchiveSha256,
                    ["counts"] = new JsonObject
                    {
                        ["manifest_entries"] = 1,
                        ["archive_pack_entries"] = 1,
                        ["verified_packages"] = 1,
                        ["missing_packages"] = 0,
                        ["unmatched_packages"] = 0
                    },
                    ["packages"] = new JsonArray
                    {
                        new JsonObject
                        {
                            ["file_name"] = fileName,
                            ["package_version"] = (overrideVersion - 1).ToString(
                                System.Globalization.CultureInfo.InvariantCulture),
                            ["file_path"] = overridePackage["file_path"]!.DeepClone(),
                            ["file_hash"] = Convert.ToHexString(SHA512.HashData(PackageBytes))
                                .ToLowerInvariant(),
                            ["file_size"] = PackageBytes.Length,
                            ["package_type"] = overridePackage["package_type"]!.DeepClone(),
                            ["package_id"] = overridePackage["package_id"]!.DeepClone(),
                            ["remote_path"] = string.Create(
                                System.Globalization.CultureInfo.InvariantCulture,
                                $"{overridePackage["file_path"]!.GetValue<string>()}/{fileName}_{overrideVersion - 1}.pack"),
                            ["storage_path"] = storagePath,
                            ["archive_member"] =
                                $"jp.aquaplus.utawarelf/files/dl/{storagePath}"
                        }
                    }
                }.ToJsonString());
        }

        public void WriteFilteredOverrideSnapshot(JsonObject overridePackage)
        {
            File.WriteAllText(
                OverrideSnapshotPath,
                new JsonObject
                {
                    ["format_version"] = 1,
                    ["packages"] = new JsonArray(overridePackage.DeepClone())
                }.ToJsonString());
        }

        public void ApplyCatalogPackageDefect(PackageDefect defect)
        {
            ApplyPackageDefect("opaque/catalog-test.pack", PackageBytes, defect);
        }

        public void WriteSnapshotWithOptionalUnitVoicePackage(PackageDefect defect)
        {
            WriteSnapshot(includeOptionalUnitVoicePackage: true);
            ApplyPackageDefect(
                OptionalUnitVoiceStoragePath,
                OptionalUnitVoicePackageBytes,
                defect);
        }

        public void WriteSnapshotWithMalformedOptionalUnitVoiceAndValidLaterCollision(
            OptionalUnitVoiceDescriptorDefect defect)
        {
            WriteSnapshot(includeOptionalUnitVoicePackage: true);
            var snapshot = JsonNode.Parse(File.ReadAllText(SnapshotPath))!.AsObject();
            var packages = snapshot["packages"]!.AsArray();
            var validPackageIndex = packages
                .Select((node, index) => (Package: node!.AsObject(), Index: index))
                .Single(item =>
                    item.Package["file_name"]!.GetValue<string>() == OptionalUnitVoiceFileName)
                .Index;
            var malformedPackage = packages[validPackageIndex]!.DeepClone().AsObject();
            ApplyOptionalUnitVoiceDescriptorDefect(malformedPackage, defect, isOverride: false);
            packages.Insert(validPackageIndex, malformedPackage);
            UpdateSnapshotPackageCounts(snapshot, packages.Count);
            File.WriteAllText(SnapshotPath, snapshot.ToJsonString());
        }

        public void WriteSnapshotWithMissingOptionalUnitVoiceAndValidLaterCollision()
        {
            WriteSnapshot(includeOptionalUnitVoicePackage: true);
            var snapshot = JsonNode.Parse(File.ReadAllText(SnapshotPath))!.AsObject();
            var packages = snapshot["packages"]!.AsArray();
            var validPackageIndex = packages
                .Select((node, index) => (Package: node!.AsObject(), Index: index))
                .Single(item =>
                    item.Package["file_name"]!.GetValue<string>() == OptionalUnitVoiceFileName)
                .Index;
            var missingPackage = packages[validPackageIndex]!.DeepClone().AsObject();
            const string missingStoragePath = "opaque/missing-unit-voice.pack";
            missingPackage["storage_path"] = missingStoragePath;
            missingPackage["archive_member"] =
                $"jp.aquaplus.utawarelf/files/dl/{missingStoragePath}";
            packages.Insert(validPackageIndex, missingPackage);
            UpdateSnapshotPackageCounts(snapshot, packages.Count);
            File.WriteAllText(SnapshotPath, snapshot.ToJsonString());
        }

        public void ApplyCatalogPackageDescriptorDefect(OptionalUnitVoiceDescriptorDefect defect)
        {
            ApplyDescriptorDefect(SnapshotPath, "catalog-test", defect, isOverride: false);
        }

        public void ApplyOptionalUnitVoiceBaseDescriptorDefect(
            OptionalUnitVoiceDescriptorDefect defect)
        {
            ApplyDescriptorDefect(
                SnapshotPath,
                OptionalUnitVoiceFileName,
                defect,
                isOverride: false);
        }

        public void ApplyOptionalUnitVoiceOverrideDescriptorDefect(
            OptionalUnitVoiceDescriptorDefect defect)
        {
            ApplyDescriptorDefect(
                OverrideSnapshotPath,
                OptionalUnitVoiceFileName,
                defect,
                isOverride: true);
        }

        public void WriteSnapshot(
            bool includeCounts = true,
            bool includePackages = true,
            bool includeUnmodifiedBasePackage = false,
            bool includeOptionalUnitVoicePackage = false)
        {
            var packageCount = (includeUnmodifiedBasePackage ? 2 : 1) +
                (includeOptionalUnitVoicePackage ? 1 : 0);
            var snapshot = new JsonObject
            {
                ["format_version"] = 1,
                ["archive_sha256"] = ArchiveSha256
            };

            if (includeCounts)
            {
                snapshot["counts"] = new JsonObject
                {
                    ["manifest_entries"] = packageCount,
                    ["archive_pack_entries"] = packageCount,
                    ["verified_packages"] = packageCount,
                    ["missing_packages"] = 0,
                    ["unmatched_packages"] = 0
                };
            }

            if (includePackages)
            {
                var packages = new JsonArray
                {
                    new JsonObject
                    {
                        ["file_name"] = "catalog-test",
                        ["package_version"] = "1",
                        ["file_path"] = "Android/Test",
                        ["file_hash"] = Convert.ToHexString(SHA512.HashData(PackageBytes))
                            .ToLowerInvariant(),
                        ["file_size"] = PackageBytes.Length,
                        ["package_type"] = "1",
                        ["package_id"] = "0",
                        ["remote_path"] = "Android/Test/catalog-test_1.pack",
                        ["storage_path"] = "opaque/catalog-test.pack",
                        ["archive_member"] =
                            "jp.aquaplus.utawarelf/files/dl/opaque/catalog-test.pack"
                    }
                };
                if (includeUnmodifiedBasePackage)
                {
                    var baseOnlyBytes = Encoding.UTF8.GetBytes("base-only-pack");
                    WritePackage("opaque/base-only.pack", baseOnlyBytes);
                    packages.Add(new JsonObject
                    {
                        ["file_name"] = "base-only",
                        ["package_version"] = "1",
                        ["file_path"] = "Android/Base",
                        ["file_hash"] = Convert.ToHexString(SHA512.HashData(baseOnlyBytes))
                            .ToLowerInvariant(),
                        ["file_size"] = baseOnlyBytes.Length,
                        ["package_type"] = "1",
                        ["package_id"] = "0",
                        ["remote_path"] = "Android/Base/base-only_1.pack",
                        ["storage_path"] = "opaque/base-only.pack",
                        ["archive_member"] =
                            "jp.aquaplus.utawarelf/files/dl/opaque/base-only.pack"
                    });
                }

                if (includeOptionalUnitVoicePackage)
                {
                    WritePackage(
                        OptionalUnitVoiceStoragePath,
                        OptionalUnitVoicePackageBytes);
                    packages.Add(CreatePackage(
                        OptionalUnitVoiceFileName,
                        OptionalUnitVoiceFilePath,
                        OptionalUnitVoiceRemotePath,
                        OptionalUnitVoiceStoragePath,
                        OptionalUnitVoicePackageBytes));
                }

                snapshot["packages"] = packages;
            }

            File.WriteAllText(SnapshotPath, snapshot.ToJsonString());
        }

        public void WriteSnapshotWithAliasCollision(bool storagePathCollidesWithEarlierRemotePath)
        {
            var secondPackageBytes = Encoding.UTF8.GetBytes("catalog-test-pack-two");
            var firstFileName = "catalog-test";
            var firstFilePath = storagePathCollidesWithEarlierRemotePath
                ? "Android/Test"
                : "opaque";
            var firstRemotePath = $"{firstFilePath}/{firstFileName}_1.pack";
            var firstStoragePath = storagePathCollidesWithEarlierRemotePath
                ? "opaque/catalog-test.pack"
                : "opaque/catalog-test-two_1.pack";
            var secondFileName = "catalog-test-two";
            var secondFilePath = storagePathCollidesWithEarlierRemotePath
                ? "Android/Test"
                : "opaque";
            var secondRemotePath = $"{secondFilePath}/{secondFileName}_1.pack";
            var secondStoragePath = storagePathCollidesWithEarlierRemotePath
                ? firstRemotePath
                : "opaque/catalog-test-two.pack";

            WritePackage(firstStoragePath, PackageBytes);
            WritePackage(secondStoragePath, secondPackageBytes);

            File.WriteAllText(
                SnapshotPath,
                new JsonObject
                {
                    ["format_version"] = 1,
                    ["archive_sha256"] = ArchiveSha256,
                    ["counts"] = new JsonObject
                    {
                        ["manifest_entries"] = 2,
                        ["archive_pack_entries"] = 2,
                        ["verified_packages"] = 2,
                        ["missing_packages"] = 0,
                        ["unmatched_packages"] = 0
                    },
                    ["packages"] = new JsonArray
                    {
                        CreatePackage(
                            firstFileName,
                            firstFilePath,
                            firstRemotePath,
                            firstStoragePath,
                            PackageBytes),
                        CreatePackage(
                            secondFileName,
                            secondFilePath,
                            secondRemotePath,
                            secondStoragePath,
                            secondPackageBytes)
                    }
                }.ToJsonString());
        }

        private static void ApplyDescriptorDefect(
            string snapshotPath,
            string fileName,
            OptionalUnitVoiceDescriptorDefect defect,
            bool isOverride)
        {
            var snapshot = JsonNode.Parse(File.ReadAllText(snapshotPath))!.AsObject();
            var package = snapshot["packages"]!
                .AsArray()
                .Select(node => node!.AsObject())
                .Single(item => item["file_name"]!.GetValue<string>() == fileName);
            ApplyOptionalUnitVoiceDescriptorDefect(package, defect, isOverride);
            File.WriteAllText(snapshotPath, snapshot.ToJsonString());
        }

        private static void ApplyOptionalUnitVoiceDescriptorDefect(
            JsonObject package,
            OptionalUnitVoiceDescriptorDefect defect,
            bool isOverride)
        {
            switch (defect)
            {
                case OptionalUnitVoiceDescriptorDefect.Hash:
                    package["file_hash"] = new string('x', 128);
                    break;
                case OptionalUnitVoiceDescriptorDefect.Size:
                    package["file_size"] = 0;
                    break;
                case OptionalUnitVoiceDescriptorDefect.Version:
                    package["package_version"] = isOverride ? "1" : "invalid";
                    if (isOverride)
                    {
                        package["remote_path"] =
                            $"{package["file_path"]!.GetValue<string>()}/" +
                            $"{package["file_name"]!.GetValue<string>()}_1.pack";
                    }

                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(defect), defect, null);
            }
        }

        private static void UpdateSnapshotPackageCounts(JsonObject snapshot, int packageCount)
        {
            var counts = snapshot["counts"]!.AsObject();
            counts["manifest_entries"] = packageCount;
            counts["archive_pack_entries"] = packageCount;
            counts["verified_packages"] = packageCount;
            counts["missing_packages"] = 0;
            counts["unmatched_packages"] = 0;
        }

        private void WritePackage(string storagePath, byte[] packageBytes)
        {
            var absolutePath = Path.Combine(
                ContentRoot,
                storagePath.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(absolutePath)!);
            File.WriteAllBytes(absolutePath, packageBytes);
        }

        private void ApplyPackageDefect(
            string storagePath,
            byte[] packageBytes,
            PackageDefect defect,
            bool pathIsAbsolute = false)
        {
            var absolutePath = pathIsAbsolute
                ? storagePath
                : Path.Combine(
                    ContentRoot,
                    storagePath.Replace('/', Path.DirectorySeparatorChar));

            switch (defect)
            {
                case PackageDefect.Missing:
                    File.Delete(absolutePath);
                    break;
                case PackageDefect.LengthMismatch:
                    File.WriteAllBytes(absolutePath, packageBytes[..^1]);
                    break;
                case PackageDefect.HashMismatch:
                    var tampered = packageBytes.ToArray();
                    tampered[0] ^= 0xff;
                    File.WriteAllBytes(absolutePath, tampered);
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(defect), defect, null);
            }
        }

        private static JsonObject CreatePackage(
            string fileName,
            string filePath,
            string remotePath,
            string storagePath,
            byte[] packageBytes,
            string packageVersion = "1")
        {
            return new JsonObject
            {
                ["file_name"] = fileName,
                ["package_version"] = packageVersion,
                ["file_path"] = filePath,
                ["file_hash"] = Convert.ToHexString(SHA512.HashData(packageBytes))
                    .ToLowerInvariant(),
                ["file_size"] = packageBytes.Length,
                ["package_type"] = "1",
                ["package_id"] = "0",
                ["remote_path"] = remotePath,
                ["storage_path"] = storagePath,
                ["archive_member"] =
                    $"jp.aquaplus.utawarelf/files/dl/{storagePath}"
            };
        }

        public void Dispose()
        {
            if (Directory.Exists(Root))
            {
                Directory.Delete(Root, recursive: true);
            }
        }
    }

    public enum PackageDefect
    {
        Missing,
        LengthMismatch,
        HashMismatch
    }

    public enum OptionalUnitVoiceDescriptorDefect
    {
        Hash,
        Size,
        Version
    }

    private static string FindProjectRoot()
    {
        foreach (var startingDirectory in new[]
                 {
                     AppContext.BaseDirectory,
                     Directory.GetCurrentDirectory()
                 })
        {
            for (var directory = new DirectoryInfo(startingDirectory);
                 directory is not null;
                 directory = directory.Parent)
            {
                if (File.Exists(Path.Combine(
                        directory.FullName,
                        "src",
                        "LostFlag.Server",
                        "LostFlag.Server.csproj")))
                {
                    return directory.FullName;
                }
            }
        }

        throw new DirectoryNotFoundException("Could not locate the Lost Flag project root.");
    }

    private sealed class TestHostEnvironment : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = Environments.Development;

        public string ApplicationName { get; set; } = "LostFlag.Server.Tests";

        public string ContentRootPath { get; set; } = string.Empty;

        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
