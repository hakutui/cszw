namespace LostFlag.Server.Storage;

/// <summary>Local economy rules for ordinary point events, selected by their real deployment start.</summary>
internal static class EventEconomyPolicy
{
    // Earlier deployments keep their economy; persisted battle/order receipts
    // continue to replay their frozen results across this rollout.
    public static readonly DateTimeOffset EffectiveFromUtc =
        new(2026, 10, 8, 15, 52, 43, TimeSpan.Zero);

    // Select by the event's start, retaining old prices throughout its grace period.
    public static readonly DateTimeOffset PtShopPriceEffectiveFromUtc =
        new(2026, 10, 29, 16, 0, 0, TimeSpan.Zero);

    public static int PointMultiplier(DateTimeOffset? deploymentStartsAtUtc) =>
        deploymentStartsAtUtc >= EffectiveFromUtc ? 2 : 1;

    public static EventShopConfig ApplyShopLimits(EventShopConfig config, DateTimeOffset deploymentStartsAtUtc)
    {
        if (deploymentStartsAtUtc < EffectiveFromUtc ||
            config.CurrencyType != EventShopPolicy.EventPointCurrencyType)
            return config;

        var expanded = config with
        {
            Offers = Array.AsReadOnly(config.Offers.Select(offer => offer.HasAccountLimit &&
                !EventPtShopSupplements.IsSupplement(offer.ShopItemId)
                ? offer with { AccountLimit = Math.Max(
                    IsLevelOneContractMaterial(offer) ? 300 : 0, checked(offer.AccountLimit * 10)) }
                : EventPtShopSupplements.IsSupplement(offer.ShopItemId) &&
                  deploymentStartsAtUtc >= PtShopPriceEffectiveFromUtc
                    ? offer with { PriceAmount = 50_000 }
                    : offer).ToArray())
        };

        // The shortened ordinary-event schedule has one recruitment allowance.
        // Retain every source ID for completed-order replay and historical counts.
        if (!UsesSingleRecruitmentAllowance(expanded, deploymentStartsAtUtc))
            return expanded;
        var tickets = expanded.Offers.Where(IsUniversalRecruitmentTicket)
            .OrderBy(offer => offer.SortNo).ToArray();
        if (tickets.Length == 0) return expanded;
        var retainedId = tickets[0].ShopItemId;
        return expanded with
        {
            Offers = Array.AsReadOnly(expanded.Offers.Select(offer => !IsUniversalRecruitmentTicket(offer)
                ? offer
                : offer.ShopItemId == retainedId
                    ? offer with { AccountLimit = RecruitmentAllowance, IsUnlimitedStock = false }
                    : offer with { UnavailableReason = "ordinary_event_recruitment_allowance_consolidated" })
                .ToArray())
        };
    }

    internal const int RecruitmentAllowance = 100;
    internal static readonly DateTimeOffset RecruitmentAllowanceEffectiveFromUtc =
        new(2026, 10, 29, 16, 0, 0, TimeSpan.Zero);

    internal static bool UsesSingleRecruitmentAllowance(EventShopConfig config, DateTimeOffset start) =>
        start >= RecruitmentAllowanceEffectiveFromUtc &&
        config.CurrencyType == EventShopPolicy.EventPointCurrencyType &&
        EventReleasePolicy.IsFollowupEventGroup(config.EventGroupId);

    internal static bool IsUniversalRecruitmentTicket(EventShopOffer offer) =>
        offer.RewardAssortmentType == 2201 && offer.RewardAssetId == 5_000_001;

    internal static bool IsLevelOneContractMaterial(EventShopOffer offer) =>
        offer.RewardAssortmentType == 2201 &&
        offer.RewardAssetId is 4_000_101 or 4_000_201 or 4_000_301 or 4_000_401 or
            4_000_501 or 4_000_601 or 4_000_701;

    // Approved ordinary PT character totals from the scheduled category-5 / 9102 offers.
    // Reconcile these at publication, never from player inventory or remaining stock.
    internal static long CharacterBudget(int group) => group switch
    {
        31 => 1_000_000,
        88 => 1_500_000,
        93 => 2_500_000,
        33 or 47 or 51 or 53 or 55 or 59 or 63 or 65 or 69 or 72 or 75 or 77 or 78 or
            80 or 81 or 83 or 84 or 87 or 91 => 500_000,
        _ => 0
    };

    internal static int DiscountPercent(long totalPt) => totalPt switch
    {
        <= 1_500_000 => 100,
        <= 1_800_000 => 90,
        <= 2_200_000 => 80,
        <= 2_600_000 => 70,
        _ => 60
    };

    internal static int ScheduledPricePercent(EventShopConfig config, DateTimeOffset start)
    {
        if (start < new DateTimeOffset(2026, 12, 17, 16, 0, 0, TimeSpan.Zero) ||
            config.CurrencyType != EventShopPolicy.EventPointCurrencyType ||
            !LaunchEventShopCatalog.IsKnownConfigVersion(config.ConfigVersion)) return 100;
        long budget = 769_500 + CharacterBudget(config.EventGroupId);
        var counted = new HashSet<long>();
        foreach (var offer in config.Offers)
        {
            if (!EventShopPolicy.IsNativeEquipmentInstance(offer.RewardAssortmentType, offer.RewardAssetId) ||
                !counted.Add(offer.RewardAssetId)) continue;
            // One original mirror, or the first two supplement tiers (1x + 2x).
            budget = checked(budget + offer.PriceAmount * (EventPtShopSupplements.IsSupplement(offer.ShopItemId) ? 3 : 1));
        }
        return DiscountPercent(budget);
    }

    internal static long PriceCharacter(long price, string version, int group, DateTimeOffset start)
    {
        if (start < new DateTimeOffset(2026, 12, 17, 16, 0, 0, TimeSpan.Zero)) return price;
        var config = EventShopPolicy.GetConfig(version);
        if (config.EventGroupId != group) return price;
        return checked(price * ScheduledPricePercent(ApplyShopLimits(config, start), start) / 100);
    }

    internal static EventShopConfig PriceMirrors(EventShopConfig limited, DateTimeOffset start)
    {
        int percent = ScheduledPricePercent(limited, start);
        if (percent == 100) return limited;
        var offers = limited.Offers.ToArray();
        for (int i = 0; i < offers.Length; i++)
        {
            var row = offers[i];
            if (EventShopPolicy.IsNativeEquipmentInstance(row.RewardAssortmentType, row.RewardAssetId))
                offers[i] = row with { PriceAmount = checked(row.PriceAmount * percent / 100) };
        }
        return limited with { Offers = Array.AsReadOnly(offers) };
    }
}
