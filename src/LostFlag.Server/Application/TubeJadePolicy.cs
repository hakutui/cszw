using LostFlag.Server.Storage;

namespace LostFlag.Server.Application;

public sealed class TubeJadeOptions
{
    public bool Enabled { get; init; }
    public DateTimeOffset? StartsAtUtc { get; init; }
    public long[] TestUserIds { get; init; } = [];
}

public sealed record TubeJadeAward(string Policy, long Amount, IReadOnlyList<int> DrawIndexes,
    IReadOnlyList<int> PickupCharacterVariationIds);

/// <summary>193 rule: only a duplicate UP in the frozen current pool earns100.</summary>
internal sealed class TubeJadePolicy
{
    public const int CurrencyType = 1050;
    public const int Category = 8;
    public const int CategoryId = 17001;
    public const int PerDuplicate = 100;
    public const int ExchangePrice = 2000;
    private readonly TubeJadeOptions options;

    public TubeJadePolicy(IConfiguration configuration)
        : this(configuration.GetSection("TubeJade").Get<TubeJadeOptions>() ?? new()) { }

    internal TubeJadePolicy(TubeJadeOptions value)
    {
        if (value.TestUserIds is null || value.TestUserIds.Any(id => id <= 0) ||
            value.TestUserIds.Distinct().Count() != value.TestUserIds.Length ||
            value.StartsAtUtc is { Offset: var offset } && offset != TimeSpan.Zero ||
            (value.Enabled || value.TestUserIds.Length > 0) && value.StartsAtUtc is null)
            throw new InvalidOperationException("TubeJade requires an explicit UTC activation and valid test accounts.");
        options = value;
    }

    public bool Available(long userId, DateTimeOffset now) => options.StartsAtUtc is { } start && now >= start &&
        (options.Enabled || options.TestUserIds.Contains(userId));

    public TubeJadeAward? Calculate(long userId, DateTimeOffset requested, DateTimeOffset now,
        NormalGachaPoolRevision revision, IReadOnlyList<NormalGachaAlphaPrizeRoll> rolls,
        IReadOnlyList<NormalGachaAlphaPrizeAcquisition> acquisitions)
    {
        if (!Available(userId, now) || requested < options.StartsAtUtc!.Value) return null;
        if (rolls.Count != acquisitions.Count) throw new InvalidOperationException("Gacha acquisition count differs.");
        var indexes = new List<int>();
        for (var i = 0; i < rolls.Count; i++)
        {
            var acquisition = acquisitions[i]; var roll = rolls[i];
            if (acquisition.DrawIndex != i || acquisition.SourcePrizeId != roll.SourcePrizeId ||
                acquisition.Rarity != roll.Rarity ||
                (roll.PrizeKind == NormalGachaAlphaPrizeKind.Unit &&
                 (acquisition.UnitId != roll.UnitId || acquisition.CharacterVariationId != roll.CharacterVariationId)))
                throw new InvalidOperationException("Gacha acquisition identity differs.");
            // Unlike gold-only pity, this rule is any repeated UP character in this exact pool.
            if (acquisition.Kind == NormalGachaAlphaAcquisitionKind.DuplicateSegment &&
                roll.PrizeKind == NormalGachaAlphaPrizeKind.Unit && roll.AwardAnyType == 2102 &&
                revision.LaunchPool?.Boxes.SelectMany(b => b.Prizes).Any(p => p.PickupType == 1 &&
                    p.GachaPrizeId == roll.SourcePrizeId && p.AnyType == 2102 && p.AnyId == roll.AwardAnyId) == true)
                indexes.Add(i + 1);
        }
        var pickups = revision.LaunchPool?.Boxes.SelectMany(b => b.Prizes)
            .Where(p => p.AnyType == 2102 && p.PickupType == 1).Select(p => checked((int)p.AnyId))
            .Distinct().Order().ToArray() ?? [];
        return new("current-pool-duplicate-up-100/v1", checked((long)indexes.Count * PerDuplicate), indexes, pickups);
    }
}
