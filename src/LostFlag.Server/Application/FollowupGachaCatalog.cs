using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using LostFlag.Server.Storage;

namespace LostFlag.Server.Application;

/// <summary>Reviewed offline additions; loading a catalog never opens a pool.</summary>
public static class FollowupGachaCatalog
{
    public const string FileName = "followup-gacha-catalog-740.json";
    public const string PresentationFileName = "followup-gacha-presentation-740.json";
    public static IReadOnlyList<int> PoolIds { get; } =
        Array.AsReadOnly(CatalogInput.Read<int[]>("followup-pools"));

    public static IReadOnlyList<LaunchGachaPool> Parse(string json)
    {
        var options = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow };
        options.Converters.Add(new JsonStringEnumConverter());
        var document = JsonSerializer.Deserialize<Document>(json, options)
            ?? throw new InvalidOperationException("Empty follow-up gacha catalog.");
        if (document.SchemaVersion != "lostflag-followup-gacha/v1" || document.MasterRevision != "740" ||
            document.Source != "official_master_and_reviewed_composed_recipes" || document.Pools is null ||
            document.Pools.Any(pool => pool is null) ||
            !document.Pools.Select(pool => pool.PoolId).Order().SequenceEqual(PoolIds.Order()))
            throw new InvalidOperationException("Invalid follow-up gacha catalog identity.");
        foreach (var pool in document.Pools)
        {
            if (pool.PoolRevision != $"followup-740/pool-{pool.PoolId}" ||
                (pool.EventGroupId != 0 && !EventReleasePolicy.IsFollowupEventGroup(pool.EventGroupId)) ||
                pool.FrontImagePath != pool.PoolId.ToString(CultureInfo.InvariantCulture) || pool.BoxGroupId <= 0 ||
                !TryDate(pool.MasterStart, out var start) || !TryDate(pool.MasterEnd, out var end) || end <= start ||
                !pool.UsesNativeBoxWeights || pool.Boxes is not { Count: > 0 } ||
                pool.Boxes.Any(box => box is null || box.BoxId <= 0 || box.PrizeGroupId <= 0 || box.LotWeight <= 0 ||
                    box.Prizes is not { Count: > 0 }) ||
                pool.Boxes.Select(box => box.BoxId).Distinct().Count() != pool.Boxes.Count ||
                pool.Boxes.Sum(box => (long)box.LotWeight) > int.MaxValue ||
                !pool.Boxes.Select(box => box.Tier).Distinct().Order().SequenceEqual(Enum.GetValues<NormalGachaPrizeTier>().Order()) ||
                pool.PickupCharacterVariationIds is not { Count: > 0 } ||
                pool.PickupCharacterVariationIds.Any(id => id <= 0) ||
                pool.PickupCharacterVariationIds.Distinct().Count() != pool.PickupCharacterVariationIds.Count ||
                pool.RequiredResourcePaths is not { Count: > 0 } ||
                pool.RequiredResourcePaths.Any(path => string.IsNullOrWhiteSpace(path) || !path.StartsWith("Android/", StringComparison.Ordinal) ||
                    path.Contains('\\') || path.Split('/').Any(part => part is "" or "." or "..")) ||
                pool.RequiredResourcePaths.Distinct(StringComparer.Ordinal).Count() != pool.RequiredResourcePaths.Count ||
                !pool.RequiredResourcePaths.Contains($"Android/Gacha/{pool.PoolId}") ||
                !pool.RequiredResourcePaths.Contains("Android/Gacha/BackGround"))
                throw Invalid(pool.PoolId);
            var prizes = pool.Boxes.SelectMany(box => box.Prizes).ToArray();
            if (prizes.Any(prize => prize is null) ||
                prizes.Select(prize => prize.GachaPrizeId).Distinct().Count() != prizes.Length ||
                pool.Boxes.Any(box => box.Prizes.Sum(prize => (long)prize.LotWeight) > int.MaxValue ||
                    box.Prizes.Any(prize => prize.Tier != box.Tier || prize.LotWeight <= 0 || prize.AnyNum != 1 ||
                        prize.AnyId <= 0 || prize.AnyId > int.MaxValue || prize.GachaPrizeId <= 0 || prize.GachaPrizeId > int.MaxValue ||
                        prize.GachaPrizeGroupId != box.PrizeGroupId || prize.PickupType is not (0 or 1) ||
                        prize.AnyType != (box.Tier is NormalGachaPrizeTier.CharacterOneStar or NormalGachaPrizeTier.CharacterTwoStar or
                            NormalGachaPrizeTier.CharacterThreeStar ? 2102 : 2501) ||
                        !TryDate(prize.PeriodStartTime, out var prizeStart) || !TryDate(prize.PeriodEndTime, out var prizeEnd) ||
                        prizeStart > start || prizeEnd < end)) ||
                !pool.PickupCharacterVariationIds.Order().SequenceEqual(prizes.Where(prize => prize.AnyType == 2102 && prize.PickupType == 1)
                    .Select(prize => checked((int)prize.AnyId)).Distinct().Order()))
                throw Invalid(pool.PoolId);
            if (pool.GuaranteesMinimumTwoStarOnLastTenDraw)
            {
                if (pool.TenDrawLastDrawBoxWeights is not { Count: > 0 } guaranteed ||
                    guaranteed.Values.Sum(weight => (long)weight) > int.MaxValue ||
                    guaranteed.Any(pair => pair.Value <= 0 || !pool.Boxes.Any(box => box.BoxId == pair.Key &&
                        box.Tier is not (NormalGachaPrizeTier.CharacterOneStar or NormalGachaPrizeTier.EquipmentOneStar))))
                    throw Invalid(pool.PoolId);
            }
            else if (pool.TenDrawLastDrawBoxWeights is { Count: > 0 }) throw Invalid(pool.PoolId);
        }
        return document.Pools.AsReadOnly();
    }

    private static bool TryDate(string value, out DateTime result) => DateTime.TryParseExact(value,
        "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out result);
    private static InvalidOperationException Invalid(int poolId) => new($"Invalid follow-up gacha pool {poolId}.");
    private sealed record Document(string SchemaVersion, string MasterRevision, string Source, List<LaunchGachaPool> Pools);
}
