using System.Security.Cryptography;
using System.Text;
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

public sealed class NativeCombatDependencyLedgerCatalogTests
{
    [Fact]
    public void AllEventVeryHardTimingOverlayRequiresExactApprovedBytes()
    {
        var source = new NativeCombatDependencySourcePackage("stages", "Master/stages_57607.pack", "57607", new string('0', 128), 1);
        const string digest = "7b26ceeb5f2f8bde1b6df4bb5c8cfe4901d41c4a2a512a90e13c35f955b0a959c4f24bb2842767c1fa38295ade69152a93b06d160694fc2d8fe5ee9299d032d3";
        ResourcePackage Package(string hash, long size = 421646, string version = "202611292884") => new()
        {
            FileName = "stages", FilePath = "Master", PackageType = "1", PackageId = "0",
            PackageVersion = version, RemotePath = "Master/stages_202611292884.pack", FileSize = size, FileHash = hash
        };
        Assert.True(NativeCombatDependencyLedgerCatalog.TryGetApprovedPackageHash(source, Package(digest), out var hash));
        Assert.Equal(digest, hash);
        Assert.False(NativeCombatDependencyLedgerCatalog.TryGetApprovedPackageHash(source, Package(new string('0', 128)), out _));
        Assert.False(NativeCombatDependencyLedgerCatalog.TryGetApprovedPackageHash(source, Package(digest, 421647), out _));
        Assert.False(NativeCombatDependencyLedgerCatalog.TryGetApprovedPackageHash(source, Package(digest, version: "202611292885"), out _));
    }

    [Fact]
    public void CanonicalArtifactCoversEveryCompleteMainlineCandidate()
    {
        var mainline = MainlineStageLedgerCatalog.LoadFromContentRoot(ServerContentRoot);
        var catalog = NativeCombatDependencyLedgerCatalog.LoadFromContentRoot(
            ServerContentRoot,
            mainline);

        Assert.Equal(
            NativeCombatDependencyLedgerCatalog.ExpectedCompleteStageCount,
            catalog.Stages.Count);
        Assert.Equal(19, catalog.SourceRevision.MasterPackages.Count);
        Assert.All(
            mainline.Stages.Where(stage =>
                stage.Integrity.Status == MainlineStageLedgerCatalog.CompleteStatus),
            stage => Assert.True(catalog.TryGetCompleteStage(stage.StageId, out _)));
        Assert.Equal(
            NativeCombatDependencyLedgerCatalog.ExpectedBlockedStageCount,
            mainline.Counts.BlockedStages);
        Assert.True(catalog.TryGetCompleteStage(
            MainlineStageLedgerCatalog.ExpectedDanglingStageId,
            out var dangling));
        Assert.Equal(
            new[] { 1100480, 1100481, 1100482, 1100483, 1100484 },
            dangling!.EnemyIds);
    }

    [Fact]
    public void CurrentMainlineReleaseHasAnExactNativeExecutionAggregate()
    {
        var mainline = MainlineStageLedgerCatalog.LoadFromContentRoot(ServerContentRoot);
        var catalog = NativeCombatDependencyLedgerCatalog.LoadFromContentRoot(
            ServerContentRoot,
            mainline);

        catalog.ValidatePublishedStages(MainlineReleaseCatalog.PublishedStageIds);
        var aggregate = catalog.Aggregate(MainlineReleaseCatalog.PublishedStageIds);

        // The native mainline publishes every ledger stage, so the aggregate is the
        // ledger's whole combat closure.
        Assert.Equal(
            new NativeCombatAggregateCounts(
                Stages: 423,
                Enemies: 1553,
                Units: 556,
                EnemySkillGroups: 1243,
                EnemySkillRows: 2984,
                Skills: 1179,
                ActiveSkills: 141,
                PassiveSkills: 1038,
                SkillSteps: 423,
                SkillEffects: 2558,
                SkillConditions: 55,
                SkillAreas: 44),
            aggregate);
    }

