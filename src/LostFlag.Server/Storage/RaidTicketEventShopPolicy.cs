using LostFlag.Server.Configuration;

namespace LostFlag.Server.Storage;

// The native ticket '+' opens category 5. Attach the currently playable raid's
// tickets to that ordinary event's currency; do not reopen its old paired event.
internal static class RaidTicketEventShopPolicy
{
    internal const int FirstOfferId = 982_010_011;
    internal const int LastOfferId = 982_170_943;

    internal static bool IsTicketOffer(int id) =>
        id >= FirstOfferId && id <= LastOfferId && id % 10 is >= 1 and <= 3 &&
        (id - 982_000_000) % 10_000 / 10 is >= 1 and <= 94;

    internal static int RaidId(int offerId) => IsTicketOffer(offerId)
        ? (offerId - 982_000_000) / 10_000 : throw new ArgumentOutOfRangeException(nameof(offerId));

    internal static int EventGroupId(int offerId) => IsTicketOffer(offerId)
        ? (offerId - 982_000_000) % 10_000 / 10 : throw new ArgumentOutOfRangeException(nameof(offerId));

    internal static bool SameStock(int left, int right) => IsTicketOffer(left) && IsTicketOffer(right) &&
        RaidId(left) == RaidId(right) && left % 10 == right % 10;

    internal static EventShopConfig Append(EventShopConfig config, GameplayPublicationOptions options,
        DateTimeOffset now, DateTimeOffset eventStart, DateTimeOffset eventEnd)
    {
        if (config.CurrencyType != EventShopPolicy.EventPointCurrencyType ||
            !options.EnableRaid || !options.EnforceWindow || !options.EnableRaidMonthlyCalendar ||
            !options.HasValidRaidCalendar()) return config;
        var nativeTickets = RaidCalendar.EventGroups.Select(group => 19_000_001L + group * 10).ToHashSet();
        config = config with { Offers = Array.AsReadOnly(config.Offers.Where(offer =>
            offer.RewardAssortmentType != 2201 || !nativeTickets.Contains(offer.RewardAssetId)).ToArray()) };
        if (now < eventStart || now >= eventEnd) return config;
        var id = RaidCalendar.CurrentId(options, now);
        if (!RaidCalendar.Window(options, id).IsCombat(now)) return config;
        // Verified for every row in recovered-raid-740: group16 -> 19000161, etc.
        var ticket = 19_000_001 + RaidCalendar.EventGroups[id - 1] * 10;
        var first = 982_000_000 + id * 10_000 + config.EventGroupId * 10 + 1;
        var sort = config.Offers.Count == 0 ? 0 : config.Offers.Max(o => o.SortNo);
        long[] prices = [500, 1000, 2000];
        var offers = Enumerable.Range(0, 3).Select(tier => new EventShopOffer(
            first + tier, "调伏战祓玉串", "用于当前调伏战的出阵或扫荡。", sort + tier + 1,
            $"Item/{ticket:D8}/itm{ticket:D8}.png", 2201, ticket, 1,
            EventShopPolicy.LocalEventPointLedgerAssortmentType, 0, prices[tier],
            tier == 2 ? 0 : 3, IsUnlimitedStock: tier == 2,
            PrerequisiteShopItemId: tier == 0 ? null : first + tier - 1,
            ResetsDaily: true)).ToArray();
        if (config.Offers.Any(o => IsTicketOffer(o.ShopItemId)))
            throw new InvalidOperationException("Raid ticket offer IDs collide with the ordinary catalog.");
        return config with { Offers = Array.AsReadOnly(config.Offers.Concat(offers).ToArray()) };
    }
}
