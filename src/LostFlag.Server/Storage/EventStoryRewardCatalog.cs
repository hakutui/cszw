using System.Text.Json;
using LostFlag.Server.Application;

namespace LostFlag.Server.Storage;

public sealed class EventStoryRewardCatalog
{
    public const string Revision = "lostflag-event-story-rewards-master57701/v1";
    private readonly IReadOnlyDictionary<int, EventStoryReward> byId;

    private EventStoryRewardCatalog(EventStoryReward[] episodes) =>
        byId = episodes.ToDictionary(episode => episode.EpisodeId);

    public IReadOnlyCollection<EventStoryReward> Episodes => byId.Values.ToArray();
    public bool TryGet(int episodeId, out EventStoryReward? reward) => byId.TryGetValue(episodeId, out reward);

    public static EventStoryRewardCatalog Load(
        RecoveredEventStoryArchive archive,
        LaunchEventStoryRewardCatalog launch,
        AlphaPlayableUnitCatalog units)
    {
        using var stream = typeof(EventStoryRewardCatalog).Assembly
            .GetManifestResourceStream("LostFlag.EventStoryRewards")
            ?? throw new InvalidOperationException("Missing event-story reward Master catalog.");
        var document = JsonSerializer.Deserialize<Document>(stream,
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
            ?? throw new InvalidOperationException("Empty event-story reward Master catalog.");
        var episodes = document.Episodes;
        if (document.Revision != Revision || episodes.Length != archive.TotalEpisodeCount ||
            episodes.Select(e => e.EpisodeId).Distinct().Count() != episodes.Length ||
            episodes.Any(e => !archive.TryGetEpisode(e.EpisodeId, out var native) ||
                native!.ChapterId != e.ChapterId || e.Rewards.Count > 3 ||
                (e.Rewards.Count > 0 && e.Rewards.All(r => r.AnyType == 2102)) ||
                e.Rewards.GroupBy(r => (r.AnyType, r.AnyId)).Any(g => g.Count() != 1) ||
                e.Rewards.Any(r => r.Amount <= 0 ||
                    (r.AnyType == 2102
                        ? r.Amount != 1 || !units.TryGetUnit(checked((int)r.AnyId), out _)
                        : r.AnyType is not (1002 or 2201) || !PlayerAssetPolicy.IsSupported(r.AnyType, r.AnyId)))))
            throw new InvalidOperationException("Invalid event-story reward scope.");
        var catalog = new EventStoryRewardCatalog(episodes);
        if (launch.Episodes.Any(e => !catalog.TryGet(e.EpisodeId, out var entry) ||
                !e.Rewards.SequenceEqual(entry!.Rewards)))
            throw new InvalidOperationException("Existing launch story rewards changed.");
        return catalog;
    }

    private sealed record Document(string Revision, EventStoryReward[] Episodes);
}

public sealed record EventStoryReward(int EpisodeId, int ChapterId, IReadOnlyList<LaunchMissionReward> Rewards);
