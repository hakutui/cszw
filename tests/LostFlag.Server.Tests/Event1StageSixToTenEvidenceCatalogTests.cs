using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Configuration;
using LostFlag.Server.Resources;
using LostFlag.Server.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class Event1StageSixToTenEvidenceCatalogTests
{
    [Fact]
    public void CanonicalEvidenceBindsPendingStagesWithoutAuthorizingPublication()
    {
        var ledger = LoadLedger();
        var evidence = Event1StageSixToTenEvidenceCatalog.LoadFromContentRoot(
            ServerContentRoot,
            ledger);

        Assert.Equal(
            [5001106, 5001107, 5001108, 5001109, 5001110],
            evidence.PendingStageIds);
        Assert.Empty(evidence.BlockedStoryEpisodeIds);
        Assert.Equal(
            [30010010, 30010011, 30010012, 30010013, 30010014],
            evidence.SilentFallbackStoryEpisodeIds);
        Assert.False(evidence.MissingVoiceBlocksPublication);
        Assert.True(evidence.DirectionDispatcherSemanticsVerified);
        Assert.True(evidence.DirectionVoiceParameterValuesVerified);
        Assert.Equal(48, evidence.PhysicalPackageCount);
        Assert.Equal(45_102_640, evidence.PhysicalPackageBytes);
        Assert.False(evidence.PublicationAuthorized);
        Assert.Equal(
            [5001101, 5001102, 5001103, 5001104, 5001105],
            ledger.RuntimePublishedStageIds);

        var exception = Assert.Throws<EventNativeCombatPublicationException>(() =>
            ledger.ValidatePublishedStages(
                EventNativeCombatDependencyLedgerCatalog.EventGroupId,
                [5001106]));
        Assert.Equal(EventNativeCombatPublicationFailureReason.PendingStage, exception.Reason);
    }

    [Fact]
    public void HostStartsWithoutRegisteringOptionalStoryEvidence()
    {
        using var factory = new LostFlagFactory();
        using var client = factory.CreateClient();

        var ledger = factory.Services
            .GetRequiredService<EventNativeCombatDependencyLedgerCatalog>();

        Assert.Null(factory.Services.GetService<Event1StageSixToTenEvidenceCatalog>());
        Assert.Equal(
            [5001106, 5001107, 5001108, 5001109, 5001110],
            ledger.PendingStageIds);
        Assert.Equal(
            [5001101, 5001102, 5001103, 5001104, 5001105],
            ledger.RuntimePublishedStageIds);
    }

    [Fact]
    public void HostRejectsRequiredNativeCombatClosureWithoutSnapshot()
    {
        using var factory = new LostFlagFactory().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Resources:RequireSnapshot", "false");
            builder.UseSetting("Resources:RequireNativeCombatClosure", "true");
            builder.UseSetting(
                "Resources:SnapshotPath",
                Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "missing.json"));
        });

        var exception = Assert.ThrowsAny<Exception>(() => factory.CreateClient());

        Assert.Contains(
            "does not use the native-combat source archive",
            exception.GetBaseException().Message,
            StringComparison.Ordinal);
    }

    [Fact]
    public void ProgramKeepsOptionalStoryEvidenceOutOfStartupPath()
    {
        var program = File.ReadAllText(Path.Combine(ServerContentRoot, "Program.cs"));

        Assert.DoesNotContain(
            nameof(Event1StageSixToTenEvidenceCatalog),
            program,
            StringComparison.Ordinal);
        Assert.DoesNotContain(
            "ValidateOptionalSilentDirectionOverlayResources",
            program,
            StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(
        Event1StageSixToTenEvidenceCatalog.PhysicalFileName,
        "a2c7877395c0fd8a2a01b9bef5e34f33fde845734b3db4831e8b5f6c720262b9")]
    [InlineData(
        "event-story-direction-voice-evidence-740-v1.json",
        "7614591cb4b201ff42aea037e2debf09e271d618d1c1fbb64967d895cfde0a05")]
    [InlineData(
        "event-story-direction-voice-evidence-740-v2.json",
        "52c67f1001aa8cbbb4ce148810cd11b56dfd8797882861727886a6c3ee82ee80")]
    [InlineData(
        "event-story-direction-voice-evidence-740-v3.json",
        "794724c538b2481dc9a0e926186ad13ae0335157bed5c646d650bafd17808ea9")]
    [InlineData(
        Event1StageSixToTenEvidenceCatalog.DispatcherFileName,
        "8132ce58cb3a0eb412e140d927305a5cd69d3d87297544aaf10f64a55cf73ff3")]
    public void BuildOutputContainsApprovedEvidenceArtifact(
        string fileName,
        string expectedSha256)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Content", fileName);

        Assert.True(File.Exists(path), $"Missing build-output evidence artifact: {path}");
        Assert.Equal(
            expectedSha256,
            Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant());
    }

    [Fact]
    public void OptionalSilentStoryEvidenceIsPinnedInSourceOnly()
    {
        var path = Source(Event1StageSixToTenEvidenceCatalog.StoryFileName);

        Assert.True(File.Exists(path), $"Missing optional silent story evidence: {path}");
        Assert.Equal(
            "200521fa0ff9863c98d9be1eb0a2d943c1173116782af97c0aa65cfa62aea7ea",
            Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant());
    }

    [Fact]
    public void OptionalSilentStoryEvidenceIsExcludedFromStandardBuildAndPublish()
    {
        var project = File.ReadAllText(Path.Combine(
            ServerContentRoot,
            "LostFlag.Server.csproj"));

        Assert.Contains(
            "<Content Update=\"Content\\event-story-direction-voice-evidence-740-v4.json\"",
            project,
            StringComparison.Ordinal);
        Assert.Contains(
            "CopyToOutputDirectory=\"Never\"",
            project,
            StringComparison.Ordinal);
        Assert.Contains(
            "CopyToPublishDirectory=\"Never\"",
            project,
            StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(
            AppContext.BaseDirectory,
            "Content",
            Event1StageSixToTenEvidenceCatalog.StoryFileName)));

        foreach (var episodeId in new[]
                 {
                     30010010,
                     30010011,
                     30010012,
                     30010013,
                     30010014,
                 })
        {
            Assert.False(File.Exists(Path.Combine(
                AppContext.BaseDirectory,
                "Content",
                "localized-resources",
                "zh-Hans",
                "lf-p9e-zh-Hans-v1",
                "StoryData",
                episodeId.ToString(),
                "direction_5802.pack")));
        }
    }

    [Fact]
    public void PhysicalEvidenceRejectsAnotherResourceArchive()
    {
        var evidence = Event1StageSixToTenEvidenceCatalog.LoadFromContentRoot(
            ServerContentRoot,
            LoadLedger());
        using var fixture = new ResourceCatalogFixture();
        var resources = fixture.CreateCatalog();

        var exception = Assert.Throws<InvalidOperationException>(() =>
            evidence.ValidateNativeCombatResourceCatalog(resources));

        Assert.Contains("approved Event 1 evidence archive", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void PhysicalPackageValidatorReadsAllFortyEightApprovedFiles()
    {
        using var fixture = new PhysicalPackageCatalogFixture();
        var resources = fixture.CreateCatalog();

        Event1StageSixToTenEvidenceCatalog.ValidateResourceCatalog(
            resources,
            fixture.ArchiveSha256,
            fixture.ExpectedPackages);

        Assert.Equal(48, resources.AvailablePackageCount);
    }

    [Fact]
    public void PhysicalPackageValidatorAcceptsApprovedLocalizedPrologueOverride()
    {
        using var fixture = new PhysicalPackageCatalogFixture(
            approvedLocalizedPrologue: true);
        var resources = fixture.CreateCatalog();

        Event1StageSixToTenEvidenceCatalog.ValidateResourceCatalog(
            resources,
            fixture.ArchiveSha256,
            fixture.ExpectedPackages);

        Assert.True(resources.OverrideSnapshotLoaded);
        Assert.Contains(
            resources.GetAvailableOverridePackages(),
            package => package.FileName == "prologue_performances" &&
                       package.PackageVersion == "57207");
    }

    [Fact]
    public void PhysicalPackageValidatorRejectsUnapprovedLocalizedPrologueOverride()
    {
        using var fixture = new PhysicalPackageCatalogFixture(
            unapprovedLocalizedPrologue: true);
        var resources = fixture.CreateCatalog();

        var exception = Assert.Throws<InvalidOperationException>(() =>
            Event1StageSixToTenEvidenceCatalog.ValidateResourceCatalog(
                resources,
                fixture.ArchiveSha256,
                fixture.ExpectedPackages));

        Assert.Contains("metadata", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void PhysicalPackageValidatorRejectsApprovedLocalizedBytesOutsideOverrideChain()
    {
        using var fixture = new PhysicalPackageCatalogFixture(
            approvedLocalizedBaseSpoof: true);
        var resources = fixture.CreateCatalog();
        resources.Initialize();

        Assert.False(resources.OverrideSnapshotLoaded);
        Assert.Equal(
            "57207",
            resources.GetAvailablePackages()
                .Single(package => package.FileName == "prologue_performances")
                .PackageVersion);

        var exception = Assert.Throws<InvalidOperationException>(() =>
            Event1StageSixToTenEvidenceCatalog.ValidateResourceCatalog(
                resources,
                fixture.ArchiveSha256,
                fixture.ExpectedPackages));

        Assert.Contains("metadata", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void PhysicalPackageValidatorRehashesApprovedLocalizedOverride()
    {
        using var fixture = new PhysicalPackageCatalogFixture(
            approvedLocalizedPrologue: true);
        var resources = fixture.CreateCatalog();
        resources.Initialize();
        fixture.TamperLocalizedPrologueWithSameLength();

        var exception = Assert.Throws<InvalidOperationException>(() =>
            Event1StageSixToTenEvidenceCatalog.ValidateResourceCatalog(
                resources,
                fixture.ArchiveSha256,
                fixture.ExpectedPackages));

        Assert.Contains("approved bytes", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void PhysicalPackageValidatorRejectsMetadataDrift()
    {
        using var fixture = new PhysicalPackageCatalogFixture(metadataDrift: true);
        var resources = fixture.CreateCatalog();

        var exception = Assert.Throws<InvalidOperationException>(() =>
            Event1StageSixToTenEvidenceCatalog.ValidateResourceCatalog(
                resources,
                fixture.ArchiveSha256,
                fixture.ExpectedPackages));

        Assert.Contains("metadata", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void PhysicalPackageValidatorRejectsSameLengthByteTamper()
    {
        using var fixture = new PhysicalPackageCatalogFixture();
        var resources = fixture.CreateCatalog();
        resources.Initialize();
        fixture.TamperFirstPackageWithSameLength();

        var exception = Assert.Throws<InvalidOperationException>(() =>
            Event1StageSixToTenEvidenceCatalog.ValidateResourceCatalog(
                resources,
                fixture.ArchiveSha256,
                fixture.ExpectedPackages));

        Assert.Contains("approved bytes", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void LoaderRejectsPhysicalArtifactTamper()
    {
        var root = CreateTemporaryRoot();
        try
        {
            var physical = Path.Combine(root, Event1StageSixToTenEvidenceCatalog.PhysicalFileName);
            var story = Path.Combine(root, Event1StageSixToTenEvidenceCatalog.StoryFileName);
            var dispatcher = Path.Combine(
                root,
                Event1StageSixToTenEvidenceCatalog.DispatcherFileName);
            File.WriteAllBytes(
                physical,
                File.ReadAllBytes(Source(Event1StageSixToTenEvidenceCatalog.PhysicalFileName))
                    .Concat(new byte[] { 0 }).ToArray());
            File.Copy(Source(Event1StageSixToTenEvidenceCatalog.StoryFileName), story);
            File.Copy(Source(Event1StageSixToTenEvidenceCatalog.DispatcherFileName), dispatcher);

            var exception = Assert.Throws<InvalidOperationException>(() =>
                Event1StageSixToTenEvidenceCatalog.Load(
                    physical,
                    story,
                    dispatcher,
                    LoadLedger()));

            Assert.Contains("approved artifact", exception.Message, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void LoaderRejectsStoryArtifactTamper()
    {
        var root = CreateTemporaryRoot();
        try
        {
            var physical = Path.Combine(root, Event1StageSixToTenEvidenceCatalog.PhysicalFileName);
            var story = Path.Combine(root, Event1StageSixToTenEvidenceCatalog.StoryFileName);
            var dispatcher = Path.Combine(
                root,
                Event1StageSixToTenEvidenceCatalog.DispatcherFileName);
            File.Copy(Source(Event1StageSixToTenEvidenceCatalog.PhysicalFileName), physical);
            File.Copy(Source(Event1StageSixToTenEvidenceCatalog.DispatcherFileName), dispatcher);
            File.WriteAllBytes(
                story,
                File.ReadAllBytes(Source(Event1StageSixToTenEvidenceCatalog.StoryFileName))
                    .Concat(new byte[] { 0 }).ToArray());

            var exception = Assert.Throws<InvalidOperationException>(() =>
                Event1StageSixToTenEvidenceCatalog.Load(
                    physical,
                    story,
                    dispatcher,
                    LoadLedger()));

            Assert.Contains("approved artifact", exception.Message, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void LoaderRejectsDispatcherArtifactTamper()
    {
        var root = CreateTemporaryRoot();
        try
        {
            var physical = Path.Combine(root, Event1StageSixToTenEvidenceCatalog.PhysicalFileName);
            var story = Path.Combine(root, Event1StageSixToTenEvidenceCatalog.StoryFileName);
            var dispatcher = Path.Combine(
                root,
                Event1StageSixToTenEvidenceCatalog.DispatcherFileName);
            File.Copy(Source(Event1StageSixToTenEvidenceCatalog.PhysicalFileName), physical);
            File.Copy(Source(Event1StageSixToTenEvidenceCatalog.StoryFileName), story);
            File.WriteAllBytes(
                dispatcher,
                File.ReadAllBytes(Source(Event1StageSixToTenEvidenceCatalog.DispatcherFileName))
                    .Concat(new byte[] { 0 }).ToArray());

            var exception = Assert.Throws<InvalidOperationException>(() =>
                Event1StageSixToTenEvidenceCatalog.Load(
                    physical,
                    story,
                    dispatcher,
                    LoadLedger()));

            Assert.Contains("approved artifact", exception.Message, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static EventNativeCombatDependencyLedgerCatalog LoadLedger() =>
        EventNativeCombatDependencyLedgerCatalog.LoadFromContentRoot(
            ServerContentRoot,
            RecoveredEventCatalog.LoadFromContentRoot(ServerCatalogContentRoot));

    private static string Source(string fileName) =>
        Path.Combine(ServerCatalogContentRoot, fileName);

    private static string CreateTemporaryRoot()
    {
        var root = Path.Combine(
            Path.GetTempPath(),
            "lostflag-event1-stage-six-to-ten-evidence-tests",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        return root;
    }

    private static string ServerContentRoot =>
        Path.Combine(FindProjectRoot(), "src", "LostFlag.Server");

    private static string ServerCatalogContentRoot =>
        Path.Combine(ServerContentRoot, "Content");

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

    private sealed class ResourceCatalogFixture : IDisposable
    {
        private readonly string root = Path.Combine(
            Path.GetTempPath(),
            "lostflag-event1-pending-resource-catalog-tests",
            Guid.NewGuid().ToString("N"));

        public ResourceCatalogFixture()
        {
            Directory.CreateDirectory(Path.Combine(root, "content"));
            File.WriteAllText(
                Path.Combine(root, "resource-snapshot.json"),
                new JsonObject
                {
                    ["format_version"] = 1,
                    ["archive_sha256"] = new string('0', 64),
                    ["counts"] = new JsonObject
                    {
                        ["manifest_entries"] = 0,
                        ["archive_pack_entries"] = 0,
                        ["verified_packages"] = 0,
                        ["missing_packages"] = 0,
                        ["unmatched_packages"] = 0
                    },
                    ["packages"] = new JsonArray()
                }.ToJsonString());
        }

        public ResourceCatalog CreateCatalog() => new(
            new TestHostEnvironment { ContentRootPath = root },
            Options.Create(new ResourceCatalogOptions
            {
                ContentRoot = Path.Combine(root, "content"),
                SnapshotPath = Path.Combine(root, "resource-snapshot.json"),
                RequireSnapshot = true
            }),
            NullLogger<ResourceCatalog>.Instance);

        public void Dispose()
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    private sealed class PhysicalPackageCatalogFixture : IDisposable
    {
        private const string PrologueOriginalHash =
            "ba3481aa2c6024fe256032799a5535112ed71265e0389c0b2d37e51dfee7c42b44c456d8be494c507c6dd7ab67e77ff9cb06fe3a22b08a86d6c346985a15a59e";
        private const string PrologueOriginalStoragePath =
            "Master/sBKCwTbm77P7ECgOhw38jAmDR94+63QY62fxjVOXIWTjeQwKgef1_H9cKHWh5CrLQrw6+KN3ch31snB70bQc5eQgjEWGkUuoFCPJOjjq8BE=.pack";
        private const string PrologueLocalizedHash =
            "b866729167e3f924946b5c075a197664339447b3a4f447008c5b47498668cb20ba54bcc9a4e9058f180449fcbdef1a3bd33fd4db982c2880d9e417fb95662cd4";
        private readonly string root = Path.Combine(
            Path.GetTempPath(),
            "lostflag-event1-pending-physical-package-tests",
            Guid.NewGuid().ToString("N"));
        private readonly string firstPackagePath;
        private readonly string? localizedProloguePath;

        public PhysicalPackageCatalogFixture(
            bool metadataDrift = false,
            bool approvedLocalizedPrologue = false,
            bool unapprovedLocalizedPrologue = false,
            bool approvedLocalizedBaseSpoof = false)
        {
            if (new[]
                {
                    approvedLocalizedPrologue,
                    unapprovedLocalizedPrologue,
                    approvedLocalizedBaseSpoof
                }.Count(enabled => enabled) > 1)
            {
                throw new ArgumentException(
                    "The localized prologue fixture must choose one approval state.");
            }

            Directory.CreateDirectory(Path.Combine(root, "content", "opaque"));
            var approvedPrologueBytes =
                approvedLocalizedPrologue || approvedLocalizedBaseSpoof
                    ? File.ReadAllBytes(Path.Combine(
                        ServerContentRoot,
                        "Content",
                        "localized-resources",
                        "zh-Hans",
                        "lf-p9e-zh-Hans-v1",
                        "prologue_performances_57207.pack"))
                    : null;
            ArchiveSha256 = Convert.ToHexString(
                SHA256.HashData(Encoding.UTF8.GetBytes("synthetic-event1-resource-archive")))
                .ToLowerInvariant();
            var expected = new List<Event1StageSixToTenEvidenceCatalog.PhysicalPackageEvidence>(48);
            var packages = new JsonArray();
            string? firstPath = null;
            for (var index = 0; index < 48; index++)
            {
                var useLocalizedPrologue =
                    index == 0 &&
                    (approvedLocalizedPrologue ||
                     unapprovedLocalizedPrologue ||
                     approvedLocalizedBaseSpoof);
                var fileName = useLocalizedPrologue
                    ? "prologue_performances"
                    : $"Event1_Evidence_{index:D2}";
                var expectedVersion = useLocalizedPrologue ? "57201" : "74000";
                var snapshotVersion = approvedLocalizedBaseSpoof && index == 0
                    ? "57207"
                    : metadataDrift && index == 0
                        ? "74001"
                        : expectedVersion;
                var filePath = useLocalizedPrologue
                    ? "Master"
                    : $"Android/Event1Evidence/{index:D2}";
                var storagePath = $"opaque/event1-evidence-{index:D2}.pack";
                var remotePath = $"{filePath}/{fileName}_{snapshotVersion}.pack";
                var expectedHash = useLocalizedPrologue
                    ? PrologueOriginalHash
                    : string.Empty;
                var bytes = approvedLocalizedBaseSpoof && index == 0
                    ? approvedPrologueBytes!
                    : useLocalizedPrologue
                        ? new byte[95_246]
                        : SHA256.HashData(Encoding.UTF8.GetBytes($"event1-package-{index:D2}"));
                if (!useLocalizedPrologue)
                {
                    expectedHash = Convert.ToHexString(SHA512.HashData(bytes))
                        .ToLowerInvariant();
                }

                var snapshotHash = approvedLocalizedBaseSpoof && index == 0
                    ? PrologueLocalizedHash
                    : expectedHash;
                var absolutePath = Path.Combine(
                    root,
                    "content",
                    storagePath.Replace('/', Path.DirectorySeparatorChar));
                File.WriteAllBytes(absolutePath, bytes);
                if (index == 0)
                {
                    firstPath = absolutePath;
                }

                expected.Add(new Event1StageSixToTenEvidenceCatalog.PhysicalPackageEvidence(
                    fileName,
                    expectedVersion,
                    expectedHash,
                    useLocalizedPrologue ? 95_246 : bytes.Length,
                    $"{filePath}/{fileName}_{expectedVersion}.pack",
                    useLocalizedPrologue ? PrologueOriginalStoragePath : storagePath));
                packages.Add(new JsonObject
                {
                    ["file_name"] = fileName,
                    ["package_version"] = snapshotVersion,
                    ["file_path"] = filePath,
                    ["file_hash"] = snapshotHash,
                    ["file_size"] = bytes.Length,
                    ["package_type"] = "1",
                    ["package_id"] = index.ToString(),
                    ["remote_path"] = remotePath,
                    ["storage_path"] = storagePath,
                    ["archive_member"] = $"jp.aquaplus.utawarelf/files/dl/{storagePath}"
                });
            }

            if (approvedLocalizedPrologue || unapprovedLocalizedPrologue)
            {
                var overrideRoot = Path.Combine(root, "override-content");
                Directory.CreateDirectory(overrideRoot);
                var overrideVersion = approvedLocalizedPrologue ? "57207" : "57208";
                var overrideBytes = approvedLocalizedPrologue
                    ? approvedPrologueBytes!
                    : SHA256.HashData(Encoding.UTF8.GetBytes("unapproved-localized-prologue"));
                var overrideHash = Convert.ToHexString(SHA512.HashData(overrideBytes))
                    .ToLowerInvariant();
                if (approvedLocalizedPrologue)
                {
                    Assert.Equal(PrologueLocalizedHash, overrideHash);
                }

                localizedProloguePath = Path.Combine(
                    overrideRoot,
                    $"prologue_performances_{overrideVersion}.pack");
                File.WriteAllBytes(localizedProloguePath, overrideBytes);
                File.WriteAllText(
                    Path.Combine(root, "resource-overrides.json"),
                    new JsonObject
                    {
                        ["format_version"] = 1,
                        ["packages"] = new JsonArray
                        {
                            new JsonObject
                            {
                                ["file_name"] = "prologue_performances",
                                ["package_version"] = overrideVersion,
                                ["file_path"] = "Master",
                                ["file_hash"] = overrideHash,
                                ["file_size"] = overrideBytes.Length,
                                ["package_type"] = "1",
                                ["package_id"] = "0",
                                ["remote_path"] =
                                    $"Master/prologue_performances_{overrideVersion}.pack",
                                ["storage_path"] =
                                    $"prologue_performances_{overrideVersion}.pack"
                            }
                        }
                    }.ToJsonString());
            }

            firstPackagePath = firstPath
                ?? throw new InvalidOperationException("The synthetic package scope is empty.");
            ExpectedPackages = expected.AsReadOnly();
            File.WriteAllText(
                Path.Combine(root, "resource-snapshot.json"),
                new JsonObject
                {
                    ["format_version"] = 1,
                    ["archive_sha256"] = ArchiveSha256,
                    ["counts"] = new JsonObject
                    {
                        ["manifest_entries"] = 48,
                        ["archive_pack_entries"] = 48,
                        ["verified_packages"] = 48,
                        ["missing_packages"] = 0,
                        ["unmatched_packages"] = 0
                    },
                    ["packages"] = packages
                }.ToJsonString());
        }

        public string ArchiveSha256 { get; }

        public IReadOnlyList<Event1StageSixToTenEvidenceCatalog.PhysicalPackageEvidence>
        ExpectedPackages
        { get; }

        public ResourceCatalog CreateCatalog() => new(
            new TestHostEnvironment { ContentRootPath = root },
            Options.Create(new ResourceCatalogOptions
            {
                ContentRoot = Path.Combine(root, "content"),
                SnapshotPath = Path.Combine(root, "resource-snapshot.json"),
                OverrideContentRoot = localizedProloguePath is null
                    ? string.Empty
                    : Path.Combine(root, "override-content"),
                OverrideSnapshotPath = localizedProloguePath is null
                    ? string.Empty
                    : Path.Combine(root, "resource-overrides.json"),
                RequireSnapshot = true,
                VerifyContentHashes = false
            }),
            NullLogger<ResourceCatalog>.Instance);

        public void TamperFirstPackageWithSameLength()
        {
            var bytes = File.ReadAllBytes(firstPackagePath);
            bytes[0] ^= 0xff;
            File.WriteAllBytes(firstPackagePath, bytes);
        }

        public void TamperLocalizedPrologueWithSameLength()
        {
            var path = localizedProloguePath
                ?? throw new InvalidOperationException("No localized prologue is configured.");
            var bytes = File.ReadAllBytes(path);
            bytes[0] ^= 0xff;
            File.WriteAllBytes(path, bytes);
        }

        public void Dispose()
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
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
