// Empty public catalog. A separate licensed data package can supply track definitions.
namespace LostFlag.Server.Configuration;
public static class MusicPackCatalog
{
    public const int MinimumClientVersion = 207;
    public sealed record Track(int ItemId, int EffectId, string PackId, string Name);
    public static readonly Track[] Tracks = [];
    public static readonly int[] ItemIds = Tracks.Select(t => t.ItemId).ToArray();
    private static readonly IReadOnlySet<int> PublishedIds = new HashSet<int>(ItemIds);
    public static bool Contains(int itemId) => PublishedIds.Contains(itemId);
}
