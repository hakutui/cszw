using System.Text.Json;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Configuration;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class TranslationCatalogTests : IDisposable
{
    private readonly string root = Path.Combine(
        Path.GetTempPath(),
        "lost-flag-translation-tests",
        Guid.NewGuid().ToString("N"));

    [Fact]
    public void AcceptedWorkbookOverlayLoads()
    {
        const string revision = "lf-p9e-zh-Hans-v1";
        var projectRoot = Path.GetFullPath(
            Path.Combine(AppContext.BaseDirectory, "../../../../.."));
        var serverRoot = Path.Combine(projectRoot, "src", "LostFlag.Server");
        var releaseManifest = new ReleaseManifestService(
            new TestHostEnvironment(serverRoot),
            Options.Create(
                new PublicBetaOptions
                {
                    Enabled = true,
                    ReleaseManifestPath = Path.Combine(
                        serverRoot,
                        "Content",
                        "release-manifest.json"),
                    ProductVersion = "1.0.28",
                    ClientVersion = "7.4.0",
                    ResourceVersion = "1",
                    TranslationRevision = revision,
                    RequireResourceSnapshot = false
                }));
        var catalog = new TranslationCatalog(
            new TestHostEnvironment(serverRoot),
            Options.Create(
                new LocalizationOptions
                {
                    Enabled = true,
                    Locale = "zh-Hans",
                    Revision = revision,
                    ContentRoot = "Content/translations"
                }),
            releaseManifest);

        Assert.True(catalog.Loaded, catalog.LoadError);
        Assert.True(catalog.IsReady);
        Assert.Equal(136199, catalog.StoredEntryCount);
        Assert.Equal(136199, catalog.ClientAppliedEntryCount);
        Assert.Equal(2, catalog.KnownTokenWarningCount);
        Assert.Equal(2, catalog.EncodedControlMarkerEntries);
        Assert.Equal(43051, catalog.SourceTypeCounts["Master"]);
        Assert.Equal(91428, catalog.SourceTypeCounts["StoryData"]);
        Assert.Equal(1720, catalog.SourceTypeCounts["客户端字面量"]);
    }

    [Fact]
    public void SampleOverlayRequiresExactSourceText()
    {
        const string key = "eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeee";
        const string revision = "sample";
        var catalog = CreateCatalog(revision, WriteOverlay(revision, [Entry(key)], totalEntries: 1));
        Assert.True(catalog.Loaded, catalog.LoadError);
        Assert.True(catalog.TryResolve(key, "原文", out var result));
        Assert.Equal("译文", result);
        Assert.False(catalog.TryResolve(key, "different", out _));
    }

    [Fact]
    public void DuplicateStableKeyFailsClosed()
    {
        const string revision = "duplicate-test";
        var translationRoot = WriteOverlay(
            revision,
            [
                Entry("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"),
                Entry("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")
            ],
            totalEntries: 2);
        var releaseManifest = CreateReleaseManifest(
            root,
            WriteReleaseManifest(revision),
            revision);
        var catalog = new TranslationCatalog(
            new TestHostEnvironment(root),
            Options.Create(
                new LocalizationOptions
                {
                    Enabled = true,
                    Locale = "zh-Hans",
                    Revision = revision,
                    ContentRoot = translationRoot
                }),
            releaseManifest);

        Assert.False(catalog.Loaded);
        Assert.Contains("duplicated", catalog.LoadError, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ReleaseRevisionMismatchFailsClosed()
    {
        const string revision = "selected-revision";
        var translationRoot = WriteOverlay(
            revision,
            [Entry("bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb")],
            totalEntries: 1);
        var releaseManifest = CreateReleaseManifest(
            root,
            WriteReleaseManifest("different-revision"),
            "different-revision");
        var catalog = new TranslationCatalog(
            new TestHostEnvironment(root),
            Options.Create(
                new LocalizationOptions
                {
                    Enabled = true,
                    Locale = "zh-Hans",
                    Revision = revision,
                    ContentRoot = translationRoot
                }),
            releaseManifest);

        Assert.False(catalog.Loaded);
        Assert.Contains("does not match", catalog.LoadError, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("coverage")]
    [InlineData("warnings")]
    public void MissingNestedManifestSectionFailsClosed(string section)
    {
        const string revision = "missing-nested-test";
        var translationRoot = WriteOverlay(
            revision,
            [Entry("cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc")],
            totalEntries: 1);
        var manifestPath = Path.Combine(translationRoot, "zh-Hans", revision, "manifest.json");
        var manifest = JsonNode.Parse(File.ReadAllText(manifestPath))!.AsObject();
        manifest[section] = null;
        File.WriteAllText(manifestPath, manifest.ToJsonString());

        var catalog = CreateCatalog(revision, translationRoot);

        Assert.False(catalog.Loaded);
        Assert.Contains("missing", catalog.LoadError, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ManifestSourceTypeKeysMustMatchEntries()
    {
        const string revision = "source-type-mismatch-test";
        var translationRoot = WriteOverlay(
            revision,
            [Entry("dddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddd")],
            totalEntries: 1);
        var manifestPath = Path.Combine(translationRoot, "zh-Hans", revision, "manifest.json");
        var manifest = JsonNode.Parse(File.ReadAllText(manifestPath))!.AsObject();
        manifest["coverage"]!["by_source_type"] = new JsonObject { ["Other"] = 0 };
        File.WriteAllText(manifestPath, manifest.ToJsonString());

        var catalog = CreateCatalog(revision, translationRoot);

        Assert.False(catalog.Loaded);
        Assert.Contains("coverage", catalog.LoadError, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("../zh-Hans", "revision")]
    [InlineData("zh-Hans", "../revision")]
    public void LocalizationPathSegmentsRejectTraversal(string locale, string revision)
    {
        var options = new LocalizationOptions
        {
            Enabled = true,
            Locale = locale,
            Revision = revision,
            ContentRoot = "translations"
        };

        Assert.False(options.IsConfigured());
    }

    public void Dispose()
    {
        if (Directory.Exists(root))
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private string WriteOverlay(
        string revision,
        IReadOnlyCollection<object> entries,
        int totalEntries)
    {
        var contentRoot = Path.Combine(root, "translations");
        var revisionRoot = Path.Combine(contentRoot, "zh-Hans", revision);
        Directory.CreateDirectory(revisionRoot);
        File.WriteAllLines(
            Path.Combine(revisionRoot, "entries.jsonl"),
            entries.Select(entry => JsonSerializer.Serialize(entry)));
        File.WriteAllText(
            Path.Combine(revisionRoot, "manifest.json"),
            JsonSerializer.Serialize(
                new
                {
                    schema_version = TranslationCatalog.SupportedSchemaVersion,
                    revision_id = revision,
                    locale = "zh-Hans",
                    coverage = new
                    {
                        total_entries = totalEntries,
                        by_source_type = new Dictionary<string, int> { ["Master"] = totalEntries },
                        client_applied_entries = 0
                    },
                    application_state = "stored_not_client_applied",
                    target_expansion_state = "pending_client_resource_repack",
                    entries_file = "entries.jsonl",
                    warnings = new
                    {
                        known_token_asymmetries = Array.Empty<object>(),
                        encoded_control_marker_entries = 0
                    }
                }));
        return contentRoot;
    }

    private string WriteReleaseManifest(string localizationVersion)
    {
        Directory.CreateDirectory(root);
        var path = Path.Combine(root, $"release-{Guid.NewGuid():N}.json");
        File.WriteAllText(
            path,
            JsonSerializer.Serialize(
                new
                {
                    release_id = "translation-test",
                    product_version = "1.0.0",
                    server_contract = "test",
                    client_version = "7.4.0",
                    client_revision = "test-client-v1",
                    master_revision = "test-master-v1",
                    resource_version = "1",
                    resource_revision = "test-resources-v1",
                    translation_revision = localizationVersion,
                    localization_version = localizationVersion,
                    resource_override_package_count = 1,
                    activities_version = "test",
                    generated_at = "2026-08-15T00:00:00Z"
                }));
        return path;
    }

    private TranslationCatalog CreateCatalog(string revision, string translationRoot)
    {
        var releaseManifest = CreateReleaseManifest(
            root,
            WriteReleaseManifest(revision),
            revision);
        return new TranslationCatalog(
            new TestHostEnvironment(root),
            Options.Create(
                new LocalizationOptions
                {
                    Enabled = true,
                    Locale = "zh-Hans",
                    Revision = revision,
                    ContentRoot = translationRoot
                }),
            releaseManifest);
    }

    private static ReleaseManifestService CreateReleaseManifest(
        string contentRoot,
        string manifestPath,
        string translationRevision = "lf-p9e-zh-Hans-v1") =>
        new(
            new TestHostEnvironment(contentRoot),
            Options.Create(
                new PublicBetaOptions
                {
                    Enabled = true,
                    ReleaseManifestPath = manifestPath,
                    ProductVersion = "1.0.0",
                    ClientVersion = "7.4.0",
                    ResourceVersion = "1",
                    TranslationRevision = translationRevision,
                    RequireResourceSnapshot = false
                }));

    private static object Entry(string stableKey) => new
    {
        stable_key = stableKey,
        source_type = "Master",
        source_file = "master.csv",
        field = "name",
        record_id_display = "1",
        source_text = "原文",
        translation = "译文",
        occurrence_count = 1
    };

    private sealed class TestHostEnvironment(string contentRootPath) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Testing";

        public string ApplicationName { get; set; } = "LostFlag.Server.Tests";

        public string ContentRootPath { get; set; } = contentRootPath;

        public IFileProvider ContentRootFileProvider { get; set; } =
            new PhysicalFileProvider(contentRootPath);
    }
}