    [Fact]
    public void LoaderRejectsAnyMutationOfTheImmutableArtifact()
    {
        var mainline = MainlineStageLedgerCatalog.LoadFromContentRoot(ServerContentRoot);
        var source = Path.Combine(
            ServerContentRoot,
            "Content",
            NativeCombatDependencyLedgerCatalog.FileName);
        var root = Path.Combine(
            Path.GetTempPath(),
            "lostflag-native-combat-ledger-tests",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var path = Path.Combine(root, NativeCombatDependencyLedgerCatalog.FileName);
        try
        {
            var document = JsonNode.Parse(File.ReadAllText(source))!.AsObject();
            document["counts"]!["skills"] = 1178;
            File.WriteAllText(path, document.ToJsonString());

            var exception = Assert.Throws<InvalidOperationException>(
                () => NativeCombatDependencyLedgerCatalog.Load(path, mainline));

            Assert.Contains("approved artifact", exception.Message, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void ResourceValidationRejectsVersionCompatibleButDifferentMasterBytes()
    {
        var mainline = MainlineStageLedgerCatalog.LoadFromContentRoot(ServerContentRoot);
        var native = NativeCombatDependencyLedgerCatalog.LoadFromContentRoot(
            ServerContentRoot,
            mainline);
        using var fixture = new ResourceFixture(native.SourceRevision);
        var resources = fixture.CreateCatalog();
        resources.Initialize();

        var exception = Assert.Throws<InvalidOperationException>(
            () => native.ValidateResourceCatalog(resources));

        Assert.Contains("approved native-combat", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ApprovedLocalizedCombatPackagesArePinnedToRepositoryBytes()
    {
        var mainline = MainlineStageLedgerCatalog.LoadFromContentRoot(ServerContentRoot);
        var native = NativeCombatDependencyLedgerCatalog.LoadFromContentRoot(
            ServerContentRoot,
            mainline);

        foreach (var key in new[]
                 {
                     "enemies", "skills", "skill_steps", "stage_missions", "stages", "units"
                 })
        {
            var source = native.SourceRevision.MasterPackages.Single(package =>
                string.Equals(package.Key, key, StringComparison.Ordinal));
            var localized = ReadLocalizedPackage(key);

            Assert.True(NativeCombatDependencyLedgerCatalog.TryGetApprovedPackageHash(
                source,
                localized,
                out var approvedHash));
            var path = Path.Combine(
                LocalizedResourceRoot,
                localized.StoragePath.Replace('/', Path.DirectorySeparatorChar));
            using var stream = File.OpenRead(path);
            Assert.Equal(
                approvedHash,
                Convert.ToHexString(SHA512.HashData(stream)).ToLowerInvariant());
        }

        var prologueSource = new NativeCombatDependencySourcePackage(
            "prologue_performances",
            "Master/prologue_performances_57201.pack",
            "57201",
            "ba3481aa2c6024fe256032799a5535112ed71265e0389c0b2d37e51dfee7c42b44c456d8be494c507c6dd7ab67e77ff9cb06fe3a22b08a86d6c346985a15a59e",
            95246);
        var prologue = ReadLocalizedPackage("prologue_performances");

        Assert.True(NativeCombatDependencyLedgerCatalog.TryGetApprovedPackageHash(
            prologueSource,
            prologue,
            out var prologueHash));
        var prologuePath = Path.Combine(
            LocalizedResourceRoot,
            prologue.StoragePath.Replace('/', Path.DirectorySeparatorChar));
        using var prologueStream = File.OpenRead(prologuePath);
        Assert.Equal(
            prologueHash,
            Convert.ToHexString(SHA512.HashData(prologueStream)).ToLowerInvariant());
    }

    [Fact]
    public void ApprovedBuffInformationsOverlayIsPinnedToRepositoryBytes()
    {
        var mainline = MainlineStageLedgerCatalog.LoadFromContentRoot(ServerContentRoot);
        var native = NativeCombatDependencyLedgerCatalog.LoadFromContentRoot(
            ServerContentRoot,
            mainline);
        var source = native.SourceRevision.MasterPackages.Single(package =>
            string.Equals(package.Key, "buff_informations", StringComparison.Ordinal));

        Assert.Equal("57201", source.PackageVersion);
        Assert.Equal("Master/buff_informations_57201.pack", source.RemotePath);
        Assert.Equal(
            "35ee2289d5c47a6ddf70b6c21317687f2ffd2f36f89c8bd43dc75a217a9a2099d4e6e3259e64737a6a94bbdd1a25dd2c882762dd1e29d6a48b5c5d3cc49325ad",
            source.PackageSha512);
        Assert.Equal(8718, source.FileSize);

        var overlay = new ResourcePackage
        {
            FileName = "buff_informations",
            PackageVersion = "57202",
            FilePath = "Master",
            FileHash =
                "9261b75de520b00d5a1b8e6472e8040f86988f574e5b3ae69f7377a2f329751b9157f33720130f9c7a118d3653b34f61486f9a2f018008978cbbef7fd21b69ee",
            FileSize = 7694,
            PackageType = "1",
            PackageId = "0",
            RemotePath = "Master/buff_informations_57202.pack",
            StoragePath = "buff_informations_57202.pack"
        };

        Assert.True(NativeCombatDependencyLedgerCatalog.TryGetApprovedPackageHash(
            source,
            overlay,
            out var overlayHash));
        Assert.Equal(overlay.FileHash, overlayHash);
        var overlayPath = Path.Combine(LocalizedResourceRoot, "buff_informations_57202.pack");
        using var overlayStream = File.OpenRead(overlayPath);
        Assert.Equal(7694, overlayStream.Length);
        Assert.Equal(
            overlayHash,
            Convert.ToHexString(SHA512.HashData(overlayStream)).ToLowerInvariant());

        Assert.False(NativeCombatDependencyLedgerCatalog.TryGetApprovedPackageHash(
            source,
            CopyPackage(overlay, packageVersion: "57203"),
            out _));
        Assert.False(NativeCombatDependencyLedgerCatalog.TryGetApprovedPackageHash(
            source,
            CopyPackage(overlay, fileHash: new string('0', 128)),
            out _));
        Assert.False(NativeCombatDependencyLedgerCatalog.TryGetApprovedPackageHash(
            source,
            CopyPackage(overlay, fileSize: 7693),
            out _));
        Assert.False(NativeCombatDependencyLedgerCatalog.TryGetApprovedPackageHash(
            source,
            new ResourcePackage
            {
                FileName = overlay.FileName,
                PackageVersion = overlay.PackageVersion,
                FilePath = overlay.FilePath,
                FileHash = overlay.FileHash,
                FileSize = overlay.FileSize,
                PackageType = overlay.PackageType,
                PackageId = overlay.PackageId,
                RemotePath = "Master/buff_informations_57201.pack",
                StoragePath = overlay.StoragePath
            },
            out _));

        var exactSource = new ResourcePackage
        {
            FileName = source.Key,
            PackageVersion = source.PackageVersion,
            FilePath = "Master",
            FileHash = source.PackageSha512,
            FileSize = source.FileSize,
            RemotePath = source.RemotePath
        };
        Assert.True(NativeCombatDependencyLedgerCatalog.TryGetApprovedPackageHash(
            source,
            exactSource,
            out var sourceHash));
        Assert.Equal(source.PackageSha512, sourceHash);
    }

    [Theory]
    [InlineData("enemy_decks", "2026093004")]
    [InlineData("enemy_skills", "2026093004")]
    [InlineData("skill_areas", "2026100501")]
    public void MasterHotfixAcceptsOnlyTheRepublishedOriginalBytes(string key, string version)
    {
        var mainline = MainlineStageLedgerCatalog.LoadFromContentRoot(ServerContentRoot);
        var native = NativeCombatDependencyLedgerCatalog.LoadFromContentRoot(
            ServerContentRoot,
            mainline);
        var source = native.SourceRevision.MasterPackages.Single(package =>
            package.Key == key);
        var hotfix = new ResourcePackage
        {
            FileName = source.Key,
            PackageVersion = version,
            FilePath = "Master",
            FileHash = source.PackageSha512,
            FileSize = source.FileSize,
            PackageType = "1",
            PackageId = "0",
            RemotePath = $"Master/{key}_{version}.pack",
            StoragePath = $"{key}_{version}.pack"
        };

        Assert.True(NativeCombatDependencyLedgerCatalog.TryGetApprovedPackageHash(
            source, hotfix, out var approvedHash));
        Assert.Equal(source.PackageSha512, approvedHash);
        Assert.False(NativeCombatDependencyLedgerCatalog.TryGetApprovedPackageHash(
            source, CopyPackage(hotfix, packageVersion: "2026093005"), out _));
        Assert.False(NativeCombatDependencyLedgerCatalog.TryGetApprovedPackageHash(
            source, CopyPackage(hotfix, fileHash: new string('0', 128)), out _));
        Assert.False(NativeCombatDependencyLedgerCatalog.TryGetApprovedPackageHash(
            source, CopyPackage(hotfix, fileSize: source.FileSize - 1), out _));
    }

    [Fact]
    public void PlayableUnitDateHotfixRequiresExactApprovedPayloadAndVersion()
    {
        var mainline = MainlineStageLedgerCatalog.LoadFromContentRoot(ServerContentRoot);
        var native = NativeCombatDependencyLedgerCatalog.LoadFromContentRoot(ServerContentRoot, mainline);
        var source = native.SourceRevision.MasterPackages.Single(package => package.Key == "units");
        var hotfix = new ResourcePackage
        {
            FileName = "units", PackageVersion = "2026101301", FilePath = "Master",
            FileHash = "89e9a45f0221001bc27558ac8db08928a6d93b9c06bcca772ab91af62a29f40df7716a9c18f6feb41bead1e7ea515e87e028419486e2b15ec5f35ef380d4934a",
            FileSize = 657422, PackageType = "1", PackageId = "0",
            RemotePath = "Master/units_2026101301.pack", StoragePath = "units_2026101301.pack"
        };
        Assert.True(NativeCombatDependencyLedgerCatalog.TryGetApprovedPackageHash(source, hotfix, out var hash));
        Assert.Equal(hotfix.FileHash, hash);
        Assert.False(NativeCombatDependencyLedgerCatalog.TryGetApprovedPackageHash(
            source, CopyPackage(hotfix, packageVersion: "2026101302"), out _));
        Assert.False(NativeCombatDependencyLedgerCatalog.TryGetApprovedPackageHash(
            source, CopyPackage(hotfix, fileHash: source.PackageSha512), out _));
        Assert.False(NativeCombatDependencyLedgerCatalog.TryGetApprovedPackageHash(
            source, CopyPackage(hotfix, fileSize: hotfix.FileSize - 1), out _));
    }

    [Fact]
    public void ResourceApprovalRejectsBrokenSkillStepsAndMetadataDrift()
    {
        var mainline = MainlineStageLedgerCatalog.LoadFromContentRoot(ServerContentRoot);
        var native = NativeCombatDependencyLedgerCatalog.LoadFromContentRoot(
            ServerContentRoot,
            mainline);
        var skillStepsSource = native.SourceRevision.MasterPackages.Single(package =>
            string.Equals(package.Key, "skill_steps", StringComparison.Ordinal));
        var brokenSkillSteps = new ResourcePackage
        {
            FileName = "skill_steps",
            PackageVersion = "57408",
            FilePath = "Master",
            FileHash =
                "b5175d27a82a5fe74deca926bd38cf949809f560574a81956886651268c990d0ce979eb99b34ad7dd53447ae91e7d7bcfe4350a49877002604401ad3ee5e67a4",
            FileSize = 146958,
            RemotePath = "Master/skill_steps_57408.pack",
            StoragePath = "skill_steps_57408.pack"
        };

        Assert.False(NativeCombatDependencyLedgerCatalog.TryGetApprovedPackageHash(
            skillStepsSource,
            brokenSkillSteps,
            out _));

        var enemiesSource = native.SourceRevision.MasterPackages.Single(package =>
            string.Equals(package.Key, "enemies", StringComparison.Ordinal));
        var enemies = ReadLocalizedPackage("enemies");
        Assert.False(NativeCombatDependencyLedgerCatalog.TryGetApprovedPackageHash(
            enemiesSource,
            CopyPackage(enemies, packageVersion: "99999"),
            out _));
        Assert.False(NativeCombatDependencyLedgerCatalog.TryGetApprovedPackageHash(
            enemiesSource,
            CopyPackage(enemies, fileHash: new string('0', 128)),
            out _));

        var prologueSource = new NativeCombatDependencySourcePackage(
            "prologue_performances",
            "Master/prologue_performances_57201.pack",
            "57201",
            "ba3481aa2c6024fe256032799a5535112ed71265e0389c0b2d37e51dfee7c42b44c456d8be494c507c6dd7ab67e77ff9cb06fe3a22b08a86d6c346985a15a59e",
            95246);
        var prologue = ReadLocalizedPackage("prologue_performances");
        Assert.False(NativeCombatDependencyLedgerCatalog.TryGetApprovedPackageHash(
            prologueSource,
            CopyPackage(prologue, fileSize: prologue.FileSize - 1),
            out _));

        var exactSource = new ResourcePackage
        {
            FileName = enemiesSource.Key,
            PackageVersion = enemiesSource.PackageVersion,
            FilePath = "Master",
            FileHash = enemiesSource.PackageSha512,
            FileSize = enemiesSource.FileSize,
            RemotePath = enemiesSource.RemotePath
        };
        Assert.True(NativeCombatDependencyLedgerCatalog.TryGetApprovedPackageHash(
            enemiesSource,
            exactSource,
            out var sourceHash));
        Assert.Equal(enemiesSource.PackageSha512, sourceHash);
    }

    [Fact]
    public void V37ReleaseNamesTheNativeExecutionLedgerAndPreservesV36StageScope()
    {
        Assert.Equal(
            $"lostflag-mainline-bundle/v36;ledger={MainlineStageLedgerCatalog.RevisionId};" +
            "batch=q19-q21-partial;published=189",
            MainlineReleaseCatalog.Q19ThroughQ21PartialBatchRevision);
        Assert.Contains(
            $"native_combat_dependency_ledger={NativeCombatDependencyLedgerCatalog.RevisionId}",
            MainlineReleaseCatalog.Revision,
            StringComparison.Ordinal);
        // v36's scope is frozen at the batch it shipped; v37 now publishes the whole
        // native mainline, so v36 is a strict subset of it.
        var v36Scope = MainlineReleaseCatalog.GetPublishedStageIds(
            MainlineReleaseCatalog.Q19ThroughQ21PartialBatchRevision);
        Assert.Equal(189, v36Scope.Count);
        Assert.Equal(423, MainlineReleaseCatalog.PublishedStageIds.Count);
        Assert.All(
            v36Scope,
            stageId => Assert.Contains(stageId, MainlineReleaseCatalog.PublishedStageIds));
    }

    private static string ServerContentRoot =>
        Path.Combine(FindProjectRoot(), "src", "LostFlag.Server");

    private static string LocalizedResourceRoot => Path.Combine(
        ServerContentRoot,
        "Content",
        "localized-resources",
        "zh-Hans",
        "lf-p9e-zh-Hans-v1");

    private static ResourcePackage ReadLocalizedPackage(string fileName)
    {
        var path = Path.Combine(LocalizedResourceRoot, "resource-overrides.json");
        var document = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        var package = document["packages"]!
            .AsArray()
            .Select(node => node!.AsObject())
            .Single(node => string.Equals(
                node["file_name"]!.GetValue<string>(),
                fileName,
                StringComparison.Ordinal));
        return new ResourcePackage
        {
            FileName = package["file_name"]!.GetValue<string>(),
            PackageVersion = package["package_version"]!.GetValue<string>(),
            FilePath = package["file_path"]!.GetValue<string>(),
            FileHash = package["file_hash"]!.GetValue<string>(),
            FileSize = package["file_size"]!.GetValue<long>(),
            PackageType = package["package_type"]!.GetValue<string>(),
            PackageId = package["package_id"]!.GetValue<string>(),
            RemotePath = package["remote_path"]!.GetValue<string>(),
            StoragePath = package["storage_path"]!.GetValue<string>()
        };
    }

    private static ResourcePackage CopyPackage(
        ResourcePackage source,
        string? packageVersion = null,
        string? fileHash = null,
        long? fileSize = null) => new()
        {
            FileName = source.FileName,
            PackageVersion = packageVersion ?? source.PackageVersion,
            FilePath = source.FilePath,
            FileHash = fileHash ?? source.FileHash,
            FileSize = fileSize ?? source.FileSize,
            PackageType = source.PackageType,
            PackageId = source.PackageId,
            RemotePath = source.RemotePath,
            StoragePath = source.StoragePath
        };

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

    private sealed class ResourceFixture : IDisposable
    {
        private readonly NativeCombatDependencySourceRevision source;

        public ResourceFixture(NativeCombatDependencySourceRevision source)
        {
            this.source = source;
            Root = Path.Combine(
                Path.GetTempPath(),
                "lostflag-native-combat-resource-tests",
                Guid.NewGuid().ToString("N"));
            ContentRoot = Path.Combine(Root, "content");
            SnapshotPath = Path.Combine(Root, "resource-snapshot.json");
            Directory.CreateDirectory(ContentRoot);
            WriteSnapshot();
        }

        private string Root { get; }

        private string ContentRoot { get; }

        private string SnapshotPath { get; }

        public ResourceCatalog CreateCatalog() => new(
            new TestHostEnvironment { ContentRootPath = Root },
            Options.Create(new ResourceCatalogOptions
            {
                ContentRoot = ContentRoot,
                SnapshotPath = SnapshotPath,
                RequireSnapshot = true,
                VerifyContentHashes = false
            }),
            NullLogger<ResourceCatalog>.Instance);

        private void WriteSnapshot()
        {
            var packages = new JsonArray();
            var index = 0;
            foreach (var package in source.MasterPackages)
            {
                var bytes = Encoding.ASCII.GetBytes($"different-master-{index++}");
                var storagePath = $"opaque/{package.Key}.pack";
                var absolutePath = Path.Combine(
                    ContentRoot,
                    storagePath.Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(absolutePath)!);
                File.WriteAllBytes(absolutePath, bytes);
                packages.Add(new JsonObject
                {
                    ["file_name"] = package.Key,
                    ["package_version"] = package.PackageVersion,
                    ["file_path"] = "Master",
                    ["file_hash"] = Convert.ToHexString(SHA512.HashData(bytes)).ToLowerInvariant(),
                    ["file_size"] = bytes.Length,
                    ["package_type"] = "1",
                    ["package_id"] = "0",
                    ["remote_path"] = package.RemotePath,
                    ["storage_path"] = storagePath,
                    ["archive_member"] =
                        $"jp.aquaplus.utawarelf/files/dl/{storagePath}"
                });
            }

            File.WriteAllText(
                SnapshotPath,
                new JsonObject
                {
                    ["format_version"] = 1,
                    ["archive_sha256"] = source.ResourceSnapshotArchiveSha256,
                    ["counts"] = new JsonObject
                    {
                        ["manifest_entries"] = packages.Count,
                        ["archive_pack_entries"] = packages.Count,
                        ["verified_packages"] = packages.Count,
                        ["missing_packages"] = 0,
                        ["unmatched_packages"] = 0
                    },
                    ["packages"] = packages
                }.ToJsonString());
        }

        public void Dispose()
        {
            if (Directory.Exists(Root))
            {
                Directory.Delete(Root, recursive: true);
            }
        }
    }

    private sealed class TestHostEnvironment : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = Environments.Development;

        public string ApplicationName { get; set; } = "LostFlag.Server.Tests";

        public string ContentRootPath { get; set; } = string.Empty;

        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
