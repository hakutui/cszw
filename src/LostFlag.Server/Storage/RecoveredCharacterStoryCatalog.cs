using System.Text.Json;

namespace LostFlag.Server.Storage;

public static class RecoveredCharacterStoryCatalog
{
    public const string CompleteRevision = "character-stories-master57701/v1";
    private static readonly Lazy<IReadOnlyList<RecoveredCharacterStory>> Complete = new(LoadComplete);
    public static IReadOnlyList<RecoveredCharacterStory> CompleteEntries => Complete.Value;

    private static IReadOnlyList<RecoveredCharacterStory> LoadComplete()
    {
        using var stream = typeof(RecoveredCharacterStoryCatalog).Assembly
            .GetManifestResourceStream("LostFlag.CompleteCharacterStories")
            ?? throw new InvalidOperationException("Complete character-story catalog is missing.");
        using var document = JsonDocument.Parse(stream);
        var root = document.RootElement;
        var entries = root.GetProperty("entries").Deserialize<RecoveredCharacterStory[]>(
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
        if (root.GetProperty("revision").GetString() != CompleteRevision || entries.Length != 514 ||
            entries.Select(e => e.EpisodeId).Distinct().Count() != 514 ||
            entries.Select(e => e.ChapterId).Distinct().Count() != 245)
            throw new InvalidOperationException("Unexpected complete character-story catalog scope.");
        return Array.AsReadOnly(entries);
    }

    public const string EvidenceRevision =
        "normal-gacha-character-story-evidence-57201-v1";

    public static IReadOnlyList<RecoveredCharacterStory> Entries =>
        Selected.Value;

    private static readonly Lazy<IReadOnlyList<RecoveredCharacterStory>> Selected = new(() =>
        Array.AsReadOnly(CatalogInput.Read<RecoveredCharacterStory[]>("character-stories")));
}

public sealed record RecoveredCharacterStory(
    int CharacterVariationId,
    int ChapterId,
    int ChapterSortOrder,
    string ChapterTitle,
    int EpisodeId,
    int EpisodeSortOrder,
    string EpisodeTitle);
