namespace LostFlag.Server.Storage;

/// <summary>
/// Closed category-180 slice recovered from Master/items and
/// character_view_types 57601. Each entry has its original CharacterTex bundle.
/// These items are owned through the ordinary assortment-2201 inventory.
/// </summary>
public static class ProfileCharacterItemCatalog
{
    public static IReadOnlyList<int> ItemIds { get; } =
        Array.AsReadOnly(CatalogInput.Read<int[]>("profile-items"));

    public static bool TryGetCharacterVariationId(int itemId, out int variationId)
    {
        variationId = ItemIds.Contains(itemId) ? itemId - 20000000 : 0;
        return variationId != 0;
    }

    public static bool IsSupportedCharacter(PlayerProfileCharacterRecord character) =>
        TryGetCharacterVariationId(character.ItemId, out var variationId) &&
        character.UnitId == 0 &&
        character.CharacterVariationId == variationId &&
        character.DisplayType == 0 &&
        // Native ProfileCharacterData(int, int, int) uses no face and no fan.
        character.FaceId == -1 &&
        character.FanType == 1;

    public static bool HasEntitledSelections(
        PlayerProfileSettingRecord profile,
        IReadOnlyList<int> ownedItemIds) =>
        profile.HasValidShape && profile.Characters.All(character =>
            character.ItemId == 0 ||
            IsSupportedCharacter(character) && ownedItemIds.Contains(character.ItemId));
}
