using System.Security.Cryptography;
using System.Text;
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

public sealed class StoryVoiceReleaseTests
{
    [Fact]
    public void EnableRollbackAndNewRevisionReactivationKeepBaseCountsAndNeverForceScalarDowngrade()
    {
        using var fixture = new Fixture();
        var active = fixture.Catalog(true);
        Assert.Equal(0, active.AvailablePackageCount);
        Assert.Equal(0, active.OverridePackageCount);
        Assert.Equal(2, active.VoiceReleasePackageCount);
        Assert.False(string.IsNullOrEmpty(active.ActiveVoiceReleaseId));
        var activePackage = active.GetDownloadPackages(true).Single(p => p.FileName.Contains("direction"));
        Assert.True(active.TryGetStaticFile(activePackage.RemotePath, out var file));
        Assert.Equal(activePackage.FileSize, new FileInfo(file.AbsolutePath).Length);
        var request = new JsonObject { ["package_type_ids"] = new JsonArray("1"), ["package_versions"] = new JsonObject() };
        Assert.Equal(2, fixture.Service(active).BuildResponse(request)["packages"]!.AsArray().Count);
        request["package_versions"] = new JsonObject {
            ["Sound_StoryVoice_30030016"] = "10", ["StoryData/30030016/direction"] = "10" };
        Assert.Empty(fixture.Service(active).BuildResponse(request)["packages"]!.AsArray());
        var disabled = fixture.Catalog(false);
        Assert.False(disabled.TryGetStaticFile(activePackage.RemotePath, out _));
        var rollback = Assert.Single(fixture.Service(disabled).BuildResponse(request)["packages"]!.AsArray())!;
        Assert.Equal("StoryData/30030016/direction", rollback["file_name"]!.GetValue<string>());
        Assert.Equal("11", rollback["package_version"]!.GetValue<string>());
        request["package_versions"]!["StoryData/30030016/direction"] = "11";
        Assert.Empty(fixture.Service(disabled).BuildResponse(request)["packages"]!.AsArray());
        Assert.Empty(fixture.Service(fixture.Catalog(true)).BuildResponse(request)["packages"]!.AsArray());
        foreach (var node in fixture.Document["packages"]!.AsArray())
        {
            node!["package_version"] = "12";
            node["remote_path"] = node["remote_path"]!.GetValue<string>().Replace("_10.pack", "_12.pack");
        }
        fixture.Save();
        Assert.Equal(2, fixture.Service(fixture.Catalog(true)).BuildResponse(request)["packages"]!.AsArray().Count);
        Assert.Empty(disabled.GetAvailablePackages());
    }

    [Fact]
    public void InvalidOptionalAudioCannotBlockBaseCatalogAndCannotBeAdvertised()
    {
        using var fixture = new Fixture();
        File.AppendAllText(Path.Combine(fixture.Root, "audio.pack"), "tampered");
        Assert.Throws<InvalidDataException>(() => StoryVoiceRelease.Load(fixture.Manifest, fixture.Digest, true));
        var catalog = fixture.Catalog(true);
        Assert.True(catalog.SnapshotLoaded);
        Assert.Equal(0, catalog.VoiceReleasePackageCount);
        Assert.Empty(catalog.GetDownloadPackages(true));
        // A damaged active audio file must not prevent the operator from publishing silent rollback directions.
        var rollback = fixture.Catalog(false);
        Assert.Equal(1, rollback.VoiceReleasePackageCount);
        Assert.Single(rollback.GetDownloadPackages(true));
    }

    [Theory]
    [InlineData("manifest_hash")]
    [InlineData("unrelated_package")]
    [InlineData("path_escape")]
    [InlineData("missing_rollback")]
    [InlineData("wrong_episode")]
    public void RejectsUntrustedOrIncompleteRelease(string defect)
    {
        using var fixture = new Fixture();
        switch (defect)
        {
            case "manifest_hash": fixture.Digest = new string('0', 64); break;
            case "unrelated_package": fixture.Document["packages"]![0]!["file_name"] = "Master/items"; break;
            case "path_escape": fixture.Document["packages"]![0]!["storage_path"] = "../audio.pack"; break;
            case "missing_rollback": fixture.Document["rollback_packages"] = new JsonArray(); break;
            case "wrong_episode": fixture.Document["packages"]![0]!["file_path"] = "Android/Sound/StoryVoice/2"; break;
        }
        if (defect != "manifest_hash") fixture.Save();
        Assert.Throws<InvalidDataException>(() => StoryVoiceRelease.Load(fixture.Manifest, fixture.Digest, true));
    }

