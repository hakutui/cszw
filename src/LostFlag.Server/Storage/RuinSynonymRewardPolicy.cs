using LostFlag.Server.Configuration;

namespace LostFlag.Server.Storage;

internal static class RuinSynonymRewardPolicy
{
    // Native 2602 is SynonymWithSlotUnlockItem: every awarded copy includes one
    // 誉の器, including a title already owned. Keep the combined native reward row
    // for display; only expand the asset mutations within the granting transaction.
    // Bare 2601 mission/assortment rows already carry any companion item explicitly.
    internal static IReadOnlyList<PlayerAssetMutation> WithSlotUnlockItems(
        IEnumerable<PlayerAssetMutation> grants)
    {
        var result = grants.ToList();
        var count = result.Where(grant => grant.AssortmentType ==
                PostgresRuinInventoryStore.SynonymWithSlotAssortmentType && grant.Delta > 0)
            .Sum(grant => grant.Delta);
        if (count > 0)
            result.Add(new(2201, SynonymSlotGameSettingsProjectionPolicy.SlotUnlockItemId, count));
        return result;
    }
}
