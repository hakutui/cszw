namespace LostFlag.Server.Storage;

public static class RecoveredMainlineCatalog
{
    private sealed record Chapter(int ChapterId, int EpisodeCount);
    private static readonly Chapter[] ChapterLayout = CatalogInput.Read<Chapter[]>("chapters");
    public static readonly IReadOnlyDictionary<int, int> StageGates =
        CatalogInput.Read<Dictionary<int, int>>("episode-gates");

    public static IReadOnlyList<int> ChapterIds { get; } =
        ChapterLayout.Select(layout => layout.ChapterId).ToArray();

    /// <summary>Mainline episode ids in unlock-chain order.</summary>
    public static IReadOnlyList<int> EpisodeIds { get; } =
        ChapterLayout
            .SelectMany(
                layout => Enumerable.Range(1, layout.EpisodeCount)
                    .Select(index => (layout.ChapterId * 100) + index))
            .ToArray();

    public static IReadOnlyList<(int ChapterId, string Title, IReadOnlyList<int> EpisodeIds)> Chapters { get; } =
        ChapterLayout
            .Select(
                layout => (
                    layout.ChapterId,
                    $"第{(layout.ChapterId - 100000) / 100}章",
                    (IReadOnlyList<int>)Enumerable.Range(1, layout.EpisodeCount)
                        .Select(index => (layout.ChapterId * 100) + index)
                        .ToArray()))
            .ToArray();
}
