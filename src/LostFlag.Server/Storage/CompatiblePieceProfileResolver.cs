using System.Collections.ObjectModel;
using System.Text.Json.Nodes;

namespace LostFlag.Server.Storage;

/// <summary>
/// Explicit compatibility data for an unknown random profile. Only native
/// pure-stat effect types are eligible; skill effects never supply a scalar.
/// </summary>
internal readonly record struct CompatiblePieceProfile(int Cost, int EffectType, int EffectSize, int RaidEffectId);

internal sealed class CompatiblePieceProfileResolver
{
    private readonly IReadOnlyDictionary<int, IReadOnlyList<CompatiblePieceProfile>> byRarity;

    private CompatiblePieceProfileResolver(
        IReadOnlyDictionary<int, IReadOnlyList<CompatiblePieceProfile>> byRarity)
    {
        this.byRarity = byRarity;
    }

    public static CompatiblePieceProfileResolver FromRaid(
        IReadOnlyList<JsonObject> fixedRows,
        IReadOnlyDictionary<int, JsonObject> effectsById)
    {
        var profiles = new Dictionary<int, List<CompatiblePieceProfile>>();
        foreach (var row in fixedRows)
        {
            var effectId = RecoveredSnapshotReader.ReadInt(
                row, "raid_piece_effect_id", "raid piece fixed generator");
            if (!effectsById.TryGetValue(effectId, out var effect)) continue;
            var effectType = RecoveredSnapshotReader.ReadInt(effect, "effect_type", "piece effect");
            if (effectType is not (21 or 22)) continue;

            var rarity = RecoveredSnapshotReader.ReadInt(row, "rarity", "raid piece fixed generator");
            var profile = new CompatiblePieceProfile(
                RecoveredSnapshotReader.ReadInt(row, "cost", "raid piece fixed generator"),
                effectType,
                RecoveredSnapshotReader.ReadInt(row, "effect_size", "raid piece fixed generator"),
                effectId);
            if (profile.Cost <= 0 || profile.EffectSize <= 0) continue;
            if (!profiles.TryGetValue(rarity, out var bucket))
            {
                bucket = [];
                profiles.Add(rarity, bucket);
            }

            bucket.Add(profile);
        }

        return new CompatiblePieceProfileResolver(
            new ReadOnlyDictionary<int, IReadOnlyList<CompatiblePieceProfile>>(
                profiles.ToDictionary(
                    pair => pair.Key,
                    pair => RecoveredSnapshotReader.ReadOnly<CompatiblePieceProfile>(pair.Value))));
    }

    /// <summary>
    /// Selects a same-rarity native stat sample. When rarity 1 has no sample,
    /// use the lowest available rarity with effect_size halved. Five-star
    /// compatibility profiles always retain native cost 1.
    /// </summary>
    public bool TryResolve(int rarity, Func<int, int>? choose, out CompatiblePieceProfile profile)
    {
        if (byRarity.TryGetValue(rarity, out var sameRarity) && sameRarity.Count > 0)
        {
            profile = sameRarity[sameRarity.Count == 1 ? 0 : Choose(choose, sameRarity.Count)];
            if (rarity == 5) profile = profile with { Cost = 1 };
            return true;
        }

        if (rarity == 1 && byRarity.Count > 0)
        {
            var lowest = byRarity.OrderBy(pair => pair.Key).First().Value;
            var selected = lowest[lowest.Count == 1 ? 0 : Choose(choose, lowest.Count)];
            profile = selected with { EffectSize = Math.Max(1, selected.EffectSize / 2) };
            return true;
        }

        profile = default;
        return false;
    }

    private static int Choose(Func<int, int>? choose, int bound)
    {
        var selected = choose?.Invoke(bound) ?? Random.Shared.Next(bound);
        if (selected < 0 || selected >= bound)
            throw new InvalidOperationException("The piece compatibility chooser returned an out-of-range value.");
        return selected;
    }
}
