using System.Collections.ObjectModel;
using System.Text;
using System.Text.Json;

namespace LostFlag.Server.Application;

public sealed class NormalGachaCharacterStoryEvidenceCatalog
{
    public const string FileName = "normal-gacha-character-story-evidence-57201.json";
    public const string SchemaVersion = "lostflag-normal-gacha-character-story-evidence/v1";
    public const string Revision = "normal-gacha-character-story-evidence-57201-v1";

    private const string CatalogState = "immutable_evidence_bound_fail_closed";
    private const string ResourceSnapshotArchiveSha256 =
        "af1ff006a07d32acf536c8c3d6a9543bdf453aba392588a06703771ae98c6431";
    private const string TranslationRevision = "lf-p9e-zh-Hans-v1";
    private const string Verified = "verified";

    private NormalGachaCharacterStoryEvidenceCatalog(CatalogDocument document)
    {
        MappedVariationIds = ReadOnly(document.Stories!
            .Where(story => string.Equals(story.MappingState, Verified, StringComparison.Ordinal))
            .Select(story => story.CharacterVariationId)
            .ToArray());
        TranslatedVariationIds = ReadOnly(document.Stories!
            .Where(story => string.Equals(story.Translation!.State, Verified, StringComparison.Ordinal))
            .Select(story => story.CharacterVariationId)
            .ToArray());
    }

    public string RevisionId => Revision;

    public IReadOnlyList<long> MappedVariationIds { get; }

    public IReadOnlyList<long> TranslatedVariationIds { get; }

