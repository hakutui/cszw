using System.Text.RegularExpressions;

namespace LostFlag.Server.Application;

/// <summary>
/// Wire-level <c>image_path</c> policy for shop cells (normal / daily / event shop).
/// </summary>
/// <remarks>
/// The native client renders every shop cell through
/// <c>CommonItemIconController.Init(ShopItemData)</c> →
/// <c>CommonRewardIconBase.SetupImage()</c>. That method treats a non-empty
/// <c>image_path</c> as the exact asset name inside the AssetBundle and loads it with
/// <c>ResourceManager.BindLoad&lt;Sprite&gt;</c> with no fallback. Item bundles only carry
/// the size-suffixed sprites (<c>itm&lt;id&gt;_m.png</c> / <c>itm&lt;id&gt;_s.png</c>), so a
/// size-less path such as <c>Item/30000042/itm30000042.png</c> (the shape of
/// <c>items.icon_image_path</c> in Master) resolves to <c>null</c>, the sprite is never
/// assigned and the cell keeps the prefab's blank white square.
/// <para>
/// When <c>image_path</c> is empty the client falls back to the virtual
/// <c>GetSprite()</c>, which derives the correct size-suffixed path from
/// <c>sale_any_type</c> / <c>sale_any_id</c> (<c>ResourcePath.GetItemPath</c> for items,
/// <c>CommonRewardIconEquipment</c> for equipment). <c>ItemDetailWindow.Init(..., string
/// imagePath = "")</c> shows that empty is the native default, so the wire layer blanks
/// the field for those two assortment types and leaves every other value untouched.
/// </para>
/// <para>
/// Legacy catalog hints can also name the bundle file itself. A bundle is not a
/// sprite asset, so those hints must use the same native reward-derived fallback.
/// </para>
/// <para>
/// Ledgers and catalogs keep their non-empty presentation hints (the embedded normal-shop
/// ledger is SHA-256 pinned and validates <c>ImagePath</c> as non-empty); only the wire
/// projection is normalised here.
/// </para>
/// </remarks>
public static class ShopImagePathPolicy
{
    public const int ItemAssortmentType = 2201;
    public const int EquipmentAssortmentType = 2501;

    // Size-less sprite names the client cannot resolve. The size-suffixed forms
    // (itm00000000_m.png, equ000000_s.png, ...) are deliberately not matched so an
    // explicit, loadable override still reaches the client unchanged.
    private static readonly Regex SizelessItemSprite = new(
        @"^Item/\d{8}/itm\d{8}(\.png)?$",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex SizelessEquipmentSprite = new(
        @"^Equipment/\d{6}/equ\d{6}(\.png)?$",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex ItemBundle = new(
        @"^Item/\d{8}/Item_\d{8}\.pack$",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex EquipmentBundle = new(
        @"^Equipment/\d{6}/Equipment_\d{6}\.pack$",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>
    /// Returns the <c>image_path</c> value to send to the client for a shop cell whose
    /// reward is <paramref name="assortmentType"/>.
    /// </summary>
    public static string ForWire(string? imagePath, int assortmentType)
    {
        if (string.IsNullOrWhiteSpace(imagePath))
        {
            return string.Empty;
        }

        if (assortmentType is not (ItemAssortmentType or EquipmentAssortmentType))
        {
            return imagePath;
        }

        var normalized = imagePath.Trim().Replace('\\', '/');
        return SizelessItemSprite.IsMatch(normalized) || SizelessEquipmentSprite.IsMatch(normalized) ||
            ItemBundle.IsMatch(normalized) || EquipmentBundle.IsMatch(normalized)
            ? string.Empty
            : imagePath;
    }
}
