using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class NormalGachaClientClosureCatalogTests
{
    [Fact]
    public void CanonicalLedgerKeepsTheUnverifiedClientFlowUnpublished()
    {
        var prizeCatalog = NormalGachaPrizeCatalog.LoadFromContentRoot(ServerContentRoot);
        var revisions = new NormalGachaPoolRevisionCatalog(prizeCatalog);
        var closure = NormalGachaClientClosureCatalog.LoadFromContentRoot(
            ServerContentRoot,
            prizeCatalog);

        var issues = closure.Validate(revisions.Require(NormalGachaPoolRevisionCatalog.LegacyRevision), Manifest);

        Assert.Equal(
            [
                "gacha_client_release_chain_not_verified",
                "gacha_client_direct_play_protocol_not_verified",
                "gacha_client_panel_logo_not_verified",
                "gacha_client_visible_controls_not_verified",
                "gacha_client_translation_not_verified",
                "gacha_client_runtime_acceptance_not_verified"
            ],
            issues.Select(issue => issue.Code));
        Assert.DoesNotContain(issues, issue => issue.Component == "background");
        Assert.DoesNotContain(issues, issue => issue.Component == "base_result_scene");
        Assert.DoesNotContain(issues, issue => issue.Component == "prize_assets");
    }

    [Fact]
    public void LoadRejectsAComponentSetThatCanNoLongerProveTheWholeFlow()
    {
        var document = LoadDocument();
        document["components"]!.AsArray().RemoveAt(0);

        using var fixture = new CatalogFixture(document);
        var prizeCatalog = NormalGachaPrizeCatalog.LoadFromContentRoot(ServerContentRoot);

        var exception = Assert.Throws<InvalidOperationException>(
            () => NormalGachaClientClosureCatalog.Load(fixture.Path, prizeCatalog));

        Assert.Contains("exact required components", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void LoadRejectsTranslatedCharacterStoriesWithoutAMapping()
    {
        var document = LoadDocument();
        var mappedIds = document["coverage"]!["character_story_mapped_variation_ids"]!
            .AsArray()
            .Select(node => node!.GetValue<long>())
            .Where(id => id != 801)
            .ToArray();
        document["counts"]!["character_story_mapped_variations"] = mappedIds.Length;
        document["coverage"]!["character_story_mapped_variation_ids"] = ToJsonArray(mappedIds);
        document["counts"]!["character_story_translated_variations"] = 1;
        document["coverage"]!["character_story_translated_variation_ids"] =
            new JsonArray(JsonValue.Create(801));

        using var fixture = new CatalogFixture(document);
        var prizeCatalog = NormalGachaPrizeCatalog.LoadFromContentRoot(ServerContentRoot);

        var exception = Assert.Throws<InvalidOperationException>(
            () => NormalGachaClientClosureCatalog.Load(fixture.Path, prizeCatalog));

        Assert.Contains("proven story mapping", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void LoadRejectsLocalizedCharacterStoryEvidenceWithoutAByteIdentity()
    {
        var document = LoadDocument();
        var evidence = LoadEvidenceDocument();
        evidence["stories"]![0]!["translation"]!["localized_package"]!["file_hash"] = "invalid";

        using var fixture = new CatalogFixture(document, evidence);
        var prizeCatalog = NormalGachaPrizeCatalog.LoadFromContentRoot(ServerContentRoot);

        var exception = Assert.Throws<InvalidOperationException>(
            () => NormalGachaClientClosureCatalog.Load(fixture.Path, prizeCatalog));

        Assert.Contains("localized character-story package is invalid", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AnEarlyRevisionClosureDoesNotAuthorizeLaterCharacterStories()
    {
        var prizeCatalog = NormalGachaPrizeCatalog.LoadFromContentRoot(ServerContentRoot);
        var revisions = new NormalGachaPoolRevisionCatalog(prizeCatalog);
        var earlyRevision = revisions.List()[0];
        var earlyCharacterIds = earlyRevision.Prizes
            .Where(prize => prize.AnyType == 2102)
            .Select(prize => prize.AnyId)
            .ToArray();
        var document = LoadDocument();
        document["counts"]!["character_story_translated_variations"] = earlyCharacterIds.Length;
        document["coverage"]!["character_story_translated_variation_ids"] =
            ToJsonArray(earlyCharacterIds);
        var evidence = LoadEvidenceDocument();
        MarkTranslated(evidence, earlyCharacterIds.ToHashSet());
        foreach (var component in document["components"]!.AsArray())
        {
            component!["state"] = "verified";
            component["blocking_reasons"] = new JsonArray();
        }

        using var fixture = new CatalogFixture(document, evidence);
        var closure = NormalGachaClientClosureCatalog.Load(fixture.Path, prizeCatalog);

        Assert.Empty(closure.Validate(earlyRevision, Manifest));
        Assert.Contains(
            closure.Validate(revisions.Require(NormalGachaPoolRevisionCatalog.LegacyRevision), Manifest),
            issue => issue.Code == "gacha_client_character_story_translation_scope_incomplete");
    }

    private static ReleaseManifest Manifest =>
        new(
            "lf-p9e-zh-Hans-v1-r9-v28-footer-selected-release",
            "lf-compat-v1",
            "7.4.0",
            "1",
            "lf-p9e-zh-Hans-v1",
            701,
            "p9-archive-44-events-1-2-3-5",
            new DateTimeOffset(2026, 8, 26, 13, 38, 51, TimeSpan.Zero))
        {
            ProductVersion = "1.0.28",
            ClientRevision = "r9-v26-apk+v28-complete-text-art-footer-selected",
            MasterRevision = "lf-p9e-unified-master-v10-24-pack",
            ResourceRevision = "lf-p9e-v28-701-pack",
            TranslationRevision = "lf-p9e-zh-Hans-v1"
        };

    private static string ServerContentRoot =>
        Path.Combine(FindProjectRoot(), "src", "LostFlag.Server");

    private static JsonObject LoadDocument() =>
        JsonNode.Parse(File.ReadAllText(Path.Combine(
            ServerContentRoot,
            "Content",
            NormalGachaClientClosureCatalog.FileName)))!.AsObject();

    private static JsonObject LoadEvidenceDocument() =>
        JsonNode.Parse(File.ReadAllText(Path.Combine(
            ServerContentRoot,
            "Content",
            NormalGachaCharacterStoryEvidenceCatalog.FileName)))!.AsObject();

    private static void MarkTranslated(JsonObject evidence, IReadOnlySet<long> translatedIds)
    {
        var missingTargets = 0;
        foreach (var story in evidence["stories"]!.AsArray())
        {
            var item = story!.AsObject();
            var translation = item["translation"]!.AsObject();
            if (!translatedIds.Contains(item["character_variation_id"]!.GetValue<long>()))
            {
                var requiredTargets = translation["required_target_count"]!.GetValue<int>();
                translation["state"] = "missing_translation";
                translation["catalog_target_count"] = 0;
                translation["missing_target_count"] = requiredTargets;
                translation["localized_package"] = null;
                missingTargets += requiredTargets;
                continue;
            }

            translation["state"] = "verified";
            translation["catalog_target_count"] = translation["required_target_count"]!.GetValue<int>();
            translation["missing_target_count"] = 0;
            var sourcePackage = item["message_resource"]!.AsObject();
            translation["localized_package"] = new JsonObject
            {
                ["logical_resource"] = sourcePackage["logical_resource"]!.GetValue<string>(),
                ["package_version"] = sourcePackage["package_version"]!.GetValue<int>() + 1,
                ["file_size"] = sourcePackage["file_size"]!.GetValue<int>(),
                ["file_hash"] = new string('a', 128),
                ["storage_path"] = $"fixture/{item["episode"]!["id"]!.GetValue<long>()}.pack"
            };
        }

        evidence["counts"]!["translated_variations"] = translatedIds.Count;
        evidence["counts"]!["missing_translation_targets"] = missingTargets;
    }

    private static JsonArray ToJsonArray(IEnumerable<long> values) =>
        new(values.Select(value => (JsonNode?)JsonValue.Create(value)).ToArray());

    private static string FindProjectRoot()
    {
        foreach (var startingDirectory in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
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

    private sealed class CatalogFixture : IDisposable
    {
        private readonly string root;

        public CatalogFixture(JsonObject document, JsonObject? evidence = null)
        {
            root = System.IO.Path.Combine(
                System.IO.Path.GetTempPath(),
                "lostflag-normal-gacha-client-closure-tests",
                Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            Path = System.IO.Path.Combine(root, NormalGachaClientClosureCatalog.FileName);
            File.WriteAllText(Path, document.ToJsonString());
            File.WriteAllText(
                System.IO.Path.Combine(root, NormalGachaCharacterStoryEvidenceCatalog.FileName),
                (evidence ?? LoadEvidenceDocument()).ToJsonString());
        }

        public string Path { get; }

        public void Dispose()
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }
}
