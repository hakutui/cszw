using System.Security.Cryptography;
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

public sealed class EnemyDeckMasterHotfixArtifactTests
{
    private const string SourceVersion = "57201";
    private const string TargetVersion = "2026093004";
    private const long ExpectedTotalSize = 423196;

    private static readonly ExpectedPackage[] ExpectedPackages =
    [
        new(
            "enemy_decks",
            "Master/enemy_decks_2026093004.pack",
            "d478bb5a166ec03dfe4795a4b7bc6afd6ad62a6d655dc38db829f5e336d20dc0fefd3d0de374a835fdf1b1bfac23f520d16632784565f62c6f32274ce233c1ff",
            93198),
        new(
            "enemy_skills",
            "Master/enemy_skills_2026093004.pack",
            "b5c9b9cd265cc8150bf59180398b00ecc83e702bd1208e03b541cdd3ba02b7cc7fee56f828d7355fbd3ea1b544b8a59cda7d458a2c4ebb041874a0a30f5012bb",
            329998)
    ];

    [Fact]
    [Trait("Category", "Artifact")]
    public void VerifiedEnemyMastersArePublishedOnceThroughTheNativeResourceDiff()
    {
        var root = Environment.GetEnvironmentVariable("LOSTFLAG_ENEMY_DECK_HOTFIX_ROOT");
        var baseRoot = Environment.GetEnvironmentVariable("LOSTFLAG_ENEMY_DECK_BASE_ROOT");
        if (string.IsNullOrWhiteSpace(root) || string.IsNullOrWhiteSpace(baseRoot))
        {
            throw SkipException.ForSkip(
                "Set LOSTFLAG_ENEMY_DECK_HOTFIX_ROOT and LOSTFLAG_ENEMY_DECK_BASE_ROOT for the offline artifact gate.");
        }

        var baseline = ReadPackages(Path.Combine(root, "base-slice.json"));
        var additions = ReadPackages(Path.Combine(root, "resource-additions.json"));
        Assert.Equal(ExpectedPackages.Select(package => package.Name).Order(), baseline.Keys.Order());
        Assert.Equal(ExpectedPackages.Select(package => package.Name).Order(), additions.Keys.Order());

        long sourceTotal = 0;
        long publishedTotal = 0;
        var publishedBytesByName = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var expected in ExpectedPackages)
        {
            var source = baseline[expected.Name];
            var addition = additions[expected.Name];
            Assert.Equal(SourceVersion, source["package_version"]!.GetValue<string>());
            Assert.Equal(TargetVersion, addition["package_version"]!.GetValue<string>());
            Assert.Equal(expected.RemotePath, addition["remote_path"]!.GetValue<string>());
            Assert.Equal(expected.Hash, addition["file_hash"]!.GetValue<string>());
            Assert.Equal(expected.Size, addition["file_size"]!.GetValue<long>());

            var sourceBytes = File.ReadAllBytes(Path.Combine(
                baseRoot,
                source["storage_path"]!.GetValue<string>()
                    .Replace('/', Path.DirectorySeparatorChar)));
            var publishedBytes = File.ReadAllBytes(Path.Combine(
                root,
                addition["storage_path"]!.GetValue<string>()));
            Assert.Equal(expected.Size, sourceBytes.LongLength);
            Assert.Equal(sourceBytes, publishedBytes);
            Assert.Equal(expected.Hash,
                Convert.ToHexString(SHA512.HashData(publishedBytes)).ToLowerInvariant());
            sourceTotal += sourceBytes.LongLength;
            publishedTotal += publishedBytes.LongLength;
            publishedBytesByName.Add(expected.Name, publishedBytes);
        }
        Assert.Equal(ExpectedTotalSize, sourceTotal);
        Assert.Equal(ExpectedTotalSize, publishedTotal);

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
        var catalog = new ResourceCatalog(
            host,
            options,
            NullLogger<ResourceCatalog>.Instance);
        catalog.Initialize();
        Assert.Equal(2, catalog.OverridePackageCount);
        Assert.Equal(0, catalog.SkippedOptionalOverridePackageCount);

