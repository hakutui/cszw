using System.Collections.ObjectModel;
using System.Text;
using System.Text.Json;

namespace LostFlag.Server.Application;

public sealed record NormalGachaClientClosureIssue(
    string Component,
    string Code,
    string Expected,
    string Actual);

/// <summary>
/// Immutable evidence gate for the client-visible ordinary-gacha flow.
/// Backend route availability alone never makes a pool publishable.
/// </summary>
public sealed class NormalGachaClientClosureCatalog
{
    public const string FileName = "normal-gacha-client-closure-57201.json";
    public const string SchemaVersion = "lostflag-normal-gacha-client-closure/v2";

    private const string CatalogState = "immutable_evidence_bound_fail_closed";
    private const string MasterRevision = "57201";
    private const string PrizeCatalogSchema = NormalGachaPrizeCatalog.SchemaVersion;
    private const string TranslationRevision = "lf-p9e-zh-Hans-v1";
    private const string CharacterStoryEvidenceRevision =
        NormalGachaCharacterStoryEvidenceCatalog.Revision;
    private const string ResourceSnapshotArchiveSha256 =
        "af1ff006a07d32acf536c8c3d6a9543bdf453aba392588a06703771ae98c6431";
    private const string ClientStaticEvidenceRevision =
        "lf-p9e-r5-main-obb-static-audit-20260828";
    private const string VerifiedState = "verified";
    private const string BlockedState = "blocked";

    private static readonly string[] RequiredComponents =
    [
        "release_chain",
        "direct_play_protocol",
        "panel_logo",
        "visible_controls",
        "background",
        "base_result_scene",
        "prize_assets",
        "character_story",
        "translation",
        "runtime_acceptance"
    ];

    private readonly ReleaseBinding releaseBinding;
    private readonly ClosureCoverage coverage;
    private readonly IReadOnlyDictionary<string, ClosureComponent> components;

    private NormalGachaClientClosureCatalog(CatalogDocument document)
    {
        releaseBinding = document.ReleaseBinding!;
        coverage = document.Coverage!;
        components = new ReadOnlyDictionary<string, ClosureComponent>(
            document.Components!.ToDictionary(component => component.Component, StringComparer.Ordinal));
    }

