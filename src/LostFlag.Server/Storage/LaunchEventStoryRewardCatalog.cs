using System.Text.Json;

namespace LostFlag.Server.Storage;

public sealed class LaunchEventStoryRewardCatalog
{
    public const string Revision = "lostflag-launch-story-rewards-master57701/v1";
    private readonly IReadOnlyDictionary<int, LaunchStoryReward> byId;
    private LaunchEventStoryRewardCatalog(LaunchStoryReward[] episodes) => byId = episodes.ToDictionary(e => e.EpisodeId);
    public IReadOnlyCollection<LaunchStoryReward> Episodes => byId.Values.ToArray();
    public bool TryGet(int episodeId, out LaunchStoryReward? reward) => byId.TryGetValue(episodeId, out reward);
    public static LaunchEventStoryRewardCatalog Load()
    {
        using var stream = typeof(LaunchEventStoryRewardCatalog).Assembly.GetManifestResourceStream("LostFlag.LaunchEventStoryRewards")
            ?? throw new InvalidOperationException("Missing launch story reward Master catalog.");
        var document = JsonSerializer.Deserialize<Document>(stream, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
        if (document.SchemaVersion != Revision || document.Episodes.Length != 65 ||
            !document.Episodes.GroupBy(e => e.EventGroupId).OrderBy(g => g.Key).Select(g => (g.Key,g.Count()))
                .SequenceEqual(new[] { (1,18),(3,22),(5,25) }) ||
            document.Episodes.Any(e => e.Rewards.Count is < 1 or > 2 ||
                e.Rewards.Count(r => r.AnyType == 1002 && r.AnyId == 0 && r.Amount == 50) != 1 ||
                e.Rewards.Any(r => r.AnyType != 1002 && (r.AnyType != 2102 || r.Amount != 1 || r.AnyId is not (4001 or 6201 or 6501)))))
            throw new InvalidOperationException("Invalid launch story reward scope.");
        return new(document.Episodes);
    }
    private sealed record Document(string SchemaVersion, LaunchStoryReward[] Episodes);
}
public sealed record LaunchStoryReward(int EpisodeId, int EventGroupId, IReadOnlyList<LaunchMissionReward> Rewards);
