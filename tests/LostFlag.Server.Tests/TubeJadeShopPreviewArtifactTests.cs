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

public sealed class TubeJadeShopPreviewArtifactTests
{
    [Theory]
    [Trait("Category", "Artifact")]
    [InlineData("1")]
    [InlineData("2")]
    public void CharacterDetailMasterIsApprovedAndRefreshesOldClientCaches(string type)
    {
        var root = Environment.GetEnvironmentVariable("LOSTFLAG_TUBE_JADE_PREVIEW_ROOT");
        if (string.IsNullOrWhiteSpace(root))
            throw SkipException.ForSkip("Set LOSTFLAG_TUBE_JADE_PREVIEW_ROOT to the captured preview artifacts.");
        var report = Read(Path.Combine(root, "candidate/preview-report.json"));
        var source = report["source"]!.AsObject();
        var target = report["package"]!.AsObject();
        Assert.Equal(1227, report["previous_rows"]!.GetValue<int>());
        Assert.Equal(1257, report["total_rows"]!.GetValue<int>());
        var additions = report["added_rows"]!.AsArray();
        Assert.Equal(TubeJadeShopCatalog.UnitIds.Select(TubeJadeShopCatalog.OfferId).Order(),
            additions.Select(r => int.Parse(r!["shop_item_id"]!.ToString())).Order());
        var offers = Read(Path.Combine(root, "offers.json"))["CharacterShop"]!["Offers"]!.AsArray();
        Assert.Equal(30, offers.Count);
        foreach (var offer in offers)
        {
            var row = Assert.Single(additions, r => r!["shop_item_id"]!.ToString() == offer!["Id"]!.ToString())!;
            Assert.Equal(offer!["UnitId"]!.ToString(), row["any_id"]!.ToString());
            Assert.Equal(offer["Category"]!.ToString(), row["shop_category"]!.ToString());
            Assert.Equal("2102", row["any_type"]!.ToString());
            Assert.Equal("1", row["level"]!.ToString());
        }
        var scratch = Path.Combine(Path.GetTempPath(), "lostflag-character-preview", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(scratch);
        try
        {
            var baseSlice = source.DeepClone().AsObject();
            baseSlice["archive_member"] = "jp.aquaplus.utawarelf/files/dl/" + source["storage_path"]!.ToString();
            File.WriteAllText(Path.Combine(scratch, "base.json"), new JsonObject
            {
                ["format_version"] = 1, ["archive_sha256"] = new string('a', 64),
                ["counts"] = new JsonObject { ["manifest_entries"] = 1, ["archive_pack_entries"] = 1,
                    ["verified_packages"] = 1, ["missing_packages"] = 0, ["unmatched_packages"] = 0 },
                ["packages"] = new JsonArray(baseSlice)
            }.ToJsonString());
            File.WriteAllText(Path.Combine(scratch, "override.json"), new JsonObject
            {
                ["format_version"] = 1, ["packages"] = new JsonArray(target.DeepClone())
            }.ToJsonString());
            var host = new Host(root);
            var options = Options.Create(new ResourceCatalogOptions
            {
                SnapshotPath = Path.Combine(scratch, "base.json"), ContentRoot = Path.Combine(root, "baseline"),
                OverrideSnapshotPath = Path.Combine(scratch, "override.json"), OverrideContentRoot = Path.Combine(root, "candidate"),
                RequireSnapshot = true, VerifyContentHashes = true
            });
            var catalog = new ResourceCatalog(host, options, NullLogger<ResourceCatalog>.Instance);
            catalog.Initialize();
            Assert.Equal(1, catalog.OverridePackageCount);
            Assert.True(catalog.TryGetStaticFile(target["remote_path"]!.ToString(), out var file));
            Assert.Equal(target["file_hash"]!.ToString(), Convert.ToHexString(SHA512.HashData(File.ReadAllBytes(file.AbsolutePath))).ToLowerInvariant());
            foreach (var version in new[] { "202610180001", "202610200001", "202610200002", "202610200003", "202610210001", "202610220001", "202610220002" })
                Assert.True(catalog.TryGetStaticFile($"Master/shop_pr_prizes_{version}.pack", out _));
            var beta = Options.Create(new PublicBetaOptions { Enabled = true, ResourceVersion = "88" });
            var service = new ResourcePackageService(catalog, options, beta,
                new ReleaseManifestService(host, beta), NullLogger<ResourcePackageService>.Instance);
            JsonObject Request(JsonNode? installed) => new()
            {
                ["package_type_ids"] = new JsonArray(new JsonObject { ["type"] = type }),
                ["package_versions"] = installed is null ? new JsonObject() : new JsonObject { ["shop_pr_prizes"] = installed }
            };
            foreach (var installed in new JsonNode?[] { null, JsonValue.Create(source["package_version"]!.ToString()),
                new JsonObject { ["package_version"] = source["package_version"]!.ToString(), ["file_hash"] = source["file_hash"]!.ToString() },
                new JsonObject { ["package_version"] = target["package_version"]!.ToString(), ["file_hash"] = new string('0', 128) } })
            {
                var result = service.BuildResponse(Request(installed));
                var package = Assert.Single(result["packages"]!.AsArray())!;
                Assert.Equal(target["package_version"]!.ToString(), package["package_version"]!.ToString());
                Assert.Equal(target["file_hash"]!.ToString(), package["file_hash"]!.ToString());
            }
            Assert.Empty(service.BuildResponse(Request(JsonValue.Create(target["package_version"]!.ToString())))["packages"]!.AsArray());
            Assert.Empty(service.BuildResponse(Request(new JsonObject { ["package_version"] = target["package_version"]!.ToString(),
                ["file_hash"] = target["file_hash"]!.ToString() }))["packages"]!.AsArray());
        }
        finally { Directory.Delete(scratch, recursive: true); }
    }

    private static JsonObject Read(string path) => JsonNode.Parse(File.ReadAllText(path))!.AsObject();
    private sealed class Host(string root) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = Environments.Development;
        public string ApplicationName { get; set; } = "LostFlag.Server.Tests";
        public string ContentRootPath { get; set; } = root;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
