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

public sealed class LaunchGachaUiReleaseTests
{
    private static readonly DateTimeOffset TestNow = new(2026, 10, 16, 12, 0, 0, TimeSpan.Zero);
    [Theory]
    [InlineData(-1, false, 0)]
    [InlineData(0, false, 1)]
    [InlineData(1, false, 0)]
    [InlineData(0, true, 0)]
    public void ReusedOriginalPoolIsReturnedOnlyWhenOpenAndMissing(int hours, bool installed, int expected)
    {
        using var fixture = new Fixture();
        var original = fixture.Package(30538);
        original["archive_member"] = "original/files/dl/" + original["storage_path"]!.GetValue<string>();
        File.WriteAllText(Path.Combine(fixture.Root, "snapshot.json"), new JsonObject {
            ["format_version"] = 1, ["archive_sha256"] = new string('a', 64),
            ["counts"] = new JsonObject { ["verified_packages"] = 1, ["manifest_entries"] = 1,
                ["archive_pack_entries"] = 1, ["missing_packages"] = 0, ["unmatched_packages"] = 0 },
            ["packages"] = new JsonArray(original)
        }.ToJsonString());
        fixture.MakeCumulative(new HashSet<string>(["Gacha_30538"], StringComparer.Ordinal));
        var catalog = fixture.Catalog();
        var reused = Assert.Single(catalog.GetDownloadPackages(true), p => p.FileName == "Gacha_30538");
        Assert.True(catalog.IsGachaUiPackage(reused));
        Assert.True(catalog.TryGetStaticFile(reused.RemotePath, out _));
        var response = fixture.Service(new LaunchGachaOptions { Pools = [Schedule(30538, TestNow, TestNow.AddHours(1))] },
            TestNow.AddHours(hours)).BuildResponse(Request(installed ? new JsonObject { ["Gacha_30538"] = "60000" } : null));
        Assert.Equal(expected, response["packages"]!.AsArray().Count);
        if (expected == 1) Assert.Equal("Gacha_30538", response["packages"]![0]!["file_name"]!.GetValue<string>());
    }
    [Theory]
    [InlineData("valid")]
    [InlineData("missing")]
    [InlineData("duplicate")]
    [InlineData("unexpected")]
    [InlineData("reuse_missing")]
    public void ScheduledReleaseRequiresExactPlanAndOriginalReuse(string defect)
    {
        using var fixture = new Fixture();
        var originals = new HashSet<string>(["Gacha_30535", "Gacha_30538", "Gacha_30539"], StringComparer.Ordinal);
        var ids = LaunchGachaUiRelease.PoolIds.Concat([30001, 90010]).Concat(LaunchGachaUiRelease.PlannedPoolIds).Distinct().ToArray();
        fixture.Document["scope"] = "cumulative_scheduled_91_gacha_ui_release";
        fixture.Document["provenance"] = "local_composite_original_characters_and_localized_titles";
        fixture.Document["resources"] = new JsonArray(ids.Where(id => !originals.Contains($"Gacha_{id}")).Select(fixture.Package).ToArray());
        fixture.Document["reused_original_pool_ids"] = new JsonArray(30535, 30538, 30539);
        var resources = fixture.Document["resources"]!.AsArray();
        if (defect == "missing") resources.RemoveAt(0);
        if (defect == "duplicate") resources.Add(resources[0]!.DeepClone());
        if (defect == "unexpected") resources[0] = fixture.Package(99999);
        if (defect == "reuse_missing") fixture.Document["reused_original_pool_ids"] = new JsonArray(30538, 30539);
        fixture.Save();
        if (defect == "valid") Assert.Equal(98, LaunchGachaUiRelease.Load(fixture.Manifest, fixture.Digest, originals).Files.Count);
        else Assert.Throws<InvalidDataException>(() => LaunchGachaUiRelease.Load(fixture.Manifest, fixture.Digest, originals));
    }