    public static NormalGachaClientClosureCatalog LoadFromContentRoot(
        string contentRoot,
        NormalGachaPrizeCatalog prizeCatalog)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(contentRoot);
        return Load(Path.Combine(contentRoot, "Content", FileName), prizeCatalog);
    }

    public static NormalGachaClientClosureCatalog Load(
        string path,
        NormalGachaPrizeCatalog prizeCatalog)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(prizeCatalog);

        var utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
        var document = JsonSerializer.Deserialize<CatalogDocument>(
            utf8.GetString(File.ReadAllBytes(path)),
            new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true,
                PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
            }) ?? throw new InvalidOperationException("The normal-gacha client closure catalog is empty.");

        var directory = Path.GetDirectoryName(Path.GetFullPath(path))!;
        var characterStoryEvidence = NormalGachaCharacterStoryEvidenceCatalog.Load(
            Path.Combine(directory, NormalGachaCharacterStoryEvidenceCatalog.FileName),
            prizeCatalog);
        ValidateDocument(document, prizeCatalog, characterStoryEvidence);
        return new NormalGachaClientClosureCatalog(document);
    }

    public IReadOnlyList<NormalGachaClientClosureIssue> Validate(
        NormalGachaPoolRevision revision,
        ReleaseManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(revision);
        ArgumentNullException.ThrowIfNull(manifest);

        var issues = new List<NormalGachaClientClosureIssue>();
        AddBindingMismatch(issues, "client_revision", releaseBinding.ClientRevision, manifest.EffectiveClientRevision);
        AddBindingMismatch(issues, "master_revision", releaseBinding.MasterRevision, manifest.MasterRevision);
        AddBindingMismatch(issues, "resource_revision", releaseBinding.ResourceRevision, manifest.ResourceRevision);
        AddBindingMismatch(
            issues,
            "translation_revision",
            releaseBinding.TranslationRevision,
            manifest.EffectiveTranslationRevision);

        var characterIds = revision.Prizes
            .Where(prize => prize.AnyType == 2102)
            .Select(prize => prize.AnyId)
            .ToHashSet();
        var equipmentIds = revision.Prizes
            .Where(prize => prize.AnyType == 2501)
            .Select(prize => prize.AnyId)
            .ToHashSet();
        AddScopeIssue(
            issues,
            "prize_assets",
            "gacha_client_character_assets_scope_incomplete",
            characterIds,
            coverage.VerifiedCharacterResourceVariationIds!);
        AddScopeIssue(
            issues,
            "prize_assets",
            "gacha_client_equipment_assets_scope_incomplete",
            equipmentIds,
            coverage.VerifiedEquipmentResourceIds!);
        AddScopeIssue(
            issues,
            "character_story",
            "gacha_client_character_story_scope_incomplete",
            characterIds,
            coverage.CharacterStoryMappedVariationIds!);
        AddScopeIssue(
            issues,
            "translation",
            "gacha_client_character_story_translation_scope_incomplete",
            characterIds,
            coverage.CharacterStoryTranslatedVariationIds!);

        foreach (var componentName in RequiredComponents)
        {
            var component = components[componentName];
            if (!string.Equals(component.State, VerifiedState, StringComparison.Ordinal))
            {
                issues.Add(new NormalGachaClientClosureIssue(
                    componentName,
                    $"gacha_client_{componentName}_not_verified",
                    VerifiedState,
                    string.Join(" ", component.BlockingReasons!)));
            }
        }

        return Array.AsReadOnly(issues.ToArray());
    }

    private static void ValidateDocument(
        CatalogDocument document,
        NormalGachaPrizeCatalog prizeCatalog,
        NormalGachaCharacterStoryEvidenceCatalog characterStoryEvidence)
    {
        if (!string.Equals(document.SchemaVersion, SchemaVersion, StringComparison.Ordinal) ||
            !string.Equals(document.CatalogState, CatalogState, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                "The normal-gacha client closure catalog has an unsupported schema or state.");
        }

        var source = document.SourceRevision ??
            throw new InvalidOperationException("The normal-gacha client closure catalog has no source revision.");
        if (!string.Equals(source.MasterRevision, MasterRevision, StringComparison.Ordinal) ||
            !string.Equals(source.PrizeCatalogSchema, PrizeCatalogSchema, StringComparison.Ordinal) ||
            !string.Equals(source.TranslationRevision, TranslationRevision, StringComparison.Ordinal) ||
            !string.Equals(
                source.CharacterStoryEvidenceRevision,
                CharacterStoryEvidenceRevision,
                StringComparison.Ordinal) ||
            !string.Equals(
                source.ResourceSnapshotArchiveSha256,
                ResourceSnapshotArchiveSha256,
                StringComparison.Ordinal) ||
            !string.Equals(
                source.ClientStaticEvidenceRevision,
                ClientStaticEvidenceRevision,
                StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                "The normal-gacha client closure source revision is not approved.");
        }

        var pool = document.Pool ??
            throw new InvalidOperationException("The normal-gacha client closure catalog has no pool.");
        if (pool.GachaId != prizeCatalog.Pool.GachaId ||
            pool.GachaType != prizeCatalog.Pool.GachaType ||
            pool.GachaId != 10001 ||
            pool.GachaType != 2)
        {
            throw new InvalidOperationException("The normal-gacha client closure pool does not match Master 57201.");
        }

        var counts = document.Counts ??
            throw new InvalidOperationException("The normal-gacha client closure catalog has no counts.");
        var characterCount = prizeCatalog.Prizes.Count(prize => prize.AnyType == 2102);
        var equipmentCount = prizeCatalog.Prizes.Count(prize => prize.AnyType == 2501);
        if (counts.Prizes != prizeCatalog.Prizes.Count ||
            counts.CharacterVariations != characterCount ||
            counts.Equipment != equipmentCount ||
            counts.VerifiedCharacterResourceSets < 0 ||
            counts.VerifiedCharacterResourceSets > characterCount ||
            counts.VerifiedEquipmentResourcePackages < 0 ||
            counts.VerifiedEquipmentResourcePackages > equipmentCount ||
            counts.CharacterStoryMappedVariations < 0 ||
            counts.CharacterStoryMappedVariations > characterCount ||
            counts.CharacterStoryTranslatedVariations < 0 ||
            counts.CharacterStoryTranslatedVariations > characterCount)
        {
            throw new InvalidOperationException("The normal-gacha client closure counts do not match the prize catalog.");
        }

        var coverage = document.Coverage ??
            throw new InvalidOperationException("The normal-gacha client closure catalog has no ID coverage.");
        var characterIds = prizeCatalog.Prizes
            .Where(prize => prize.AnyType == 2102)
            .Select(prize => prize.AnyId)
            .ToHashSet();
        var equipmentIds = prizeCatalog.Prizes
            .Where(prize => prize.AnyType == 2501)
            .Select(prize => prize.AnyId)
            .ToHashSet();
        ValidateCoverageIds(
            coverage.VerifiedCharacterResourceVariationIds,
            characterIds,
            counts.VerifiedCharacterResourceSets,
            "verified character resources");
        ValidateCoverageIds(
            coverage.VerifiedEquipmentResourceIds,
            equipmentIds,
            counts.VerifiedEquipmentResourcePackages,
            "verified equipment resources");
        ValidateCoverageIds(
            coverage.CharacterStoryMappedVariationIds,
            characterIds,
            counts.CharacterStoryMappedVariations,
            "mapped character stories");
        ValidateCoverageIds(
            coverage.CharacterStoryTranslatedVariationIds,
            characterIds,
            counts.CharacterStoryTranslatedVariations,
            "translated character stories");
        if (!coverage.CharacterStoryTranslatedVariationIds!
            .ToHashSet()
            .IsSubsetOf(coverage.CharacterStoryMappedVariationIds!))
        {
            throw new InvalidOperationException(
                "Translated character stories must also have a proven story mapping.");
        }
        if (!coverage.CharacterStoryMappedVariationIds!.ToHashSet()
                .SetEquals(characterStoryEvidence.MappedVariationIds) ||
            !coverage.CharacterStoryTranslatedVariationIds!.ToHashSet()
                .SetEquals(characterStoryEvidence.TranslatedVariationIds))
        {
            throw new InvalidOperationException(
                "The normal-gacha client closure character-story coverage does not match its evidence ledger.");
        }

        ValidateRequiredText(document.ReleaseBinding?.ClientRevision, "client release binding");
        ValidateRequiredText(document.ReleaseBinding?.MasterRevision, "Master release binding");
        ValidateRequiredText(document.ReleaseBinding?.ResourceRevision, "resource release binding");
        ValidateRequiredText(document.ReleaseBinding?.TranslationRevision, "translation release binding");

        var components = document.Components ??
            throw new InvalidOperationException("The normal-gacha client closure catalog has no components.");
        if (components.Count != RequiredComponents.Length ||
            components.Select(component => component.Component).Distinct(StringComparer.Ordinal).Count() !=
            components.Count ||
            !components.Select(component => component.Component).ToHashSet(StringComparer.Ordinal)
                .SetEquals(RequiredComponents))
        {
            throw new InvalidOperationException(
                "The normal-gacha client closure catalog does not contain the exact required components.");
        }

        foreach (var component in components)
        {
            ValidateComponent(component);
        }

    }

    private static void ValidateCoverageIds(
        IReadOnlyList<long>? actual,
        IReadOnlySet<long> allowed,
        int expectedCount,
        string field)
    {
        if (actual is null ||
            actual.Count != expectedCount ||
            actual.Distinct().Count() != actual.Count ||
            actual.Any(id => !allowed.Contains(id)))
        {
            throw new InvalidOperationException(
                $"The normal-gacha client closure {field} are invalid.");
        }
    }

    private static void ValidateComponent(ClosureComponent? component)
    {
        if (component is null || string.IsNullOrWhiteSpace(component.Component) ||
            component.EvidenceReferences is null || component.EvidenceReferences.Count == 0 ||
            component.EvidenceReferences.Any(string.IsNullOrWhiteSpace) ||
            component.EvidenceReferences.Distinct(StringComparer.Ordinal).Count() !=
            component.EvidenceReferences.Count ||
            component.BlockingReasons is null ||
            component.BlockingReasons.Any(string.IsNullOrWhiteSpace))
        {
            throw new InvalidOperationException("The normal-gacha client closure component is malformed.");
        }

        if (string.Equals(component.State, VerifiedState, StringComparison.Ordinal))
        {
            if (component.BlockingReasons.Count != 0)
            {
                throw new InvalidOperationException("Verified client closure components cannot have blockers.");
            }

            return;
        }

        if (!string.Equals(component.State, BlockedState, StringComparison.Ordinal) ||
            component.BlockingReasons.Count == 0)
        {
            throw new InvalidOperationException(
                "Client closure components must be verified or carry an explicit blocker.");
        }
    }

    private static void AddBindingMismatch(
        ICollection<NormalGachaClientClosureIssue> issues,
        string component,
        string expected,
        string? actual)
    {
        if (!string.Equals(expected, actual, StringComparison.Ordinal))
        {
            issues.Add(new NormalGachaClientClosureIssue(
                component,
                $"gacha_client_{component}_mismatch",
                expected,
                actual ?? string.Empty));
        }
    }

    private static void AddScopeIssue(
        ICollection<NormalGachaClientClosureIssue> issues,
        string component,
        string code,
        IReadOnlySet<long> required,
        IReadOnlyList<long> verified)
    {
        var missing = required.Except(verified).Order().ToArray();
        if (missing.Length > 0)
        {
            issues.Add(new NormalGachaClientClosureIssue(
                component,
                code,
                "all IDs in the selected gacha revision",
                string.Join(",", missing)));
        }
    }

    private static void ValidateRequiredText(string? value, string field)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new InvalidOperationException($"The normal-gacha client closure {field} is missing.");
        }
    }

    private sealed record CatalogDocument(
        string SchemaVersion,
        string CatalogState,
        SourceRevision? SourceRevision,
        PoolIdentity? Pool,
        ClosureCounts? Counts,
        ClosureCoverage? Coverage,
        ReleaseBinding? ReleaseBinding,
        IReadOnlyList<ClosureComponent>? Components);

    private sealed record SourceRevision(
        string MasterRevision,
        string PrizeCatalogSchema,
        string TranslationRevision,
        string CharacterStoryEvidenceRevision,
        string ResourceSnapshotArchiveSha256,
        string ClientStaticEvidenceRevision);

    private sealed record PoolIdentity(int GachaId, int GachaType);

    private sealed record ClosureCounts(
        int Prizes,
        int CharacterVariations,
        int Equipment,
        int VerifiedCharacterResourceSets,
        int VerifiedEquipmentResourcePackages,
        int CharacterStoryMappedVariations,
        int CharacterStoryTranslatedVariations);

    private sealed record ClosureCoverage(
        IReadOnlyList<long>? VerifiedCharacterResourceVariationIds,
        IReadOnlyList<long>? VerifiedEquipmentResourceIds,
        IReadOnlyList<long>? CharacterStoryMappedVariationIds,
        IReadOnlyList<long>? CharacterStoryTranslatedVariationIds);

    private sealed record ReleaseBinding(
        string ClientRevision,
        string MasterRevision,
        string ResourceRevision,
        string TranslationRevision);

    private sealed record ClosureComponent(
        string Component,
        string State,
        IReadOnlyList<string>? EvidenceReferences,
        IReadOnlyList<string>? BlockingReasons);
}
