using System.ComponentModel.DataAnnotations;

namespace LostFlag.Server.Configuration;

/// <summary>
/// Local-only seed grants for the recovered Home background/BGM setting flow.
/// Both categories must always have a client-resolvable entitlement: the native
/// picker assumes each list is non-empty.
/// </summary>
public sealed class HomeCustomizationOptions
{
    public const string SectionName = "HomeCustomization";
    public const int VerifiedCompatibilityBackgroundItemId = 16000001;
    public const int VerifiedCompatibilityBgmItemId = 17000003;
    public const int FirstPublicAlphaBackgroundItemId = 16000001;
    public const int LastPublicAlphaBackgroundItemId = 16000117;
    public const int FirstPublicAlphaBgmItemId = 17000001;
    public const int LastPublicAlphaBgmItemId = 17000120;
    public const int PublicAlphaBackgroundItemCount = 117;
    public const int PublicAlphaBgmItemCount = 119;
    public const int ClientResolvableLegacyBgmSelectionItemId = 17000001;

    private static readonly IReadOnlyList<int> publicAlphaBackgroundItemIds =
        Array.AsReadOnly(
            Enumerable.Range(
                FirstPublicAlphaBackgroundItemId,
                PublicAlphaBackgroundItemCount).ToArray());

    private static readonly IReadOnlyList<int> publicAlphaBgmItemIds =
        Array.AsReadOnly(
            Enumerable.Range(
                    FirstPublicAlphaBgmItemId,
                    LastPublicAlphaBgmItemId - FirstPublicAlphaBgmItemId + 1)
                .Where(itemId => itemId != 17000002)
                .ToArray());

    private static readonly IReadOnlySet<int> VerifiedCompatibilityBackgroundItemIds =
        new HashSet<int>(publicAlphaBackgroundItemIds);

    private static readonly IReadOnlySet<int> VerifiedCompatibilityBgmItemIds =
        new HashSet<int>(publicAlphaBgmItemIds);

    public static IReadOnlyList<int> PublicAlphaBackgroundItemIds =>
        publicAlphaBackgroundItemIds;

    public static IReadOnlyList<int> PublicAlphaBgmItemIds =>
        publicAlphaBgmItemIds;

    [Required]
    public int[] LocalCompatibilityInitialBackgroundItemIds { get; init; } = [];

    [Required]
    public int[] LocalCompatibilityInitialBgmItemIds { get; init; } = [];

    public bool HasOnlyVerifiedDistinctItemIds() =>
        HasOnlyVerifiedDistinctItemIds(
            LocalCompatibilityInitialBackgroundItemIds,
            IsVerifiedBackgroundItemId) &&
        HasOnlyVerifiedDistinctItemIds(
            LocalCompatibilityInitialBgmItemIds,
            IsVerifiedBgmItemId);

    public int[] GetInitialBackgroundItemIds() =>
        GetSafeInitialBackgroundItemIds(LocalCompatibilityInitialBackgroundItemIds);

    public int[] GetInitialBgmItemIds() =>
        GetSafeInitialBgmItemIds(LocalCompatibilityInitialBgmItemIds);

    public static int[] GetSafeInitialBackgroundItemIds(IEnumerable<int>? itemIds)
    {
        var verifiedItemIds = FilterVerifiedBackgroundItemIds(itemIds ?? []);
        return verifiedItemIds.Length > 0
            ? verifiedItemIds
            : publicAlphaBackgroundItemIds.ToArray();
    }

    public static int[] GetSafeInitialBgmItemIds(IEnumerable<int>? itemIds)
    {
        var verifiedItemIds = FilterVerifiedBgmItemIds(itemIds ?? []);
        return verifiedItemIds.Length > 0
            ? verifiedItemIds
            : publicAlphaBgmItemIds.ToArray();
    }

