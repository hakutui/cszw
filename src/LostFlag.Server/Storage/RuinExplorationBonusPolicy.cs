using System.Collections.Frozen;

namespace LostFlag.Server.Storage;

internal static class RuinExplorationBonusPolicy
{
    private static readonly FrozenDictionary<int, int[]> EligibleUnits =
        CatalogInput.Read<Dictionary<int, int[]>>("ruin-bonuses").ToFrozenDictionary();

    // The official server cap was not recovered. This local ceiling admits every
    // eligible character in the recovered catalog, matching the per-character rule.
    internal static int MaximumBonusDraws => EligibleUnits.Values.Max(ids => ids.Length);

    internal static int AdditionalDraws(int ruin, IEnumerable<int> ownedUnits) =>
        EligibleUnits.TryGetValue(ruin, out var eligible)
            ? ownedUnits.Distinct().Count(eligible.Contains) : 0;

    internal static RuinExplorationDefinition Freeze(RuinExplorationDefinition definition, IEnumerable<int> ownedUnits) =>
        definition with { BonusPickCount = AdditionalDraws(definition.RuinId, ownedUnits) };
}
