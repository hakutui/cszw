using System.Text.Json;
using LostFlag.Server.Application;
using LostFlag.Server.Storage;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class EventShopContractKaiTests
{
    public static IEnumerable<object[]> EventGroups => EventActivityProfileCatalog.Default.Profiles
        .Select(profile => new object[] { profile.EventGroupId, profile.ShopConfigVersion });

    [Theory]
    [MemberData(nameof(EventGroups))]
    public void EveryEventOffersExactlyTenKaiForThreeThousandPointsEach(int group, string version)
    {
        var config = EventShopPolicy.GetConfigForEventGroup(version, group);
        var effective = EventEconomyPolicy.ApplyShopLimits(config, EventEconomyPolicy.EffectiveFromUtc);
        var offer = Assert.Single(effective.Offers, IsKai);
        Assert.Equal(1, offer.RewardAmount);
        Assert.Equal(3_000, offer.PriceAmount);
        Assert.Equal(10, offer.AccountLimit);
        Assert.True(offer.HasAccountLimit);
        Assert.False(offer.ResetsDaily);
        Assert.Null(offer.StockResetsAfter);
        Assert.Null(offer.PrerequisiteShopItemId);
        Assert.Null(offer.UnavailableReason);
        Assert.Equal(group, LaunchEventShopCatalog.FindOfferGroup(offer.ShopItemId));
        Assert.Equal(config.Offers.Count, config.Offers.Select(item => item.ShopItemId).Distinct().Count());
        Assert.True(EventShopPolicy.IsOfferAvailable(effective, offer,
            new EventShopPlayerState(30_000, new Dictionary<int, int>()),
            EventEconomyPolicy.EffectiveFromUtc, EventEconomyPolicy.EffectiveFromUtc));
        LaunchEventShopCatalog.ValidateReward(offer);
        var cranes = effective.Offers.Where(item => item.RewardAssortmentType == 2201 &&
            item.RewardAssetId is 4_000_101 or 4_000_201 or 4_000_301 or 4_000_401 or
                4_000_501 or 4_000_601 or 4_000_701).ToArray();
        Assert.InRange(cranes.Length, 6, 7);
        Assert.All(cranes, crane =>
        {
            Assert.Equal(1, crane.RewardAmount);
            Assert.Equal(80, crane.PriceAmount);
            var original = config.Offers.Single(item => item.ShopItemId == crane.ShopItemId);
            if (original.HasAccountLimit)
            {
                Assert.Equal(Math.Max(300, original.AccountLimit * 10), crane.AccountLimit);
                Assert.False(crane.IsUnlimitedStock);
                Assert.Equal(original with { AccountLimit = Math.Max(300, original.AccountLimit * 10) }, crane);
            }
            else
            {
                Assert.Equal(original, crane);
                Assert.True(crane.IsUnlimitedStock);
            }
        });
    }

    [Theory]
    [MemberData(nameof(EventGroups))]
    public async Task PurchasesGrantTenTotalEnforceStockAndReplayWithoutDuplicateCostOrItems(int group, string version)
    {
        var assets = new KaiAssets(group);
        var store = new InMemoryEventShopStore(assets);
        var start = EventEconomyPolicy.EffectiveFromUtc;
        var now = start.AddHours(1);
        var revision = await store.CreateDraftAsync(group, version, now, CancellationToken.None);
        await store.SetStateAsync(revision.RevisionId, EventShopRevisionState.Published, now, CancellationToken.None);
        var offer = Assert.Single(EventShopPolicy.GetConfig(version).Offers, IsKai);
        var firstCommand = new EventShopPurchaseCommand(1001, Guid.NewGuid(), revision.RevisionId, group,
            offer.ShopItemId, 4, "kai-first-four", now, start,
            snapshot => $"{{\"points\":{snapshot.EventProgress!.EventPoint}}}");
        var first = await store.PurchaseAsync(firstCommand, CancellationToken.None);
        Assert.Equal(EventShopPurchaseStatus.Completed, first.Status);
        Assert.Equal(12_000, first.Order!.CurrencyCost);
        var firstReplay = await store.PurchaseAsync(firstCommand, CancellationToken.None);
        Assert.Equal(EventShopPurchaseStatus.Replayed, firstReplay.Status);
        Assert.Equal(first.ResponseJson, firstReplay.ResponseJson);
        Assert.Equal(4, assets.Quantity);
        Assert.Equal(18_000, assets.Progress.EventPoint);

        var remainder = firstCommand with { PurchaseNum = 6, RequestKey = "kai-last-six" };
        var last = await store.PurchaseAsync(remainder, CancellationToken.None);
        Assert.Equal(EventShopPurchaseStatus.Completed, last.Status);
        Assert.Equal(18_000, last.Order!.CurrencyCost);
        Assert.Equal(EventShopPurchaseStatus.LimitReached, (await store.PurchaseAsync(
            firstCommand with { PurchaseNum = 1, RequestKey = "kai-eleventh" }, CancellationToken.None)).Status);
        var replay = await store.PurchaseAsync(remainder with { RequestedAtUtc = now.AddDays(2) }, CancellationToken.None);
        Assert.Equal(EventShopPurchaseStatus.Replayed, replay.Status);
        Assert.Equal(last.ResponseJson, replay.ResponseJson);
        Assert.Equal(10, assets.Quantity);
        Assert.Equal(0, assets.Progress.EventPoint);
        Assert.Equal(2, assets.GrantCount);
    }

    [Fact]
    public void ExistingKaiOfferIdentitiesAndLimitsRemainCompatibleWithPurchasedStock()
    {
        using var stream = typeof(LaunchEventShopCatalog).Assembly
            .GetManifestResourceStream("LostFlag.FollowupEventShops")!;
        using var document = JsonDocument.Parse(stream);
        var existingCount = 0;
        foreach (var eventNode in document.RootElement.GetProperty("events").EnumerateArray())
        foreach (var table in eventNode.GetProperty("tables").EnumerateArray())
        foreach (var row in table.GetProperty("rows").EnumerateArray())
        {
            if (!row.TryGetProperty("asset_id", out var asset) ||
                asset.ValueKind != JsonValueKind.Number || asset.GetInt64() != 4_001_603) continue;
            var group = eventNode.GetProperty("event_group_id").GetInt32();
            var config = EventShopPolicy.GetConfig(LaunchEventShopCatalog.GetFollowupConfigVersion(group));
            var offer = Assert.Single(config.Offers, IsKai);
            Assert.Equal(row.GetProperty("shop_item_id").GetInt32(), offer.ShopItemId);
            Assert.Equal(row.GetProperty("stock").GetInt32(), offer.AccountLimit);
            Assert.Equal(row.GetProperty("event_point_price").GetInt64(), offer.PriceAmount);
            var state = new EventShopPlayerState(30_000, new Dictionary<int, int> { [offer.ShopItemId] = 4 });
            var effective = EventEconomyPolicy.ApplyShopLimits(config, EventEconomyPolicy.EffectiveFromUtc);
            Assert.Equal(4, EventShopPolicy.PurchasedCount(effective, offer, state,
                EventEconomyPolicy.EffectiveFromUtc, EventEconomyPolicy.EffectiveFromUtc.AddDays(1)));
            existingCount++;
        }
        Assert.Equal(29, existingCount);
    }

    [Fact]
    public void AddsOnlyMissingKaiOffersAndKeepsHistoricalLaunchSnapshots()
    {
        var configs = EventActivityProfileCatalog.Default.Profiles
            .Select(profile => EventShopPolicy.GetConfig(profile.ShopConfigVersion)).ToArray();
        Assert.Equal(53, configs.Length);
        Assert.Equal(53, configs.Sum(config => config.Offers.Count(IsKai)));
        Assert.Equal(24, configs.Sum(config => config.Offers.Count(offer =>
            offer.ShopItemId == 99_000_000 + config.EventGroupId * 100 + 99)));
        Assert.Equal(53, configs.Select(config => Assert.Single(config.Offers, IsKai).ShopItemId).Distinct().Count());
        foreach (var group in Enumerable.Range(1, 5))
            Assert.DoesNotContain(EventShopPolicy.GetConfig($"launch-event-{group}-wiki-v1").Offers, IsKai);
    }

    private static bool IsKai(EventShopOffer offer) =>
        offer.RewardAssortmentType == 2201 && offer.RewardAssetId == 4_001_603;

    private sealed class KaiAssets(int group) : IEventShopAssetGrantStore
    {
        public int GrantCount { get; private set; }
        public long Quantity { get; private set; }
        public PlayerEventProgressState Progress { get; private set; } = new(group, 30_000, 30_000);
        public Task<PlayerEventProgressState?> GetEventProgressAsync(long user, int eventGroup, CancellationToken token) =>
            Task.FromResult<PlayerEventProgressState?>(Progress);
        public Task<IReadOnlyList<PlayerEventProgressState>> ListEventProgressAsync(long user, CancellationToken token) =>
            Task.FromResult<IReadOnlyList<PlayerEventProgressState>>([Progress]);
        public Task<EventShopAssetGrantResult?> GrantEventShopAsync(long user, int eventGroup, Guid order,
            long cost, IReadOnlyList<EventShopAssetGrant> rewards, DateTimeOffset now, CancellationToken token,
            Func<EventShopAssetGrantResult, string>? responseFactory = null)
        {
            var progress = Progress with { EventPoint = Progress.EventPoint - cost };
            var result = new EventShopAssetGrantResult(PlayerAssetBalances.Empty, progress);
            result = result with { ResponseJson = responseFactory?.Invoke(result) };
            Quantity += rewards.Sum(reward => reward.Amount);
            GrantCount++;
            Progress = progress;
            return Task.FromResult<EventShopAssetGrantResult?>(result);
        }
    }
}
