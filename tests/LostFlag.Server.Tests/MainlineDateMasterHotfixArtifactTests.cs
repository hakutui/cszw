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
using Xunit.Sdk;

namespace LostFlag.Server.Tests;

public sealed class MainlineDateMasterHotfixArtifactTests
{
    private const string TargetVersion = "2026100101";
    private static readonly string[] Names = ["areas", "drop_boxes", "stages", "world_maps"];

    [Fact]
    [Trait("Category", "Artifact")]
    public void VerifiedMainlineDateMastersAreDeliveredThroughTheNativeDiff()
    {
        var root = RequireArtifactRoot();
        var baseRoot = Environment.GetEnvironmentVariable("LOSTFLAG_MAINLINE_DATE_BASE_ROOT");
        if (string.IsNullOrWhiteSpace(baseRoot))
        {
            throw SkipException.ForSkip("Set LOSTFLAG_MAINLINE_DATE_BASE_ROOT for the artifact gate.");
        }

        var baseline = ReadPackages(Path.Combine(root, "base-slice.json"));
        var additions = ReadPackages(Path.Combine(root, "resource-additions.json"));
        Assert.Equal(Names, additions.Keys.Order());
        Assert.Equal(Names, baseline.Keys.Order());
        var options = Options.Create(new ResourceCatalogOptions
        {
            SnapshotPath = Path.Combine(root, "base-slice.json"),
            ContentRoot = baseRoot,
            OverrideSnapshotPath = Path.Combine(root, "resource-additions.json"),
            OverrideContentRoot = root,
            RequireSnapshot = true,
            VerifyContentHashes = true
        });
        var host = new TestHost(root);
        var catalog = new ResourceCatalog(host, options, NullLogger<ResourceCatalog>.Instance);
        catalog.Initialize();
        Assert.Equal(4, catalog.OverridePackageCount);
        Assert.Equal(0, catalog.SkippedOptionalOverridePackageCount);
        foreach (var package in catalog.GetAvailableOverridePackages())
        {
            Assert.Equal(TargetVersion, package.PackageVersion);
            Assert.True(catalog.TryGetStaticFile(package.RemotePath, out var file));
            var bytes = File.ReadAllBytes(file.AbsolutePath);
            Assert.Equal(package.FileSize, bytes.LongLength);
            Assert.Equal(package.FileHash, Convert.ToHexString(SHA512.HashData(bytes)).ToLowerInvariant());
        }

        var beta = Options.Create(new PublicBetaOptions { Enabled = true });
        var service = new ResourcePackageService(catalog, options, beta,
            new ReleaseManifestService(host, beta), NullLogger<ResourcePackageService>.Instance);
        foreach (var type in new[] { "1", "2" })
        {
            AssertPackages(service.BuildResponse(Request(type, null)), additions);
            AssertPackages(service.BuildResponse(Request(type, "57607")), additions);
            AssertPackages(service.BuildResponse(Request(type, "2026092700")), additions);
            Assert.Empty(service.BuildResponse(Request(type, TargetVersion))["packages"]!.AsArray());
            Assert.Empty(service.BuildResponse(Request(type, "2026100102"))["packages"]!.AsArray());
        }
        var mixed = Request("1", "2026092700");
        mixed["package_versions"]!["stages"] = TargetVersion;
        Assert.Equal(Names.Where(name => name != "stages"),
            service.BuildResponse(mixed)["packages"]!.AsArray()
                .Select(node => node!["file_name"]!.GetValue<string>()).Order());
    }

    [Fact]
    [Trait("Category", "Artifact")]
    public void DateCompatibilityStagesHaveAnExactApprovalAndRetainTheLocalizedApproval()
    {
        var root = RequireArtifactRoot();
        var content = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "src", "LostFlag.Server"));
        var mainline = MainlineStageLedgerCatalog.LoadFromContentRoot(content);
        var native = NativeCombatDependencyLedgerCatalog.LoadFromContentRoot(content, mainline);
        var source = native.SourceRevision.MasterPackages.Single(package => package.Key == "stages");
        var package = ReadPackages(Path.Combine(root, "resource-additions.json"))["stages"];
        var available = package.Deserialize<ResourcePackage>()!;
        Assert.True(NativeCombatDependencyLedgerCatalog.TryGetApprovedPackageHash(source, available, out var hash));
        Assert.Equal(available.FileHash, hash);
        foreach (var field in new[] { "file_name", "package_version", "remote_path", "file_hash", "file_size" })
        {
            var changed = package.DeepClone().AsObject();
            changed[field] = field == "file_size" ? JsonValue.Create(available.FileSize - 1) : JsonValue.Create("invalid");
            Assert.False(NativeCombatDependencyLedgerCatalog.TryGetApprovedPackageHash(
                source, changed.Deserialize<ResourcePackage>()!, out _));
        }
        var localizedManifest = Path.Combine(content, "Content", "localized-resources", "zh-Hans", "lf-p9e-zh-Hans-v1", "resource-overrides.json");
        var localized = ReadPackages(localizedManifest)["stages"].Deserialize<ResourcePackage>()!;
        Assert.Equal("57607", localized.PackageVersion);
        Assert.True(NativeCombatDependencyLedgerCatalog.TryGetApprovedPackageHash(source, localized, out _));
    }

    private static string RequireArtifactRoot()
    {
        var root = Environment.GetEnvironmentVariable("LOSTFLAG_MAINLINE_DATE_HOTFIX_ROOT");
        return !string.IsNullOrWhiteSpace(root) ? root : throw SkipException.ForSkip(
            "Set LOSTFLAG_MAINLINE_DATE_HOTFIX_ROOT for the offline artifact gate.");
    }

    private static Dictionary<string, JsonObject> ReadPackages(string path) =>
        JsonNode.Parse(File.ReadAllText(path))!["packages"]!.AsArray()
            .Select(node => node!.AsObject()).ToDictionary(node => node["file_name"]!.GetValue<string>(), StringComparer.Ordinal);

    private static JsonObject Request(string type, string? version)
    {
        var versions = new JsonObject();
        if (version is not null)
        {
            foreach (var name in Names) versions[name] = version;
        }
        return new JsonObject
        {
            ["package_type_ids"] = new JsonArray(new JsonObject { ["type"] = type }),
            ["package_versions"] = versions
        };
    }

    private static void AssertPackages(JsonObject response, Dictionary<string, JsonObject> expected)
    {
        var packages = response["packages"]!.AsArray().ToDictionary(
            node => node!["file_name"]!.GetValue<string>(), node => node!.AsObject(), StringComparer.Ordinal);
        Assert.Equal(Names, packages.Keys.Order());
        foreach (var name in Names)
        {
            Assert.Equal(TargetVersion, packages[name]["package_version"]!.GetValue<string>());
            Assert.Equal(expected[name]["file_hash"]!.GetValue<string>(), packages[name]["file_hash"]!.GetValue<string>());
            Assert.Equal(expected[name]["file_size"]!.GetValue<long>().ToString(), packages[name]["file_size"]!.GetValue<string>());
        }
    }

    private sealed class TestHost(string root) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = Environments.Development;
        public string ApplicationName { get; set; } = "LostFlag.Server.Tests";
        public string ContentRootPath { get; set; } = root;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