    [Theory]
    [InlineData("valid")]
    [InlineData("missing")]
    [InlineData("duplicate")]
    [InlineData("unexpected")]
    [InlineData("reuse_missing")]
    [InlineData("tampered")]
    public void RebalanceReleaseAddsOnly30199AndKeepsScheduledLoginGate(string defect)
    {
        using var fixture = new Fixture();
        var originals = new HashSet<string>(["Gacha_30535", "Gacha_30538", "Gacha_30539"], StringComparer.Ordinal);
        var ids = LaunchGachaUiRelease.PoolIds.Concat([30001, 90010, 30199])
            .Concat(LaunchGachaUiRelease.PlannedPoolIds).Distinct();
        fixture.Document["scope"] = "cumulative_scheduled_92_gacha_ui_release";
        fixture.Document["provenance"] = "local_composite_original_characters_and_localized_titles";
        fixture.Document["resources"] = new JsonArray(ids.Where(id => !originals.Contains($"Gacha_{id}"))
            .Select(fixture.Package).ToArray());
        fixture.Document["reused_original_pool_ids"] = new JsonArray(30535, 30538, 30539);
        var resources = fixture.Document["resources"]!.AsArray();
        var added = resources.Single(p => p!["file_name"]!.GetValue<string>() == "Gacha_30199")!;
        if (defect == "missing") resources.Remove(added);
        if (defect == "duplicate") resources.Add(added.DeepClone());
        if (defect == "unexpected") resources.Add(fixture.Package(99999));
        if (defect == "reuse_missing") fixture.Document["reused_original_pool_ids"] = new JsonArray(30538, 30539);
        if (defect == "tampered") File.AppendAllText(Path.Combine(fixture.Root, "Gacha/30199/Gacha_30199.pack"), "bad");
        fixture.Save();
        if (defect != "valid")
        {
            Assert.Throws<InvalidDataException>(() => LaunchGachaUiRelease.Load(fixture.Manifest, fixture.Digest, originals));
            return;
        }
        Assert.Equal(99, LaunchGachaUiRelease.Load(fixture.Manifest, fixture.Digest, originals).Files.Count);
        fixture.Document["reused_original_pool_ids"] = new JsonArray();
        foreach (var id in new[] { 30535, 30538, 30539 }) fixture.Document["resources"]!.AsArray().Add(fixture.Package(id));
        fixture.Save();
        var schedule = new LaunchGachaOptions { Pools = [Schedule(30199, TestNow, TestNow.AddHours(1))] };
        foreach (var hours in new[] { -1, 0, 1 })
        {
            var response = fixture.Service(schedule, TestNow.AddHours(hours)).BuildResponse(Request());
            Assert.Equal(hours == 0 ? 1 : 0, response["packages"]!.AsArray().Count);
            if (hours == 0) Assert.Equal("Gacha_30199", response["packages"]![0]!["file_name"]!.GetValue<string>());
        }
    }

