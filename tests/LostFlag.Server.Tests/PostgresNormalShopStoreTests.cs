using System.Runtime.ExceptionServices;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Storage;
using Microsoft.Extensions.Configuration;
using Npgsql;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed partial class PostgresNormalShopStoreTests
{
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task BulkQuoteAndPurchaseAreDurableAtomicAndConcurrent(int category)
    {
        await using var scope = await PostgresNormalShopScope.CreateAsync();
        var player = await scope.CreatePlayerAsync();
        await scope.GrantOrdinaryCoinAsync(player.UserId, 1_000_000_000);
        await scope.GrantFreeCoinAsync(player.UserId, 1_000_000_000);
        var date = new DateOnly(2026, 10, 18);
        var now = new DateTimeOffset(2026, 10, 18, 6, 0, 0, TimeSpan.Zero);
        var catalog = new NormalShopCatalog(NormalShopCatalog.ProductLedgerRevisionV3);
        var quote = await scope.Store.QuoteAsync(player.UserId, category, date, now, "release-190", catalog, default);
        // A different store instance must load the persisted quote.
        var restarted = new PostgresNormalShopStore(scope.Configuration, scope.AssetSettlements, catalog);
        var request = new NormalShopBulkBuyRequest(player.UserId, category, quote.QuoteId, "bulk190-durable", date, now, "release-190");
        var before = await scope.AssetSettlements.GetAssetsAsync(player.UserId, default);
        var results = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => restarted.BuyBulkAsync(request, catalog,
            (lines, balances) => new JsonObject { ["count"] = lines.Count, ["coin"] = balances.OrdinaryCoin, ["free"] = balances.FreeCoin }.ToJsonString(), default)));
        Assert.All(results, result => { Assert.Null(result.ErrorCode); Assert.Equal(results[0].ResponseJson, result.ResponseJson); });
        var after = await scope.AssetSettlements.GetAssetsAsync(player.UserId, default);
        foreach (var cost in quote.Costs)
            Assert.Equal(NormalShopBulkPolicy.Owned(before, cost.AssortmentType, cost.AssetId) - cost.Required,
                NormalShopBulkPolicy.Owned(after, cost.AssortmentType, cost.AssetId));
        var state = await scope.Store.GetStateAsync(player.UserId, date, catalog, default);
        foreach (var line in quote.Items) Assert.Equal(line.PurchaseNum, state.Purchases[line.ShopItemId].PurchaseCount);
        Assert.Equal("normal_shop_bulk_requote_required", (await restarted.BuyBulkAsync(request with { RequestId = "second" }, catalog,
            (_, _) => throw new Exception("Stale quote cannot grant rewards"), default)).ErrorCode);
        var again = new PostgresNormalShopStore(scope.Configuration, scope.AssetSettlements, catalog);
        Assert.Equal(results[0].ResponseJson, (await again.BuyBulkAsync(request with { ServerDate = date.AddDays(1), RequestedAtUtc = now.AddDays(1) }, catalog,
            (_, _) => throw new Exception("Replay cannot rebuild receipt"), default)).ResponseJson);
    }

    [Fact]
    public async Task BulkInsufficiencyAndReceiptFailureNeverPartiallyBuyInventory()
    {
        await using var scope = await PostgresNormalShopScope.CreateAsync();
        var player = await scope.CreatePlayerAsync();
        var date = new DateOnly(2026, 10, 18);
        var now = new DateTimeOffset(2026, 10, 18, 6, 0, 0, TimeSpan.Zero);
        var catalog = new NormalShopCatalog(NormalShopCatalog.ProductLedgerRevisionV3);
        var quote = await scope.Store.QuoteAsync(player.UserId, 3, date, now, null, catalog, default);
        var request = new NormalShopBulkBuyRequest(player.UserId, 3, quote.QuoteId, "poor190", date, now, null);
        Assert.Equal("normal_shop_bulk_insufficient_balance", (await scope.Store.BuyBulkAsync(request, catalog, (_, _) => "{}", default)).ErrorCode);
        Assert.Empty((await scope.Store.GetStateAsync(player.UserId, date, catalog, default)).Purchases);
        await scope.GrantFreeCoinAsync(player.UserId, 1_000_000_000);
        Assert.Equal("normal_shop_bulk_insufficient_balance", (await scope.Store.BuyBulkAsync(request, catalog, (_, _) => "{}", default)).ErrorCode);
        var before = await scope.AssetSettlements.GetAssetsAsync(player.UserId, default);
        await Assert.ThrowsAsync<InvalidOperationException>(() => scope.Store.BuyBulkAsync(request with { RequestId = "rollback190" }, catalog,
            (_, _) => throw new InvalidOperationException("receipt"), default));
        Assert.Empty((await scope.Store.GetStateAsync(player.UserId, date, catalog, default)).Purchases);
        Assert.Equal(before.FreeCoin, (await scope.AssetSettlements.GetAssetsAsync(player.UserId, default)).FreeCoin);
    }

    [Theory]
    [InlineData("refresh")]
    [InlineData("date")]
    [InlineData("release")]
    public async Task BulkConfirmRejectsPersistedStaleSnapshot(string change)
    {
        await using var scope = await PostgresNormalShopScope.CreateAsync();
        var player = await scope.CreatePlayerAsync();
        await scope.GrantOrdinaryCoinAsync(player.UserId, 1_000_000_000);
        var date = new DateOnly(2026, 10, 18);
        var now = new DateTimeOffset(2026, 10, 18, 6, 0, 0, TimeSpan.Zero);
        var catalog = new NormalShopCatalog(NormalShopCatalog.ProductLedgerRevisionV3);
        var quote = await scope.Store.QuoteAsync(player.UserId, 2, date, now, "a", catalog, default);
        var request = new NormalShopBulkBuyRequest(player.UserId, 2, quote.QuoteId, "stale190", date, now, "a");
        if (change == "refresh") await scope.Store.RefreshDailyAsync(player.UserId, date, catalog, default);
        if (change == "date") request = request with { ServerDate = date.AddDays(1) };
        if (change == "release") request = request with { ReleaseRevision = "b" };
        Assert.Equal("normal_shop_bulk_requote_required", (await scope.Store.BuyBulkAsync(request, catalog, (_, _) => "{}", default)).ErrorCode);
        Assert.Empty((await scope.Store.GetStateAsync(player.UserId, date, catalog, default)).Purchases);
    }

    [Fact]
    public async Task BulkConcurrentDistinctRequestsCannotDoubleSpendAndRejectForeignQuoteOrCashCategory()
    {
        await using var scope = await PostgresNormalShopScope.CreateAsync();
        var player = await scope.CreatePlayerAsync();
        var foreign = await scope.CreatePlayerAsync();
        await scope.GrantOrdinaryCoinAsync(player.UserId, 1_000_000_000);
        var date = new DateOnly(2026, 10, 18);
        var now = new DateTimeOffset(2026, 10, 18, 6, 0, 0, TimeSpan.Zero);
        var catalog = new NormalShopCatalog(NormalShopCatalog.ProductLedgerRevisionV3);
        var quote = await scope.Store.QuoteAsync(player.UserId, 1, date, now, null, catalog, default);
        var request = new NormalShopBulkBuyRequest(player.UserId, 1, quote.QuoteId, "race190", date, now, null);
        Assert.Equal("normal_shop_bulk_requote_required", (await scope.Store.BuyBulkAsync(request with { UserId = foreign.UserId }, catalog,
            (_, _) => "{}", default)).ErrorCode);
        var results = await Task.WhenAll(Enumerable.Range(0, 5).Select(index => scope.Store.BuyBulkAsync(
            request with { RequestId = $"race190-{index}" }, catalog, (_, _) => "{}", default)));
        Assert.Single(results, result => result.ErrorCode is null);
        Assert.Equal(4, results.Count(result => result.ErrorCode == "normal_shop_bulk_requote_required"));
        Assert.Equal("normal_shop_bulk_operation_conflict", (await scope.Store.BuyBulkAsync(
            request with { RequestId = "race190-0", QuoteId = Guid.NewGuid().ToString("N") }, catalog, (_, _) => "{}", default)).ErrorCode);
        await Assert.ThrowsAsync<LostFlag.Server.Protocol.ProtocolException>(() => scope.Store.QuoteAsync(player.UserId, 4, date, now, null, catalog, default));
        await Assert.ThrowsAsync<LostFlag.Server.Protocol.ProtocolException>(() => scope.Store.BuyBulkAsync(request with { ShopCategory = 4 }, catalog, (_, _) => "{}", default));
    }

    [Theory]
    [InlineData(820001, 30, 300)]
    [InlineData(820002, 20, 200)]
    [InlineData(820003, 10, 100)]
    public async Task IncreasedDailyVitalityLimitRetainsExistingCountsSnapshotsAndReplay(
        int shopItemId, int oldLimit, int newLimit)
    {
        await using var scope = await PostgresNormalShopScope.CreateAsync();
        var player = await scope.CreatePlayerAsync();
        var catalog = new NormalShopCatalog(NormalShopCatalog.ProductLedgerRevisionV3);
        var day = new DateOnly(2026, 10, 13);
        var now = new DateTimeOffset(2026, 10, 13, 12, 0, 0, TimeSpan.Zero);
        var offer = catalog.FindDailyCandidate(shopItemId)!;
        Assert.Equal(newLimit, offer.PlayerLimit);
        // Persist a pre-upgrade shelf and already exhausted source allowance.
        await using (var connection = new NpgsqlConnection(scope.Configuration.GetConnectionString("LostFlag")))
        {
            await connection.OpenAsync();
            await using var seed = new NpgsqlCommand("""
                INSERT INTO normal_shop_daily_snapshots
                    (user_id,catalog_version,server_date,offer_ids,refresh_count,created_at)
                VALUES (@u,'alpha-v1',@d,@ids,0,@now);
                INSERT INTO normal_shop_purchase_limits
                    (user_id,catalog_version,shop_category,scope_date,shop_item_id,purchase_count,updated_at)
                VALUES (@u,'alpha-v1',2,@d,@i,@count,@now);
                """, connection);
            seed.Parameters.AddWithValue("u", player.UserId);
            seed.Parameters.AddWithValue("d", day);
            seed.Parameters.AddWithValue("ids", new[] { shopItemId, shopItemId == 820001 ? 820002 : 820001 });
            seed.Parameters.AddWithValue("i", shopItemId);
            seed.Parameters.AddWithValue("count", oldLimit);
            seed.Parameters.AddWithValue("now", now);
            await seed.ExecuteNonQueryAsync();
        }
        var store = new PostgresNormalShopStore(scope.Configuration, scope.AssetSettlements, catalog);
        var state = await store.GetStateAsync(player.UserId, day, CancellationToken.None);
        Assert.Equal(oldLimit, state.Purchases[shopItemId].PurchaseCount);
        Assert.Equal(newLimit, state.DailyOffers.Single(o => o.ShopItemId == shopItemId).PlayerLimit);
        var remaining = newLimit - oldLimit;
        await scope.GrantOrdinaryCoinAsync(player.UserId, offer.OrdinaryCoinPrice * remaining);
        var request = Purchase(player.UserId, shopItemId, remaining, day, now, "remaining-allowance", 2);
        Assert.Equal(NormalShopPurchaseStatus.Completed,
            (await store.PurchaseAsync(request, CancellationToken.None)).Status);
        var rebuilt = new PostgresNormalShopStore(scope.Configuration, scope.AssetSettlements, catalog);
        state = await rebuilt.GetStateAsync(player.UserId, day, CancellationToken.None);
        Assert.Equal(newLimit, state.Purchases[shopItemId].PurchaseCount);
        Assert.Equal(NormalShopPurchaseStatus.LimitReached, (await rebuilt.PurchaseAsync(
            request with { PurchaseNum = 1, OperationId = "over-limit" }, CancellationToken.None)).Status);
        var reset = new DateTimeOffset(2026, 10, 13, 21, 0, 0, TimeSpan.Zero);
        Assert.Equal(NormalShopPurchaseStatus.Replayed, (await rebuilt.PurchaseAsync(
            request with { ServerDate = ShopBusinessCalendar.GetBusinessDate(reset), RequestedAtUtc = reset },
            CancellationToken.None)).Status);
        state = await rebuilt.GetStateAsync(player.UserId, day.AddDays(1), CancellationToken.None);
        Assert.False(state.Purchases.ContainsKey(shopItemId));
        var assets = await scope.AssetSettlements.GetAssetsAsync(player.UserId, CancellationToken.None);
        Assert.Equal(0, assets.OrdinaryCoin);
        Assert.Equal(remaining, assets.Items.Single(i => i.ItemId == offer.RewardItemId).Amount);
    }

    [Fact]
    public async Task DailyLimitsDoNotReuseLegacyMondayWeeklyRows()
    {
        await using var scope = await PostgresNormalShopScope.CreateAsync();
        var player = await scope.CreatePlayerAsync();
        var offer = GetOffer(scope.Catalog, 810001);
        var monday = new DateOnly(2026, 8, 31);
        var now = new DateTimeOffset(2026, 8, 31, 1, 0, 0, TimeSpan.Zero);
        await scope.GrantOrdinaryCoinAsync(player.UserId, offer.OrdinaryCoinPrice * 2);
        await using (var connection = new NpgsqlConnection(scope.Configuration.GetConnectionString("LostFlag")))
        {
            await connection.OpenAsync();
            await using var seed = new NpgsqlCommand("INSERT INTO normal_shop_purchase_limits (user_id,catalog_version,shop_category,scope_date,shop_item_id,purchase_count,updated_at) VALUES (@u,'alpha-v1',1,@d,@i,999,@now)", connection);
            seed.Parameters.AddWithValue("u", player.UserId);
            seed.Parameters.AddWithValue("d", monday);
            seed.Parameters.AddWithValue("i", offer.ShopItemId);
            seed.Parameters.AddWithValue("now", now);
            await seed.ExecuteNonQueryAsync();
        }
        var request = Purchase(player.UserId, offer.ShopItemId, 1, monday, now, "daily-transition");
        var bought = await scope.Store.PurchaseAsync(request, CancellationToken.None);
        Assert.Equal(NormalShopPurchaseStatus.Completed, bought.Status);
        var state = await scope.Store.GetStateAsync(player.UserId, monday, CancellationToken.None);
        Assert.Equal(1, state.Purchases[offer.ShopItemId].PurchaseCount);
        var next = await scope.Store.GetStateAsync(player.UserId, monday.AddDays(1), CancellationToken.None);
        Assert.False(next.Purchases.ContainsKey(offer.ShopItemId));
        Assert.Equal(1, await scope.CountAsync("SELECT COUNT(*) FROM normal_shop_purchase_limits WHERE user_id=@user_id AND catalog_version='alpha-v1' AND purchase_count=999", player.UserId));
        var replay = await scope.Store.PurchaseAsync(request with { OperationId = null, ServerDate = monday.AddDays(1), RequestedAtUtc = now.AddSeconds(1) }, CancellationToken.None);
        Assert.Equal(NormalShopPurchaseStatus.Replayed, replay.Status);
    }

    [Fact]
    public async Task ItemShopPersistsFreePreciousCoinPurchaseAndReplaysLegacyTransportRetry()
    {
        await using var scope = await PostgresNormalShopScope.CreateAsync();
        var player = await scope.CreatePlayerAsync();
        var offer = GetItemOffer(scope.Catalog, 830001);
        await scope.GrantFreeCoinAsync(player.UserId, offer.OrdinaryCoinPrice);
        var requestedAt = new DateTimeOffset(2026, 8, 27, 1, 0, 0, TimeSpan.Zero);
        var request = Purchase(
            player.UserId,
            offer.ShopItemId,
            1,
            new DateOnly(2026, 8, 27),
            requestedAt,
            "item-shop-operation-001",
            NormalShopCatalog.ItemShopCategory);

        var completed = await scope.Store.PurchaseAsync(request, CancellationToken.None);
        var reloaded = new PostgresNormalShopStore(
            scope.Configuration,
            scope.AssetSettlements,
            scope.Catalog);
        var transportReplay = await reloaded.PurchaseAsync(
            request with { OperationId = null },
            CancellationToken.None);
        var reloadedState = await reloaded.GetStateAsync(
            player.UserId,
            request.ServerDate,
            CancellationToken.None);
        var assets = await scope.AssetSettlements.GetAssetsAsync(
            player.UserId,
            CancellationToken.None);

        Assert.Equal(NormalShopPurchaseStatus.Completed, completed.Status);
        Assert.Equal(NormalShopPurchaseStatus.Replayed, transportReplay.Status);
        Assert.Equal(completed.ResponseJson, transportReplay.ResponseJson);
        Assert.Equal(1, reloadedState.Purchases[offer.ShopItemId].PurchaseCount);
        Assert.Equal(0, assets.FreeCoin);
        Assert.Equal(0, assets.OrdinaryCoin);
        var reward = Assert.Single(assets.Items);
        Assert.Equal(offer.RewardItemId, reward.ItemId);
        Assert.Equal(offer.RewardAmount, reward.Amount);
        Assert.Equal(1, await scope.CountAsync(
            "SELECT COUNT(*) FROM normal_shop_orders WHERE user_id = @user_id AND shop_category = 3;",
            player.UserId));
        Assert.Equal(1, await scope.CountAsync(
            "SELECT COUNT(*) FROM normal_shop_purchase_limits WHERE user_id = @user_id AND shop_category = 3 AND purchase_count = 1;",
            player.UserId));
    }

    [Fact]
    public async Task ItemShopOperationIdPersistsFreePreciousCoinFailureInChinese()
    {
        await using var scope = await PostgresNormalShopScope.CreateAsync();
        var player = await scope.CreatePlayerAsync();
        var offer = GetItemOffer(scope.Catalog, 830001);
        var requestedAt = new DateTimeOffset(2026, 8, 27, 1, 30, 0, TimeSpan.Zero);
        var request = Purchase(
            player.UserId,
            offer.ShopItemId,
            1,
            new DateOnly(2026, 8, 27),
            requestedAt,
            "item-shop-insufficient-001",
            NormalShopCatalog.ItemShopCategory);

        var first = await scope.Store.PurchaseAsync(request, CancellationToken.None);
        var replay = await scope.Store.PurchaseAsync(
            request with { RequestedAtUtc = requestedAt.AddDays(1) },
            CancellationToken.None);
        var operation = await scope.ReadOperationAsync(
            player.UserId,
            "item-shop-insufficient-001");

        Assert.Equal(NormalShopPurchaseStatus.InsufficientFreeCoin, first.Status);
        Assert.Equal(NormalShopPurchaseStatus.InsufficientFreeCoin, replay.Status);
        Assert.Equal(NormalShopStore.InsufficientFreeCoinResponseJson, replay.ResponseJson);
        Assert.Equal(NormalShopStore.InsufficientFreeCoinErrorCode, operation.ErrorCode);
        Assert.Equal(NormalShopStore.InsufficientFreeCoinResponseJson, operation.ResponseJson);
    }

    [Fact]
    public async Task DailyOperationIdReplaysAcrossDaysWithoutApplyingAssetsTwice()
    {
        await using var scope = await PostgresNormalShopScope.CreateAsync();
        var player = await scope.CreatePlayerAsync();
        var serverDate = new DateOnly(2026, 8, 27);
        var offer = scope.Catalog.CreateDailyOfferSet(player.UserId, serverDate)[0];
        await scope.GrantOrdinaryCoinAsync(player.UserId, offer.OrdinaryCoinPrice * 2);
        var requestedAt = new DateTimeOffset(2026, 8, 27, 1, 0, 0, TimeSpan.Zero);
        var request = Purchase(
            player.UserId,
            offer.ShopItemId,
            1,
            serverDate,
            requestedAt,
            "normal-shop-operation-001",
            NormalShopCatalog.DailyShopCategory);

        var completed = await scope.Store.PurchaseAsync(request, CancellationToken.None);
        var reloaded = new PostgresNormalShopStore(
            scope.Configuration,
            scope.AssetSettlements,
            scope.Catalog);
        var replay = await reloaded.PurchaseAsync(
            request with
            {
                ServerDate = request.ServerDate.AddDays(1),
                RequestedAtUtc = requestedAt.AddDays(1),
                ResponseSnapshot = new JsonObject { ["result"] = "must-not-be-used" }
            },
            CancellationToken.None);

        Assert.Equal(NormalShopPurchaseStatus.Completed, completed.Status);
        Assert.Equal(NormalShopPurchaseStatus.Replayed, replay.Status);
        Assert.Null(replay.Offer);
        Assert.Equal(completed.ResponseJson, replay.ResponseJson);
        var assets = await scope.AssetSettlements.GetAssetsAsync(player.UserId, CancellationToken.None);
        Assert.Equal(offer.OrdinaryCoinPrice, assets.OrdinaryCoin);
        var reward = Assert.Single(assets.Items);
        Assert.Equal(offer.RewardItemId, reward.ItemId);
        Assert.Equal(offer.RewardAmount, reward.Amount);
        Assert.Equal(1, await scope.CountAsync(
            "SELECT COUNT(*) FROM normal_shop_orders WHERE user_id = @user_id;",
            player.UserId));
        Assert.Equal(1, await scope.CountOperationsAsync(
            player.UserId,
            "normal-shop-operation-001",
            "completed"));
    }

    [Fact]
    public async Task OperationIdWithChangedPurchaseQuantityReturnsConflict()
    {
        await using var scope = await PostgresNormalShopScope.CreateAsync();
        var player = await scope.CreatePlayerAsync();
        var offer = GetOffer(scope.Catalog, 810001);
        await scope.GrantOrdinaryCoinAsync(player.UserId, offer.OrdinaryCoinPrice * 3);
        var requestedAt = new DateTimeOffset(2026, 8, 27, 2, 0, 0, TimeSpan.Zero);
        var request = Purchase(
            player.UserId,
            offer.ShopItemId,
            1,
            new DateOnly(2026, 8, 27),
            requestedAt,
            "normal-shop-operation-002");

        var completed = await scope.Store.PurchaseAsync(request, CancellationToken.None);
        var conflict = await scope.Store.PurchaseAsync(
            request with
            {
                PurchaseNum = 2,
                ServerDate = request.ServerDate.AddDays(1),
                RequestedAtUtc = requestedAt.AddDays(1)
            },
            CancellationToken.None);

        Assert.Equal(NormalShopPurchaseStatus.Completed, completed.Status);
        Assert.Equal(NormalShopPurchaseStatus.Conflict, conflict.Status);
        var assets = await scope.AssetSettlements.GetAssetsAsync(player.UserId, CancellationToken.None);
        Assert.Equal(offer.OrdinaryCoinPrice * 2, assets.OrdinaryCoin);
        var reward = Assert.Single(assets.Items);
        Assert.Equal(offer.RewardItemId, reward.ItemId);
        Assert.Equal(offer.RewardAmount, reward.Amount);
        Assert.Equal(1, await scope.CountAsync(
            "SELECT COUNT(*) FROM normal_shop_orders WHERE user_id = @user_id;",
            player.UserId));
        Assert.Equal(1, await scope.CountOperationsAsync(
            player.UserId,
            "normal-shop-operation-002",
            "completed"));
    }

    [Fact]
    public async Task UnavailableItemOperationPersistsFailureAcrossDaysWithoutPendingState()
    {
        await using var scope = await PostgresNormalShopScope.CreateAsync();
        var player = await scope.CreatePlayerAsync();
        var requestedAt = new DateTimeOffset(2026, 8, 27, 3, 0, 0, TimeSpan.Zero);
        var request = Purchase(
            player.UserId,
            899999,
            1,
            new DateOnly(2026, 8, 27),
            requestedAt,
            "normal-shop-operation-003");

        var unavailable = await scope.Store.PurchaseAsync(request, CancellationToken.None);
        var replay = await scope.Store.PurchaseAsync(
            request with
            {
                ServerDate = request.ServerDate.AddDays(1),
                RequestedAtUtc = requestedAt.AddDays(1),
                ResponseSnapshot = new JsonObject { ["result"] = "must-not-be-used" }
            },
            CancellationToken.None);
        var operation = await scope.ReadOperationAsync(player.UserId, "normal-shop-operation-003");

        Assert.Equal(NormalShopPurchaseStatus.ItemUnavailable, unavailable.Status);
        Assert.Equal(NormalShopPurchaseStatus.ItemUnavailable, replay.Status);
        Assert.Equal(NormalShopStore.ItemUnavailableResponseJson, replay.ResponseJson);
        Assert.Equal("failed", operation.State);
        Assert.Equal(NormalShopStore.ItemUnavailableErrorCode, operation.ErrorCode);
        Assert.Equal(NormalShopStore.ItemUnavailableResponseJson, operation.ResponseJson);
        Assert.Equal(1, await scope.CountOperationsAsync(
            player.UserId,
            "normal-shop-operation-003",
            "failed"));
        Assert.Equal(0, await scope.CountOperationsAsync(
            player.UserId,
            "normal-shop-operation-003",
            "pending"));
        Assert.Equal(0, await scope.CountAsync(
            "SELECT COUNT(*) FROM normal_shop_orders WHERE user_id = @user_id;",
            player.UserId));
    }

    [Fact]
    public async Task PurchaseLimitOperationPersistsFailureAcrossDaysWithoutPendingState()
    {
        await using var scope = await PostgresNormalShopScope.CreateAsync();
        var player = await scope.CreatePlayerAsync();
        var offer = GetOffer(scope.Catalog, 810001);
        await scope.GrantOrdinaryCoinAsync(
            player.UserId,
            offer.OrdinaryCoinPrice * offer.PlayerLimit);
        var requestedAt = new DateTimeOffset(2026, 8, 27, 4, 0, 0, TimeSpan.Zero);
        var exhausted = Purchase(
            player.UserId,
            offer.ShopItemId,
            offer.PlayerLimit,
            new DateOnly(2026, 8, 27),
            requestedAt,
            null);
        var limited = Purchase(
            player.UserId,
            offer.ShopItemId,
            1,
            new DateOnly(2026, 8, 27),
            requestedAt.AddMinutes(1),
            "normal-shop-operation-004");

        var completed = await scope.Store.PurchaseAsync(exhausted, CancellationToken.None);
        var firstLimitFailure = await scope.Store.PurchaseAsync(limited, CancellationToken.None);
        var replay = await scope.Store.PurchaseAsync(
            limited with
            {
                ServerDate = limited.ServerDate.AddDays(1),
                RequestedAtUtc = limited.RequestedAtUtc.AddDays(1),
                ResponseSnapshot = new JsonObject { ["result"] = "must-not-be-used" }
            },
            CancellationToken.None);
        var operation = await scope.ReadOperationAsync(player.UserId, "normal-shop-operation-004");

        Assert.Equal(NormalShopPurchaseStatus.Completed, completed.Status);
        Assert.Equal(NormalShopPurchaseStatus.LimitReached, firstLimitFailure.Status);
        Assert.Equal(NormalShopPurchaseStatus.LimitReached, replay.Status);
        Assert.Equal(NormalShopStore.PurchaseLimitResponseJson, replay.ResponseJson);
        Assert.Equal("failed", operation.State);
        Assert.Equal(NormalShopStore.PurchaseLimitErrorCode, operation.ErrorCode);
        Assert.Equal(NormalShopStore.PurchaseLimitResponseJson, operation.ResponseJson);
        Assert.Equal(1, await scope.CountOperationsAsync(
            player.UserId,
            "normal-shop-operation-004",
            "failed"));
        Assert.Equal(0, await scope.CountOperationsAsync(
            player.UserId,
            "normal-shop-operation-004",
            "pending"));
        Assert.Equal(1, await scope.CountAsync(
            "SELECT COUNT(*) FROM normal_shop_orders WHERE user_id = @user_id;",
            player.UserId));
        var assets = await scope.AssetSettlements.GetAssetsAsync(player.UserId, CancellationToken.None);
        Assert.Equal(0, assets.OrdinaryCoin);
        var reward = Assert.Single(assets.Items);
        Assert.Equal(offer.RewardItemId, reward.ItemId);
        Assert.Equal(offer.RewardAmount * offer.PlayerLimit, reward.Amount);
    }

    [Theory]
    [InlineData(NormalShopCatalog.NormalShopCategory, 810004)]
    [InlineData(NormalShopCatalog.ItemShopCategory, 830004)]
    [InlineData(NormalShopCatalog.DailyShopCategory, 0)]
    public async Task ConcurrentLimitedPurchasesCommitExactlyOneOrderAndReplayBothOperations(
        int shopCategory,
        int configuredShopItemId)
    {
        await using var scope = await PostgresNormalShopScope.CreateAsync();
        var player = await scope.CreatePlayerAsync();
        var serverDate = new DateOnly(2026, 9, 4);
        var offer = shopCategory switch
        {
            NormalShopCatalog.NormalShopCategory =>
                GetOffer(scope.Catalog, configuredShopItemId),
            NormalShopCatalog.ItemShopCategory =>
                GetItemOffer(scope.Catalog, configuredShopItemId),
            NormalShopCatalog.DailyShopCategory =>
                scope.Catalog.CreateDailyOfferSet(player.UserId, serverDate)[0],
            _ => throw new InvalidOperationException("Unsupported shop category fixture.")
        };
        Assert.Equal(shopCategory == NormalShopCatalog.DailyShopCategory ? 100 : 1, offer.PlayerLimit);
        if (shopCategory == NormalShopCatalog.ItemShopCategory)
        {
            var normalOffer = GetOffer(scope.Catalog, 810004);
            Assert.Equal(normalOffer.RewardItemId, offer.RewardItemId);
            Assert.Equal(normalOffer.RewardAmount, offer.RewardAmount);
            Assert.Equal(normalOffer.PlayerLimit, offer.PlayerLimit);
            Assert.Equal(
                checked((normalOffer.OrdinaryCoinPrice + 9) / 10),
                offer.OrdinaryCoinPrice);
            Assert.Equal(
                NormalShopCatalog.FreePreciousCoinAssortmentType,
                offer.PaymentAssortmentType);
            Assert.Equal(NormalShopCatalog.FreePreciousCoinAssetId, offer.PaymentAssetId);
            Assert.NotEqual(
                normalOffer.PaymentAssortmentType,
                offer.PaymentAssortmentType);
            await scope.GrantFreeCoinAsync(player.UserId, offer.OrdinaryCoinPrice * offer.PlayerLimit * 2);
        }
        else
        {
            await scope.GrantOrdinaryCoinAsync(player.UserId, offer.OrdinaryCoinPrice * offer.PlayerLimit * 2);
        }

        var requestedAt = new DateTimeOffset(2026, 9, 4, 2, 0, 0, TimeSpan.Zero);
        var firstRequest = Purchase(
            player.UserId,
            offer.ShopItemId,
            offer.PlayerLimit,
            serverDate,
            requestedAt,
            $"normal-shop-race-{shopCategory}-a",
            shopCategory);
        var secondRequest = Purchase(
            player.UserId,
            offer.ShopItemId,
            offer.PlayerLimit,
            serverDate,
            requestedAt,
            $"normal-shop-race-{shopCategory}-b",
            shopCategory);

        var heldPlayerLock = await scope.HoldPlayerAssetLockAsync(player.UserId);
        var first = Task.Run(() =>
            scope.Store.PurchaseAsync(firstRequest, CancellationToken.None));
        var second = Task.Run(() =>
            scope.Store.PurchaseAsync(secondRequest, CancellationToken.None));
        var bothTransactionsBlocked = false;
        Exception? waitFailure = null;
        try
        {
            bothTransactionsBlocked = await scope.WaitForBlockedConnectionsAsync(
                heldPlayerLock.ProcessId,
                expectedCount: 2,
                TimeSpan.FromSeconds(10));
        }
        catch (Exception exception)
        {
            waitFailure = exception;
        }
        finally
        {
            await heldPlayerLock.DisposeAsync();
        }

        var results = await Task.WhenAll(first, second);
        if (waitFailure is not null)
        {
            ExceptionDispatchInfo.Capture(waitFailure).Throw();
        }
        Assert.True(
            bothTransactionsBlocked,
            "Both normal-shop purchase transactions must wait on the held player asset lock before the race is released.");
        var attempts = new[]
        {
            (Request: firstRequest, Result: results[0]),
            (Request: secondRequest, Result: results[1])
        };
        var completed = Assert.Single(
            attempts,
            attempt => attempt.Result.Status == NormalShopPurchaseStatus.Completed);
        var limited = Assert.Single(
            attempts,
            attempt => attempt.Result.Status == NormalShopPurchaseStatus.LimitReached);

        await AssertConcurrentLimitedPurchaseStateAsync(
            scope,
            player.UserId,
            serverDate,
            offer,
            completed.Request.OperationId!,
            limited.Request.OperationId!,
            completed.Result.ResponseJson!);
        var persistenceBeforeReplay =
            await scope.ReadConcurrentPurchasePersistenceSnapshotAsync(
                player.UserId,
                shopCategory,
                offer.ShopItemId,
                serverDate);

        var reloaded = new PostgresNormalShopStore(
            scope.Configuration,
            scope.AssetSettlements,
            scope.Catalog);
        if (shopCategory == NormalShopCatalog.DailyShopCategory)
        {
            var expectedIds = scope.Catalog.CreateDailyOfferSet(
                    player.UserId,
                    serverDate)
                .Select(candidate => candidate.ShopItemId)
                .ToArray();
            var persistedIds = await scope.ScalarAsync<int[]>(
                "SELECT offer_ids FROM normal_shop_daily_snapshots WHERE user_id = @user_id AND catalog_version = @catalog_version AND server_date = @server_date;",
                new NpgsqlParameter("user_id", player.UserId),
                new NpgsqlParameter("catalog_version", NormalShopCatalog.Version),
                new NpgsqlParameter("server_date", serverDate));
            var reloadedState = await reloaded.GetStateAsync(
                player.UserId,
                serverDate,
                CancellationToken.None);
            Assert.Equal(expectedIds, persistedIds);
            Assert.Equal(
                persistedIds,
                reloadedState.DailyOffers.Select(candidate => candidate.ShopItemId));
        }
        var completedReplay = await reloaded.PurchaseAsync(
            completed.Request with { RequestedAtUtc = requestedAt.AddDays(1) },
            CancellationToken.None);
        var limitedReplay = await reloaded.PurchaseAsync(
            limited.Request with { RequestedAtUtc = requestedAt.AddDays(1) },
            CancellationToken.None);

        Assert.Equal(NormalShopPurchaseStatus.Replayed, completedReplay.Status);
        Assert.Equal(completed.Result.ResponseJson, completedReplay.ResponseJson);
        Assert.Equal(NormalShopPurchaseStatus.LimitReached, limitedReplay.Status);
        Assert.Equal(NormalShopStore.PurchaseLimitResponseJson, limitedReplay.ResponseJson);
        await AssertConcurrentLimitedPurchaseStateAsync(
            scope,
            player.UserId,
            serverDate,
            offer,
            completed.Request.OperationId!,
            limited.Request.OperationId!,
            completed.Result.ResponseJson!);
        Assert.Equal(
            persistenceBeforeReplay,
            await scope.ReadConcurrentPurchasePersistenceSnapshotAsync(
                player.UserId,
                shopCategory,
                offer.ShopItemId,
                serverDate));
    }

    [Fact]
    public async Task WeeklyMigrationPreservesLegacyCountsAndNewDailyAllowanceIsIndependent()
    {
        await using var scope = await PostgresNormalShopScope.CreateAsync(17);
        var playerId = await scope.ScalarAsync<long>(
            """
            INSERT INTO players
                (device_uuid, alias_id, user_name, crypto_key, access_token)
            VALUES
                ('legacy-weekly-reset', 'legacy-weekly-reset', 'legacy',
                 'legacy-key', 'legacy-token')
            RETURNING user_id;
            """);
        var offer = GetOffer(scope.Catalog, 810001);
        var now = DateTimeOffset.UtcNow;
        var currentWeek = DateOnly.FromDateTime(await scope.ScalarAsync<DateTime>(
            """
            SELECT (
                business_date - (EXTRACT(ISODOW FROM business_date)::integer - 1)
            )::date
            FROM (
                SELECT (
                    (CURRENT_TIMESTAMP AT TIME ZONE 'Asia/Tokyo') - INTERVAL '4 hours'
                )::date AS business_date
            ) AS clock;
            """));
        var nextWeek = currentWeek.AddDays(7);
        await scope.ExecuteAsync(
            """
            INSERT INTO normal_shop_purchase_limits (
                user_id,
                catalog_version,
                shop_category,
                scope_date,
                shop_item_id,
                purchase_count,
                last_purchase_at,
                updated_at)
            VALUES
                (@user_id, 'alpha-v1', 1, DATE '2000-01-01', @shop_item_id, 4,
                    @legacy_purchase_at, @legacy_purchase_at),
                (@user_id, 'alpha-v1', 1, @current_week, @shop_item_id, 3,
                    @current_purchase_at, @current_purchase_at),
                (@user_id, 'alpha-v1', 1, @next_week, @shop_item_id, 3,
                    @current_purchase_at, @current_purchase_at);
            """,
            new NpgsqlParameter("user_id", playerId),
            new NpgsqlParameter("shop_item_id", offer.ShopItemId),
            new NpgsqlParameter("legacy_purchase_at", now.AddMinutes(-2)),
            new NpgsqlParameter("current_week", currentWeek),
            new NpgsqlParameter("next_week", nextWeek),
            new NpgsqlParameter("current_purchase_at", now.AddMinutes(-1)));

        await PostgresTestEnvironment.MigrateAsync(
            scope.Configuration,
            CancellationToken.None);
        Assert.NotNull(await scope.Players.GetByUserIdAsync(
            playerId,
            CancellationToken.None));
        await scope.GrantOrdinaryCoinAsync(playerId, offer.OrdinaryCoinPrice);

        Assert.Equal(0, await scope.CountAsync(
            "SELECT COUNT(*) FROM normal_shop_purchase_limits WHERE user_id = @user_id AND scope_date = DATE '2000-01-01';",
            playerId));
        Assert.Equal(1, await scope.CountAsync(
            "SELECT COUNT(*) FROM normal_shop_purchase_limits WHERE user_id = @user_id AND catalog_version = 'alpha-v1' AND shop_category = 1 AND shop_item_id = 810001 AND purchase_count = 7;",
            playerId));
        var mergedScope = DateOnly.FromDateTime(await scope.ScalarAsync<DateTime>(
            "SELECT scope_date FROM normal_shop_purchase_limits WHERE user_id = @user_id AND catalog_version = 'alpha-v1' AND shop_category = 1 AND shop_item_id = 810001 AND purchase_count = 7;",
            new NpgsqlParameter("user_id", playerId)));
        var limited = await scope.Store.PurchaseAsync(
            Purchase(
                playerId,
                offer.ShopItemId,
                1,
                mergedScope,
                now,
                null),
            CancellationToken.None);

        Assert.Equal(NormalShopPurchaseStatus.Completed, limited.Status);
        var assets = await scope.AssetSettlements.GetAssetsAsync(
            playerId,
            CancellationToken.None);
        Assert.Equal(0, assets.OrdinaryCoin);
        Assert.Equal(offer.RewardAmount, Assert.Single(assets.Items).Amount);
        Assert.Equal(1, await scope.CountAsync(
            "SELECT COUNT(*) FROM normal_shop_purchase_limits WHERE user_id = @user_id AND catalog_version = 'alpha-v1-daily-180' AND purchase_count = 1;",
            playerId));
    }

    [Fact]
    public async Task LegacyOperationIdReplaysItsPermanentFirstResponse()
    {
        await using var scope = await PostgresNormalShopScope.CreateAsync();
        var player = await scope.CreatePlayerAsync();
        const string operationId = "legacy-normal-shop-operation-001";
        const string responseJson = "{\"result\":\"legacy-operation\"}";
        var now = new DateTimeOffset(2026, 8, 27, 6, 0, 0, TimeSpan.Zero);
        await scope.ExecuteAsync(
            """
            INSERT INTO player_operations (
                user_id,
                route,
                operation_id,
                request_fingerprint,
                state,
                response_json,
                created_at,
                updated_at,
                completed_at)
            VALUES (
                @user_id,
                'shop/buy_item',
                @operation_id,
                'alpha-v1:1:810001:1',
                'completed',
                @response_json,
                @completed_at,
                @completed_at,
                @completed_at);
            """,
            new NpgsqlParameter("user_id", player.UserId),
            new NpgsqlParameter("operation_id", operationId),
            new NpgsqlParameter("response_json", responseJson),
            new NpgsqlParameter("completed_at", now.AddDays(-7)));

        var replay = await scope.Store.PurchaseAsync(
            Purchase(
                player.UserId,
                810001,
                1,
                new DateOnly(2026, 8, 27),
                now,
                operationId),
            CancellationToken.None);

        Assert.Equal(NormalShopPurchaseStatus.Replayed, replay.Status);
        Assert.Equal(responseJson, replay.ResponseJson);
        var assets = await scope.AssetSettlements.GetAssetsAsync(
            player.UserId,
            CancellationToken.None);
        Assert.Equal(0, assets.OrdinaryCoin);
        Assert.Empty(assets.Items);
    }

    [Fact]
    public async Task LegacyTransportFingerprintReplaysDuringTheFifteenSecondWindow()
    {
        await using var scope = await PostgresNormalShopScope.CreateAsync();
        var player = await scope.CreatePlayerAsync();
        const string responseJson = "{\"result\":\"legacy-transport-replay\"}";
        var now = new DateTimeOffset(2026, 8, 27, 7, 0, 0, TimeSpan.Zero);
        await scope.ExecuteAsync(
            """
            INSERT INTO normal_shop_orders (
                order_id,
                user_id,
                catalog_version,
                shop_category,
                scope_date,
                shop_item_id,
                purchase_num,
                request_fingerprint,
                replay_expires_at,
                response_json,
                created_at)
            VALUES (
                @order_id,
                @user_id,
                'alpha-v1',
                1,
                DATE '2000-01-01',
                810001,
                1,
                'alpha-v1:1:20000101:810001:1',
                @replay_expires_at,
                @response_json,
                @created_at);
            """,
            new NpgsqlParameter("order_id", Guid.NewGuid()),
            new NpgsqlParameter("user_id", player.UserId),
            new NpgsqlParameter("replay_expires_at", now.AddSeconds(10)),
            new NpgsqlParameter("response_json", responseJson),
            new NpgsqlParameter("created_at", now.AddSeconds(-1)));

        var replay = await scope.Store.PurchaseAsync(
            Purchase(
                player.UserId,
                810001,
                1,
                new DateOnly(2026, 8, 27),
                now,
                null),
            CancellationToken.None);

        Assert.Equal(NormalShopPurchaseStatus.Replayed, replay.Status);
        Assert.Equal(responseJson, replay.ResponseJson);
        Assert.Equal(1, await scope.CountAsync(
            "SELECT COUNT(*) FROM normal_shop_orders WHERE user_id = @user_id;",
            player.UserId));
        var assets = await scope.AssetSettlements.GetAssetsAsync(
            player.UserId,
            CancellationToken.None);
        Assert.Equal(0, assets.OrdinaryCoin);
        Assert.Empty(assets.Items);
    }

    [Fact]
    public async Task DailyTransportRetryReplaysBeforeTheNewDayOfferIsResolved()
    {
        await using var scope = await PostgresNormalShopScope.CreateAsync();
        var player = await scope.CreatePlayerAsync();
        var currentDate = new DateOnly(2026, 8, 27);
        NormalShopOffer? droppedOffer = null;
        for (var day = 0; day < 30 && droppedOffer is null; day++)
        {
            var candidateDate = currentDate.AddDays(day);
            var currentOfferIds = scope.Catalog
                .CreateDailyOfferSet(player.UserId, candidateDate)
                .Select(offer => offer.ShopItemId)
                .ToHashSet();
            droppedOffer = scope.Catalog
                .CreateDailyOfferSet(player.UserId, candidateDate.AddDays(-1))
                .FirstOrDefault(offer => !currentOfferIds.Contains(offer.ShopItemId));
            if (droppedOffer is not null)
            {
                currentDate = candidateDate;
            }
        }

        Assert.NotNull(droppedOffer);
        var previousDate = currentDate.AddDays(-1);
        var now = new DateTimeOffset(2026, 8, 27, 7, 30, 0, TimeSpan.Zero);
        const string responseJson = "{\"result\":\"prior-daily-replay\"}";
        await scope.ExecuteAsync(
            """
            INSERT INTO normal_shop_orders (
                order_id,
                user_id,
                catalog_version,
                shop_category,
                scope_date,
                shop_item_id,
                purchase_num,
                request_fingerprint,
                replay_expires_at,
                response_json,
                created_at)
            VALUES (
                @order_id,
                @user_id,
                'alpha-v1',
                2,
                @previous_date,
                @shop_item_id,
                1,
                @request_fingerprint,
                @replay_expires_at,
                @response_json,
                @created_at);
            """,
            new NpgsqlParameter("order_id", Guid.NewGuid()),
            new NpgsqlParameter("user_id", player.UserId),
            new NpgsqlParameter("previous_date", previousDate),
            new NpgsqlParameter("shop_item_id", droppedOffer!.ShopItemId),
            new NpgsqlParameter(
                "request_fingerprint",
                $"alpha-v1:2:{previousDate:yyyyMMdd}:{droppedOffer.ShopItemId}:1"),
            new NpgsqlParameter("replay_expires_at", now.AddSeconds(10)),
            new NpgsqlParameter("response_json", responseJson),
            new NpgsqlParameter("created_at", now.AddSeconds(-1)));

        var replay = await scope.Store.PurchaseAsync(
            Purchase(
                player.UserId,
                droppedOffer.ShopItemId,
                1,
                currentDate,
                now,
                null,
                NormalShopCatalog.DailyShopCategory),
            CancellationToken.None);

        Assert.Equal(NormalShopPurchaseStatus.Replayed, replay.Status);
        Assert.Equal(responseJson, replay.ResponseJson);
        Assert.Null(replay.Offer);
        var assets = await scope.AssetSettlements.GetAssetsAsync(
            player.UserId,
            CancellationToken.None);
        Assert.Equal(0, assets.OrdinaryCoin);
        Assert.Empty(assets.Items);
    }

    private static NormalShopPurchaseRequest Purchase(
        long userId,
        int shopItemId,
        int purchaseNum,
        DateOnly serverDate,
        DateTimeOffset requestedAtUtc,
        string? operationId,
        int shopCategory = NormalShopCatalog.NormalShopCategory) =>
        new(
            userId,
            shopCategory,
            shopItemId,
            purchaseNum,
            serverDate,
            requestedAtUtc,
            new JsonObject { ["result"] = "stored" },
            operationId);

    private static NormalShopOffer GetOffer(NormalShopCatalog catalog, int shopItemId)
    {
        var offer = catalog.FindNormalOffer(shopItemId);
        Assert.NotNull(offer);
        return offer!;
    }

    private static NormalShopOffer GetItemOffer(NormalShopCatalog catalog, int shopItemId)
    {
        var offer = catalog.FindItemOffer(shopItemId);
        Assert.NotNull(offer);
        return offer!;
    }

    private static async Task AssertConcurrentLimitedPurchaseStateAsync(
        PostgresNormalShopScope scope,
        long userId,
        DateOnly serverDate,
        NormalShopOffer offer,
        string completedOperationId,
        string failedOperationId,
        string completedResponseJson)
    {
        var assets = await scope.AssetSettlements.GetAssetsAsync(
            userId,
            CancellationToken.None);
        if (offer.ShopCategory == NormalShopCatalog.ItemShopCategory)
        {
            Assert.Equal(offer.OrdinaryCoinPrice * offer.PlayerLimit, assets.FreeCoin);
            Assert.Equal(0, assets.OrdinaryCoin);
        }
        else
        {
            Assert.Equal(offer.OrdinaryCoinPrice * offer.PlayerLimit, assets.OrdinaryCoin);
            Assert.Equal(0, assets.FreeCoin);
        }
        var reward = Assert.Single(assets.Items);
        Assert.Equal(offer.RewardItemId, reward.ItemId);
        Assert.Equal(offer.RewardAmount * offer.PlayerLimit, reward.Amount);

        var expectedScopeDate = NormalShopCatalog.GetPurchaseLimitScopeDate(
            offer.ShopCategory,
            serverDate);
        Assert.Equal(1L, await scope.ScalarAsync<long>(
            "SELECT COUNT(*) FROM normal_shop_orders WHERE user_id = @user_id AND shop_category = @shop_category AND shop_item_id = @shop_item_id;",
            new NpgsqlParameter("user_id", userId),
            new NpgsqlParameter("shop_category", offer.ShopCategory),
            new NpgsqlParameter("shop_item_id", offer.ShopItemId)));
        Assert.Equal(1L, await scope.ScalarAsync<long>(
            "SELECT COUNT(*) FROM normal_shop_orders WHERE user_id = @user_id AND shop_category = @shop_category AND scope_date = @scope_date AND shop_item_id = @shop_item_id AND purchase_num = @limit AND response_json = @response_json;",
            new NpgsqlParameter("user_id", userId),
            new NpgsqlParameter("shop_category", offer.ShopCategory),
            new NpgsqlParameter("scope_date", expectedScopeDate),
            new NpgsqlParameter("shop_item_id", offer.ShopItemId),
            new NpgsqlParameter("limit", offer.PlayerLimit),
            new NpgsqlParameter("response_json", completedResponseJson)));
        Assert.Equal(1L, await scope.ScalarAsync<long>(
            "SELECT COUNT(*) FROM normal_shop_purchase_limits WHERE user_id = @user_id AND shop_category = @shop_category AND shop_item_id = @shop_item_id;",
            new NpgsqlParameter("user_id", userId),
            new NpgsqlParameter("shop_category", offer.ShopCategory),
            new NpgsqlParameter("shop_item_id", offer.ShopItemId)));
        Assert.Equal(1L, await scope.ScalarAsync<long>(
            "SELECT COUNT(*) FROM normal_shop_purchase_limits WHERE user_id = @user_id AND shop_category = @shop_category AND scope_date = @scope_date AND shop_item_id = @shop_item_id AND purchase_count = @limit AND last_purchase_at IS NOT NULL;",
            new NpgsqlParameter("user_id", userId),
            new NpgsqlParameter("shop_category", offer.ShopCategory),
            new NpgsqlParameter("scope_date", expectedScopeDate),
            new NpgsqlParameter("shop_item_id", offer.ShopItemId),
            new NpgsqlParameter("limit", offer.PlayerLimit)));
        Assert.Equal(1L, await scope.ScalarAsync<long>(
            "SELECT COUNT(*) FROM player_asset_transactions WHERE user_id = @user_id AND source_kind = 'normal_shop' AND source_id = @shop_item_id;",
            new NpgsqlParameter("user_id", userId),
            new NpgsqlParameter("shop_item_id", offer.ShopItemId)));
        Assert.Equal(2L, await scope.ScalarAsync<long>(
            "SELECT COUNT(*) FROM player_asset_ledger WHERE user_id = @user_id AND source_kind = 'normal_shop' AND source_id = @shop_item_id;",
            new NpgsqlParameter("user_id", userId),
            new NpgsqlParameter("shop_item_id", offer.ShopItemId)));
        Assert.Equal(1L, await scope.ScalarAsync<long>(
            "SELECT COUNT(*) FROM player_asset_ledger WHERE user_id = @user_id AND source_kind = 'normal_shop' AND source_id = @shop_item_id AND assortment_type = @payment_type AND asset_id = @payment_id AND delta = @payment_delta;",
            new NpgsqlParameter("user_id", userId),
            new NpgsqlParameter("shop_item_id", offer.ShopItemId),
            new NpgsqlParameter("payment_type", offer.PaymentAssortmentType),
            new NpgsqlParameter("payment_id", offer.PaymentAssetId),
            new NpgsqlParameter("payment_delta", -offer.OrdinaryCoinPrice * offer.PlayerLimit)));
        Assert.Equal(1L, await scope.ScalarAsync<long>(
            "SELECT COUNT(*) FROM player_asset_ledger WHERE user_id = @user_id AND source_kind = 'normal_shop' AND source_id = @shop_item_id AND assortment_type = @reward_type AND asset_id = @reward_id AND delta = @reward_delta;",
            new NpgsqlParameter("user_id", userId),
            new NpgsqlParameter("shop_item_id", offer.ShopItemId),
            new NpgsqlParameter("reward_type", NormalShopCatalog.ItemAssortmentType),
            new NpgsqlParameter("reward_id", offer.RewardItemId),
            new NpgsqlParameter("reward_delta", offer.RewardAmount * offer.PlayerLimit)));
        Assert.Equal(1, await scope.CountOperationsAsync(
            userId,
            completedOperationId,
            "completed"));
        Assert.Equal(1, await scope.CountOperationsAsync(
            userId,
            failedOperationId,
            "failed"));
        Assert.Equal(2L, await scope.ScalarAsync<long>(
            "SELECT COUNT(*) FROM player_operations WHERE user_id = @user_id AND route = 'shop/buy_item';",
            new NpgsqlParameter("user_id", userId)));
        var completedOperation = await scope.ReadOperationAsync(userId, completedOperationId);
        Assert.Equal("completed", completedOperation.State);
        Assert.Equal(string.Empty, completedOperation.ErrorCode);
        Assert.Equal(completedResponseJson, completedOperation.ResponseJson);
        var failedOperation = await scope.ReadOperationAsync(userId, failedOperationId);
        Assert.Equal("failed", failedOperation.State);
        Assert.Equal(NormalShopStore.PurchaseLimitErrorCode, failedOperation.ErrorCode);
        Assert.Equal(NormalShopStore.PurchaseLimitResponseJson, failedOperation.ResponseJson);
    }

    private sealed class PostgresNormalShopScope : IAsyncDisposable
    {
        private readonly string schemaName;
        private readonly string schemaConnectionString;

        private PostgresNormalShopScope(
            string schemaName,
            string schemaConnectionString,
            IConfiguration configuration,
            NormalShopCatalog catalog,
            PostgresPlayerStore players,
            PostgresPlayerAssetStore assetSettlements,
            PostgresNormalShopStore store)
        {
            this.schemaName = schemaName;
            this.schemaConnectionString = schemaConnectionString;
            Configuration = configuration;
            Catalog = catalog;
            Players = players;
            AssetSettlements = assetSettlements;
            Store = store;
        }

        public IConfiguration Configuration { get; }

        public NormalShopCatalog Catalog { get; }

        public PostgresPlayerStore Players { get; }

        public PostgresPlayerAssetStore AssetSettlements { get; }

        public PostgresNormalShopStore Store { get; }

        public static async Task<PostgresNormalShopScope> CreateAsync(
            int? maximumMigrationVersion = null)
        {
            var schemaConnectionString = PostgresTestEnvironment.RequireConnectionString();
            var schemaName = $"lostflag_normal_shop_{Guid.NewGuid():N}";
            try
            {
                await using var connection = new NpgsqlConnection(schemaConnectionString);
                await connection.OpenAsync();
                await using var command = new NpgsqlCommand(
                    $"CREATE SCHEMA \"{schemaName}\";",
                    connection);
                await command.ExecuteNonQueryAsync();
            }
            catch (NpgsqlException exception)
            {
                throw PostgresTestEnvironment.Unavailable(exception);
            }

            var connectionString = new NpgsqlConnectionStringBuilder(schemaConnectionString)
            {
                SearchPath = schemaName,
                ApplicationName = schemaName
            }.ConnectionString;
            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ConnectionStrings:LostFlag"] = connectionString
                })
                .Build();
            if (maximumMigrationVersion is { } version)
            {
                await PostgresTestEnvironment.ApplyMigrationsThroughAsync(
                    configuration,
                    version,
                    CancellationToken.None);
            }
            else
            {
                await PostgresTestEnvironment.MigrateAsync(
                    configuration,
                    CancellationToken.None);
            }
            var players = new PostgresPlayerStore(configuration);
            await players.InitializeAsync(CancellationToken.None);
            var assetSettlements = new PostgresPlayerAssetStore(configuration);
            await assetSettlements.InitializeAsync(CancellationToken.None);
            var catalog = new NormalShopCatalog();
            var store = new PostgresNormalShopStore(configuration, assetSettlements, catalog);
            return new PostgresNormalShopScope(
                schemaName,
                schemaConnectionString,
                configuration,
                catalog,
                players,
                assetSettlements,
                store);
        }

        public async Task<PlayerRecord> CreatePlayerAsync()
        {
            var pending = await Players.GetOrCreatePendingAsync(
                $"normal-shop-{Guid.NewGuid():N}",
                CancellationToken.None);
            await Players.MarkCreatedAsync(
                pending.UserId,
                pending.AccessToken,
                CancellationToken.None);
            return await Players.LoginAsync(pending.UserId, CancellationToken.None);
        }

        public async Task GrantOrdinaryCoinAsync(long userId, long amount)
        {
            var result = await AssetSettlements.TransactAsync(
                new PlayerAssetTransactionCommand(
                    userId,
                    $"normal-shop-seed-{Guid.NewGuid():N}",
                    $"normal-shop-seed-request-{Guid.NewGuid():N}",
                    "normal_shop_test_seed",
                    1,
                    [new PlayerAssetMutation(NormalShopCatalog.OrdinaryCoinAssortmentType, 0, amount)],
                    "{}",
                    new DateTimeOffset(2026, 8, 27, 0, 0, 0, TimeSpan.Zero)),
                CancellationToken.None);
            Assert.Equal(PlayerAssetTransactionStatus.Completed, result.Status);
        }

        public async Task GrantFreeCoinAsync(long userId, long amount)
        {
            var result = await AssetSettlements.TransactAsync(
                new PlayerAssetTransactionCommand(
                    userId,
                    $"item-shop-seed-{Guid.NewGuid():N}",
                    $"item-shop-seed-request-{Guid.NewGuid():N}",
                    "normal_shop_test_seed",
                    1,
                    [new PlayerAssetMutation(
                        NormalShopCatalog.FreePreciousCoinAssortmentType,
                        NormalShopCatalog.FreePreciousCoinAssetId,
                        amount)],
                    "{}",
                    new DateTimeOffset(2026, 8, 27, 0, 0, 0, TimeSpan.Zero)),
                CancellationToken.None);
            Assert.Equal(PlayerAssetTransactionStatus.Completed, result.Status);
        }

        public async Task<int> CountAsync(string sql, long userId)
        {
            await using var connection = new NpgsqlConnection(
                Configuration.GetConnectionString("LostFlag"));
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(sql, connection);
            command.Parameters.AddWithValue("user_id", userId);
            return Convert.ToInt32(await command.ExecuteScalarAsync());
        }

        public async Task ExecuteAsync(string sql, params NpgsqlParameter[] parameters)
        {
            await using var connection = new NpgsqlConnection(
                Configuration.GetConnectionString("LostFlag"));
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(sql, connection);
            command.Parameters.AddRange(parameters);
            await command.ExecuteNonQueryAsync();
        }

        public async Task<T> ScalarAsync<T>(
            string sql,
            params NpgsqlParameter[] parameters)
        {
            await using var connection = new NpgsqlConnection(
                Configuration.GetConnectionString("LostFlag"));
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(sql, connection);
            command.Parameters.AddRange(parameters);
            var value = await command.ExecuteScalarAsync();
            return value is T typed
                ? typed
                : throw new InvalidOperationException(
                    $"Expected scalar value of type {typeof(T).Name}.");
        }

        public async Task<int> CountOperationsAsync(long userId, string operationId, string state)
        {
            const string sql =
                """
                SELECT COUNT(*)
                FROM player_operations
                WHERE user_id = @user_id
                  AND route = 'shop/buy_item'
                  AND operation_id = @operation_id
                  AND state = @state;
                """;
            await using var connection = new NpgsqlConnection(
                Configuration.GetConnectionString("LostFlag"));
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(sql, connection);
            command.Parameters.AddWithValue("user_id", userId);
            command.Parameters.AddWithValue("operation_id", operationId);
            command.Parameters.AddWithValue("state", state);
            return Convert.ToInt32(await command.ExecuteScalarAsync());
        }

        public async Task<PlayerAssetLockLease> HoldPlayerAssetLockAsync(long userId)
        {
            var connectionString = new NpgsqlConnectionStringBuilder(schemaConnectionString)
            {
                SearchPath = schemaName,
                ApplicationName = $"{schemaName}-blocker"
            }.ConnectionString;
            var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync();
            var transaction = await connection.BeginTransactionAsync();
            try
            {
                await PostgresPlayerAssetLock.AcquireAsync(
                    connection,
                    transaction,
                    userId,
                    CancellationToken.None);
                return new PlayerAssetLockLease(connection, transaction);
            }
            catch
            {
                await transaction.DisposeAsync();
                await connection.DisposeAsync();
                throw;
            }
        }

        public async Task<bool> WaitForBlockedConnectionsAsync(
            int blockerProcessId,
            int expectedCount,
            TimeSpan timeout)
        {
            var deadline = DateTimeOffset.UtcNow + timeout;
            await using var connection = new NpgsqlConnection(schemaConnectionString);
            await connection.OpenAsync();
            const string sql =
                """
                SELECT COUNT(DISTINCT activity.pid)
                FROM pg_stat_activity AS activity
                INNER JOIN pg_locks AS locks ON locks.pid = activity.pid
                WHERE activity.datname = current_database()
                  AND activity.application_name = @application_name
                  AND locks.locktype = 'advisory'
                  AND locks.granted = FALSE
                  AND @blocker_pid = ANY (pg_blocking_pids(activity.pid));
                """;
            await using var command = new NpgsqlCommand(sql, connection);
            command.Parameters.AddWithValue("application_name", schemaName);
            command.Parameters.AddWithValue("blocker_pid", blockerProcessId);
            while (DateTimeOffset.UtcNow < deadline)
            {
                if (Convert.ToInt32(await command.ExecuteScalarAsync()) >= expectedCount)
                {
                    return true;
                }

                await Task.Delay(TimeSpan.FromMilliseconds(25));
            }

            return false;
        }

        public async Task<StoredOperation> ReadOperationAsync(long userId, string operationId)
        {
            const string sql =
                """
                SELECT state, error_code, response_json
                FROM player_operations
                WHERE user_id = @user_id
                  AND route = 'shop/buy_item'
                  AND operation_id = @operation_id;
                """;
            await using var connection = new NpgsqlConnection(
                Configuration.GetConnectionString("LostFlag"));
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(sql, connection);
            command.Parameters.AddWithValue("user_id", userId);
            command.Parameters.AddWithValue("operation_id", operationId);
            await using var reader = await command.ExecuteReaderAsync();
            if (!await reader.ReadAsync())
            {
                throw new InvalidOperationException("The expected player operation was not stored.");
            }

            return new StoredOperation(
                reader.GetString(0),
                reader.IsDBNull(1) ? string.Empty : reader.GetString(1),
                reader.GetString(2));
        }

        public Task<string> ReadConcurrentPurchasePersistenceSnapshotAsync(
            long userId,
            int shopCategory,
            int shopItemId,
            DateOnly serverDate) =>
            ScalarAsync<string>(
                """
                SELECT jsonb_build_object(
                    'daily_snapshots', COALESCE((
                        SELECT jsonb_agg(to_jsonb(snapshot_row) ORDER BY server_date)
                        FROM normal_shop_daily_snapshots AS snapshot_row
                        WHERE user_id = @user_id
                          AND catalog_version = @catalog_version
                          AND server_date = @server_date
                    ), '[]'::jsonb),
                    'balances', COALESCE((
                        SELECT jsonb_agg(to_jsonb(balance_row) ORDER BY assortment_type, asset_id)
                        FROM player_asset_balances AS balance_row
                        WHERE user_id = @user_id
                    ), '[]'::jsonb),
                    'limits', COALESCE((
                        SELECT jsonb_agg(to_jsonb(limit_row) ORDER BY scope_date, shop_item_id)
                        FROM normal_shop_purchase_limits AS limit_row
                        WHERE user_id = @user_id
                          AND shop_category = @shop_category
                          AND shop_item_id = @shop_item_id
                    ), '[]'::jsonb),
                    'orders', COALESCE((
                        SELECT jsonb_agg(to_jsonb(order_row) ORDER BY created_at, order_id)
                        FROM normal_shop_orders AS order_row
                        WHERE user_id = @user_id
                          AND shop_category = @shop_category
                          AND shop_item_id = @shop_item_id
                    ), '[]'::jsonb),
                    'asset_transactions', COALESCE((
                        SELECT jsonb_agg(to_jsonb(transaction_row) ORDER BY transaction_id)
                        FROM player_asset_transactions AS transaction_row
                        WHERE user_id = @user_id
                          AND source_kind = 'normal_shop'
                          AND source_id = @shop_item_id
                    ), '[]'::jsonb),
                    'asset_ledger', COALESCE((
                        SELECT jsonb_agg(to_jsonb(ledger_row) ORDER BY ledger_id)
                        FROM player_asset_ledger AS ledger_row
                        WHERE user_id = @user_id
                          AND source_kind = 'normal_shop'
                          AND source_id = @shop_item_id
                    ), '[]'::jsonb),
                    'operations', COALESCE((
                        SELECT jsonb_agg(to_jsonb(operation_row) ORDER BY operation_id)
                        FROM player_operations AS operation_row
                        WHERE user_id = @user_id
                          AND route = 'shop/buy_item'
                    ), '[]'::jsonb)
                )::text;
                """,
                new NpgsqlParameter("user_id", userId),
                new NpgsqlParameter("catalog_version", NormalShopCatalog.Version),
                new NpgsqlParameter("server_date", serverDate),
                new NpgsqlParameter("shop_category", shopCategory),
                new NpgsqlParameter("shop_item_id", shopItemId));

        public async ValueTask DisposeAsync()
        {
            await using var connection = new NpgsqlConnection(schemaConnectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(
                $"DROP SCHEMA IF EXISTS \"{schemaName}\" CASCADE;",
                connection);
            await command.ExecuteNonQueryAsync();
        }
    }

    private sealed class PlayerAssetLockLease(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction) : IAsyncDisposable
    {
        public int ProcessId => connection.ProcessID;

        public async ValueTask DisposeAsync()
        {
            await transaction.RollbackAsync();
            await transaction.DisposeAsync();
            await connection.DisposeAsync();
        }
    }

    private sealed record StoredOperation(string State, string ErrorCode, string ResponseJson);
}
