using System.Globalization;
using System.Net;
using LostFlag.Server.Application;
using LostFlag.Server.Storage;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;
using static LostFlag.Server.Tests.PostgresNormalShopEndpointIntegrationTests;

namespace LostFlag.Server.Tests;

public sealed partial class LaunchEventShopEndpointTests
{
    [Theory]
    [InlineData("/api", 9999)]
    [InlineData("/api0000", 9999)]
    [InlineData("/api", 10000)]
    [InlineData("/api0000", 10000)]
    [InlineData("/api", 10001)]
    [InlineData("/api0000", 10001)]
    [InlineData("/api", 99999)]
    [InlineData("/api0000", 99999)]
    public async Task UnlimitedCopperGrowthMirrorAcceptsLargeQuantityAndReplaysAfterRestart(string prefix, int quantity)
    {
        await using var scope = await EventStageBattlePostgresIntegrationTests.PostgresEventStageBattleScope.CreateAsync();
        var group = LaunchEventStageCatalog.LoadFromContentRoot(Path.Combine(Root(), "src", "LostFlag.Server", "Content"))
            .Groups.Single(g => g.EventGroupId == 5);
        var offer = EventShopPolicy.GetConfig(EventShopPolicy.LaunchEvent5SharedV2).Offers.Single(o => o.ShopItemId == 9000532);
        Assert.False(offer.HasAccountLimit);
        Assert.Equal(2501, offer.RewardAssortmentType);
        Assert.Equal(12001, offer.RewardAssetId);
        Assert.Equal(30, offer.PriceAmount);
        Assert.Equal(1, offer.RewardAmount);
        SessionCredentials session;
        string saved;
        long user;
        using (var app = App(scope, group))
        {
            var now = DateTimeOffset.UtcNow;
            var events = app.Services.GetRequiredService<IEventReleaseStore>();
            var revision = await events.CreateProtocolVerifiedRevisionAsync(5, now.AddMinutes(-10), default,
                publishedStageIds: group.Stages.Select(s => s.StageId).ToArray());
            await events.PublishAsync(revision.RevisionId, now.AddMinutes(-5), now.AddDays(1), now.AddMinutes(-4), default);
            var shops = app.Services.GetRequiredService<IEventShopStore>();
            var shop = await shops.CreateDraftAsync(5, EventShopPolicy.LaunchEvent5SharedV2, now.AddMinutes(-8), default);
            await shops.SetStateAsync(shop.RevisionId, EventShopRevisionState.Published, now.AddMinutes(-7), default);
            await app.Services.GetRequiredService<IContentReleaseStore>().PublishContentReleaseAsync(
                "large-growth-quantity", revision.RevisionId.ToString("D"), now.AddMinutes(-6), default,
                rewardRevision: RewardReleaseCatalog.LaunchRevision, missionRevision: LaunchEventMissionCatalog.ReleaseRevision,
                shopRevision: ShopReleaseRevisionBundle.Create(shop.RevisionId, NormalShopCatalog.ProductLedgerRevisionV2));
            var protocol = new ProtocolTestClient(app.CreateClient());
            session = await EstablishSessionAsync(protocol, prefix);
            user = long.Parse(session.UserId, CultureInfo.InvariantCulture);
            await SetPoints(scope.ConnectionString, user, 5, 30L * quantity + 7);
            var before = await app.Services.GetRequiredService<IPlayerAssetReader>().GetAssetsAsync(user, default);
            Assert.DoesNotContain(before.GrowthEquipments, x => x.EquipmentId == 12001);
            var bought = await Buy(protocol, session, prefix, offer.ShopItemId, quantity, "large-growth-buy");
            Assert.True(bought.StatusCode == HttpStatusCode.OK, bought.Envelope.ToJsonString());
            saved = protocol.DecryptResponseBody(bought, session.CryptoKey).ToJsonString();
        }
        using var rebuilt = App(scope, group);
        var replayProtocol = new ProtocolTestClient(rebuilt.CreateClient());
        var replay = await Buy(replayProtocol, session, prefix, offer.ShopItemId, quantity, "large-growth-buy");
        Assert.True(replay.StatusCode == HttpStatusCode.OK, replay.Envelope.ToJsonString());
        Assert.Equal(saved, replayProtocol.DecryptResponseBody(replay, session.CryptoKey).ToJsonString());
        var assets = await rebuilt.Services.GetRequiredService<IPlayerAssetReader>().GetAssetsAsync(user, default);
        Assert.Equal(quantity, Assert.Single(assets.GrowthEquipments, x => x.EquipmentId == 12001).Amount);
        Assert.Equal(7, (await rebuilt.Services.GetRequiredService<IPlayerEventProgressReader>()
            .GetEventProgressAsync(user, 5, default))!.EventPoint);
        await using var c = new NpgsqlConnection(scope.ConnectionString);
        await c.OpenAsync();
        await using var counts = new NpgsqlCommand("SELECT COUNT(*), MAX(purchase_num) FROM event_shop_orders WHERE user_id=@u;", c);
        counts.Parameters.AddWithValue("u", user);
        await using var reader = await counts.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal(1L, reader.GetInt64(0));
        Assert.Equal(quantity, reader.GetInt32(1));
    }
}