    /// <summary>
    /// Classifies only IDs whose item and resource closure have been verified
    /// for this compatibility slice. Unknown IDs and IDs that ever overlap
    /// both categories fail closed.
    /// </summary>
    public static bool TryClassifyVerifiedItemId(
        int itemId,
        out HomeCustomizationItemType itemType)
    {
        var isBackground = VerifiedCompatibilityBackgroundItemIds.Contains(itemId);
        var isBgm = VerifiedCompatibilityBgmItemIds.Contains(itemId) || MusicPackCatalog.Contains(itemId);
        if (isBackground == isBgm)
        {
            itemType = default;
            return false;
        }

        itemType = isBackground
            ? HomeCustomizationItemType.Background
            : HomeCustomizationItemType.Bgm;
        return true;
    }

    public static bool IsVerifiedBackgroundItemId(int itemId) =>
        TryClassifyVerifiedItemId(itemId, out var itemType) &&
        itemType == HomeCustomizationItemType.Background;

    public static bool IsVerifiedBgmItemId(int itemId) =>
        TryClassifyVerifiedItemId(itemId, out var itemType) &&
        itemType == HomeCustomizationItemType.Bgm;

    public static int[] FilterVerifiedBackgroundItemIds(IEnumerable<int> itemIds) =>
        itemIds.Where(IsVerifiedBackgroundItemId).Distinct().Order().ToArray();

    public static int[] FilterVerifiedBgmItemIds(IEnumerable<int> itemIds) =>
        itemIds.Where(IsVerifiedBgmItemId).Distinct().Order().ToArray();

    // Published optional music is available to every account. Local installation
    // determines playback only; it never grants ownership or changes a saved ID.
    public static bool HasBgmSelection(int itemId, IEnumerable<int> entitlementItemIds) =>
        MusicPackCatalog.Contains(itemId) ||
        (IsVerifiedBgmItemId(itemId) && entitlementItemIds.Contains(itemId));

    public static bool HasEntitledMediaSelections(
        int backgroundItemId,
        int bgmItemId,
        IEnumerable<int> backgroundEntitlementItemIds,
        IEnumerable<int> bgmEntitlementItemIds) =>
        IsVerifiedBackgroundItemId(backgroundItemId) &&
        FilterVerifiedBackgroundItemIds(backgroundEntitlementItemIds)
            .Contains(backgroundItemId) &&
        HasBgmSelection(bgmItemId, bgmEntitlementItemIds);

    /// <summary>
    /// Resolves the Background selection that is safe to expose to the client.
    /// Background selections still require a verified, projected entitlement.
    /// </summary>
    public static int ResolveClientBackgroundSelectionItemId(
        int selectedItemId,
        IEnumerable<int> entitlementItemIds)
    {
        var verifiedEntitlements = FilterVerifiedBackgroundItemIds(entitlementItemIds);
        return IsVerifiedBackgroundItemId(selectedItemId) &&
               verifiedEntitlements.Contains(selectedItemId)
            ? selectedItemId
            : ResolveDefaultSelectionItemId(
                VerifiedCompatibilityBackgroundItemId,
                verifiedEntitlements);
    }

    /// <summary>
    /// Resolves the BGM selection that is safe to expose to the client.
    ///
    /// Every published BGM, including 17000001, requires a verified player
    /// entitlement. A stale selection falls back to the fixed compatibility
    /// default when that default is granted, never merely the first item.
    /// </summary>
    public static int ResolveClientBgmSelectionItemId(
        int selectedItemId,
        IEnumerable<int> entitlementItemIds,
        bool allowLegacySelectionReadThrough = false)
    {
        var verifiedEntitlements = FilterVerifiedBgmItemIds(entitlementItemIds);
        if (HasBgmSelection(selectedItemId, verifiedEntitlements))
        {
            return selectedItemId;
        }

        return ResolveDefaultSelectionItemId(
            VerifiedCompatibilityBgmItemId,
            verifiedEntitlements);
    }

    private static int ResolveDefaultSelectionItemId(
        int defaultItemId,
        IReadOnlyList<int> entitlementItemIds) =>
        entitlementItemIds.Contains(defaultItemId)
            ? defaultItemId
            : entitlementItemIds.FirstOrDefault();

    private static bool HasOnlyVerifiedDistinctItemIds(
        IReadOnlyCollection<int> itemIds,
        Func<int, bool> isVerified) =>
        itemIds.All(isVerified) &&
        itemIds.Distinct().Count() == itemIds.Count;
}

public enum HomeCustomizationItemType
{
    Background,
    Bgm
}
