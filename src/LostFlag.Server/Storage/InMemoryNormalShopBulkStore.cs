using LostFlag.Server.Application;

namespace LostFlag.Server.Storage;

internal sealed partial class InMemoryNormalShopStore
{
    private readonly Dictionary<(long UserId, string QuoteId), NormalShopBulkQuote> bulkQuotes = [];
    private readonly Dictionary<(long UserId, string RequestId), (string Fingerprint, NormalShopBulkResult Result)> bulkReceipts = [];

    public async Task<NormalShopBulkQuote> QuoteAsync(long userId, int category, DateOnly date, DateTimeOffset now,
        string? releaseRevision, NormalShopCatalog catalog, CancellationToken ct, bool includeCommonKey = false)
    {
        if (includeCommonKey) throw new InvalidOperationException("Common-key purchases require PostgreSQL storage.");
        NormalShopBulkPolicy.RequireCategory(category);
        await gate.WaitAsync(ct);
        try
        {
            var state = BuildState(userId, date, GetOrCreateDailyOffers(userId, date, catalog));
            var assets = await assetTransactions.GetAssetsAsync(userId, ct);
            var quote = NormalShopBulkPolicy.Create(category, date, now, releaseRevision, catalog, state,
                GetOrCreateDailySnapshot(userId, date, catalog).RefreshSequence, assets);
            bulkQuotes[(userId, quote.QuoteId)] = quote;
            return quote;
        }
        finally { gate.Release(); }
    }

    public async Task<NormalShopBulkResult> BuyBulkAsync(NormalShopBulkBuyRequest request, NormalShopCatalog catalog,
        Func<IReadOnlyList<NormalShopBulkLine>, PlayerAssetBalances, string> responseFactory, CancellationToken ct)
    {
        if (request.IncludeCommonKey) throw new InvalidOperationException("Common-key purchases require PostgreSQL storage.");
        NormalShopBulkPolicy.RequireCategory(request.ShopCategory);
        await gate.WaitAsync(ct);
        try
        {
            var fingerprint = NormalShopBulkPolicy.BuyFingerprint(request);
            var key = (request.UserId, request.RequestId);
            if (bulkReceipts.TryGetValue(key, out var receipt))
                return receipt.Fingerprint == fingerprint ? receipt.Result : new(null, "normal_shop_bulk_operation_conflict");
            NormalShopBulkResult Fail(string code)
            {
                var failed = new NormalShopBulkResult(null, code);
                bulkReceipts[key] = (fingerprint, failed);
                return failed;
            }
            if (!bulkQuotes.TryGetValue((request.UserId, request.QuoteId), out var quote) ||
                quote.ShopCategory != request.ShopCategory || quote.ServerDate != request.ServerDate ||
                request.RequestedAtUtc >= quote.ExpiresAtUtc)
                return Fail("normal_shop_bulk_requote_required");
            var state = BuildState(request.UserId, request.ServerDate, GetOrCreateDailyOffers(request.UserId, request.ServerDate, catalog));
            var offers = NormalShopBulkPolicy.Offers(request.ShopCategory, catalog, state);
            var refresh = GetOrCreateDailySnapshot(request.UserId, request.ServerDate, catalog).RefreshSequence;
            if (quote.Snapshot != NormalShopBulkPolicy.Snapshot(request.ShopCategory, request.ServerDate, request.ReleaseRevision, offers, state, refresh))
                return Fail("normal_shop_bulk_requote_required");
            var assets = await assetTransactions.GetAssetsAsync(request.UserId, ct);
            var current = NormalShopBulkPolicy.Create(request.ShopCategory, request.ServerDate, request.RequestedAtUtc,
                request.ReleaseRevision, catalog, state, refresh, assets);
            if (current.Items.Count == 0) return Fail("normal_shop_bulk_empty");
            if (!current.CanPurchase) return Fail("normal_shop_bulk_insufficient_balance");
            // All debits and grants are one asset operation, never one operation per product.
            var command = new PlayerAssetTransactionCommand(request.UserId, NormalShopBulkPolicy.AssetOperationKey(request.RequestId),
                fingerprint, "normal_shop_bulk", request.ShopCategory, NormalShopBulkPolicy.Mutations(current, offers), "{}", request.RequestedAtUtc)
            { ResponseFactory = after => responseFactory(current.Items, after) };
            var result = await assetTransactions.TransactAsync(command, ct);
            if (result.Status == PlayerAssetTransactionStatus.InsufficientBalance)
                return Fail("normal_shop_bulk_insufficient_balance");
            if (result.Status is not (PlayerAssetTransactionStatus.Completed or PlayerAssetTransactionStatus.Replayed))
                throw new InvalidOperationException("New bulk asset operation did not complete.");
            foreach (var line in current.Items)
            {
                var count = state.Purchases.GetValueOrDefault(line.ShopItemId)?.PurchaseCount ?? 0;
                purchases[(request.UserId, request.ShopCategory, ScopeDate(request.ShopCategory, request.ServerDate), line.ShopItemId)] =
                    new NormalShopPurchaseState(checked(count + line.PurchaseNum), request.RequestedAtUtc);
            }
            var completed = new NormalShopBulkResult(result.ResponseJson);
            bulkReceipts[key] = (fingerprint, completed);
            return completed;
        }
        finally { gate.Release(); }
    }
}