    private sealed class Fixture : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "lostflag-voice-test-" + Guid.NewGuid().ToString("N"));
        public string Manifest => Path.Combine(Root, "voice-release.json");
        public string Digest { get; set; } = "";
        public JsonObject Document { get; }
        public Fixture()
        {
            Directory.CreateDirectory(Root);
            File.WriteAllText(Path.Combine(Root, "snapshot.json"), JsonSerializer.Serialize(new {
                format_version = 1, archive_sha256 = new string('a', 64),
                counts = new { verified_packages = 0, manifest_entries = 0, missing_packages = 0,
                    archive_pack_entries = 0, unmatched_packages = 0 }, packages = Array.Empty<object>() }));
            Document = new JsonObject {
                ["schema_version"] = "lostflag-synthetic-voice-release/v2",
                ["audio_origin"] = "gpt_sovits_synthetic_not_official_source", ["content_release_mutated"] = false,
                ["release_id"] = "test-" + new string('a', 16), ["source_sha256"] = new string('a', 64),
                ["packages"] = new JsonArray(Package("Sound_StoryVoice_30030016", "audio.pack", "10", "Android/Sound/StoryVoice/30030016"),
                    Package("StoryData/30030016/direction", "active.pack", "10", "Master")),
                ["rollback_packages"] = new JsonArray(Package("StoryData/30030016/direction", "silent.pack", "11", "Master")) };
            Save();
        }
        private JsonObject Package(string name, string storage, string version, string path)
        {
            var raw = Encoding.UTF8.GetBytes(storage);
            File.WriteAllBytes(Path.Combine(Root, storage), raw);
            return JsonSerializer.SerializeToNode(new ResourcePackage { FileName = name, StoragePath = storage,
                PackageVersion = version, FilePath = path, RemotePath = $"{path}/{name}_{version}.pack",
                PackageType = "1", PackageId = "0", FileSize = raw.Length,
                FileHash = Convert.ToHexString(SHA512.HashData(raw)).ToLowerInvariant() })!.AsObject();
        }
        public void Save()
        {
            var raw = Encoding.UTF8.GetBytes(Document.ToJsonString());
            File.WriteAllBytes(Manifest, raw);
            Digest = Convert.ToHexString(SHA256.HashData(raw)).ToLowerInvariant();
        }
        public ResourceCatalog Catalog(bool enabled)
        {
            var catalog = new ResourceCatalog(new Environment(Root), Options.Create(new ResourceCatalogOptions {
                ContentRoot = Root, SnapshotPath = Path.Combine(Root, "snapshot.json"), RequireSnapshot = true,
                VoiceReleaseManifestPath = Manifest, VoiceReleaseManifestSha256 = Digest, VoiceReleaseEnabled = enabled
            }), NullLogger<ResourceCatalog>.Instance);
            catalog.Initialize();
            return catalog;
        }
        public ResourcePackageService Service(ResourceCatalog catalog)
        {
            var beta = Options.Create(new PublicBetaOptions { Enabled = true, ReleaseManifestPath = Path.Combine(Root, "absent.json") });
            return new ResourcePackageService(catalog, Options.Create(new ResourceCatalogOptions()), beta,
                new ReleaseManifestService(new Environment(Root), beta), NullLogger<ResourcePackageService>.Instance);
        }
        public void Dispose() => Directory.Delete(Root, true);
    }
    private sealed class Environment(string root) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = Environments.Development;
        public string ApplicationName { get; set; } = "LostFlag.Server.Tests";
        public string ContentRootPath { get; set; } = root;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
