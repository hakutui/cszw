using System.Text.Json;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using Npgsql;

namespace LostFlag.Server.Storage;

internal sealed partial class PostgresNormalShopStore
{
    internal async Task<int> CommonKeyPurchaseCountAsync(long userId, DateTimeOffset now, CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        await PostgresPlayerAssetLock.AcquireAsync(connection, transaction, userId, ct);
        var purchases = await RuinKeyShopService.ReadPurchasesAsync(connection, transaction, userId, now, ct);
        await transaction.CommitAsync(ct);
        return purchases.GetValueOrDefault(RuinCommonKeyShopCatalog.OfferId);
    }
    public async Task<NormalShopBulkQuote> QuoteAsync(long userId, int category, DateOnly date, DateTimeOffset now,
        string? releaseRevision, NormalShopCatalog catalog, CancellationToken ct, bool includeCommonKey = false)
    {
        NormalShopBulkPolicy.RequireCategory(category);
        await using var connection = await OpenAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        await PostgresPlayerAssetLock.AcquireAsync(connection, transaction, userId, ct);
        var (state, refresh) = await ReadBulkStateAsync(connection, transaction, userId, date, catalog, ct);
        if (category == 3 && includeCommonKey)
            state = await WithCommonKeyStateAsync(connection, transaction, userId, now, state, ct);
        var assets = await assetTransactions.ReadInTransactionAsync(connection, transaction, userId, false, ct);
        var quote = NormalShopBulkPolicy.Create(category, date, now, releaseRevision, catalog, state, refresh, assets, includeCommonKey);
        await PostgresPlayerOperationStore.ClaimAsync(connection, transaction, userId, NormalShopBulkPolicy.QuoteRoute,
            quote.QuoteId, NormalShopBulkPolicy.QuoteFingerprint, now, ct);
        await PostgresPlayerOperationStore.CompleteAsync(connection, transaction, userId, NormalShopBulkPolicy.QuoteRoute,
            quote.QuoteId, NormalShopBulkPolicy.QuoteFingerprint, JsonSerializer.Serialize(quote), now, ct);
        await transaction.CommitAsync(ct);
        return quote;
    }

