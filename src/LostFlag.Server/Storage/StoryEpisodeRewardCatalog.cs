using System.Text.Json;
using LostFlag.Server.Application;

namespace LostFlag.Server.Storage;

public sealed class StoryEpisodeRewardCatalog
{
    public const string Revision = "lostflag-story-episode-rewards-master57701/v1";
    private readonly IReadOnlyDictionary<int, EventStoryReward> byId;
    private StoryEpisodeRewardCatalog(EventStoryReward[] episodes) => byId = episodes.ToDictionary(e => e.EpisodeId);
    public IReadOnlyCollection<EventStoryReward> Episodes => byId.Values.ToArray();
    public bool TryGet(int episodeId, out EventStoryReward? reward) => byId.TryGetValue(episodeId, out reward);

    public static StoryEpisodeRewardCatalog Load(AlphaPlayableUnitCatalog units, EquipmentCatalogService equipments)
    {
        using var stream = typeof(StoryEpisodeRewardCatalog).Assembly.GetManifestResourceStream("LostFlag.StoryEpisodeRewards")
            ?? throw new InvalidOperationException("Missing story-episode reward Master catalog.");
        var document = JsonSerializer.Deserialize<Document>(stream, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
            ?? throw new InvalidOperationException("Empty story-episode reward Master catalog.");
        var expected = RecoveredMainlineCatalog.EpisodeIds
            .Concat(RecoveredCharacterStoryCatalog.CompleteEntries.Select(e => e.EpisodeId))
            .Concat(RecoveredStoryCatalog.KoikoiStoryEpisodeIds).ToHashSet();
        if (document.Revision != Revision || document.Episodes.Length != expected.Count ||
            !expected.SetEquals(document.Episodes.Select(e => e.EpisodeId)) ||
            document.Episodes.Any(e => e.ChapterId != e.EpisodeId / 100 || e.Rewards.Count > 2 ||
                e.Rewards.GroupBy(r => (r.AnyType,r.AnyId)).Any(g => g.Count() != 1) ||
                e.Rewards.Any(r => r.Amount <= 0 || (r.AnyType switch
                {
                    1002 => r.AnyId != 0 || r.Amount is not (50 or 200),
                    2102 => r.Amount != 1 || !units.TryGetUnit(checked((int)r.AnyId), out _),
                    2501 => r.Amount != 1 || equipments.FindEconomyItem(checked((int)r.AnyId))?.EquipmentType != 1,
                    _ => true
                }))))
            throw new InvalidOperationException("Invalid story-episode reward scope.");
        return new(document.Episodes);
    }

    private sealed record Document(string Revision, EventStoryReward[] Episodes);
}
