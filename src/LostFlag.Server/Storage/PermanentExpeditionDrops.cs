using System.Security.Cryptography;
using System.Text.Json;

namespace LostFlag.Server.Storage;

// Native Master56002 controls pick counts and weighted rewards. Success-rating
// probabilities are server rules absent from these tables: do not invent them.
internal static class PermanentExpeditionDrops
{
    private static readonly Document Catalog = Load();

    public static bool Supports(int requestId) => requestId is >= 1 and <= 28;

    internal static (int Recommended, long GreatThreshold, int Attribute) StrengthTerms(int requestId)
    {
        var request = Catalog.Requests.Single(r => r.RequestId == requestId);
        return (request.RecommendedStrength,
            checked((long)request.RecommendedStrength * request.MaxSuccessStrengthRate) / 10_000,
            request.EffectiveAttribute);
    }

    public static IReadOnlyList<RedWhiteExpeditionRewards.Reward> Roll(
        int requestId, int successType, Func<int, int>? next = null)
    {
        if (!Supports(requestId) || successType is < 1 or > 4)
            throw new InvalidOperationException("Unsupported permanent expedition drop request or rating.");
        next ??= RandomNumberGenerator.GetInt32;
        var request = Catalog.Requests.Single(r => r.RequestId == requestId);
        var rewards = new List<RedWhiteExpeditionRewards.Reward>();
        foreach (var pick in request.Picks.Where(p => p.SuccessType == successType))
        {
            var box = Catalog.Boxes.Single(b => b.BoxId == pick.BoxId);
            var total = checked(box.Rewards.Sum(r => r.Weight));
            for (var i = 0; i < pick.Count; i++)
            {
                var value = next(total);
                if (value < 0 || value >= total)
                    throw new InvalidOperationException("Invalid expedition random source value.");
                foreach (var reward in box.Rewards)
                {
                    if (value < reward.Weight) { rewards.Add(reward); break; }
                    value -= reward.Weight;
                }
            }
        }
        return rewards;
    }

    private static Document Load()
    {
        using var stream = typeof(PermanentExpeditionDrops).Assembly
            .GetManifestResourceStream("LostFlag.PermanentExpeditionDrops")
            ?? throw new InvalidDataException("Permanent expedition drop Master is missing.");
        var data = JsonSerializer.Deserialize<Document>(stream, new JsonSerializerOptions
            { PropertyNameCaseInsensitive = true })
            ?? throw new InvalidDataException("Permanent expedition drop Master is empty.");
        if (data.Revision != "permanent-expedition-drops-master56002/v1" ||
            !data.Requests.Select(r => r.RequestId).Order().SequenceEqual(Enumerable.Range(1, 28)) ||
            data.Boxes.Select(b => b.BoxId).Distinct().Count() != data.Boxes.Length ||
            data.Requests.Any(r => r.RecommendedStrength != ExpeditionRequestCompatibilityPolicy.ResolveRecommendedStrength(r.RequestId) ||
                r.MaxSuccessStrengthRate < 10_000 || r.EffectiveAttribute is < 1 or > 7 || r.Picks.Length == 0 ||
                !r.Picks.Select(p => p.SuccessType).Distinct().Order().SequenceEqual(Enumerable.Range(1, 4)) ||
                r.Picks.Any(p => p.Count < 0 || data.Boxes.Count(b => b.BoxId == p.BoxId) != 1)) ||
            data.Boxes.Any(b => b.Rewards.Length == 0 || b.Rewards.Any(r =>
                r.Weight <= 0 || r.Amount <= 0 || (r.AnyType == 2202
                    ? r.Amount != 1 || r.AnyId is not (13000001 or 13000002 or 13000003)
                    : !PlayerAssetPolicy.IsSupported(r.AnyType, r.AnyId)))))
            throw new InvalidDataException("Invalid permanent expedition drop dependencies.");
        return data;
    }

    private sealed record Pick(int SuccessType, int BoxId, int Count);
    private sealed record Request(int RequestId, Pick[] Picks, int RecommendedStrength,
        int MaxSuccessStrengthRate, int EffectiveAttribute);
    private sealed record Box(int BoxId, RedWhiteExpeditionRewards.Reward[] Rewards);
    private sealed record Document(string Revision, Request[] Requests, Box[] Boxes);
}