    public static NormalGachaCharacterStoryEvidenceCatalog LoadFromContentRoot(
        string contentRoot,
        NormalGachaPrizeCatalog prizeCatalog)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(contentRoot);
        return Load(Path.Combine(contentRoot, "Content", FileName), prizeCatalog);
    }

    public static NormalGachaCharacterStoryEvidenceCatalog Load(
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
            }) ?? throw new InvalidOperationException("The normal-gacha character-story evidence is empty.");
        Validate(document, prizeCatalog);
        return new NormalGachaCharacterStoryEvidenceCatalog(document);
    }

    private static void Validate(CatalogDocument document, NormalGachaPrizeCatalog prizeCatalog)
    {
        if (!string.Equals(document.SchemaVersion, SchemaVersion, StringComparison.Ordinal) ||
            !string.Equals(document.RevisionId, Revision, StringComparison.Ordinal) ||
            !string.Equals(document.CatalogState, CatalogState, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("The normal-gacha character-story evidence has an unsupported identity.");
        }

        ValidateSource(document.SourceRevision);
        if (document.Pool is null ||
            document.Pool.GachaId != prizeCatalog.Pool.GachaId ||
            document.Pool.GachaType != prizeCatalog.Pool.GachaType ||
            document.Pool.GachaId != 10001 ||
            document.Pool.GachaType != 2)
        {
            throw new InvalidOperationException("The normal-gacha character-story evidence has the wrong pool.");
        }

        var characterIds = prizeCatalog.Prizes
            .Where(prize => prize.AnyType == 2102)
            .Select(prize => prize.AnyId)
            .ToHashSet();
        var stories = document.Stories;
        if (document.Counts is null || stories is null ||
            stories.Count != characterIds.Count ||
            stories.Select(story => story.CharacterVariationId).Distinct().Count() != stories.Count ||
            !stories.Select(story => story.CharacterVariationId).ToHashSet().SetEquals(characterIds))
        {
            throw new InvalidOperationException("The normal-gacha character-story evidence does not cover the exact prize scope.");
        }

        foreach (var story in stories)
        {
            ValidateStory(story);
        }

        var mapped = stories.Count(story => string.Equals(story.MappingState, Verified, StringComparison.Ordinal));
        var translated = stories.Count(story => string.Equals(story.Translation!.State, Verified, StringComparison.Ordinal));
        var messageRows = stories.Sum(story => story.Translation!.MessageRowCount);
        var requiredTargets = stories.Sum(story => story.Translation!.RequiredTargetCount);
        var missingTargets = stories.Sum(story => story.Translation!.MissingTargetCount);
        var legacyPackages = stories.Count(story =>
            string.Equals(story.Translation!.CipherMode, "legacy_memory_password", StringComparison.Ordinal));
        var dataPackages = stories.Count(story =>
            string.Equals(story.Translation!.CipherMode, "data__", StringComparison.Ordinal));
        if (document.Counts.CharacterVariations != characterIds.Count ||
            document.Counts.MappedVariations != mapped ||
            document.Counts.TranslatedVariations != translated ||
            document.Counts.MessageRows != messageRows ||
            document.Counts.RequiredTranslationTargets != requiredTargets ||
            document.Counts.MissingTranslationTargets != missingTargets ||
            document.Counts.LegacyMemoryPasswordPackages != legacyPackages ||
            document.Counts.DataHeaderPackages != dataPackages ||
            mapped != characterIds.Count)
        {
            throw new InvalidOperationException("The normal-gacha character-story evidence counts are inconsistent.");
        }
    }

    private static void ValidateSource(SourceRevision? source)
    {
        var contract = source?.ClientContract;
        if (source is null || contract is null ||
            !string.Equals(source.NormalGachaMasterRevision, "57201", StringComparison.Ordinal) ||
            !string.Equals(source.ChaptersSourceVersion, "57701", StringComparison.Ordinal) ||
            !string.Equals(source.EpisodesSourceVersion, "57701", StringComparison.Ordinal) ||
            !string.Equals(source.TranslationRevision, TranslationRevision, StringComparison.Ordinal) ||
            !string.Equals(source.ResourceSnapshotArchiveSha256, ResourceSnapshotArchiveSha256, StringComparison.Ordinal) ||
            !string.Equals(contract.Method, "GachaResultCharacterController.checkFirstStory", StringComparison.Ordinal) ||
            !string.Equals(contract.MethodAddress, "0x1F99B4C", StringComparison.Ordinal) ||
            contract.ChapterStoryId != 2 ||
            !string.Equals(contract.ChapterFilter, "chapter.unit_id == drawn_character_variation_id", StringComparison.Ordinal) ||
            !string.Equals(contract.ChapterFilterAddress, "0x1F9A784", StringComparison.Ordinal) ||
            !string.Equals(contract.ChapterOrderAddress, "0x1F9A818", StringComparison.Ordinal) ||
            !string.Equals(contract.EpisodeOrderAddress, "0x1F9A830", StringComparison.Ordinal) ||
            contract.GameDataKey != 31 ||
            !string.Equals(contract.GameDataKeyName, "GachaFirstGetCharacterEpisodeIds", StringComparison.Ordinal))
        {
            throw new InvalidOperationException("The normal-gacha character-story native contract is not approved.");
        }
    }

    private static void ValidateStory(StoryEvidence? story)
    {
        if (story is null || story.CharacterVariationId <= 0 ||
            !string.Equals(story.MappingState, Verified, StringComparison.Ordinal) ||
            story.Chapter is null || story.Episode is null || story.Translation is null ||
            story.Chapter.Id <= 0 || story.Chapter.StoryId != 2 || story.Chapter.SortNo < 0 ||
            story.Chapter.UnitId != story.CharacterVariationId ||
            story.Episode.Id <= 0 || story.Episode.ChapterId != story.Chapter.Id || story.Episode.SortNo < 0 ||
            string.IsNullOrWhiteSpace(story.Chapter.SourceName) ||
            string.IsNullOrWhiteSpace(story.Episode.SourceName))
        {
            throw new InvalidOperationException("The normal-gacha character-story mapping is invalid.");
        }

        ValidatePackage(story.MessageResource, $"StoryData/{story.Episode.Id}/message");
        ValidatePackage(story.DirectionResource, $"StoryData/{story.Episode.Id}/direction");
        var translation = story.Translation;
        if (translation.MessageRowCount <= 0 || translation.RequiredTargetCount <= 0 ||
            translation.CatalogTargetCount < 0 ||
            translation.MissingTargetCount < 0 ||
            translation.CatalogTargetCount + translation.MissingTargetCount != translation.RequiredTargetCount ||
            translation.CipherMode is not ("data__" or "legacy_memory_password"))
        {
            throw new InvalidOperationException("The normal-gacha character-story translation coverage is invalid.");
        }

        if (string.Equals(translation.State, Verified, StringComparison.Ordinal))
        {
            if (translation.MissingTargetCount != 0 || translation.LocalizedPackage is null)
            {
                throw new InvalidOperationException("Verified character stories require complete localized packages.");
            }
            ValidateLocalizedPackage(
                translation.LocalizedPackage,
                $"StoryData/{story.Episode.Id}/message",
                story.MessageResource!.PackageVersion);
            return;
        }

        if (translation.State is not ("missing_translation" or "missing_localized_package") ||
            translation.LocalizedPackage is not null ||
            (translation.State == "missing_translation" && translation.MissingTargetCount == 0) ||
            (translation.State == "missing_localized_package" && translation.MissingTargetCount != 0))
        {
            throw new InvalidOperationException("Blocked character stories must retain an exact blocker.");
        }
    }

    private static void ValidatePackage(PackageEvidence? package, string expectedResource)
    {
        if (package is null ||
            !string.Equals(package.LogicalResource, expectedResource, StringComparison.Ordinal) ||
            package.PackageVersion <= 0 || package.FileSize <= 0 ||
            package.FileHash.Length != 128 ||
            package.FileHash.Any(character => character is not (>= '0' and <= '9') and not (>= 'a' and <= 'f')) ||
            string.IsNullOrWhiteSpace(package.StoragePath))
        {
            throw new InvalidOperationException("The normal-gacha character-story source package is invalid.");
        }
    }

    private static void ValidateLocalizedPackage(
        LocalizedPackageEvidence package,
        string expectedResource,
        int sourceVersion)
    {
        if (!string.Equals(package.LogicalResource, expectedResource, StringComparison.Ordinal) ||
            package.PackageVersion <= sourceVersion || package.FileSize <= 0 ||
            string.IsNullOrWhiteSpace(package.FileHash) || package.FileHash.Length != 128 ||
            package.FileHash.Any(character => character is not (>= '0' and <= '9') and not (>= 'a' and <= 'f')) ||
            string.IsNullOrWhiteSpace(package.StoragePath))
        {
            throw new InvalidOperationException("The normal-gacha localized character-story package is invalid.");
        }
    }

    private static IReadOnlyList<T> ReadOnly<T>(IReadOnlyList<T> source) =>
        new ReadOnlyCollection<T>(source.ToArray());

    private sealed record CatalogDocument(
        string SchemaVersion,
        string RevisionId,
        string CatalogState,
        SourceRevision? SourceRevision,
        PoolIdentity? Pool,
        EvidenceCounts? Counts,
        IReadOnlyList<StoryEvidence>? Stories);

    private sealed record SourceRevision(
        string NormalGachaMasterRevision,
        string ChaptersSourceVersion,
        string EpisodesSourceVersion,
        string TranslationRevision,
        string ResourceSnapshotArchiveSha256,
        ClientContract? ClientContract);

    private sealed record ClientContract(
        string Method,
        string MethodAddress,
        int ChapterStoryId,
        string ChapterFilter,
        string ChapterFilterAddress,
        string ChapterOrder,
        string ChapterOrderAddress,
        string EpisodeOrder,
        string EpisodeOrderAddress,
        int GameDataKey,
        string GameDataKeyName);

    private sealed record PoolIdentity(int GachaId, int GachaType);

    private sealed record EvidenceCounts(
        int CharacterVariations,
        int MappedVariations,
        int TranslatedVariations,
        int MessageRows,
        int RequiredTranslationTargets,
        int MissingTranslationTargets,
        int LegacyMemoryPasswordPackages,
        int DataHeaderPackages);

    private sealed record StoryEvidence(
        long CharacterVariationId,
        string MappingState,
        ChapterEvidence? Chapter,
        EpisodeEvidence? Episode,
        PackageEvidence? MessageResource,
        PackageEvidence? DirectionResource,
        TranslationEvidence? Translation);

    private sealed record ChapterEvidence(long Id, int StoryId, int SortNo, long UnitId, string SourceName);

    private sealed record EpisodeEvidence(long Id, long ChapterId, int SortNo, string SourceName);

    private sealed record PackageEvidence(
        string LogicalResource,
        int PackageVersion,
        int FileSize,
        string FileHash,
        string StoragePath);

    private sealed record TranslationEvidence(
        string State,
        string CipherMode,
        int MessageRowCount,
        int RequiredTargetCount,
        int CatalogTargetCount,
        int MissingTargetCount,
        LocalizedPackageEvidence? LocalizedPackage);

    private sealed record LocalizedPackageEvidence(
        string LogicalResource,
        int PackageVersion,
        int FileSize,
        string FileHash,
        string StoragePath);
}
