using System.Globalization;
using System.Text.Json.Nodes;
using LostFlag.Server.Storage;

namespace LostFlag.Server.Application;

/// <summary>
/// Projects the three ruin-sourced inventories into the client's common response fields.
/// </summary>
/// <remarks>
/// <para>
/// The client parses every protocol response through <c>CommonResponseDataBase</c>, a flat
/// container whose <c>user_synonyms</c>, <c>user_treasures</c> and <c>user_artifact_modules</c>
/// lists are left untouched when absent. Endpoints therefore publish these fields where the
/// player can act on them rather than on every response.
/// </para>
/// <para>
/// Counts come from <see cref="PlayerAssetBalances.RuinAssets"/>, which is where the ruin
/// reward flow already banks AssortmentTypeID 2601/2602 Synonym, 10201 Treasure and
/// 10101 ArtifactModule. <see cref="PlayerRuinInventoryState"/> only supplies the state a
/// balance row cannot carry, and an absent state row falls back to the defaults below so a
/// player who earned assets before the state tables existed still sees the inventory.
/// </para>
/// </remarks>
internal static class RuinInventoryProtocolProjection
{
    /// <summary>
    /// Builds <c>user_synonyms</c>. Both AssortmentTypeID 2601 (the bare synonym from a
    /// treasure) and 2602 (the ruin drop that also unlocks a slot) name the same synonym, so a
    /// player holding both forms still gets one entry. The client's UserSynonymResponseData
    /// carries no count — a synonym is owned or it is not.
    /// </summary>
    public static JsonArray BuildUserSynonyms(
        PlayerAssetBalances assets,
        PlayerRuinInventoryState state,
        DateTimeOffset fallbackGotAt)
    {
        var synonymIds = assets.RuinAssets
            .Where(asset => asset.Amount > 0 && asset.AssortmentType is
                PostgresRuinInventoryStore.SynonymAssortmentType or
                PostgresRuinInventoryStore.SynonymWithSlotAssortmentType)
            .Select(asset => asset.AssetId)
            .Distinct()
            .Order();

        var synonyms = new JsonArray();
        foreach (var synonymId in synonymIds)
        {
            state.Synonyms.TryGetValue(synonymId, out var owned);
            synonyms.Add(
                new JsonObject
                {
                    ["synonym_id"] = Text(synonymId),
                    // Ownership is established by the typed balance above. Also repairs
                    // projection of legacy rows written with the old incorrect zero status.
                    ["status"] = "1",
                    ["got_time"] = RuinExplorationClock.Format(owned?.GotAt ?? fallbackGotAt)
                });
        }

        return synonyms;
    }

    /// <summary>Builds <c>user_treasures</c>. <c>item_num</c> is the unopened stock.</summary>
    public static JsonArray BuildUserTreasures(PlayerAssetBalances assets, IEnumerable<long>? changedIds = null)
    {
        var balances = assets.RuinAssets
            .Where(asset => asset.AssortmentType == PostgresRuinInventoryStore.TreasureAssortmentType)
            .ToDictionary(asset => asset.AssetId, asset => asset.Amount);
        var treasures = new JsonArray();
        foreach (var id in balances.Where(row => row.Value > 0).Select(row => row.Key)
            .Concat(changedIds ?? []).Distinct().Order())
        {
            treasures.Add(
                new JsonObject
                {
                    ["treasure_id"] = Text(id),
                    ["item_num"] = Text(balances.GetValueOrDefault(id))
                });
        }

        return treasures;
    }

    /// <summary>
    /// Builds <c>user_artifact_modules</c>. <c>current_level</c> 0 means the module is held but
    /// not activated, which is what /artifact/module_activate changes.
    /// </summary>
    /// <summary>
    /// Projects every artifact module the player has any state for: spare copies in the asset
    /// balance, an activation level, or both.
    /// </summary>
    /// <remarks>
    /// Stock and level are independent — <c>player_artifact_modules</c> keeps them in two columns —
    /// so a module that has been activated and then upgraded until its spare copies ran out is a
    /// legitimate <c>stock_num</c> 0 / <c>current_level</c> N state. Listing only the rows with
    /// stock left would make exactly those modules, the ones the player invested the most in,
    /// disappear from the client's artifact screen.
    /// </remarks>
    public static JsonArray BuildUserArtifactModules(
        PlayerAssetBalances assets,
        PlayerRuinInventoryState state)
    {
        var stock = assets.RuinAssets
            .Where(asset => asset.Amount > 0
                && asset.AssortmentType == PostgresRuinInventoryStore.ArtifactModuleAssortmentType)
            .GroupBy(asset => asset.AssetId)
            .ToDictionary(group => group.Key, group => group.Sum(asset => asset.Amount));

        var modules = new JsonArray();
        foreach (var moduleId in stock.Keys
            .Concat(state.ArtifactModules
                .Where(entry => entry.Value.CurrentLevel > 0)
                .Select(entry => entry.Key))
            .Distinct()
            .Order())
        {
            state.ArtifactModules.TryGetValue(moduleId, out var owned);
            modules.Add(
                new JsonObject
                {
                    ["artifact_module_id"] = Text(moduleId),
                    ["stock_num"] = Text(stock.GetValueOrDefault(moduleId)),
                    ["current_level"] = Text(owned?.CurrentLevel ?? 0)
                });
        }

        return modules;
    }

    private static string Text(long value) => value.ToString(CultureInfo.InvariantCulture);
}
