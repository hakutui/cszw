using LostFlag.Server.Storage;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class LaunchEventShopCatalogTests
{
    [Fact]
    public void FourthShopUsesItsOwnThirtyThreeRowsAndNativeMirrorPreview()
    {
        var config = EventShopPolicy.GetConfig(EventShopPolicy.LaunchEvent4SharedV2);
        Assert.Equal(34, config.Offers.Count);
        Assert.Equal(4, config.EventGroupId);
        var ticket = config.Offers[0];
        Assert.Equal(5000001, ticket.RewardAssetId);
        Assert.Equal(10000, ticket.PriceAmount);
        var mirror = config.Offers[1];
        Assert.Equal(31024, mirror.RewardAssetId);
        Assert.Equal(180010005, mirror.ShopItemId);
        Assert.Equal(5, config.Offers[2].AccountLimit);
        Assert.Equal(ticket.ShopItemId, config.Offers[2].PrerequisiteShopItemId);
        Assert.All(config.Offers, LaunchEventShopCatalog.ValidateReward);
        Assert.All(config.Offers, offer => Assert.Null(offer.AvailableAfterDeploymentStart));
    }

    [Fact]
    public void FollowupActivitiesReuseTheOnlineSharedShopContractPerEventGroup()
    {
        foreach (var eventGroupId in new[]
        {
            7, 8, 9, 11, 13, 14, 15, 17, 19, 21, 23, 25, 27, 29, 31, 33,
            35, 39, 41, 43, 47, 49, 51, 53, 55, 57, 59, 61, 63,
            65, 69, 71, 72, 75, 77, 78, 80, 81, 83, 84, 85, 87, 88, 91, 92, 93
        })
        {
            var version = LaunchEventShopCatalog.GetFollowupConfigVersion(eventGroupId);
            var config = EventShopPolicy.GetConfigForEventGroup(version, eventGroupId);

            Assert.Equal(version, config.ConfigVersion);
            Assert.Equal(eventGroupId, config.EventGroupId);
            Assert.True(config.Offers.Count > 0);
            Assert.Equal(config.Offers.Count, config.Offers.Select(offer => offer.ShopItemId).Distinct().Count());
            Assert.Equal(Enumerable.Range(1, config.Offers.Count), config.Offers.Select(offer => offer.SortNo));
            Assert.All(config.Offers, LaunchEventShopCatalog.ValidateReward);
            // Some original shops have no recruitment tickets. Every ticket
            // they do sell must use the shared universal inventory identity.
            Assert.All(
                config.Offers.Where(offer => offer.Name.Contains("招募", StringComparison.Ordinal) ||
                    offer.Name.Contains("召集", StringComparison.Ordinal)),
                offer => Assert.Equal(5_000_001, offer.RewardAssetId));
            Assert.DoesNotContain(config.Offers, offer =>
                offer.RewardAssetId is >= 5_000_004 and <= 5_000_009);
        }
    }

    [Theory]
    [InlineData(10)]
    [InlineData(12)]
    [InlineData(94)]
    public void Does_not_expose_special_or_unregistered_followup_shop_groups(int eventGroupId)
    {
        Assert.False(EventReleasePolicy.IsPublishable(eventGroupId));
        Assert.False(LaunchEventShopCatalog.IsKnownEventGroup(eventGroupId));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            LaunchEventShopCatalog.GetFollowupConfigVersion(eventGroupId));
    }

    [Theory]
    [InlineData(2501, 99999)]
    [InlineData(2501, 31099)]
    [InlineData(1002, 1)]
    [InlineData(1101, 1)]
    [InlineData(2201, 0)]
    [InlineData(9999, 1)]
    public void Rejects_rewards_that_cannot_be_stored_and_projected(int type, long id)
    {
        var offer = EventShopPolicy.GetConfig(EventShopPolicy.LaunchEvent1SharedV2).Offers[0];
        Assert.Throws<InvalidDataException>(() => LaunchEventShopCatalog.ValidateReward(
            offer with { RewardAssortmentType = type, RewardAssetId = id }));
    }

    [Fact]
    public void Every_launch_reward_has_a_supported_instance_or_stack_contract()
    {
        foreach (var group in new[] { 1, 2, 3, 4, 5 })
        foreach (var version in new[] { $"launch-event-{group}-wiki-v1", LaunchEventShopCatalog.GetSharedConfigVersion(group) })
        foreach (var offer in EventShopPolicy.GetConfig(version).Offers)
            LaunchEventShopCatalog.ValidateReward(offer);
    }

    // The four ordinary equipment rewards are rebound from the local 9000xxx
    // identity to the original Master shop_pr_prizes.shop_item_id, because the
    // client detail window resolves that row by itemData.id. Every other offer
    // keeps its local deterministic identity.
    private static readonly IReadOnlyDictionary<long, int> MasterEquipmentOfferIds =
        new Dictionary<long, int>
        {
            [31008] = 5264,
            [31016] = 180010004,
            [31020] = 5263,
            [31024] = 180010005,
            [31027] = 5262
        };

    private static int ExpectedShopItemId(EventShopOffer offer, int localShopItemId) =>
        offer.RewardAssortmentType == 2501 && MasterEquipmentOfferIds.TryGetValue(offer.RewardAssetId, out var masterId)
            ? masterId
            : localShopItemId;

    [Fact]
    public void Loads_all_source_rows_with_local_deterministic_ids()
    {
        var configs = new[]
        {
            EventShopPolicy.GetConfig(EventShopPolicy.LaunchEvent1WikiV1),
            EventShopPolicy.GetConfig(EventShopPolicy.LaunchEvent2WikiV1),
            EventShopPolicy.GetConfig(EventShopPolicy.LaunchEvent3WikiV1),
            EventShopPolicy.GetConfig(EventShopPolicy.LaunchEvent5WikiV1)
        };

        Assert.Equal(new[] { 32, 32, 32, 33 }, configs.Select(config => config.Offers.Count));
        Assert.Equal(129, configs.Sum(config => config.Offers.Count));
        Assert.All(configs, config => Assert.All(config.Offers, offer =>
            Assert.Equal(
                ExpectedShopItemId(offer, 9_000_000 + config.EventGroupId * 100 + offer.SortNo),
                offer.ShopItemId)));
        Assert.Equal(1, configs[0].EventGroupId);
        Assert.Equal(2, configs[1].EventGroupId);
        Assert.Equal(3, configs[2].EventGroupId);
        Assert.Equal(5, configs[3].EventGroupId);
        Assert.All(configs.SelectMany(config => config.Offers), offer =>
            Assert.False(string.IsNullOrWhiteSpace(offer.ImagePath)));
    }

    [Fact]
    public void Enforces_tier_and_deployment_relative_availability_without_deduplicating_yuzuha()
    {
        var event1 = EventShopPolicy.GetConfig(EventShopPolicy.LaunchEvent1WikiV1);
        var lockedSoulTier = event1.Offers.Single(offer => offer.ShopItemId == 9_000_103);
        var startsAt = new DateTimeOffset(2026, 9, 7, 0, 0, 0, TimeSpan.Zero);
        Assert.False(EventShopPolicy.IsOfferAvailable(
            event1, lockedSoulTier, new EventShopPlayerState(0, new Dictionary<int, int>()), startsAt, startsAt));
        Assert.True(EventShopPolicy.IsOfferAvailable(
            event1,
            lockedSoulTier,
            new EventShopPlayerState(0, new Dictionary<int, int> { [9_000_102] = 5 }),
            startsAt,
            startsAt));

        var event5 = EventShopPolicy.GetConfig(EventShopPolicy.LaunchEvent5WikiV1);
        var secondHalfAnju = event5.Offers.Single(offer => offer.ShopItemId == 9_000_508);
        Assert.False(EventShopPolicy.IsOfferAvailable(
            event5, secondHalfAnju, new EventShopPlayerState(0, new Dictionary<int, int>()), startsAt,
            startsAt.AddDays(13).AddHours(23)));
        Assert.True(EventShopPolicy.IsOfferAvailable(
            event5, secondHalfAnju, new EventShopPlayerState(0, new Dictionary<int, int>()), startsAt,
            startsAt.AddDays(14)));
        Assert.False(EventShopPolicy.IsOfferAvailable(
            event5, event5.Offers.Single(offer => offer.ShopItemId == 9_000_511),
            new EventShopPlayerState(0, new Dictionary<int, int>()), startsAt, startsAt.AddDays(30)));

        var yuzuha5000 = event5.Offers.Where(offer =>
            offer.RewardAssortmentType == 2201 && offer.RewardAssetId == 2_006_501 &&
            offer.PriceAmount == 5_000).ToArray();
        Assert.Equal(new[] { 9_000_504, 9_000_505 }, yuzuha5000.Select(offer => offer.ShopItemId));
        Assert.DoesNotContain(event5.Offers, offer =>
            offer.RewardAssortmentType == 2201 && offer.RewardAssetId == 2_006_501 &&
            offer.PriceAmount == 100);
        Assert.True(EventShopPolicy.IsNativeEquipmentInstance(2501, 31008));
        Assert.True(EventShopPolicy.IsNativeEquipmentInstance(2501, 31016));
        Assert.False(EventShopPolicy.IsNativeEquipmentInstance(2501, 33001));
    }

    [Fact]
    public void Derives_shared_v2_from_group3_economics_without_changing_v1_rows()
    {
        var v1Configs = new[]
        {
            EventShopPolicy.GetConfig(EventShopPolicy.LaunchEvent1WikiV1),
            EventShopPolicy.GetConfig(EventShopPolicy.LaunchEvent2WikiV1),
            EventShopPolicy.GetConfig(EventShopPolicy.LaunchEvent3WikiV1),
            EventShopPolicy.GetConfig(EventShopPolicy.LaunchEvent5WikiV1)
        };
        var template = EventShopPolicy.GetConfig(EventShopPolicy.LaunchEvent3WikiV1);

        Assert.Equal(129, v1Configs.Sum(config => config.Offers.Count));
        Assert.Equal(32, template.Offers.Count);
        foreach (var source in v1Configs)
        {
            var shared = EventShopPolicy.GetConfig(LaunchEventShopCatalog.GetSharedConfigVersion(source.EventGroupId));

            Assert.Equal(source.EventGroupId, shared.EventGroupId);
            Assert.Equal(source.EventGroupId == 5 ? 35 : 33, shared.Offers.Count);
            Assert.Equal(shared.Offers.Count, shared.Offers.Select(offer => offer.ShopItemId).Distinct().Count());
            Assert.Equal(Enumerable.Range(1, shared.Offers.Count), shared.Offers.Select(offer => offer.SortNo));
            Assert.All(shared.Offers, offer =>
            {
                Assert.Null(offer.AvailableAfterDeploymentStart);
                Assert.Null(offer.UnavailableReason);
            });
            Assert.Throws<ArgumentException>(() => EventShopPolicy.GetConfigForEventGroup(
                shared.ConfigVersion, source.EventGroupId == 1 ? 2 : 1));

            foreach (var templateOffer in template.Offers)
            {
                var sharedOffer = shared.Offers.Single(offer => offer.SortNo == templateOffer.SortNo);
                var sourceRow = SourceRowForTemplateRow(source.EventGroupId, templateOffer.SortNo);
                if (sourceRow is int row)
                {
                    // v1 SortNo == local source row, and the offer identity may be
                    // rebound to a Master shop_item_id, so look the row up by
                    // position rather than by the raw local identity.
                    var sourceOffer = source.Offers.Single(offer => offer.SortNo == row);
                    Assert.Equal(sourceOffer.ShopItemId, sharedOffer.ShopItemId);
                    Assert.Equal(sourceOffer.Name, sharedOffer.Name);
                    Assert.Equal(sourceOffer.ImagePath, sharedOffer.ImagePath);
                    Assert.Equal(sourceOffer.RewardAssortmentType, sharedOffer.RewardAssortmentType);
                    Assert.Equal(sourceOffer.RewardAssetId, sharedOffer.RewardAssetId);
                }
                else
                {
                    Assert.Equal(9_000_000 + source.EventGroupId * 100 + 90, sharedOffer.ShopItemId);
                    Assert.Equal(templateOffer.Name, sharedOffer.Name);
                    Assert.Equal(templateOffer.ImagePath, sharedOffer.ImagePath);
                    Assert.Equal(templateOffer.RewardAssortmentType, sharedOffer.RewardAssortmentType);
                    Assert.Equal(templateOffer.RewardAssetId, sharedOffer.RewardAssetId);
                }

                Assert.Equal(templateOffer.Description, sharedOffer.Description);
                Assert.Equal(templateOffer.RewardAmount, sharedOffer.RewardAmount);
                Assert.Equal(templateOffer.PriceAmount, sharedOffer.PriceAmount);
                Assert.Equal(templateOffer.AccountLimit, sharedOffer.AccountLimit);
                Assert.Equal(templateOffer.IsUnlimitedStock, sharedOffer.IsUnlimitedStock);
                Assert.Equal(templateOffer.AvailableAfterDeploymentStart, sharedOffer.AvailableAfterDeploymentStart);
                Assert.Equal(templateOffer.UnavailableReason, sharedOffer.UnavailableReason);
                Assert.Equal(PrerequisiteSortNo(template.Offers, templateOffer), PrerequisiteSortNo(shared.Offers, sharedOffer));
            }
        }

        Assert.Equal(EventShopPolicy.LaunchEvent4SharedV2, LaunchEventShopCatalog.GetSharedConfigVersion(4));
    }

    [Theory]
    [InlineData(1, 31008, 2004001, 2000901, 2001401, 5000001, 9000190)]
    [InlineData(2, 31016, 2000301, 2006101, 2005901, 5000001, 9000290)]
    [InlineData(3, 31020, 2006201, 2004801, 2005801, 5000001, 9000324)]
    [InlineData(5, 31027, 2006501, 2005601, 2006001, 5000001, 9000525)]
    public void Shared_shop_keeps_the_actual_event_rewards_and_normalized_limits(
        int group, long mirror, long firstSoul, long upSoul1, long upSoul2, long ticket, int waterId)
    {
        var config = EventShopPolicy.GetConfig(LaunchEventShopCatalog.GetSharedConfigVersion(group));
        Assert.Equal(new[] { mirror, firstSoul, upSoul1, upSoul2, ticket },
            new[] { 0, 1, 5, 7, 9 }.Select(index => config.Offers[index].RewardAssetId));
        Assert.Equal(new long[] { 100, 500, 1000, 5000 },
            config.Offers.Where(offer => offer.RewardAssetId == firstSoul).Select(offer => offer.PriceAmount));
        Assert.Equal(new[] { 5, 10, 10, 10 },
            config.Offers.Where(offer => offer.RewardAssetId == firstSoul).Select(offer => offer.AccountLimit));
        Assert.Equal(10, Assert.Single(config.Offers, offer => offer.RewardAssetId == ticket).AccountLimit);
        Assert.Equal(4000201, config.Offers.Single(offer => offer.ShopItemId == waterId).RewardAssetId);
        Assert.All(config.Offers, offer =>
        {
            Assert.Null(offer.UnavailableReason);
            Assert.Null(offer.AvailableAfterDeploymentStart);
        });
    }

    [Fact]
    public async Task In_memory_completed_order_replays_across_launch_versions_without_a_second_grant()
    {
        var assets = new ShopAssets();
        var store = new InMemoryEventShopStore(assets);
        var now = DateTimeOffset.UtcNow;
        var v1 = await store.CreateDraftAsync(5, EventShopPolicy.LaunchEvent5WikiV1, now, CancellationToken.None);
        await store.SetStateAsync(v1.RevisionId, EventShopRevisionState.Published, now, CancellationToken.None);
        var order = new EventShopPurchaseCommand(1001, Guid.NewGuid(), v1.RevisionId, 5,
            9000533, 1, "shared-replay", now, ResponseFactory: snapshot =>
                $"{{\"event_point\":{snapshot.EventProgress!.EventPoint}}}");
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.PurchaseAsync(
            order with { ResponseFactory = _ => throw new InvalidOperationException("Injected response failure.") },
            CancellationToken.None));
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.PurchaseAsync(
            order with { ResponseFactory = _ => "[]" }, CancellationToken.None));
        Assert.Equal(0, assets.GrantCount);
        Assert.Equal(1000, assets.Progress.EventPoint);
        Assert.Empty((await store.GetPlayerStateAsync(1001, v1, CancellationToken.None))
            .PurchasedByItemId);
        var first = await store.PurchaseAsync(order, CancellationToken.None);
        Assert.Equal(EventShopPurchaseStatus.Completed, first.Status);
        var v2 = await store.CreateDraftAsync(5, EventShopPolicy.LaunchEvent5SharedV2, now, CancellationToken.None);
        await store.SetStateAsync(v2.RevisionId, EventShopRevisionState.Published, now, CancellationToken.None);
        var retry = order with { RevisionId = v2.RevisionId };
        var replay = await store.PurchaseAsync(retry, CancellationToken.None);
        Assert.Equal(EventShopPurchaseStatus.Replayed, replay.Status);
        Assert.Equal(first.Order, replay.Order);
        Assert.Equal("{\"event_point\":980}", first.ResponseJson);
        Assert.Equal(first.ResponseJson, replay.ResponseJson);
        Assert.Equal(1, assets.GrantCount);
        Assert.Equal(EventShopPurchaseStatus.Conflict,
            (await store.PurchaseAsync(retry with { PurchaseNum = 2 }, CancellationToken.None)).Status);
        Assert.Equal(EventShopPurchaseStatus.Conflict,
            (await store.PurchaseAsync(retry with { DeploymentId = Guid.NewGuid() }, CancellationToken.None)).Status);
        Assert.Equal(EventShopPurchaseStatus.Conflict,
            (await store.PurchaseAsync(retry with { ShopItemId = 9000510 }, CancellationToken.None)).Status);
        Assert.Equal(1, assets.GrantCount);
        Assert.Equal(980, assets.Progress.EventPoint);
    }

    [Fact]
    public async Task In_memory_response_failure_leaves_assets_and_grant_source_available_for_retry()
    {
        var assets = new InMemoryBattleSettlementStore();
        var orderId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        EventShopAssetGrant[] rewards = [new(2201, 30000006, 1, 9000102)];
        await Assert.ThrowsAsync<InvalidOperationException>(() => assets.GrantEventShopAsync(
            1001, 5, orderId, 0, rewards, now, CancellationToken.None,
            _ => throw new InvalidOperationException("Injected response failure.")));
        Assert.Empty((await assets.GetAssetsAsync(1001, CancellationToken.None)).Items);

        var retry = await assets.GrantEventShopAsync(
            1001, 5, orderId, 0, rewards, now, CancellationToken.None, _ => "{}");
        Assert.Equal("{}", retry!.ResponseJson);
        Assert.Equal(1, Assert.Single((await assets.GetAssetsAsync(1001, CancellationToken.None)).Items).Amount);
    }

    [Fact]
    public async Task FutureShopEnforcesExpandedLimitAndReplaysWithoutChargingAgain()
    {
        var assets = new ShopAssets(1000000);
        var store = new InMemoryEventShopStore(assets);
        var now = EventEconomyPolicy.EffectiveFromUtc.AddHours(1);
        var revision = await store.CreateDraftAsync(5, EventShopPolicy.LaunchEvent5SharedV2, now, CancellationToken.None);
        await store.SetStateAsync(revision.RevisionId, EventShopRevisionState.Published, now, CancellationToken.None);
        var offer = EventShopPolicy.GetConfig(revision.ConfigVersion).Offers.First(o =>
            o.HasAccountLimit && o.RewardAssortmentType == 2201 && o.AccountLimit == 1 && o.PrerequisiteShopItemId is null);
        var order = new EventShopPurchaseCommand(1001, Guid.NewGuid(), revision.RevisionId, 5,
            offer.ShopItemId, offer.AccountLimit * 10, "future-limit", now,
            EventEconomyPolicy.EffectiveFromUtc,
            snapshot => $"{{\"limit\":{snapshot.Offer.AccountLimit},\"points\":{snapshot.EventProgress!.EventPoint}}}");
        var first = await store.PurchaseAsync(order, CancellationToken.None);
        Assert.Equal(EventShopPurchaseStatus.Completed, first.Status);
        Assert.Equal(offer.AccountLimit * 10, first.Offer!.AccountLimit);
        Assert.Equal(offer.PriceAmount * order.PurchaseNum, first.Order!.CurrencyCost);
        Assert.Equal(EventShopPurchaseStatus.LimitReached, (await store.PurchaseAsync(
            order with { RequestKey = "over-limit", PurchaseNum = 1 }, CancellationToken.None)).Status);
        var replay = await store.PurchaseAsync(order with { RequestedAtUtc = now.AddDays(30) }, CancellationToken.None);
        Assert.Equal(EventShopPurchaseStatus.Replayed, replay.Status);
        Assert.Equal(first.ResponseJson, replay.ResponseJson);
        Assert.Equal(1, assets.GrantCount);
    }

    private sealed class ShopAssets(long initialPoints = 1000) : IEventShopAssetGrantStore
    {
        public int GrantCount { get; private set; }
        public PlayerEventProgressState Progress { get; private set; } = new(5, initialPoints, initialPoints);
        public Task<PlayerEventProgressState?> GetEventProgressAsync(long user, int group, CancellationToken token) =>
            Task.FromResult<PlayerEventProgressState?>(Progress);
        public Task<IReadOnlyList<PlayerEventProgressState>> ListEventProgressAsync(long user, CancellationToken token) =>
            Task.FromResult<IReadOnlyList<PlayerEventProgressState>>([Progress]);
        public Task<EventShopAssetGrantResult?> GrantEventShopAsync(long user, int group, Guid order,
            long cost, IReadOnlyList<EventShopAssetGrant> rewards, DateTimeOffset now, CancellationToken token,
            Func<EventShopAssetGrantResult, string>? responseFactory = null)
        {
            var afterProgress = Progress with { EventPoint = Progress.EventPoint - cost };
            var result = new EventShopAssetGrantResult(PlayerAssetBalances.Empty, afterProgress);
            result = result with { ResponseJson = responseFactory?.Invoke(result) };
            GrantCount++;
            Progress = afterProgress;
            return Task.FromResult<EventShopAssetGrantResult?>(result);
        }
    }

    private static int? SourceRowForTemplateRow(int eventGroupId, int templateRow) => eventGroupId switch
    {
        1 or 2 when templateRow is >= 11 and <= 23 => templateRow + 1,
        1 or 2 when templateRow == 24 => null,
        5 when templateRow >= 11 => templateRow + 1,
        _ => templateRow
    };

    private static int SourceShopItemId(int eventGroupId, int sourceRow) =>
        9_000_000 + eventGroupId * 100 + sourceRow;

    private static int? PrerequisiteSortNo(IReadOnlyList<EventShopOffer> offers, EventShopOffer offer) =>
        offer.PrerequisiteShopItemId is int prerequisiteId
            ? offers.Single(candidate => candidate.ShopItemId == prerequisiteId).SortNo
            : null;
}
