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

public sealed class SkillMasterHotfixArtifactTests
{
    [Fact]
    [Trait("Category", "Artifact")]
    public void VerifiedMastersArePublishedOnceThroughTheNativeResourceDiff()
    {
        var root = Environment.GetEnvironmentVariable("LOSTFLAG_SKILL_HOTFIX_ROOT");
        var baseRoot = Environment.GetEnvironmentVariable("LOSTFLAG_SKILL_BASE_ROOT");
        if (string.IsNullOrWhiteSpace(root) || string.IsNullOrWhiteSpace(baseRoot))
        {
            throw SkipException.ForSkip("Set LOSTFLAG_SKILL_HOTFIX_ROOT and LOSTFLAG_SKILL_BASE_ROOT for the offline artifact gate.");
        }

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
        Assert.Equal(2, catalog.OverridePackageCount);
        Assert.Equal(0, catalog.SkippedOptionalOverridePackageCount);
        var baseline = JsonNode.Parse(File.ReadAllText(Path.Combine(root, "base-slice.json")))!["packages"]!.AsArray();
        foreach (var published in catalog.GetAvailableOverridePackages())
        {
            var original = baseline.Single(p => p!["file_name"]!.GetValue<string>() == published.FileName)!;
            var source = new NativeCombatDependencySourcePackage(
                published.FileName,
                original["remote_path"]!.GetValue<string>(),
                original["package_version"]!.GetValue<string>(),
                original["file_hash"]!.GetValue<string>(),
                original["file_size"]!.GetValue<long>());
            Assert.True(NativeCombatDependencyLedgerCatalog.TryGetApprovedPackageHash(
                source, published, out var approvedHash));
            Assert.Equal(source.PackageSha512, approvedHash);
        }
        var beta = Options.Create(new PublicBetaOptions { Enabled = true });
        var service = new ResourcePackageService(catalog, options, beta,
            new ReleaseManifestService(host, beta), NullLogger<ResourcePackageService>.Instance);
        var installed = new JsonObject();
        var request = new JsonObject
        {
            ["package_type_ids"] = new JsonArray(new JsonObject { ["type"] = "1" }),
            ["package_versions"] = installed
        };
        var packages = service.BuildResponse(request)["packages"]!.AsArray();
        Assert.Equal(["active_skills", "skill_growth_parameters"],
            packages.Select(p => p!["file_name"]!.GetValue<string>()).Order());
        foreach (var package in packages)
        {
            var name = package!["file_name"]!.GetValue<string>();
            var published = catalog.GetAvailableOverridePackages().Single(p => p.FileName == name);
            Assert.True(catalog.TryGetStaticFile(published.RemotePath, out var file));
            Assert.Equal(published.FileSize, new FileInfo(file.AbsolutePath).Length);
            installed[name] = new JsonObject
            {
                ["package_version"] = published.PackageVersion,
                ["file_hash"] = published.FileHash
            };
        }
        Assert.Empty(service.BuildResponse(request)["packages"]!.AsArray());
    }

    private sealed class TestHost(string root) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = Environments.Development;
        public string ApplicationName { get; set; } = "LostFlag.Server.Tests";
        public string ContentRootPath { get; set; } = root;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
