using System.Security.Cryptography;
using System.Text.Json;

namespace LostFlag.Server.Storage;

internal static class RedWhiteExpeditionRewards
{
    private static readonly Document Catalog = Load();

    public static bool Supports(int requestId) => Catalog.Requests.Any(r => r.RequestId == requestId);
    public static int Points(int requestId) => Catalog.Requests.Single(r => r.RequestId == requestId).EventPoint;

    public static IReadOnlyList<Reward> Roll(int requestId)
    {
        var rewards = new List<Reward>();
        foreach (var pick in Catalog.Requests.Single(r => r.RequestId == requestId).Picks)
        {
            var box = Catalog.Boxes.Single(b => b.BoxId == pick.BoxId);
            for (var i = 0; i < pick.Count; i++)
            {
                var value = RandomNumberGenerator.GetInt32(box.Rewards.Sum(r => r.Weight));
                foreach (var reward in box.Rewards)
                {
                    value -= reward.Weight;
                    if (value >= 0) continue;
                    rewards.Add(reward);
                    break;
                }
            }
        }
        return rewards;
    }

    private static Document Load()
    {
        using var stream = typeof(RedWhiteExpeditionRewards).Assembly
            .GetManifestResourceStream("LostFlag.RedWhiteExpeditions")
            ?? throw new InvalidDataException("Red-white expedition Master is missing.");
        var data = JsonSerializer.Deserialize<Document>(stream, new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true
        }) ?? throw new InvalidDataException("Red-white expedition Master is empty.");
        if (data.Revision != "red-white-expedition-master56002/v1" || data.SuccessType != 1 ||
            !data.Requests.Select(r => r.RequestId).Order().SequenceEqual(Enumerable.Range(50010, 9)) ||
            data.Boxes.Select(b => b.BoxId).Distinct().Count() != data.Boxes.Length ||
            data.Requests.Any(r => r.EventPoint <= 0 || r.Picks.Length == 0 ||
                r.Picks.Any(p => p.Count <= 0 || data.Boxes.Count(b => b.BoxId == p.BoxId) != 1)) ||
            data.Boxes.Any(b => b.Rewards.Length == 0 || b.Rewards.Any(r => r.Weight <= 0 || r.Amount <= 0 ||
                (r.AnyType == 2202 ? !new long[] { 13000008, 13000009 }.Contains(r.AnyId) :
                    !PlayerAssetPolicy.IsSupported(r.AnyType, r.AnyId)))))
            throw new InvalidDataException("Unsupported red-white expedition reward dependency.");
        return data;
    }

    internal sealed record Reward(int AnyType, long AnyId, int Amount, int Weight)
    {
        public long? GrantedAuthId { get; init; }
    }
    private sealed record Pick(int BoxId, int Count);
    private sealed record Request(int RequestId, int EventPoint, Pick[] Picks);
    private sealed record Box(int BoxId, Reward[] Rewards);
    private sealed record Document(string Revision, int SuccessType, Request[] Requests, Box[] Boxes);
}
