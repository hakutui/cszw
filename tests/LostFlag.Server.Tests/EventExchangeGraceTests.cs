using LostFlag.Server.Application;
using LostFlag.Server.Configuration;
using LostFlag.Server.Storage;
using Microsoft.Extensions.Options;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class EventExchangeGraceTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;

    [Theory]
    [InlineData(1, 72)]
    [InlineData(3, 72)]
    [InlineData(4, 72)]
    [InlineData(5, 72)]
    public void GraceKeepsAtLeastThreeDaysAndExclusiveBoundary(int group, int hours)
    {
        var catalog = Catalog();
        var end = DateTimeOffset.Parse("2026-10-15T15:52:43Z");
        var deployment = new EventReleaseDeployment(Guid.NewGuid(), Guid.NewGuid(), group,
            end.AddDays(-1), end, end.AddDays(-2), null, null);
        Assert.Equal(end.AddHours(hours), EventExchangePolicy.EndsAt(deployment, catalog));
        Assert.False(EventExchangePolicy.IsGrace(deployment, end.AddTicks(-1), catalog));
        Assert.True(EventExchangePolicy.IsGrace(deployment, end, catalog));
        Assert.True(EventExchangePolicy.IsGrace(deployment, end.AddHours(hours).AddTicks(-1), catalog));
        Assert.False(EventExchangePolicy.IsShopOpen(deployment, end.AddHours(hours), catalog));
        Assert.False(deployment.IsCurrentAt(end));
        Assert.False(EventExchangePolicy.IsShopOpen(deployment with { RetiredAtUtc = end.AddMinutes(-1) }, end, catalog));
    }

    [Fact]
    public async Task GroupThreeExchangeDoesNotRebindToGroupFiveOrReviveGameplay()
    {
        var (catalog, releases, closure, native) = Stores();
        var now = DateTimeOffset.UtcNow;
        var old = await Publish(releases, closure, 3, now.AddDays(-3), now.AddHours(-1));
        await Publish(releases, closure, 5, now.AddMinutes(-30), now.AddDays(6));
        var contents = new InMemoryContentReleaseStore();
        var oldShop = Guid.NewGuid();
        await contents.PublishContentReleaseAsync("old-exchange", old.RevisionId.ToString("D"), now.AddDays(-4), Ct,
            shopRevision: ShopReleaseRevisionBundle.Create(oldShop));
        var exchanges = await EventExchangePolicy.ResolveAsync(releases, catalog, contents, now, true, Ct);
        var exchange = Assert.Single(exchanges);
        Assert.Equal(old.DeploymentId, exchange.Deployment.DeploymentId);
        Assert.Equal(3, exchange.Revision.EventGroupId);
        var schedule = new ContentReleaseSchedule(exchange.ContentRelease!.RevisionId, old.StartsAtUtc, old.EndsAtUtc,
            now.AddDays(-4), "exchange-test", ActivatedAtUtc: old.StartsAtUtc);
        Assert.True(EventExchangePolicy.IsPublishedBinding(exchange.ContentRelease, old.RevisionId, [schedule]));
        Assert.False(EventExchangePolicy.IsPublishedBinding(exchange.ContentRelease, old.RevisionId,
            [schedule with { CancelledAtUtc = now }]));
        Assert.False(EventExchangePolicy.IsPublishedBinding(exchange.ContentRelease, old.RevisionId,
            [schedule with { ActivatedAtUtc = null }]));
        Assert.False(EventExchangePolicy.IsPublishedBinding(exchange.ContentRelease, Guid.NewGuid(), [schedule]));
        Assert.True(ShopReleaseRevisionBundle.TryParse(exchange.ContentRelease!.Snapshot.ShopRevision, out var binding));
        Assert.Equal(oldShop, binding!.EventShopRevisionId);
        var projection = new EventReleaseProjectionService(releases, catalog, native,
            Options.Create(new EventOptions { EnablePublishedEvents = true }), Options.Create(new LostFlagOptions()),
            launchStages: closure);
        Assert.Equal(5, (await projection.GetActiveAsync(Ct))!.EventGroupId);
        var summary = await projection.GetExchangeAsync(catalog.Groups.Single(item => item.EventGroupId == 3).EventTopGroupId, Ct);
        Assert.NotNull(summary);
        Assert.Empty(summary!.PublishedStageIds);
        Assert.Empty(summary.PublishedEpisodeIds);
        Assert.Empty(summary.PublishedExhibitionStageIds);
        Assert.Null(await projection.GetExchangeAsync(99999, Ct));
        Assert.Single(await EventExchangePolicy.ResolveAsync(releases, catalog, contents, old.EndsAtUtc.AddDays(2), true, Ct));
        Assert.Empty(await EventExchangePolicy.ResolveAsync(releases, catalog, contents, old.EndsAtUtc.AddDays(3), true, Ct));
        Assert.Empty(await EventExchangePolicy.ResolveAsync(releases, catalog, new InMemoryContentReleaseStore(), now, true, Ct));
    }

    [Fact]
    public async Task GracePurchaseDebitsOldCurrencyAndPreservesReplayAndIdentity()
    {
        var (_, releases, closure, _) = Stores();
        var now = DateTimeOffset.UtcNow;
        var old = await Publish(releases, closure, 3, now.AddDays(-3), now.AddHours(-1));
        var current = await Publish(releases, closure, 5, now.AddMinutes(-30), now.AddDays(6));
        var assets = new EventAssets();
        var shops = new InMemoryEventShopStore(assets, releases);
        var shop = await shops.CreateDraftAsync(3, EventShopPolicy.LaunchEvent3SharedV2, now.AddDays(-3), Ct);
        await shops.SetStateAsync(shop.RevisionId, EventShopRevisionState.Published, now.AddDays(-3), Ct);
        var offer = EventShopPolicy.GetConfig(shop.ConfigVersion).Offers.First(o => o.PrerequisiteShopItemId is null &&
            !EventShopPolicy.IsNativeEquipmentInstance(o.RewardAssortmentType, o.RewardAssetId) &&
            (o.AvailableAfterDeploymentStart is null || o.AvailableAfterDeploymentStart == TimeSpan.Zero) && o.UnavailableReason is null);
        var command = new EventShopPurchaseCommand(123, old.DeploymentId, shop.RevisionId, 3, offer.ShopItemId, 1,
            "grace-old-currency", now, old.StartsAtUtc, _ => "{\"receipt\":\"old\"}");
        var purchased = await shops.PurchaseAsync(command, Ct);
        Assert.Equal(EventShopPurchaseStatus.Completed, purchased.Status);
        Assert.Equal(100000 - offer.PriceAmount, assets.Points[3]);
        Assert.Equal(200000, assets.Points[5]);
        var replay = await shops.PurchaseAsync(command with { RequestedAtUtc = old.EndsAtUtc.AddDays(4) }, Ct);
        Assert.Equal(EventShopPurchaseStatus.Replayed, replay.Status);
        Assert.Equal(purchased.ResponseJson, replay.ResponseJson);
        Assert.Equal(1, assets.Grants);
        Assert.Equal(EventShopPurchaseStatus.Conflict, (await shops.PurchaseAsync(command with { PurchaseNum = 2 }, Ct)).Status);
        Assert.Equal(EventShopPurchaseStatus.Unavailable, (await shops.PurchaseAsync(command with
            { RequestKey = "wrong-deployment", DeploymentId = current.DeploymentId }, Ct)).Status);
        Assert.Equal(EventShopPurchaseStatus.Unavailable, (await shops.PurchaseAsync(command with
            { RequestKey = "after-grace", RequestedAtUtc = old.EndsAtUtc.AddDays(3) }, Ct)).Status);
        Assert.Equal(1, assets.Grants);
        Assert.Equal(3, EventExchangePolicy.FindOfferGroup(offer.ShopItemId));
        var liveOffer = EventShopPolicy.GetConfig(EventShopPolicy.LaunchEvent5SharedV2).Offers.First();
        Assert.Equal(5, EventExchangePolicy.FindOfferGroup(liveOffer.ShopItemId));
        Assert.Null(EventExchangePolicy.FindOfferGroup(int.MaxValue));
    }

    private static async Task<EventReleaseDeployment> Publish(InMemoryEventReleaseStore releases,
        LaunchEventStageCatalog closure, int group, DateTimeOffset start, DateTimeOffset end)
    {
        var revision = await releases.CreateProtocolVerifiedRevisionAsync(group, start.AddMinutes(-5), Ct,
            publishedStageIds: closure.Groups.Single(item => item.EventGroupId == group).Stages.Select(item => item.StageId).ToArray());
        return await releases.PublishAsync(revision.RevisionId, start, end, start.AddMinutes(1), Ct);
    }

    private static (RecoveredEventCatalog Catalog, InMemoryEventReleaseStore Releases,
        LaunchEventStageCatalog Closure, EventNativeCombatDependencyLedgerCatalog Native) Stores()
    {
        var root = Root();
        var catalog = Catalog();
        var native = EventNativeCombatDependencyLedgerCatalog.LoadFromContentRoot(root, catalog);
        var closure = LaunchEventStageCatalog.LoadFromContentRoot(Path.Combine(root, "Content"));
        return (catalog, new(catalog, native, closure), closure, native);
    }

    private static RecoveredEventCatalog Catalog() => RecoveredEventCatalog.LoadFromContentRoot(Path.Combine(Root(), "Content"));
    private static string Root()
    {
        var configured = Environment.GetEnvironmentVariable("LOSTFLAG_TEST_REPOSITORY_PATH");
        if (!string.IsNullOrEmpty(configured)) return Path.Combine(configured, "src", "LostFlag.Server");
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d is not null; d = d.Parent)
            if (File.Exists(Path.Combine(d.FullName, "LostFlag.sln"))) return Path.Combine(d.FullName, "src", "LostFlag.Server");
        throw new DirectoryNotFoundException();
    }

    private sealed class EventAssets : IEventShopAssetGrantStore
    {
        internal Dictionary<int, long> Points { get; } = new() { [3] = 100000, [5] = 200000 };
        internal int Grants { get; private set; }
        public Task<PlayerEventProgressState?> GetEventProgressAsync(long user, int group, CancellationToken ct) =>
            Task.FromResult<PlayerEventProgressState?>(new(group, Points.GetValueOrDefault(group), Points.GetValueOrDefault(group)));
        public Task<IReadOnlyList<PlayerEventProgressState>> ListEventProgressAsync(long user, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<PlayerEventProgressState>>(Points.Select(item => new PlayerEventProgressState(item.Key, item.Value, item.Value)).ToArray());
        public Task<EventShopAssetGrantResult?> GrantEventShopAsync(long user, int group, Guid order, long cost,
            IReadOnlyList<EventShopAssetGrant> rewards, DateTimeOffset at, CancellationToken ct,
            Func<EventShopAssetGrantResult, string>? responseFactory = null)
        {
            if (Points.GetValueOrDefault(group) < cost) return Task.FromResult<EventShopAssetGrantResult?>(null);
            Points[group] -= cost;
            Grants++;
            var result = new EventShopAssetGrantResult(new(0, 0, 0, []), new(group, Points[group], 100000));
            return Task.FromResult<EventShopAssetGrantResult?>(result with { ResponseJson = responseFactory?.Invoke(result) });
        }
    }
}
