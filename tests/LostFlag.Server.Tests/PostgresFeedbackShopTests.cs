using LostFlag.Server.Application;
using LostFlag.Server.Configuration;
using LostFlag.Server.Storage;
using Microsoft.Extensions.Configuration;
using Npgsql;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed partial class PostgresNormalShopStoreTests
{
    [Theory]
    [InlineData(2)]
    [InlineData(9998)]
    [InlineData(9999)]
    [InlineData(10000)]
    [InlineData(10001)]
    [InlineData(99999)]
    public async Task HonorExchangeIsAtomicConcurrentAndExcludedFromBulkPurchase(int quantity)
    {
        await using var scope = await PostgresNormalShopScope.CreateAsync();
        var player = await scope.CreatePlayerAsync();
        var now = DateTimeOffset.UtcNow;
        var catalog = scope.Catalog;
        var offer = catalog.FindNormalOffer(NormalShopCatalog.HonorExchangeShopItemId)!;
        await scope.AssetSettlements.TransactAsync(new(player.UserId, "honor-seed", "honor-seed",
            "test", 0, [new(2201, NormalShopCatalog.HonorVesselItemId, quantity + 1)], "{}", now), default);
        var request = new NormalShopPurchaseRequest(player.UserId, 1, offer.ShopItemId, quantity,
            ShopBusinessCalendar.GetBusinessDate(now), now, new(), "honor-pg-buy");
        var results = await Task.WhenAll(scope.Store.PurchaseAsync(request, catalog, default),
            scope.Store.PurchaseAsync(request, catalog, default));
        Assert.Single(results, x => x.Status == NormalShopPurchaseStatus.Completed);
        Assert.Single(results, x => x.Status == NormalShopPurchaseStatus.Replayed);
        var after = await scope.AssetSettlements.GetAssetsAsync(player.UserId, default);
        Assert.Equal(1, after.Items.Single(x => x.ItemId == NormalShopCatalog.HonorVesselItemId).Amount);
        Assert.Equal(20L * quantity, after.Items.Single(x => x.ItemId == NormalShopCatalog.HonorExperienceItemId).Amount);
        Assert.Equal(0, after.OrdinaryCoin); Assert.Equal(0, after.FreeCoin);
        var rebuilt = new PostgresNormalShopStore(scope.Configuration, scope.AssetSettlements, catalog);
        Assert.Equal(NormalShopPurchaseStatus.Replayed,
            (await rebuilt.PurchaseAsync(request, catalog, default)).Status);
        Assert.Equal(20L * quantity, (await scope.AssetSettlements.GetAssetsAsync(player.UserId, default))
            .Items.Single(x => x.ItemId == NormalShopCatalog.HonorExperienceItemId).Amount);
        Assert.Equal(1, await scope.CountAsync("SELECT COUNT(*) FROM normal_shop_orders WHERE user_id=@user_id;", player.UserId));
        Assert.Equal(NormalShopPurchaseStatus.InsufficientMaterial,
            (await scope.Store.PurchaseAsync(request with { OperationId = "honor-pg-short" }, catalog, default)).Status);
        var quote = await scope.Store.QuoteAsync(player.UserId, 1, request.ServerDate, now, null, catalog, default);
        Assert.DoesNotContain(quote.Items, x => x.ShopItemId == offer.ShopItemId);
    }

    [Fact]
    public async Task RaidDailyStockReadsCrossGroupOrdersInsteadOfLegacyCumulativeLimits()
    {
        await using var scope = await PostgresNormalShopScope.CreateAsync();
        var player = await scope.CreatePlayerAsync();
        var other = await scope.CreatePlayerAsync();
        var now = DateTimeOffset.Parse("2026-10-27T05:00:00+08:00").ToUniversalTime();
        var store = new PostgresEventShopStore(scope.Configuration);
        var previous = await store.CreateDraftAsync(3, EventShopPolicy.LaunchEvent3SharedV2, now, default);
        var current = await store.CreateDraftAsync(5, EventShopPolicy.LaunchEvent5SharedV2, now, default);
        await using var c = new NpgsqlConnection(scope.Configuration.GetConnectionString("LostFlag"));
        await c.OpenAsync();
        await using (var oldLimit = new NpgsqlCommand("INSERT INTO event_shop_purchase_limits " +
            "(user_id,event_group_id,shop_item_id,purchase_count,updated_at) VALUES(@u,3,982010031,90,@now);", c))
        {
            oldLimit.Parameters.AddWithValue("u", player.UserId);oldLimit.Parameters.AddWithValue("now", now);
            await oldLimit.ExecuteNonQueryAsync();
        }
        await Seed(player.UserId, 982010031, 2, now);
        await Seed(player.UserId, 982010031, 3, now.AddSeconds(-1));
        await Seed(player.UserId, 982010032, 3, now);
        await Seed(player.UserId, 982020031, 3, now);
        await Seed(other.UserId, 982010031, 3, now);
        var state = await store.GetPlayerStateAsync(player.UserId, current, default);
        Assert.Equal(4, state.TimedPurchases.Count);
        Assert.All(state.TimedPurchases, order =>
        { Assert.Equal(player.UserId, order.UserId);Assert.Equal(3, order.EventGroupId);
          Assert.Equal(previous.RevisionId, order.RevisionId); });
        var options = new GameplayPublicationOptions { EnableRaid = true, EnforceWindow = true,
            EnableRaidMonthlyCalendar = true, RaidSequenceStartAtUtc = now.AddDays(-1),
            RaidFirstBattleEndAtUtc = now.AddDays(30) };
        var config = RaidTicketEventShopPolicy.Append(EventShopPolicy.GetConfig(current.ConfigVersion),
            options, now, now.AddDays(-1), now.AddDays(2));
        var cheap = config.Offers.Single(x => x.ShopItemId == 982010051);
        Assert.Equal(2, EventShopPolicy.PurchasedCount(config, cheap, state, now.AddDays(-1), now));
        Assert.Equal(0, EventShopPolicy.PurchasedCount(config, cheap, state, now.AddDays(-1), now.AddDays(1)));
        var middle = config.Offers.Single(x => x.ShopItemId == 982010052);
        Assert.False(EventShopPolicy.IsOfferAvailable(config, middle, state, now.AddDays(-1), now));
        await Seed(player.UserId, 982010031, 1, now.AddMinutes(1));
        state = await store.GetPlayerStateAsync(player.UserId, current, default);
        Assert.True(EventShopPolicy.IsOfferAvailable(config, middle, state, now.AddDays(-1), now.AddMinutes(1)));
        Assert.False(EventShopPolicy.IsOfferAvailable(config, middle, state, now.AddDays(-1), now.AddDays(1)));

        async Task Seed(long user, int id, int count, DateTimeOffset at)
        {
            await using var command = new NpgsqlCommand("INSERT INTO event_shop_orders " +
                "(order_id,user_id,revision_id,event_group_id,shop_item_id,request_key,purchase_num,currency_cost,created_at) " +
                "VALUES(@id,@u,@r,3,@item,@key,@n,500,@at);", c);
            command.Parameters.AddWithValue("id", Guid.NewGuid());command.Parameters.AddWithValue("u", user);
            command.Parameters.AddWithValue("r", previous.RevisionId);command.Parameters.AddWithValue("item", id);
            command.Parameters.AddWithValue("key", Guid.NewGuid().ToString("N"));
            command.Parameters.AddWithValue("n", count);command.Parameters.AddWithValue("at", at);
            await command.ExecuteNonQueryAsync();
        }
    }
}
