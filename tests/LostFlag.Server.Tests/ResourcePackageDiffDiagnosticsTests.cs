using System.Security.Cryptography;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Configuration;
using LostFlag.Server.Resources;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class ResourcePackageDiffDiagnosticsTests
{
    [Theory]
    [InlineData("events", "202711288934")]
    [InlineData("shop_categories", "202811300006")]
    public void HistoricalHigherCalendarVersionsCannotHideCurrentRelease(string name, string installed)
    {
        using var fixture = new Fixture(withCandidate: true, candidateName: name,
            candidateVersion: "202611301071", candidateFilePath: "Master");
        var service = fixture.Service(new CapturingLogger<ResourcePackageService>());
        Assert.Single(service.BuildResponse(Request("1", new JsonObject { [name] = installed }))["packages"]!.AsArray());
        Assert.Empty(service.BuildResponse(Request("1", new JsonObject { [name] = "202611301071" }))["packages"]!.AsArray());
        Assert.Single(service.BuildResponse(Request("1", new JsonObject { [name] = new JsonObject {
            ["package_version"] = installed, ["file_hash"] = new string('0',128) } }))["packages"]!.AsArray());
    }
    [Theory]
    [InlineData("2026102801", "storyvoice-native-20261028", false)]
    [InlineData("2026102802", "storyvoice-native-20261028", true)]
    [InlineData("2026102801", "another-release", true)]
    public void Client193DirectionReleaseIsNotAdvertisedButFutureUpdatesRemain(
        string version, string storageRoot, bool expected)
    {
        using var fixture = new Fixture(withCandidate: true, withSecondTypePackage: true,
            candidateVersion: version, candidateName: "StoryData/10010001/direction",
            candidateStorage: storageRoot + "/StoryData/10010001/direction_" + version + ".pack",
            candidateFilePath: "Master");
        var service = fixture.Service(new CapturingLogger<ResourcePackageService>());
        foreach (var installed in new[] {new JsonObject(), new JsonObject {
            ["StoryData/10010001/direction"] = "2026100102"}, new JsonObject {
            ["StoryData/10010001/direction"] = new JsonObject {
                ["package_version"] = "2026100102", ["file_hash"] = new string('0',128)}}})
        {
            Assert.Equal(expected ? 1 : 0, service.BuildResponse(Request("1", installed))["packages"]!.AsArray().Count);
            Assert.Single(service.BuildResponse(Request("2", installed.DeepClone().AsObject()))["packages"]!.AsArray());
        }
    }

    [Fact]
    public void MatchingCandidateIsReturnedAndLogsRequestTypeAndNoWarning()
    {
        using var fixture = new Fixture(withCandidate: true);
        var logger = new CapturingLogger<ResourcePackageService>();

        var response = fixture.Service(logger).BuildResponse(Request("1"));

        Assert.Single(response["packages"]!.AsArray());
        var info = Assert.Single(logger.Entries, entry => entry.Level == LogLevel.Information);
        Assert.Contains("request_types=1", info.Message);
        Assert.Contains("rejected_type=0", info.Message);
        Assert.DoesNotContain(logger.Entries, entry => entry.Level == LogLevel.Warning);
    }

    /// <summary>
    /// The imported snapshot labels every package package_type "1", but the
    /// native client asks for type "2" on some screens. Rejecting those
    /// requests left the client with no item icons and no hot-fix packages, so
    /// a type the catalog never publishes now means "no type restriction".
    /// </summary>
    [Fact]
    public void RequestForATypeTheCatalogNeverPublishesIsNotFiltered()
    {
        using var fixture = new Fixture(withCandidate: true);
        var logger = new CapturingLogger<ResourcePackageService>();

        var response = fixture.Service(logger).BuildResponse(Request("2"));

        Assert.Single(response["packages"]!.AsArray());
        var info = Assert.Single(logger.Entries, entry => entry.Level == LogLevel.Information);
        Assert.Contains("request_types=2", info.Message);
        Assert.Contains("rejected_type=0", info.Message);
        Assert.DoesNotContain(logger.Entries, entry => entry.Level == LogLevel.Warning);
    }

    [Theory]
    [InlineData("1")]
    [InlineData("2")]
    public void NativeChapterIdsCannotBecomeTheWholeHotfixCatalog(string packageType)
    {
        using var fixture = new Fixture(withCandidate: true);
        var logger = new CapturingLogger<ResourcePackageService>();
        var request = Request(packageType);
        request["package_type_ids"]![0]!["ids"] = new JsonArray(10010001L);

        var response = fixture.Service(logger).BuildResponse(request);

        Assert.Empty(response["packages"]!.AsArray());
        var info = Assert.Single(logger.Entries, entry => entry.Level == LogLevel.Information);
        Assert.Contains("ids=1", info.Message);
        Assert.Contains("request_id_sample=10010001", info.Message);
        Assert.Contains("returned=0 bytes=0", info.Message);
    }

    [Theory]
    [InlineData("1")]
    [InlineData("2")]
    public void NativeIdsPreserveMatchingIdsAndInstalledVersionFiltering(string packageType)
    {
        using var fixture = new Fixture(withCandidate: true);
        var service = fixture.Service(new CapturingLogger<ResourcePackageService>());
        var request = Request(packageType);
        request["package_type_ids"]![0]!["ids"] = new JsonArray(0L);
        Assert.Single(service.BuildResponse(request)["packages"]!.AsArray());
        request["package_versions"]!["candidate"] = "2";
        Assert.Empty(service.BuildResponse(request)["packages"]!.AsArray());
    }

    [Theory]
    [InlineData("1")]
    [InlineData("2")]
    public void ExplicitEmptyNativeIdsKeepGeneralHotfixCompatibility(string packageType)
    {
        using var fixture = new Fixture(withCandidate: true);
        var request = Request(packageType);
        request["package_type_ids"]![0]!["ids"] = new JsonArray();
        Assert.Single(fixture.Service(new CapturingLogger<ResourcePackageService>())
            .BuildResponse(request)["packages"]!.AsArray());
    }

    [Theory]
    [InlineData("null")]
    [InlineData("100100")]
    [InlineData("{}")]
    [InlineData("[{}]")]
    [InlineData("[null]")]
    [InlineData("[\"\"]")]
    public void MalformedNativeIdsCannotFallBackToTheWholeCatalog(string json)
    {
        using var fixture = new Fixture(withCandidate: true);
        var request = Request("2");
        request["package_type_ids"]![0]!["ids"] = JsonNode.Parse(json);
        Assert.Throws<LostFlag.Server.Protocol.ProtocolException>(() =>
            fixture.Service(new CapturingLogger<ResourcePackageService>()).BuildResponse(request));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NativeAndLegacyNestedIdsShareTheExistingTotalLimit(bool mixedShapes)
    {
        using var fixture = new Fixture(withCandidate: true);
        var ids = new JsonArray();
        for (long i = 0; i < ResourcePackageService.MaxPackageTypeIds; i++) ids.Add(i);
        var request = Request("2");
        request["package_type_ids"]![0]!["ids"] = ids;
        // Exactly the limit remains a valid request.
        fixture.Service(new CapturingLogger<ResourcePackageService>()).BuildResponse(request);
        request["package_type_ids"]!.AsArray().Add(mixedShapes
            ? new JsonObject { ["package_type"] = 2L, ["package_type_ids"] = new JsonArray(100100L) }
            : new JsonObject { ["type"] = 2L, ["ids"] = new JsonArray(100100L) });
        Assert.Throws<LostFlag.Server.Protocol.ProtocolException>(() =>
            fixture.Service(new CapturingLogger<ResourcePackageService>()).BuildResponse(request));
    }

    /// <summary>
    /// A type the catalog does publish is still matched exactly, so the
    /// relaxation above cannot leak packages of the wrong type.
    /// </summary>
    [Fact]
    public void RequestForAPublishedTypeStillExcludesOtherTypes()
    {
        using var fixture = new Fixture(withCandidate: true, withSecondTypePackage: true);
        var logger = new CapturingLogger<ResourcePackageService>();

        var response = fixture.Service(logger).BuildResponse(Request("2"));

        var package = Assert.IsType<JsonObject>(
            Assert.Single(response["packages"]!.AsArray()));
        Assert.Equal("2", package["package_type"]!.GetValue<string>());
        Assert.Equal("other", package["file_name"]!.GetValue<string>());
        var info = Assert.Single(logger.Entries, entry => entry.Level == LogLevel.Information);
        Assert.Contains("rejected_type=1", info.Message);
    }

    [Fact]
    public void CurrentCandidateIsRejectedAndStillProducesWarning()
    {
        using var fixture = new Fixture(withCandidate: true);
        var logger = new CapturingLogger<ResourcePackageService>();

        var response = fixture.Service(logger).BuildResponse(Request(
            "1",
            new JsonObject
            {
                ["candidate"] = new JsonObject
                {
                    ["package_version"] = "2",
                    ["file_hash"] = fixture.CandidateHash
                }
            }));

        Assert.Empty(response["packages"]!.AsArray());
        var info = Assert.Single(logger.Entries, entry => entry.Level == LogLevel.Information);
        Assert.Contains("rejected_current=1", info.Message);
        Assert.Contains(logger.Entries, entry => entry.Level == LogLevel.Warning);
    }

    [Fact]
    public void NoCandidatesDoesNotProduceWarning()
    {
        using var fixture = new Fixture(withCandidate: false);
        var logger = new CapturingLogger<ResourcePackageService>();

        var response = fixture.Service(logger).BuildResponse(Request("1"));

        Assert.Empty(response["packages"]!.AsArray());
        Assert.DoesNotContain(logger.Entries, entry => entry.Level == LogLevel.Warning);
    }

    [Theory]
    [InlineData("1", "1", true, false, true)]
    [InlineData("2", "1", false, false, true)]
    [InlineData("1", "2026092700", true, true, true)]
    [InlineData("2", "2026092700", false, true, true)]
    [InlineData("1", "202610139010", true, true, true)]
    [InlineData("2", "202610139010", false, false, true)]
    [InlineData("1", "0", true, false, false)]
    [InlineData("2", "0", false, true, false)]
    [InlineData("1", "invalid", false, false, false)]
    public void IdenticalBaseContentDoesNotRequireAnotherDownload(
        string packageType, string installedVersion, bool withHash, bool missingBase, bool current)
    {
        using var fixture = new Fixture(withCandidate: true, unchangedCandidate: true,
            missingBase: missingBase, candidateVersion: "202610139010");
        var installed = withHash
            ? (JsonNode)new JsonObject { ["package_version"] = installedVersion,
                ["file_hash"] = fixture.CandidateHash }
            : JsonValue.Create(installedVersion)!;
        // Exercise both native scalar versions and optional hash-bearing maps.
        var response = fixture.Service(new CapturingLogger<ResourcePackageService>()).BuildResponse(
            Request(packageType,
                new JsonObject { ["candidate"] = installed }));
        Assert.Equal(current ? 0 : 1, response["packages"]!.AsArray().Count);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void ChangedOrMissingOrCorruptContentStillDownloads(bool unchangedCandidate, bool missingBase)
    {
        using var fixture = new Fixture(withCandidate: true, unchangedCandidate: unchangedCandidate,
            missingBase: missingBase, candidateVersion: "202610139010");
        var service = fixture.Service(new CapturingLogger<ResourcePackageService>());
        Assert.Single(service.BuildResponse(Request("1"))["packages"]!.AsArray());
        Assert.Single(service.BuildResponse(Request("1", new JsonObject {
            ["candidate"] = new JsonObject { ["package_version"] = "202610139010",
                ["file_hash"] = new string('0', 128) }
        }))["packages"]!.AsArray());
        if (!unchangedCandidate)
            Assert.Single(service.BuildResponse(Request("1", new JsonObject {
                ["candidate"] = "2026092700"
            }))["packages"]!.AsArray());
        Assert.Empty(service.BuildResponse(Request("1", new JsonObject {
            ["candidate"] = "202610139010"
        }))["packages"]!.AsArray());
    }

    private static JsonObject Request(string packageType, JsonObject? installed = null)
    {
        return new JsonObject
        {
            ["package_type_ids"] = new JsonArray(new JsonObject { ["type"] = packageType }),
            ["package_versions"] = installed ?? new JsonObject()
        };
    }

    [Theory]
    [InlineData("1", "2026092802", false, false, "2026100201", false)]
    [InlineData("2", "2026092802", false, false, "2026100201", false)]
    [InlineData("1", "57201", true, false, "2026100201", false)]
    [InlineData("2", "2026092802", true, false, "2026100201", false)]
    [InlineData("1", "2026092802", true, true, "2026100201", false)]
    [InlineData("1", "2026100201", false, false, "2026100201", true)]
    [InlineData("2", "2026100201", true, false, "2026100201", true)]
    [InlineData("1", "2026100201", true, true, "2026100201", false)]
    [InlineData("1", "2026100201", false, false, "2026101401", false)]
    [InlineData("2", "2026092802", false, false, "2026101401", false)]
    [InlineData("1", "2026101401", false, false, "2026101401", true)]
    [InlineData("2", "2026101401", true, false, "2026101401", true)]
    public void PromotionRepairRequiresPublishedVersionDespiteIdenticalBaseContent(
        string packageType, string installedVersion, bool withHash, bool corruptHash,
        string publishedVersion, bool current)
    {
        // n1 claimed 2026092802 but omitted the promotion file. The repaired
        // full table equals the native base, whose lower version cannot prove
        // that the client received the mandatory repair.
        using var fixture = new Fixture(withCandidate: true, unchangedCandidate: true,
            missingBase: true, candidateVersion: publishedVersion,
            candidateName: "unit_promotions", baseVersion: "57201");
        JsonNode installed = withHash
            ? new JsonObject { ["package_version"] = installedVersion,
                ["file_hash"] = corruptHash ? new string('0', 128) : fixture.CandidateHash }
            : JsonValue.Create(installedVersion)!;
        var service = fixture.Service(new CapturingLogger<ResourcePackageService>());
        var response = service.BuildResponse(Request(packageType,
            new JsonObject { ["unit_promotions"] = installed }));
        Assert.Equal(current ? 0 : 1, response["packages"]!.AsArray().Count);
        Assert.Single(service.BuildResponse(Request(packageType))["packages"]!.AsArray());
        if (!current)
        {
            var package = response["packages"]![0]!;
            Assert.Equal("unit_promotions", package["file_name"]!.GetValue<string>());
            Assert.Equal(publishedVersion, package["package_version"]!.GetValue<string>());
        }
    }

    private sealed class Fixture : IDisposable
    {
        private readonly string root = Path.Combine(
            Path.GetTempPath(), "lf-resource-diff-" + Guid.NewGuid().ToString("N"));
        private readonly string contentRoot;
        private readonly string overrideContentRoot;
        private readonly string snapshotPath;
        private readonly string overrideSnapshotPath;

        public Fixture(bool withCandidate, bool withSecondTypePackage = false,
            bool unchangedCandidate = false, bool missingBase = false, string candidateVersion = "2",
            string candidateName = "candidate", string baseVersion = "1",
            string candidateStorage = "candidate.pack", string candidateFilePath = "Android/Test")
        {
            contentRoot = Path.Combine(root, "content");
            overrideContentRoot = Path.Combine(root, "override-content");
            snapshotPath = Path.Combine(root, "snapshot.json");
            overrideSnapshotPath = Path.Combine(root, "overrides.json");
            Directory.CreateDirectory(Path.Combine(contentRoot, "opaque"));
            Directory.CreateDirectory(overrideContentRoot);

            var baseBytes = "base"u8.ToArray();
            File.WriteAllBytes(Path.Combine(contentRoot, "opaque", "candidate.pack"), baseBytes);
            if (missingBase) File.Delete(Path.Combine(contentRoot, "opaque", "candidate.pack"));
            var basePackage = Package(candidateName, baseVersion, baseBytes, "opaque/candidate.pack");
            basePackage["file_path"] = candidateFilePath;
            basePackage["remote_path"] = candidateFilePath + "/" + candidateName + "_" + baseVersion + ".pack";
            var basePackages = new JsonArray
            {
                basePackage
            };
            if (withSecondTypePackage)
            {
                var otherBytes = "other"u8.ToArray();
                File.WriteAllBytes(Path.Combine(contentRoot, "opaque", "other.pack"), otherBytes);
                basePackages.Add(
                    Package("other", "1", otherBytes, "opaque/other.pack", packageType: "2"));
            }

            File.WriteAllText(snapshotPath, Snapshot(basePackages).ToJsonString());

            if (withCandidate)
            {
                var candidateBytes = unchangedCandidate ? baseBytes : "candidate"u8.ToArray();
                CandidateHash = Convert.ToHexString(SHA512.HashData(candidateBytes)).ToLowerInvariant();
                var candidatePath = Path.Combine(overrideContentRoot, candidateStorage);
                Directory.CreateDirectory(Path.GetDirectoryName(candidatePath)!);
                File.WriteAllBytes(candidatePath, candidateBytes);
                var candidate = Package(candidateName, candidateVersion, candidateBytes, candidateStorage);
                candidate["file_path"] = candidateFilePath;
                candidate["remote_path"] = candidateFilePath + "/" + candidateName + "_" + candidateVersion + ".pack";
                var overridePackages = new JsonArray
                {
                    candidate
                };
                if (withSecondTypePackage)
                {
                    var otherBytes = "other-override"u8.ToArray();
                    File.WriteAllBytes(
                        Path.Combine(overrideContentRoot, "other.pack"),
                        otherBytes);
                    overridePackages.Add(
                        Package("other", "2", otherBytes, "other.pack", packageType: "2"));
                }

                File.WriteAllText(overrideSnapshotPath, new JsonObject
                {
                    ["format_version"] = 1,
                    ["packages"] = overridePackages
                }.ToJsonString());
            }
        }

        public string CandidateHash { get; } = string.Empty;

        public ResourcePackageService Service(ILogger<ResourcePackageService> logger)
        {
            var options = new ResourceCatalogOptions
            {
                ContentRoot = contentRoot,
                SnapshotPath = snapshotPath,
                RequireSnapshot = true,
                AllowMissingPackages = true,
                OverrideContentRoot = Directory.Exists(overrideContentRoot) && File.Exists(overrideSnapshotPath)
                    ? overrideContentRoot
                    : string.Empty,
                OverrideSnapshotPath = File.Exists(overrideSnapshotPath) ? overrideSnapshotPath : string.Empty
            };
            var catalog = new ResourceCatalog(
                new TestHost(root),
                Options.Create(options),
                new CapturingLogger<ResourceCatalog>());
            catalog.Initialize();
            var beta = Options.Create(new PublicBetaOptions
            {
                Enabled = true,
                ReleaseManifestPath = Path.Combine(root, "missing-release.json")
            });
            return new ResourcePackageService(
                catalog,
                Options.Create(new ResourceCatalogOptions()),
                beta,
                new ReleaseManifestService(new TestHost(root), beta),
                logger);
        }

        public void Dispose() => Directory.Delete(root, recursive: true);

        private static JsonObject Snapshot(JsonArray packages)
        {
            return new JsonObject
            {
                ["format_version"] = 1,
                ["archive_sha256"] = new string('a', 64),
                ["counts"] = new JsonObject
                {
                    ["manifest_entries"] = packages.Count,
                    ["archive_pack_entries"] = packages.Count,
                    ["verified_packages"] = packages.Count,
                    ["missing_packages"] = 0,
                    ["unmatched_packages"] = 0
                },
                ["packages"] = packages
            };
        }

        private static JsonObject Package(
            string fileName,
            string version,
            byte[] bytes,
            string storagePath,
            string packageType = "1")
        {
            var hash = Convert.ToHexString(SHA512.HashData(bytes)).ToLowerInvariant();
            return new JsonObject
            {
                ["file_name"] = fileName,
                ["package_version"] = version,
                ["file_path"] = "Android/Test",
                ["file_hash"] = hash,
                ["file_size"] = bytes.Length,
                ["package_type"] = packageType,
                ["package_id"] = "0",
                ["remote_path"] = $"Android/Test/{fileName}_{version}.pack",
                ["storage_path"] = storagePath,
                ["archive_member"] = $"jp.aquaplus.utawarelf/files/dl/{storagePath}"
            };
        }
    }

    private sealed class TestHost(string root) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = Environments.Development;
        public string ApplicationName { get; set; } = "LostFlag.Server.Tests";
        public string ContentRootPath { get; set; } = root;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];

        public IDisposable BeginScope<TState>(TState state) where TState : notnull => NoopScope.Instance;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            Entries.Add((logLevel, formatter(state, exception)));
        }

        private sealed class NoopScope : IDisposable
        {
            public static NoopScope Instance { get; } = new();
            public void Dispose() { }
        }
    }
}