    public async Task<NormalShopBulkResult> BuyBulkAsync(NormalShopBulkBuyRequest request, NormalShopCatalog catalog,
        Func<IReadOnlyList<NormalShopBulkLine>, PlayerAssetBalances, string> responseFactory, CancellationToken ct)
    {
        NormalShopBulkPolicy.RequireCategory(request.ShopCategory);
        await using var connection = await OpenAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        await PostgresPlayerAssetLock.AcquireAsync(connection, transaction, request.UserId, ct);
        if (request.UtcNow is { } utcNow)
        {
            var now = utcNow();
            request = request with
            {
                RequestedAtUtc = now, ServerDate = ShopBusinessCalendar.GetBusinessDate(now),
                IncludeCommonKey = request.CommonKeyAvailability?.Invoke(now) ?? request.IncludeCommonKey
            };
        }
        var fingerprint = NormalShopBulkPolicy.BuyFingerprint(request);
        var operation = await PostgresPlayerOperationStore.ClaimAsync(connection, transaction, request.UserId,
            NormalShopBulkPolicy.BuyRoute, request.RequestId, fingerprint, request.RequestedAtUtc, ct);
        if (operation.Status != PostgresPlayerOperationClaimStatus.Started)
        {
            await transaction.CommitAsync(ct);
            return operation.Status switch
            {
                PostgresPlayerOperationClaimStatus.Replayed => new(operation.ResponseJson),
                PostgresPlayerOperationClaimStatus.Failed => new(null, operation.ErrorCode),
                PostgresPlayerOperationClaimStatus.Conflict => new(null, "normal_shop_bulk_operation_conflict"),
                _ => new(null, "operation_in_progress")
            };
        }
        async Task<NormalShopBulkResult> Fail(string code)
        {
            await PostgresPlayerOperationStore.FailAsync(connection, transaction, request.UserId,
                NormalShopBulkPolicy.BuyRoute, request.RequestId, fingerprint, "{}", code, request.RequestedAtUtc, ct);
            await transaction.CommitAsync(ct);
            return new(null, code);
        }
        var quoteJson = await PostgresPlayerOperationStore.ReadCompletedAsync(connection, transaction, request.UserId,
            NormalShopBulkPolicy.QuoteRoute, request.QuoteId, NormalShopBulkPolicy.QuoteFingerprint, ct);
        var quote = quoteJson is null ? null : JsonSerializer.Deserialize<NormalShopBulkQuote>(quoteJson);
        if (quote is null || quote.ShopCategory != request.ShopCategory || quote.ServerDate != request.ServerDate ||
            request.RequestedAtUtc >= quote.ExpiresAtUtc)
            return await Fail("normal_shop_bulk_requote_required");
        var (state, refresh) = await ReadBulkStateAsync(connection, transaction, request.UserId, request.ServerDate, catalog, ct);
        if (request.ShopCategory == 3 && request.IncludeCommonKey)
            state = await WithCommonKeyStateAsync(connection, transaction, request.UserId, request.RequestedAtUtc, state, ct);
        var offers = NormalShopBulkPolicy.Offers(request.ShopCategory, catalog, state, request.IncludeCommonKey);
        if (quote.Snapshot != NormalShopBulkPolicy.Snapshot(request.ShopCategory, request.ServerDate,
                request.ReleaseRevision, offers, state, refresh))
            return await Fail("normal_shop_bulk_requote_required");
        var assets = await assetTransactions.ReadInTransactionAsync(connection, transaction, request.UserId, false, ct);
        var current = NormalShopBulkPolicy.Create(request.ShopCategory, request.ServerDate, request.RequestedAtUtc,
            request.ReleaseRevision, catalog, state, refresh, assets, request.IncludeCommonKey);
        if (!current.Costs.Select(cost => (cost.AssortmentType, cost.AssetId, cost.Required))
                .SequenceEqual(quote.Costs.Select(cost => (cost.AssortmentType, cost.AssetId, cost.Required))))
            return await Fail("normal_shop_bulk_requote_required");
        if (current.Items.Count == 0) return await Fail("normal_shop_bulk_empty");
        if (!current.CanPurchase) return await Fail("normal_shop_bulk_insufficient_balance");
        var assetCommand = new PlayerAssetTransactionCommand(request.UserId,
            NormalShopBulkPolicy.AssetOperationKey(request.RequestId), fingerprint, "normal_shop_bulk", request.ShopCategory,
            NormalShopBulkPolicy.Mutations(current, offers), "{}", request.RequestedAtUtc)
        { ResponseFactory = after =>
            {
                var response = JsonNode.Parse(responseFactory(current.Items, after))!.AsObject();
                response["purchased_items"] = new JsonArray(current.Items.Select(line => (JsonNode)new JsonObject
                    { ["shop_item_id"] = line.ShopItemId, ["purchase_num"] = line.PurchaseNum }).ToArray());
                return response.ToJsonString();
            } };
        var result = await assetTransactions.TransactInTransactionAsync(connection, transaction, assetCommand, ct);
        if (result.Status == PlayerAssetTransactionStatus.InsufficientBalance)
            return await Fail("normal_shop_bulk_insufficient_balance");
        if (result.Status != PlayerAssetTransactionStatus.Completed)
            throw new InvalidOperationException("New bulk asset transaction did not complete.");
        foreach (var line in current.Items.Where(line => line.ShopItemId != RuinCommonKeyShopCatalog.OfferId))
        {
            var scope = ScopeDate(request.ShopCategory, request.ServerDate);
            await EnsurePurchaseRowAsync(connection, transaction, request.UserId, request.ShopCategory, scope,
                line.ShopItemId, request.RequestedAtUtc, ct);
            var count = state.Purchases.GetValueOrDefault(line.ShopItemId)?.PurchaseCount ?? 0;
            await UpdatePurchaseStateAsync(connection, transaction, request.UserId, request.ShopCategory, scope,
                line.ShopItemId, checked(count + line.PurchaseNum), request.RequestedAtUtc, ct);
        }
        var response = result.ResponseJson ?? throw new InvalidOperationException("Bulk receipt is missing.");
        await PostgresPlayerOperationStore.CompleteAsync(connection, transaction, request.UserId, NormalShopBulkPolicy.BuyRoute,
            request.RequestId, fingerprint, response, request.RequestedAtUtc, ct);
        await transaction.CommitAsync(ct);
        return new(response);
    }

    private async Task<(NormalShopPlayerState State, int Refresh)> ReadBulkStateAsync(NpgsqlConnection connection,
        NpgsqlTransaction transaction, long userId, DateOnly date, NormalShopCatalog catalog, CancellationToken ct)
    {
        var daily = await GetOrCreateDailyOffersAsync(connection, transaction, userId, date, catalog, ct);
        var purchases = await ReadPurchaseStatesAsync(connection, transaction, userId, date, ct);
        var snapshot = await ReadDailySnapshotForUpdateAsync(connection, transaction, userId, date, catalog, ct);
        return (new NormalShopPlayerState(daily, purchases), snapshot.RefreshSequence);
    }

    private static async Task<NormalShopPlayerState> WithCommonKeyStateAsync(NpgsqlConnection connection,
        NpgsqlTransaction transaction, long userId, DateTimeOffset now, NormalShopPlayerState state, CancellationToken ct)
    {
        var purchases = await RuinKeyShopService.ReadPurchasesAsync(connection, transaction, userId, now, ct);
        return state with
        {
            CommonKeyPurchaseCount = purchases.GetValueOrDefault(RuinCommonKeyShopCatalog.OfferId),
            CommonKeyMonthStart = RuinCommonKeyShopCatalog.MonthStart(now)
        };
    }
}