        var publishedPackages = catalog.GetAvailableOverridePackages()
            .ToDictionary(package => package.FileName, StringComparer.Ordinal);
        Assert.Equal(ExpectedPackages.Select(package => package.Name).Order(),
            publishedPackages.Keys.Order());
        foreach (var expected in ExpectedPackages)
        {
            var original = baseline[expected.Name];
            var published = publishedPackages[expected.Name];
            var source = new NativeCombatDependencySourcePackage(
                original["file_name"]!.GetValue<string>(),
                original["remote_path"]!.GetValue<string>(),
                original["package_version"]!.GetValue<string>(),
                original["file_hash"]!.GetValue<string>(),
                original["file_size"]!.GetValue<long>());
            Assert.True(NativeCombatDependencyLedgerCatalog.TryGetApprovedPackageHash(
                source,
                published,
                out var approvedHash));
            Assert.Equal(expected.Hash, approvedHash);
            Assert.True(catalog.TryGetStaticFile(published.RemotePath, out var file));
            Assert.Equal(expected.Size, new FileInfo(file.AbsolutePath).Length);
            Assert.Equal(publishedBytesByName[expected.Name], File.ReadAllBytes(file.AbsolutePath));
        }

        var publicBeta = Options.Create(new PublicBetaOptions { Enabled = true });
        var service = new ResourcePackageService(
            catalog,
            options,
            publicBeta,
            new ReleaseManifestService(host, publicBeta),
            NullLogger<ResourcePackageService>.Instance);

        AssertOnlyEnemyMasters(service.BuildResponse(CreateRequest("1", installedVersion: null)));
        AssertOnlyEnemyMasters(service.BuildResponse(CreateRequest("2", installedVersion: null)));
        AssertOnlyEnemyMasters(service.BuildResponse(CreateRequest("1", SourceVersion)));
        Assert.Empty(service.BuildResponse(CreateRequest("1", TargetVersion))["packages"]!.AsArray());
    }

    private static Dictionary<string, JsonObject> ReadPackages(string path)
    {
        return JsonNode.Parse(File.ReadAllText(path))!["packages"]!.AsArray()
            .Select(package => Assert.IsType<JsonObject>(package))
            .ToDictionary(
                package => package["file_name"]!.GetValue<string>(),
                StringComparer.Ordinal);
    }

    private static JsonObject CreateRequest(string packageType, string? installedVersion)
    {
        var installed = new JsonObject();
        if (installedVersion is not null)
        {
            foreach (var expected in ExpectedPackages)
            {
                installed[expected.Name] = installedVersion;
            }
        }

        return new JsonObject
        {
            ["package_type_ids"] = new JsonArray(
                new JsonObject { ["type"] = packageType }),
            ["package_versions"] = installed
        };
    }

    private static void AssertOnlyEnemyMasters(JsonObject response)
    {
        var packages = response["packages"]!.AsArray()
            .Select(package => Assert.IsType<JsonObject>(package))
            .ToDictionary(
                package => package["file_name"]!.GetValue<string>(),
                StringComparer.Ordinal);
        Assert.Equal(ExpectedPackages.Select(package => package.Name).Order(), packages.Keys.Order());
        foreach (var expected in ExpectedPackages)
        {
            var package = packages[expected.Name];
            Assert.Equal(TargetVersion, package["package_version"]!.GetValue<string>());
            Assert.Equal(expected.Hash, package["file_hash"]!.GetValue<string>());
            Assert.Equal(expected.Size.ToString(), package["file_size"]!.GetValue<string>());
        }
    }

    private sealed record ExpectedPackage(
        string Name,
        string RemotePath,
        string Hash,
        long Size);

    private sealed class TestHost(string root) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = Environments.Development;
        public string ApplicationName { get; set; } = "LostFlag.Server.Tests";
        public string ContentRootPath { get; set; } = root;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