    [Theory]
    [InlineData("valid")]
    [InlineData("missing")]
    [InlineData("duplicate")]
    [InlineData("unexpected")]
    public void Year2026ReleaseRequiresExactCumulativePools(string defect)
    {
        using var fixture = new Fixture();
        fixture.Document["scope"] = "cumulative_year2026_gacha_ui_release";
        fixture.Document["provenance"] = "local_composite_original_characters_and_localized_titles";
        var ids = LaunchGachaUiRelease.PoolIds.Concat([30001, 90010]).Concat(LaunchGachaUiRelease.Year2026PoolIds);
        fixture.Document["resources"] = new JsonArray(ids.Select(fixture.Package).ToArray());
        var resources = fixture.Document["resources"]!.AsArray();
        if (defect == "missing") resources.RemoveAt(0);
        if (defect == "duplicate") resources.Add(resources[0]!.DeepClone());
        if (defect == "unexpected") resources[0] = fixture.Package(99999);
        fixture.Save();
        if (defect == "valid") Assert.Equal(28, LaunchGachaUiRelease.Load(fixture.Manifest, fixture.Digest, new HashSet<string>()).Files.Count);
        else Assert.Throws<InvalidDataException>(() => LaunchGachaUiRelease.Load(fixture.Manifest, fixture.Digest, new HashSet<string>()));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CumulativeReleaseRequiresAllPoolsAndReusesExactOriginalArchives(bool reuseOriginals)
    {
        using var fixture = new Fixture();
        var originals = reuseOriginals
            ? new HashSet<string>(["Gacha_30538", "Gacha_30539"], StringComparer.Ordinal)
            : new HashSet<string>(StringComparer.Ordinal);
        fixture.MakeCumulative(originals);
        var release = LaunchGachaUiRelease.Load(fixture.Manifest, fixture.Digest, originals);
        Assert.Equal(121 - originals.Count, release.Files.Count);
        Assert.DoesNotContain(release.Files, file => originals.Contains(file.Package.FileName));
    }

    [Theory]
    [InlineData("missing_pool")]
    [InlineData("duplicate_pool")]
    [InlineData("missing_reuse")]
    [InlineData("duplicate_reuse")]
    [InlineData("invented_reuse")]
    [InlineData("overwrite_original")]
    public void CumulativeReleaseRejectsIncompleteOrInventedReuse(string defect)
    {
        using var fixture = new Fixture();
        var originals = new HashSet<string>(["Gacha_30538", "Gacha_30539"], StringComparer.Ordinal);
        fixture.MakeCumulative(originals);
        var resources = fixture.Document["resources"]!.AsArray();
        var reused = fixture.Document["reused_original_pool_ids"]!.AsArray();
        switch (defect)
        {
            case "missing_pool": resources.RemoveAt(0); break;
            case "duplicate_pool": resources.Add(resources[0]!.DeepClone()); break;
            case "missing_reuse": reused.RemoveAt(0); break;
            case "duplicate_reuse": reused.Add(30538); break;
            case "invented_reuse": reused[0] = 30535; break;
            case "overwrite_original": resources.Add(fixture.Package(30538)); break;
        }
        fixture.Save();
        Assert.Throws<InvalidDataException>(() => LaunchGachaUiRelease.Load(fixture.Manifest, fixture.Digest, originals));
    }

    [Fact]
    public void ExpandedReleaseAddsFirstPoolAndRejectsMissingOrDuplicatePool()
    {
        using var fixture = new Fixture();
        fixture.Document["scope"] = "bounded_nine_gacha_ui_release";
        fixture.Document["provenance"] = "local_composite_original_characters_and_localized_titles";
        var packages = fixture.Document["resources"]!.AsArray();
        var first = packages[0]!.DeepClone().AsObject();
        first["file_name"] = "Gacha_30001";
        first["file_path"] = "Android/Gacha/30001";
        first["storage_path"] = "Gacha/30001/Gacha_30001.pack";
        first["remote_path"] = "Android/Gacha/30001/Gacha_30001_60000.pack";
        Directory.CreateDirectory(Path.Combine(fixture.Root, "Gacha/30001"));
        File.WriteAllBytes(Path.Combine(fixture.Root, "Gacha/30001/Gacha_30001.pack"), [1, 2, 3, 4]);
        fixture.Save();
        Assert.Equal(0, fixture.Catalog().GachaUiPackageCount);
        packages.Add(first);
        fixture.Save();
        Assert.Equal(9, fixture.Catalog().GachaUiPackageCount);
        packages.Add(first.DeepClone());
        fixture.Save();
        Assert.Equal(0, fixture.Catalog().GachaUiPackageCount);
    }

    [Fact]
    public void LocalArtIsDownloadableAndAvailableToPoolGateWithoutChangingOriginalArchiveCounts()
    {
        using var fixture = new Fixture();
        var catalog = fixture.Catalog();
        Assert.Equal(8, catalog.GachaUiPackageCount);
        Assert.Equal(0, catalog.AvailablePackageCount);
        Assert.Equal(0, catalog.OverridePackageCount);
        var packagesByPath = catalog.GetDownloadPackages(false).GroupBy(p => p.FilePath)
            .ToDictionary(g => g.Key, g => g.ToArray());
        foreach (var id in LaunchGachaUiRelease.PoolIds)
        {
            var package = Assert.Single(packagesByPath[$"Android/Gacha/{id}"]);
            Assert.True(catalog.TryGetStaticFile(package.RemotePath, out var file));
            Assert.Equal(package.FileSize, new FileInfo(file.AbsolutePath).Length);
            Assert.False(catalog.IsSourcePackageAvailable(package.RemotePath));
        }
        var beta = Options.Create(new PublicBetaOptions { Enabled = true, ReleaseManifestPath = "absent.json" });
        var response = new ResourcePackageService(catalog, Options.Create(new ResourceCatalogOptions()), beta,
            new ReleaseManifestService(new Host(fixture.Root), beta), NullLogger<ResourcePackageService>.Instance)
            .BuildResponse(new JsonObject { ["package_type_ids"] = new JsonArray("1"), ["package_versions"] = new JsonObject() });
        Assert.Equal(8, response["packages"]!.AsArray().Count);
        var disabled = fixture.Catalog(false);
        Assert.Equal(0, disabled.GachaUiPackageCount);
        Assert.Empty(disabled.GetDownloadPackages(true));
        Assert.False(disabled.TryGetStaticFile(catalog.GetDownloadPackages(true)[0].RemotePath, out _));
    }

    [Fact]
    public void ResourceDiffReturnsOnlyThePoolOpenAtLoginTime()
    {
        using var fixture = new Fixture();
        var response = fixture.Service(
                new LaunchGachaOptions
                {
                    Pools =
                    [
                        Schedule(30002, TestNow.AddHours(-1), TestNow.AddHours(1)),
                        Schedule(30003, TestNow.AddHours(1), TestNow.AddHours(2))
                    ]
                },
                TestNow)
            .BuildResponse(Request());

        var package = Assert.Single(response["packages"]!.AsArray());
        Assert.Equal("Gacha_30002", package!["file_name"]!.GetValue<string>());
    }

    [Fact]
    public void ResourceDiffReturnsTwoPoolsWhenTheirWindowsOverlap()
    {
        using var fixture = new Fixture();
        var response = fixture.Service(
                new LaunchGachaOptions
                {
                    Pools =
                    [
                        Schedule(30002, TestNow, TestNow.AddHours(1)),
                        Schedule(30003, TestNow.AddMinutes(-1), TestNow.AddMinutes(1))
                    ]
                },
                TestNow)
            .BuildResponse(Request());

        Assert.Equal(
            ["Gacha_30002", "Gacha_30003"],
            response["packages"]!.AsArray()
                .Select(node => node!["file_name"]!.GetValue<string>())
                .Order());
    }

    [Fact]
    public void ResourceDiffIncludesStartButExcludesEndBoundary()
    {
        using var fixture = new Fixture();
        var response = fixture.Service(
                new LaunchGachaOptions
                {
                    Pools =
                    [
                        Schedule(30002, TestNow, TestNow.AddHours(1)),
                        Schedule(30003, TestNow.AddHours(-1), TestNow)
                    ]
                },
                TestNow)
            .BuildResponse(Request());

        var package = Assert.Single(response["packages"]!.AsArray());
        Assert.Equal("Gacha_30002", package!["file_name"]!.GetValue<string>());
    }

    [Fact]
    public void ResourceDiffDoesNotReturnInstalledCurrentActivePool()
    {
        using var fixture = new Fixture();
        var installed = new JsonObject
        {
            ["Gacha_30002"] = new JsonObject
            {
                ["package_version"] = "60000",
                ["file_hash"] = Convert.ToHexString(SHA512.HashData([1, 2, 3, 4])).ToLowerInvariant()
            }
        };
        var response = fixture.Service(
                new LaunchGachaOptions
                {
                    Pools = [Schedule(30002, TestNow.AddHours(-1), TestNow.AddHours(1))]
                },
                TestNow)
            .BuildResponse(Request(installed));

        Assert.Empty(response["packages"]!.AsArray());
    }

    [Fact]
    public void EmptyScheduleClosesGachaUiDownload()
    {
        using var fixture = new Fixture();
        var response = fixture.Service(new LaunchGachaOptions(), TestNow)
            .BuildResponse(Request());

        Assert.Empty(response["packages"]!.AsArray());
    }

    [Fact]
    public void NonUtcScheduleIsRejectedForResourceDownload()
    {
        using var fixture = new Fixture();
        var localStarts = new DateTimeOffset(2026, 10, 16, 20, 0, 0, TimeSpan.FromHours(9));
        var localEnds = localStarts.AddHours(1);
        var response = fixture.Service(
                new LaunchGachaOptions
                {
                    Pools = [Schedule(30002, localStarts, localEnds)]
                },
                TestNow)
            .BuildResponse(Request());

        Assert.Empty(response["packages"]!.AsArray());
    }

    [Fact]
    public void DuplicatePoolScheduleIsRejectedForResourceDownload()
    {
        using var fixture = new Fixture();
        var response = fixture.Service(
                new LaunchGachaOptions
                {
                    Pools =
                    [
                        Schedule(30002, TestNow.AddHours(-1), TestNow.AddHours(1)),
                        Schedule(30002, TestNow.AddHours(-2), TestNow.AddHours(2))
                    ]
                },
                TestNow)
            .BuildResponse(Request());

        Assert.Empty(response["packages"]!.AsArray());
    }

    private static LaunchGachaSchedule Schedule(int poolId, DateTimeOffset starts, DateTimeOffset ends) => new()
    {
        PoolId = poolId,
        Enabled = true,
        StartsAtUtc = starts,
        EndsAtUtc = ends
    };

    private static JsonObject Request(JsonObject? installed = null) => new()
    {
        ["package_type_ids"] = new JsonArray("1"),
        ["package_versions"] = installed ?? new JsonObject()
    };

    [Theory]
    [InlineData("missing_pool")]
    [InlineData("tampered_file")]
    [InlineData("manifest_hash")]
    [InlineData("wrong_native_path")]
    [InlineData("path_escape")]
    [InlineData("null_resources")]
    public void InvalidArtDoesNotEnterDownloadOrPoolProjectionAndDoesNotBreakBase(string defect)
    {
        using var fixture = new Fixture();
        var packages = fixture.Document["resources"]!.AsArray();
        switch (defect)
        {
            case "missing_pool": packages.RemoveAt(0); break;
            case "tampered_file": File.AppendAllText(Path.Combine(fixture.Root, "Gacha/30002/Gacha_30002.pack"), "bad"); break;
            case "manifest_hash": fixture.Digest = new string('0', 64); break;
            case "wrong_native_path": packages[0]!["file_path"] = "Android/Gacha/10001"; break;
            case "path_escape": packages[0]!["storage_path"] = "../Gacha_30002.pack"; break;
            case "null_resources": fixture.Document["resources"] = null; break;
        }
        if (defect != "manifest_hash") fixture.Save();
        var catalog = fixture.Catalog();
        Assert.True(catalog.SnapshotLoaded);
        Assert.Equal(0, catalog.GachaUiPackageCount);
        Assert.Empty(catalog.GetDownloadPackages(true));
    }

    private sealed class Fixture : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "lf-gacha-art-" + Guid.NewGuid().ToString("N"));
        public string Manifest => Path.Combine(Root, "resource-manifest.json");
        public string Digest { get; set; } = "";
        public JsonObject Document { get; }
        public Fixture()
        {
            Directory.CreateDirectory(Root);
            File.WriteAllText(Path.Combine(Root, "snapshot.json"), JsonSerializer.Serialize(new {
                format_version = 1, archive_sha256 = new string('a', 64),
                counts = new { verified_packages = 0 }, packages = Array.Empty<object>() }));
            var packages = new JsonArray();
            foreach (var id in LaunchGachaUiRelease.PoolIds)
            {
                var raw = new byte[] { 1, 2, 3, 4 };
                var storage = $"Gacha/{id}/Gacha_{id}.pack";
                Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(Root, storage))!);
                File.WriteAllBytes(Path.Combine(Root, storage), raw);
                packages.Add(JsonSerializer.SerializeToNode(new ResourcePackage {
                    FileName = $"Gacha_{id}", PackageVersion = "60000", FilePath = $"Android/Gacha/{id}",
                    StoragePath = storage, RemotePath = $"Android/Gacha/{id}/Gacha_{id}_60000.pack",
                    PackageType = "1", PackageId = "0", FileSize = raw.Length,
                    FileHash = Convert.ToHexString(SHA512.HashData(raw)).ToLowerInvariant() }));
            }
            Document = new JsonObject { ["format_version"] = 1,
                ["scope"] = "bounded_offline_eight_gacha_ui_bundle_builder",
                ["provenance"] = "local_chinese_synthetic_not_official_art", ["resources"] = packages };
            Save();
        }
        public void Save()
        {
            File.WriteAllText(Manifest, Document.ToJsonString());
            Digest = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(Manifest))).ToLowerInvariant();
        }
        public JsonNode Package(int id)
        {
            var raw = new byte[] { 1, 2, 3, 4 };
            var storage = $"Gacha/{id}/Gacha_{id}.pack";
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(Root, storage))!);
            File.WriteAllBytes(Path.Combine(Root, storage), raw);
            return JsonSerializer.SerializeToNode(new ResourcePackage {
                FileName = $"Gacha_{id}", PackageVersion = "60000", FilePath = $"Android/Gacha/{id}",
                StoragePath = storage, RemotePath = $"Android/Gacha/{id}/Gacha_{id}_60000.pack",
                PackageType = "1", PackageId = "0", FileSize = raw.Length,
                FileHash = Convert.ToHexString(SHA512.HashData(raw)).ToLowerInvariant() })!;
        }
        public void MakeCumulative(ISet<string> originals)
        {
            var ids = LaunchGachaUiRelease.PoolIds.Concat([30001, 90010])
                .Concat(FollowupGachaCatalog.PoolIds).Order().ToArray();
            Document["scope"] = "cumulative_followup_106_gacha_ui_release";
            Document["provenance"] = "local_composite_original_characters_and_localized_titles";
            Document["resources"] = new JsonArray(ids.Where(id => !originals.Contains($"Gacha_{id}"))
                .Select(Package).ToArray());
            Document["reused_original_pool_ids"] = new JsonArray(ids.Where(id => originals.Contains($"Gacha_{id}"))
                .Select(id => JsonValue.Create(id)!).ToArray<JsonNode>());
            Save();
        }
        public ResourceCatalog Catalog(bool enabled = true)
        {
            var catalog = new ResourceCatalog(new Host(Root), Options.Create(new ResourceCatalogOptions {
                ContentRoot = Root, SnapshotPath = Path.Combine(Root, "snapshot.json"), RequireSnapshot = true,
                GachaUiManifestPath = Manifest, GachaUiManifestSha256 = Digest, GachaUiEnabled = enabled }),
                NullLogger<ResourceCatalog>.Instance);
            catalog.Initialize();
            return catalog;
        }
        public ResourcePackageService Service(LaunchGachaOptions schedule, DateTimeOffset now)
        {
            var beta = Options.Create(new PublicBetaOptions { Enabled = true, ReleaseManifestPath = "absent.json" });
            return new ResourcePackageService(
                Catalog(),
                Options.Create(new ResourceCatalogOptions()),
                beta,
                new ReleaseManifestService(new Host(Root), beta),
                NullLogger<ResourcePackageService>.Instance,
                new FixedOptionsMonitor<LaunchGachaOptions>(schedule),
                new FixedTimeProvider(now));
        }

        public void Dispose() => Directory.Delete(Root, true);
    }
    private sealed class FixedOptionsMonitor<T>(T value) : IOptionsMonitor<T>
        where T : class
    {
        public T CurrentValue => value;
        public T Get(string? name) => value;
        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
    private sealed class Host(string root) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = Environments.Development;
        public string ApplicationName { get; set; } = "LostFlag.Server.Tests";
        public string ContentRootPath { get; set; } = root;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
