using System.Text.Json.Nodes;
using System.Runtime.CompilerServices;
using LostFlag.Server.Application;
using Npgsql;

namespace LostFlag.Server.Storage;

internal sealed partial class NormalShopStore
{
    internal const string OperationRoute = "shop/buy_item";
    internal const string InsufficientCoinErrorCode = "normal_shop_insufficient_coin";
    internal const string InsufficientCoinErrorMessage = "普通金币不足，无法购买该商品。";
    internal const string InsufficientCoinResponseJson =
        "{\"code\":\"normal_shop_insufficient_coin\",\"mes\":\"普通金币不足，无法购买该商品。\"}";
    internal const string InsufficientFreeCoinErrorCode = "normal_shop_insufficient_free_coin";
    internal const string InsufficientFreeCoinErrorMessage = "免费宝珠不足，无法购买该商品。";
    internal const string InsufficientFreeCoinResponseJson =
        "{\"code\":\"normal_shop_insufficient_free_coin\",\"mes\":\"免费宝珠不足，无法购买该商品。\"}";
    internal const string InsufficientMikujiErrorCode = "normal_shop_insufficient_mikuji";
    internal const string InsufficientMaterialErrorCode = "normal_shop_insufficient_material";
    internal const string InsufficientMaterialErrorMessage = "誉之器不足，无法兑换。";
    internal const string InsufficientMaterialResponseJson =
        "{\"code\":\"normal_shop_insufficient_material\",\"mes\":\"誉之器不足，无法兑换。\"}";
    internal const string InsufficientMikujiErrorMessage = "御签之缘不足，无法兑换该商品。";
    internal const string InsufficientMikujiResponseJson =
        "{\"code\":\"normal_shop_insufficient_mikuji\",\"mes\":\"御签之缘不足，无法兑换该商品。\"}";
    internal const string PurchaseLimitErrorCode = "normal_shop_purchase_limit_reached";
    internal const string PurchaseLimitErrorMessage = "该商品已达到个人购买上限。";
    internal const string PurchaseLimitResponseJson =
        "{\"code\":\"normal_shop_purchase_limit_reached\",\"mes\":\"该商品已达到个人购买上限。\"}";
    internal const string ItemUnavailableErrorCode = "normal_shop_item_unavailable";
    internal const string ItemUnavailableErrorMessage = "商品不存在或当前未上架。";
    internal const string ItemUnavailableResponseJson =
        "{\"code\":\"normal_shop_item_unavailable\",\"mes\":\"商品不存在或当前未上架。\"}";
    internal const string QuantityOverflowErrorCode = "normal_shop_quantity_overflow";
    internal const string QuantityOverflowErrorMessage = "购买数量超出可处理范围。";
    internal const string QuantityOverflowResponseJson =
        "{\"code\":\"normal_shop_quantity_overflow\",\"mes\":\"购买数量超出可处理范围。\"}";

    private static readonly ConditionalWeakTable<IPlayerAssetTransactionStore, InMemoryNormalShopStore>
        inMemoryStores = new();
    private readonly INormalShopStore inner;
    private readonly NormalShopCatalog defaultCatalog;

    public NormalShopStore(
        IConfiguration configuration,
        IPlayerAssetTransactionStore assetTransactions,
        NormalShopCatalog catalog)
    {
        defaultCatalog = catalog;
        inner = assetTransactions is PostgresPlayerAssetStore postgresAssets
            ? new PostgresNormalShopStore(configuration, postgresAssets)
            : inMemoryStores.GetValue(
                assetTransactions,
                store => new InMemoryNormalShopStore(store));
    }

    public Task<NormalShopPlayerState> GetStateAsync(
        long userId,
        DateOnly serverDate,
        CancellationToken cancellationToken) =>
        inner.GetStateAsync(userId, serverDate, defaultCatalog, cancellationToken);

    public Task<NormalShopPlayerState> GetStateAsync(
        long userId,
        DateOnly serverDate,
        NormalShopCatalog catalog,
        CancellationToken cancellationToken) =>
        inner.GetStateAsync(userId, serverDate, catalog, cancellationToken);

    public Task<NormalShopPlayerState> RefreshDailyAsync(
        long userId,
        DateOnly serverDate,
        CancellationToken cancellationToken) =>
        inner.RefreshDailyAsync(userId, serverDate, defaultCatalog, cancellationToken);

    public Task<NormalShopPlayerState> RefreshDailyAsync(
        long userId,
        DateOnly serverDate,
        NormalShopCatalog catalog,
        CancellationToken cancellationToken) =>
        inner.RefreshDailyAsync(userId, serverDate, catalog, cancellationToken);

    public Task<NormalShopPurchaseResult> PurchaseAsync(
        NormalShopPurchaseRequest request,
        CancellationToken cancellationToken) =>
        inner.PurchaseAsync(request, defaultCatalog, cancellationToken);

    public Task<NormalShopPurchaseResult> PurchaseAsync(
        NormalShopPurchaseRequest request,
        NormalShopCatalog catalog,
        CancellationToken cancellationToken) =>
        inner.PurchaseAsync(request, catalog, cancellationToken);

    internal static NormalShopPurchaseStatus GetInsufficientBalanceStatus(
        NormalShopOffer offer) =>
        offer.ShopItemId == NormalShopCatalog.HonorExchangeShopItemId
            ? NormalShopPurchaseStatus.InsufficientMaterial
            :
        offer.PaymentAssortmentType == PlayerAssetPolicy.DustAssortmentType
            ? NormalShopPurchaseStatus.InsufficientMikuji
            : offer.PaymentAssortmentType == NormalShopCatalog.FreePreciousCoinAssortmentType
            ? NormalShopPurchaseStatus.InsufficientFreeCoin
            : NormalShopPurchaseStatus.InsufficientCoin;

    internal static string GetInsufficientBalanceResponse(NormalShopOffer offer) =>
        offer.ShopItemId == NormalShopCatalog.HonorExchangeShopItemId
            ? InsufficientMaterialResponseJson
            :
        offer.PaymentAssortmentType == PlayerAssetPolicy.DustAssortmentType
            ? InsufficientMikujiResponseJson
            : offer.PaymentAssortmentType == NormalShopCatalog.FreePreciousCoinAssortmentType
            ? InsufficientFreeCoinResponseJson
            : InsufficientCoinResponseJson;

    internal static string GetInsufficientBalanceErrorCode(NormalShopOffer offer) =>
        offer.ShopItemId == NormalShopCatalog.HonorExchangeShopItemId
            ? InsufficientMaterialErrorCode
            :
        offer.PaymentAssortmentType == PlayerAssetPolicy.DustAssortmentType
            ? InsufficientMikujiErrorCode
            : offer.PaymentAssortmentType == NormalShopCatalog.FreePreciousCoinAssortmentType
            ? InsufficientFreeCoinErrorCode
            : InsufficientCoinErrorCode;
}

internal sealed record NormalShopPurchaseState(
    int PurchaseCount,
    DateTimeOffset? LastPurchaseAtUtc);

internal sealed record NormalShopPlayerState(
    IReadOnlyList<NormalShopOffer> DailyOffers,
    IReadOnlyDictionary<int, NormalShopPurchaseState> Purchases)
{
    internal int CommonKeyPurchaseCount { get; init; }
    internal DateTimeOffset? CommonKeyMonthStart { get; init; }
}

internal sealed record NormalShopPurchaseRequest(
    long UserId,
    int ShopCategory,
    int ShopItemId,
    int PurchaseNum,
    DateOnly ServerDate,
    DateTimeOffset RequestedAtUtc,
    JsonObject ResponseSnapshot,
    string? OperationId = null,
    Guid? ContentReleaseRevisionId = null,
    Func<PlayerAssetBalances, string>? ResponseFactory = null);

internal enum NormalShopPurchaseStatus
{
    Completed,
    Replayed,
    Conflict,
    OperationInProgress,
    InsufficientCoin,
    InsufficientFreeCoin,
    InsufficientMikuji,
    LimitReached,
    ItemUnavailable,
    InvalidQuantity,
    Overflow,
    InsufficientMaterial
}

internal sealed record NormalShopPurchaseResult(
    NormalShopPurchaseStatus Status,
    NormalShopOffer? Offer,
    string? ResponseJson,
    PlayerAssetBalances? AfterAssets = null);

internal partial interface INormalShopStore
{
    Task<NormalShopPlayerState> GetStateAsync(
        long userId,
        DateOnly serverDate,
        NormalShopCatalog catalog,
        CancellationToken cancellationToken);

    Task<NormalShopPlayerState> RefreshDailyAsync(
        long userId,
        DateOnly serverDate,
        NormalShopCatalog catalog,
        CancellationToken cancellationToken);

    Task<NormalShopPurchaseResult> PurchaseAsync(
        NormalShopPurchaseRequest request,
        NormalShopCatalog catalog,
        CancellationToken cancellationToken);
}

internal sealed partial class InMemoryNormalShopStore(
    IPlayerAssetTransactionStore assetTransactions) : INormalShopStore
{
    private sealed record DailySnapshot(int[] OfferIds, int RefreshSequence);

    private sealed record StoredOrder(
        string RequestFingerprint,
        DateTimeOffset ReplayExpiresAtUtc,
        string ResponseJson);

    private sealed record StoredOperation(
        string RequestFingerprint,
        NormalShopPurchaseStatus Status,
        string ResponseJson);

    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly Dictionary<(long UserId, DateOnly ServerDate), DailySnapshot> dailySnapshots = [];
    private readonly Dictionary<(long UserId, int Category, DateOnly ScopeDate, int ItemId),
        NormalShopPurchaseState> purchases = [];
    private readonly Dictionary<long, List<StoredOrder>> orders = [];
    private readonly Dictionary<(long UserId, string Route, string OperationId), StoredOperation>
        operations = [];

    public async Task<NormalShopPlayerState> GetStateAsync(
        long userId,
        DateOnly serverDate,
        NormalShopCatalog catalog,
        CancellationToken cancellationToken)
    {
        await gate.WaitAsync(cancellationToken);
        try
        {
            return BuildState(userId, serverDate, GetOrCreateDailyOffers(userId, serverDate, catalog));
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<NormalShopPlayerState> RefreshDailyAsync(
        long userId,
        DateOnly serverDate,
        NormalShopCatalog catalog,
        CancellationToken cancellationToken)
    {
        await gate.WaitAsync(cancellationToken);
        try
        {
            var key = (userId, serverDate);
            if (!dailySnapshots.TryGetValue(key, out var current))
            {
                current = GetOrCreateDailySnapshot(userId, serverDate, catalog);
                return BuildState(userId, serverDate, ResolveDailyOffers(current.OfferIds, catalog));
            }

            var nextSequence = checked(current.RefreshSequence + 1);
            var refreshed = catalog.CreateDailyOfferSet(
                    userId,
                    serverDate,
                    nextSequence)
                .Select(offer => offer.ShopItemId)
                .ToArray();
            if (refreshed.SequenceEqual(current.OfferIds))
            {
                throw new InvalidOperationException("Daily shop refresh did not change the offer set.");
            }

            dailySnapshots[key] = new DailySnapshot(
                refreshed,
                nextSequence);
            return BuildState(userId, serverDate, ResolveDailyOffers(refreshed, catalog));
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<NormalShopPurchaseResult> PurchaseAsync(
        NormalShopPurchaseRequest request,
        NormalShopCatalog catalog,
        CancellationToken cancellationToken)
    {
        if (request.PurchaseNum <= 0)
        {
            return new NormalShopPurchaseResult(
                NormalShopPurchaseStatus.InvalidQuantity, null, null);
        }

        await gate.WaitAsync(cancellationToken);
        try
        {
            var operationId = request.OperationId;
            var dailyOffers = GetOrCreateDailyOffers(request.UserId, request.ServerDate, catalog);
            var scopeDate = ScopeDate(request.ShopCategory, request.ServerDate);
            var operationFingerprint = OperationFingerprint(request);
            var replayFingerprint = ReplayFingerprint(request, scopeDate);
            var acceptedReplayFingerprints = ReplayFingerprints(
                request,
                scopeDate,
                replayFingerprint);
            if (operationId is not null)
            {
                var operationKey = (request.UserId, NormalShopStore.OperationRoute, operationId);
                if (operations.TryGetValue(operationKey, out var operation))
                {
                    return string.Equals(
                        operation.RequestFingerprint,
                        operationFingerprint,
                        StringComparison.Ordinal)
                        ? new NormalShopPurchaseResult(
                            operation.Status == NormalShopPurchaseStatus.Completed
                                ? NormalShopPurchaseStatus.Replayed
                                : operation.Status,
                            null,
                            operation.ResponseJson)
                        : new NormalShopPurchaseResult(
                            NormalShopPurchaseStatus.Conflict,
                            null,
                            null);
                }
            }
            else
            {
                var replay = orders.GetValueOrDefault(request.UserId)?
                    .LastOrDefault(order =>
                        acceptedReplayFingerprints.Contains(
                            order.RequestFingerprint,
                            StringComparer.Ordinal) &&
                        request.RequestedAtUtc <= order.ReplayExpiresAtUtc);
                if (replay is not null)
                {
                    return new NormalShopPurchaseResult(
                        NormalShopPurchaseStatus.Replayed, null, replay.ResponseJson);
                }
            }

            var offer = ResolveOffer(request.ShopCategory, request.ShopItemId, dailyOffers, catalog);
            if (offer is null)
            {
                StoreFailure(
                    request,
                    operationId,
                    operationFingerprint,
                    NormalShopPurchaseStatus.ItemUnavailable,
                    NormalShopStore.ItemUnavailableResponseJson);
                return new NormalShopPurchaseResult(
                    NormalShopPurchaseStatus.ItemUnavailable, null, null);
            }

            var key = (request.UserId, offer.ShopCategory, scopeDate, offer.ShopItemId);
            var current = purchases.GetValueOrDefault(key) ?? new NormalShopPurchaseState(0, null);
            if (offer.PlayerLimit > 0 && request.PurchaseNum > offer.PlayerLimit - current.PurchaseCount)
            {
                StoreFailure(
                    request,
                    operationId,
                    operationFingerprint,
                    NormalShopPurchaseStatus.LimitReached,
                    NormalShopStore.PurchaseLimitResponseJson);
                return new NormalShopPurchaseResult(
                    NormalShopPurchaseStatus.LimitReached, offer, null);
            }

            PlayerAssetTransactionCommand assetCommand;
            try
            {
                assetCommand = catalog.CreateAssetTransaction(
                    request.UserId,
                    offer,
                    request.PurchaseNum,
                    Guid.NewGuid(),
                    request.ResponseSnapshot,
                    request.RequestedAtUtc);
            }
            catch (OverflowException)
            {
                StoreFailure(
                    request,
                    operationId,
                    operationFingerprint,
                    NormalShopPurchaseStatus.Overflow,
                    NormalShopStore.QuantityOverflowResponseJson);
                return new NormalShopPurchaseResult(
                    NormalShopPurchaseStatus.Overflow, offer, null);
            }

            var assetResult = await assetTransactions.TransactAsync(
                assetCommand,
                cancellationToken);
            if (assetResult.Status == PlayerAssetTransactionStatus.InsufficientBalance)
            {
                var insufficientStatus = NormalShopStore.GetInsufficientBalanceStatus(offer);
                var insufficientResponse = NormalShopStore.GetInsufficientBalanceResponse(offer);
                if (operationId is not null)
                {
                    operations.Add(
                        (request.UserId, NormalShopStore.OperationRoute, operationId),
                        new StoredOperation(
                            operationFingerprint,
                            insufficientStatus,
                            insufficientResponse));
                }

                return new NormalShopPurchaseResult(
                    insufficientStatus, offer, null);
            }

            if (assetResult.Status != PlayerAssetTransactionStatus.Completed)
            {
                throw new InvalidOperationException(
                    "A newly created normal shop asset transaction did not complete.");
            }

            purchases[key] = new NormalShopPurchaseState(
                checked(current.PurchaseCount + request.PurchaseNum),
                request.RequestedAtUtc);
            var responseJson = assetResult.ResponseJson ?? throw new InvalidOperationException(
                "Completed normal shop asset transaction lost its response snapshot.");
            responseJson = request.ResponseFactory?.Invoke(assetResult.AfterAssets) ?? responseJson;
            var stored = new StoredOrder(
                replayFingerprint,
                request.RequestedAtUtc + NormalShopCatalog.TransportReplayWindow,
                responseJson);
            if (!orders.TryGetValue(request.UserId, out var playerOrders))
            {
                playerOrders = [];
                orders.Add(request.UserId, playerOrders);
            }

            playerOrders.Add(stored);
            if (operationId is not null)
            {
                operations.Add(
                        (request.UserId, NormalShopStore.OperationRoute, operationId),
                        new StoredOperation(
                            operationFingerprint,
                            NormalShopPurchaseStatus.Completed,
                            responseJson));
            }

            return new NormalShopPurchaseResult(
                NormalShopPurchaseStatus.Completed, offer, responseJson, assetResult.AfterAssets);
        }
        finally
        {
            gate.Release();
        }
    }

    private NormalShopPlayerState BuildState(
        long userId,
        DateOnly serverDate,
        IReadOnlyList<NormalShopOffer> dailyOffers)
    {
        var normalScopeDate = NormalShopCatalog.GetPurchaseLimitScopeDate(
            NormalShopCatalog.NormalShopCategory,
            serverDate);
        var state = purchases
            .Where(entry => entry.Key.UserId == userId &&
                ((entry.Key.Category == NormalShopCatalog.NormalShopCategory &&
                   entry.Key.ScopeDate == normalScopeDate) ||
                 (entry.Key.Category == NormalShopCatalog.ItemShopCategory &&
                   entry.Key.ScopeDate == normalScopeDate) ||
                 (entry.Key.Category == NormalShopCatalog.DailyShopCategory &&
                   entry.Key.ScopeDate == serverDate) ||
                 (entry.Key.Category == NormalShopCatalog.MikujiShopCategory &&
                   entry.Key.ScopeDate == ScopeDate(NormalShopCatalog.MikujiShopCategory, serverDate))))
            .ToDictionary(entry => entry.Key.ItemId, entry => entry.Value);
        return new NormalShopPlayerState(dailyOffers, state);
    }

    private IReadOnlyList<NormalShopOffer> GetOrCreateDailyOffers(
        long userId,
        DateOnly serverDate,
        NormalShopCatalog catalog)
    {
        return ResolveDailyOffers(
            GetOrCreateDailySnapshot(userId, serverDate, catalog).OfferIds,
            catalog);
    }

    private DailySnapshot GetOrCreateDailySnapshot(
        long userId,
        DateOnly serverDate,
        NormalShopCatalog catalog)
    {
        var key = (userId, serverDate);
        if (!dailySnapshots.TryGetValue(key, out var snapshot))
        {
            snapshot = new DailySnapshot(
                catalog.CreateDailyOfferSet(userId, serverDate)
                    .Select(offer => offer.ShopItemId)
                    .ToArray(),
                0);
            dailySnapshots[key] = snapshot;
        }

        return snapshot;
    }

    private static IReadOnlyList<NormalShopOffer> ResolveDailyOffers(
        IEnumerable<int> ids,
        NormalShopCatalog catalog) =>
        ids.Select(id => catalog.FindDailyCandidate(id) ??
                throw new InvalidOperationException("Persisted daily shop item is not in the Alpha catalog."))
            .ToArray();

    private NormalShopOffer? ResolveOffer(
        int category,
        int itemId,
        IReadOnlyList<NormalShopOffer> dailyOffers,
        NormalShopCatalog catalog) =>
        category switch
        {
            NormalShopCatalog.NormalShopCategory => catalog.FindNormalOffer(itemId),
            NormalShopCatalog.ItemShopCategory => catalog.FindItemOffer(itemId),
            NormalShopCatalog.MikujiShopCategory => catalog.FindMikujiOffer(itemId),
            NormalShopCatalog.DailyShopCategory =>
                dailyOffers.SingleOrDefault(offer => offer.ShopItemId == itemId),
            _ => null
        };

    private static DateOnly ScopeDate(int shopCategory, DateOnly serverDate) =>
        NormalShopCatalog.GetPurchaseLimitScopeDate(shopCategory, serverDate);

    private static string OperationFingerprint(NormalShopPurchaseRequest request) =>
        $"{ContentReleaseFingerprint(request)}{NormalShopCatalog.Version}:{request.ShopCategory}:{request.ShopItemId}:{request.PurchaseNum}";

    private static string ReplayFingerprint(NormalShopPurchaseRequest request, DateOnly scopeDate) =>
        $"{ContentReleaseFingerprint(request)}{NormalShopCatalog.Version}:{request.ShopCategory}:{scopeDate:yyyyMMdd}:{request.ShopItemId}:{request.PurchaseNum}";

    private static string[] ReplayFingerprints(
        NormalShopPurchaseRequest request,
        DateOnly scopeDate,
        string currentFingerprint)
    {
        var compatibleScopeDates = request.ShopCategory switch
        {
            NormalShopCatalog.NormalShopCategory =>
                new[]
                {
                    scopeDate,
                    scopeDate.AddDays(-1),
                    GameBusinessCalendar.GetWeekStart(scopeDate),
                    GameBusinessCalendar.GetWeekStart(scopeDate).AddDays(-7),
                    NormalShopCatalog.LegacyNormalLimitScopeDate
                },
            NormalShopCatalog.ItemShopCategory =>
                new[]
                {
                    scopeDate,
                    scopeDate.AddDays(-1),
                    GameBusinessCalendar.GetWeekStart(scopeDate),
                    GameBusinessCalendar.GetWeekStart(scopeDate).AddDays(-7),
                    NormalShopCatalog.LegacyNormalLimitScopeDate
                },
            NormalShopCatalog.DailyShopCategory =>
                new[] { scopeDate, scopeDate.AddDays(-1) },
            NormalShopCatalog.MikujiShopCategory => [scopeDate, scopeDate.AddMonths(-1)],
            _ => [scopeDate]
        };
        return compatibleScopeDates
            .Distinct()
            .Select(date => date == scopeDate
                ? currentFingerprint
                : ReplayFingerprint(request, date))
            .ToArray();
    }

    private static string ContentReleaseFingerprint(NormalShopPurchaseRequest request) =>
        request.ContentReleaseRevisionId is { } revisionId
            ? $"release:{revisionId:D}:"
            : string.Empty;

    private void StoreFailure(
        NormalShopPurchaseRequest request,
        string? operationId,
        string operationFingerprint,
        NormalShopPurchaseStatus status,
        string responseJson)
    {
        if (operationId is null)
        {
            return;
        }

        operations.Add(
            (request.UserId, NormalShopStore.OperationRoute, operationId),
            new StoredOperation(operationFingerprint, status, responseJson));
    }
}

internal sealed partial class PostgresNormalShopStore : INormalShopStore
{
    private readonly string connectionString;
    private readonly PostgresPlayerAssetStore assetTransactions;
    private NormalShopCatalog? defaultCatalog;

    public PostgresNormalShopStore(
        IConfiguration configuration,
        PostgresPlayerAssetStore assetTransactions)
    {
        connectionString = configuration.GetConnectionString("LostFlag")
            ?? throw new InvalidOperationException("ConnectionStrings:LostFlag is required.");
        this.assetTransactions = assetTransactions;
    }

    public PostgresNormalShopStore(
        IConfiguration configuration,
        PostgresPlayerAssetStore assetTransactions,
        NormalShopCatalog catalog) : this(configuration, assetTransactions)
    {
        defaultCatalog = catalog;
    }

    public Task<NormalShopPlayerState> GetStateAsync(
        long userId,
        DateOnly serverDate,
        CancellationToken cancellationToken) =>
        GetStateAsync(userId, serverDate, RequireDefaultCatalog(), cancellationToken);

    public Task<NormalShopPurchaseResult> PurchaseAsync(
        NormalShopPurchaseRequest request,
        CancellationToken cancellationToken) =>
        PurchaseAsync(request, RequireDefaultCatalog(), cancellationToken);

    public Task<NormalShopPlayerState> RefreshDailyAsync(
        long userId,
        DateOnly serverDate,
        CancellationToken cancellationToken) =>
        RefreshDailyAsync(userId, serverDate, RequireDefaultCatalog(), cancellationToken);

    public async Task<NormalShopPlayerState> GetStateAsync(
        long userId,
        DateOnly serverDate,
        NormalShopCatalog catalog,
        CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await PostgresPlayerAssetLock.AcquireAsync(
            connection,
            transaction,
            userId,
            cancellationToken);
        var dailyOffers = await GetOrCreateDailyOffersAsync(
            connection,
            transaction,
            userId,
            serverDate,
            catalog,
            cancellationToken);
        var purchases = await ReadPurchaseStatesAsync(
            connection,
            transaction,
            userId,
            serverDate,
            cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new NormalShopPlayerState(dailyOffers, purchases);
    }

    public async Task<NormalShopPlayerState> RefreshDailyAsync(
        long userId,
        DateOnly serverDate,
        NormalShopCatalog catalog,
        CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await PostgresPlayerAssetLock.AcquireAsync(
            connection,
            transaction,
            userId,
            cancellationToken);
        var snapshot = await ReadDailySnapshotForUpdateAsync(
            connection,
            transaction,
            userId,
            serverDate,
            catalog,
            cancellationToken);
        if (snapshot.Created)
        {
            var initialPurchases = await ReadPurchaseStatesAsync(
                connection,
                transaction,
                userId,
                serverDate,
                cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return new NormalShopPlayerState(
                snapshot.OfferIds.Select(id => catalog.FindDailyCandidate(id) ??
                        throw new InvalidOperationException("Persisted daily shop item is not in the Alpha catalog."))
                    .ToArray(),
                initialPurchases);
        }

        var nextSequence = checked(snapshot.RefreshSequence + 1);
        var ids = catalog.CreateDailyOfferSet(userId, serverDate, nextSequence)
            .Select(offer => offer.ShopItemId)
            .ToArray();
        if (ids.SequenceEqual(snapshot.OfferIds))
        {
            throw new InvalidOperationException("Daily shop refresh did not change the offer set.");
        }

        const string updateSql =
            "UPDATE normal_shop_daily_snapshots SET offer_ids = @offer_ids, refresh_count = @refresh_count, created_at = @created_at WHERE user_id = @user_id AND catalog_version = @catalog_version AND server_date = @server_date;";
        await using var update = new NpgsqlCommand(updateSql, connection, transaction);
        update.Parameters.AddWithValue("offer_ids", ids);
        update.Parameters.AddWithValue("refresh_count", nextSequence);
        update.Parameters.AddWithValue("created_at", DateTimeOffset.UtcNow);
        update.Parameters.AddWithValue("user_id", userId);
        update.Parameters.AddWithValue("catalog_version", NormalShopCatalog.Version);
        update.Parameters.AddWithValue("server_date", serverDate);
        if (await update.ExecuteNonQueryAsync(cancellationToken) != 1)
        {
            throw new InvalidOperationException("Daily shop snapshot disappeared during refresh.");
        }

        var purchases = await ReadPurchaseStatesAsync(
            connection,
            transaction,
            userId,
            serverDate,
            cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new NormalShopPlayerState(
            ids.Select(id => catalog.FindDailyCandidate(id) ??
                    throw new InvalidOperationException("Persisted daily shop item is not in the Alpha catalog."))
                .ToArray(),
            purchases);
    }

    public async Task<NormalShopPurchaseResult> PurchaseAsync(
        NormalShopPurchaseRequest request,
        NormalShopCatalog catalog,
        CancellationToken cancellationToken)
    {
        if (request.PurchaseNum <= 0)
        {
            return new NormalShopPurchaseResult(
                NormalShopPurchaseStatus.InvalidQuantity, null, null);
        }

        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var operationId = request.OperationId;
        var scopeDate = ScopeDate(request.ShopCategory, request.ServerDate);
        var operationFingerprint = OperationFingerprint(request);
        var replayFingerprint = ReplayFingerprint(request, scopeDate);
        var acceptedReplayFingerprints = ReplayFingerprints(
            request,
            scopeDate,
            replayFingerprint);
        if (operationId is not null)
        {
            var claim = await PostgresPlayerOperationStore.ClaimAsync(
                connection,
                transaction,
                request.UserId,
                NormalShopStore.OperationRoute,
                operationId,
                operationFingerprint,
                request.RequestedAtUtc,
                cancellationToken);
            switch (claim.Status)
            {
                case PostgresPlayerOperationClaimStatus.Replayed:
                    await transaction.CommitAsync(cancellationToken);
                    return new NormalShopPurchaseResult(
                        NormalShopPurchaseStatus.Replayed,
                        null,
                        claim.ResponseJson);
                case PostgresPlayerOperationClaimStatus.Failed:
                    await transaction.CommitAsync(cancellationToken);
                    return new NormalShopPurchaseResult(
                        StoredFailureStatus(claim.ErrorCode),
                        null,
                        claim.ResponseJson);
                case PostgresPlayerOperationClaimStatus.Conflict:
                    await transaction.CommitAsync(cancellationToken);
                    return new NormalShopPurchaseResult(
                        NormalShopPurchaseStatus.Conflict, null, null);
                case PostgresPlayerOperationClaimStatus.InProgress:
                    await transaction.CommitAsync(cancellationToken);
                    return new NormalShopPurchaseResult(
                        NormalShopPurchaseStatus.OperationInProgress, null, null);
                case PostgresPlayerOperationClaimStatus.Started:
                    break;
                default:
                    throw new InvalidOperationException("Unknown normal shop operation claim status.");
            }
        }

        await PostgresPlayerAssetLock.AcquireAsync(
            connection,
            transaction,
            request.UserId,
            cancellationToken);
        if (operationId is null)
        {
            var replay = await ReadActiveReplayAsync(
                connection,
                transaction,
                request.UserId,
                acceptedReplayFingerprints,
                request.RequestedAtUtc,
                cancellationToken);
            if (replay is not null)
            {
                await transaction.CommitAsync(cancellationToken);
                return new NormalShopPurchaseResult(
                    NormalShopPurchaseStatus.Replayed, null, replay);
            }
        }

        var dailyOffers = await GetOrCreateDailyOffersAsync(
            connection,
            transaction,
            request.UserId,
            request.ServerDate,
            catalog,
            cancellationToken);
        var offer = ResolveOffer(request.ShopCategory, request.ShopItemId, dailyOffers, catalog);
        if (offer is null)
        {
            if (operationId is null)
            {
                await transaction.CommitAsync(cancellationToken);
            }
            else
            {
                await PersistFailureAsync(
                    connection,
                    transaction,
                    request,
                    operationId,
                    operationFingerprint,
                    NormalShopStore.ItemUnavailableErrorCode,
                    NormalShopStore.ItemUnavailableResponseJson,
                    cancellationToken);
                await transaction.CommitAsync(cancellationToken);
            }

            return new NormalShopPurchaseResult(
                NormalShopPurchaseStatus.ItemUnavailable, null, null);
        }

        await EnsurePurchaseRowAsync(
            connection,
            transaction,
            request.UserId,
            offer.ShopCategory,
            scopeDate,
            offer.ShopItemId,
            request.RequestedAtUtc,
            cancellationToken);
        var current = await ReadPurchaseStateForUpdateAsync(
            connection,
            transaction,
            request.UserId,
            offer.ShopCategory,
            scopeDate,
            offer.ShopItemId,
            cancellationToken);
        if (offer.PlayerLimit > 0 && request.PurchaseNum > offer.PlayerLimit - current.PurchaseCount)
        {
            if (operationId is null)
            {
                await transaction.CommitAsync(cancellationToken);
            }
            else
            {
                await PersistFailureAsync(
                    connection,
                    transaction,
                    request,
                    operationId,
                    operationFingerprint,
                    NormalShopStore.PurchaseLimitErrorCode,
                    NormalShopStore.PurchaseLimitResponseJson,
                    cancellationToken);
                await transaction.CommitAsync(cancellationToken);
            }

            return new NormalShopPurchaseResult(
                NormalShopPurchaseStatus.LimitReached, offer, null);
        }

        PlayerAssetTransactionCommand assetCommand;
        try
        {
            assetCommand = catalog.CreateAssetTransaction(
                request.UserId,
                offer,
                request.PurchaseNum,
                Guid.NewGuid(),
                request.ResponseSnapshot,
                request.RequestedAtUtc);
        }
        catch (OverflowException)
        {
            if (operationId is null)
            {
                await transaction.CommitAsync(cancellationToken);
            }
            else
            {
                await PersistFailureAsync(
                    connection,
                    transaction,
                    request,
                    operationId,
                    operationFingerprint,
                    NormalShopStore.QuantityOverflowErrorCode,
                    NormalShopStore.QuantityOverflowResponseJson,
                    cancellationToken);
                await transaction.CommitAsync(cancellationToken);
            }

            return new NormalShopPurchaseResult(
                NormalShopPurchaseStatus.Overflow, offer, null);
        }

        var assetResult = await assetTransactions.TransactInTransactionAsync(
            connection,
            transaction,
            assetCommand,
            cancellationToken);
        if (assetResult.Status == PlayerAssetTransactionStatus.InsufficientBalance)
        {
            var insufficientStatus = NormalShopStore.GetInsufficientBalanceStatus(offer);
            var insufficientResponse = NormalShopStore.GetInsufficientBalanceResponse(offer);
            var insufficientErrorCode = NormalShopStore.GetInsufficientBalanceErrorCode(offer);
            if (operationId is not null)
            {
                await PostgresPlayerOperationStore.FailAsync(
                    connection,
                    transaction,
                    request.UserId,
                    NormalShopStore.OperationRoute,
                    operationId,
                    operationFingerprint,
                    insufficientResponse,
                    insufficientErrorCode,
                    request.RequestedAtUtc,
                    cancellationToken);
                await transaction.CommitAsync(cancellationToken);
            }
            else
            {
                await transaction.RollbackAsync(cancellationToken);
            }

            return new NormalShopPurchaseResult(
                insufficientStatus, offer, null);
        }

        if (assetResult.Status != PlayerAssetTransactionStatus.Completed)
        {
            throw new InvalidOperationException(
                "A newly created normal shop asset transaction did not complete.");
        }

        var completedAtUtc = request.RequestedAtUtc.ToUniversalTime();
        await UpdatePurchaseStateAsync(
            connection,
            transaction,
            request.UserId,
            offer.ShopCategory,
            scopeDate,
            offer.ShopItemId,
            checked(current.PurchaseCount + request.PurchaseNum),
            completedAtUtc,
            cancellationToken);
        var responseJson = assetResult.ResponseJson ?? throw new InvalidOperationException(
            "Completed normal shop asset transaction lost its response snapshot.");
        responseJson = request.ResponseFactory?.Invoke(assetResult.AfterAssets) ?? responseJson;
        await InsertOrderAsync(
            connection,
            transaction,
            Guid.NewGuid(),
            request,
            scopeDate,
            replayFingerprint,
            responseJson,
            completedAtUtc,
            cancellationToken);
        if (operationId is not null)
        {
            await PostgresPlayerOperationStore.CompleteAsync(
                connection,
                transaction,
                request.UserId,
                NormalShopStore.OperationRoute,
                operationId,
                operationFingerprint,
                responseJson,
                completedAtUtc,
                cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
        return new NormalShopPurchaseResult(
            NormalShopPurchaseStatus.Completed, offer, responseJson, assetResult.AfterAssets);
    }

    private async Task<IReadOnlyList<NormalShopOffer>> GetOrCreateDailyOffersAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long userId,
        DateOnly serverDate,
        NormalShopCatalog catalog,
        CancellationToken cancellationToken)
    {
        const string readSql =
            "SELECT offer_ids, refresh_count FROM normal_shop_daily_snapshots WHERE user_id = @user_id AND catalog_version = @catalog_version AND server_date = @server_date FOR UPDATE;";
        await using var read = new NpgsqlCommand(readSql, connection, transaction);
        read.Parameters.AddWithValue("user_id", userId);
        read.Parameters.AddWithValue("catalog_version", NormalShopCatalog.Version);
        read.Parameters.AddWithValue("server_date", serverDate);
        int[]? existing = null;
        var refreshSequence = 0;
        await using (var reader = await read.ExecuteReaderAsync(cancellationToken))
        {
            if (await reader.ReadAsync(cancellationToken))
            {
                existing = reader.GetFieldValue<int[]>(0);
                refreshSequence = reader.GetInt32(1);
            }
        }
        var ids = existing ?? catalog.CreateDailyOfferSet(userId, serverDate)
            .Select(offer => offer.ShopItemId)
            .ToArray();
        if (existing is null)
        {
            const string insertSql =
                "INSERT INTO normal_shop_daily_snapshots (user_id, catalog_version, server_date, offer_ids, refresh_count, created_at) VALUES (@user_id, @catalog_version, @server_date, @offer_ids, @refresh_count, @created_at);";
            await using var insert = new NpgsqlCommand(insertSql, connection, transaction);
            insert.Parameters.AddWithValue("user_id", userId);
            insert.Parameters.AddWithValue("catalog_version", NormalShopCatalog.Version);
            insert.Parameters.AddWithValue("server_date", serverDate);
            insert.Parameters.AddWithValue("offer_ids", ids);
            insert.Parameters.AddWithValue("refresh_count", refreshSequence);
            insert.Parameters.AddWithValue("created_at", DateTimeOffset.UtcNow);
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }

        return ids.Select(id => catalog.FindDailyCandidate(id) ??
                throw new InvalidOperationException("Persisted daily shop item is not in the Alpha catalog."))
            .ToArray();
    }

    private static async Task<(int[] OfferIds, int RefreshSequence, bool Created)> ReadDailySnapshotForUpdateAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long userId,
        DateOnly serverDate,
        NormalShopCatalog catalog,
        CancellationToken cancellationToken)
    {
        const string sql =
            "SELECT offer_ids, refresh_count FROM normal_shop_daily_snapshots WHERE user_id = @user_id AND catalog_version = @catalog_version AND server_date = @server_date FOR UPDATE;";
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("user_id", userId);
        command.Parameters.AddWithValue("catalog_version", NormalShopCatalog.Version);
        command.Parameters.AddWithValue("server_date", serverDate);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (await reader.ReadAsync(cancellationToken))
        {
            return (reader.GetFieldValue<int[]>(0), reader.GetInt32(1), false);
        }

        await reader.DisposeAsync();
        var ids = catalog.CreateDailyOfferSet(userId, serverDate)
            .Select(offer => offer.ShopItemId)
            .ToArray();
        const string insertSql =
            "INSERT INTO normal_shop_daily_snapshots (user_id, catalog_version, server_date, offer_ids, refresh_count, created_at) VALUES (@user_id, @catalog_version, @server_date, @offer_ids, 0, @created_at);";
        await using var insert = new NpgsqlCommand(insertSql, connection, transaction);
        insert.Parameters.AddWithValue("user_id", userId);
        insert.Parameters.AddWithValue("catalog_version", NormalShopCatalog.Version);
        insert.Parameters.AddWithValue("server_date", serverDate);
        insert.Parameters.AddWithValue("offer_ids", ids);
        insert.Parameters.AddWithValue("created_at", DateTimeOffset.UtcNow);
        await insert.ExecuteNonQueryAsync(cancellationToken);
        return (ids, 0, true);
    }

    private static async Task<IReadOnlyDictionary<int, NormalShopPurchaseState>> ReadPurchaseStatesAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long userId,
        DateOnly serverDate,
        CancellationToken cancellationToken)
    {
        const string sql =
            "SELECT shop_item_id, purchase_count, last_purchase_at FROM normal_shop_purchase_limits WHERE user_id = @user_id AND ((catalog_version = @daily_limit_version AND shop_category IN (1, 3) AND scope_date = @normal_scope_date) OR (catalog_version = @catalog_version AND shop_category = 2 AND scope_date = @server_date) OR (catalog_version = @catalog_version AND shop_category = 7 AND scope_date = @mikuji_scope_date));";
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("user_id", userId);
        command.Parameters.AddWithValue("catalog_version", NormalShopCatalog.Version);
        command.Parameters.AddWithValue("daily_limit_version", NormalShopCatalog.DailyLimitVersion);
        command.Parameters.AddWithValue("mikuji_scope_date", ScopeDate(NormalShopCatalog.MikujiShopCategory, serverDate));
        command.Parameters.AddWithValue(
            "normal_scope_date",
            NormalShopCatalog.GetPurchaseLimitScopeDate(
                NormalShopCatalog.NormalShopCategory,
                serverDate));
        command.Parameters.AddWithValue("server_date", serverDate);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var result = new Dictionary<int, NormalShopPurchaseState>();
        while (await reader.ReadAsync(cancellationToken))
        {
            result[reader.GetInt32(0)] = new NormalShopPurchaseState(
                reader.GetInt32(1),
                reader.IsDBNull(2) ? null : reader.GetFieldValue<DateTimeOffset>(2));
        }

        return result;
    }

    private static async Task EnsurePurchaseRowAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long userId,
        int shopCategory,
        DateOnly scopeDate,
        int shopItemId,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        const string sql =
            "INSERT INTO normal_shop_purchase_limits (user_id, catalog_version, shop_category, scope_date, shop_item_id, purchase_count, last_purchase_at, updated_at) VALUES (@user_id, @catalog_version, @shop_category, @scope_date, @shop_item_id, 0, NULL, @updated_at) ON CONFLICT DO NOTHING;";
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("user_id", userId);
        command.Parameters.AddWithValue("catalog_version", NormalShopCatalog.PurchaseLimitVersion(shopCategory));
        command.Parameters.AddWithValue("shop_category", shopCategory);
        command.Parameters.AddWithValue("scope_date", scopeDate);
        command.Parameters.AddWithValue("shop_item_id", shopItemId);
        command.Parameters.AddWithValue("updated_at", now);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<NormalShopPurchaseState> ReadPurchaseStateForUpdateAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long userId,
        int shopCategory,
        DateOnly scopeDate,
        int shopItemId,
        CancellationToken cancellationToken)
    {
        const string sql =
            "SELECT purchase_count, last_purchase_at FROM normal_shop_purchase_limits WHERE user_id = @user_id AND catalog_version = @catalog_version AND shop_category = @shop_category AND scope_date = @scope_date AND shop_item_id = @shop_item_id FOR UPDATE;";
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("user_id", userId);
        command.Parameters.AddWithValue("catalog_version", NormalShopCatalog.PurchaseLimitVersion(shopCategory));
        command.Parameters.AddWithValue("shop_category", shopCategory);
        command.Parameters.AddWithValue("scope_date", scopeDate);
        command.Parameters.AddWithValue("shop_item_id", shopItemId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            throw new InvalidOperationException("Normal shop purchase state row was not created.");
        }

        return new NormalShopPurchaseState(
            reader.GetInt32(0),
            reader.IsDBNull(1) ? null : reader.GetFieldValue<DateTimeOffset>(1));
    }

    private static async Task UpdatePurchaseStateAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long userId,
        int shopCategory,
        DateOnly scopeDate,
        int shopItemId,
        int purchaseCount,
        DateTimeOffset purchasedAtUtc,
        CancellationToken cancellationToken)
    {
        const string sql =
            "UPDATE normal_shop_purchase_limits SET purchase_count = @purchase_count, last_purchase_at = @last_purchase_at, updated_at = @updated_at WHERE user_id = @user_id AND catalog_version = @catalog_version AND shop_category = @shop_category AND scope_date = @scope_date AND shop_item_id = @shop_item_id;";
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("purchase_count", purchaseCount);
        command.Parameters.AddWithValue("last_purchase_at", purchasedAtUtc);
        command.Parameters.AddWithValue("updated_at", purchasedAtUtc);
        command.Parameters.AddWithValue("user_id", userId);
        command.Parameters.AddWithValue("catalog_version", NormalShopCatalog.PurchaseLimitVersion(shopCategory));
        command.Parameters.AddWithValue("shop_category", shopCategory);
        command.Parameters.AddWithValue("scope_date", scopeDate);
        command.Parameters.AddWithValue("shop_item_id", shopItemId);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<string?> ReadActiveReplayAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long userId,
        string[] requestFingerprints,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        const string sql =
            "SELECT response_json FROM normal_shop_orders WHERE user_id = @user_id AND catalog_version = @catalog_version AND request_fingerprint = ANY (@request_fingerprints) AND replay_expires_at >= @now ORDER BY created_at DESC, order_id DESC LIMIT 1 FOR UPDATE;";
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("user_id", userId);
        command.Parameters.AddWithValue("catalog_version", NormalShopCatalog.Version);
        command.Parameters.AddWithValue("request_fingerprints", requestFingerprints);
        command.Parameters.AddWithValue("now", now);
        var response = await command.ExecuteScalarAsync(cancellationToken);
        return response is null or DBNull ? null : (string)response;
    }

    private static async Task InsertOrderAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid orderId,
        NormalShopPurchaseRequest request,
        DateOnly scopeDate,
        string requestFingerprint,
        string responseJson,
        DateTimeOffset createdAtUtc,
        CancellationToken cancellationToken)
    {
        const string sql =
            "INSERT INTO normal_shop_orders (order_id, user_id, catalog_version, shop_category, scope_date, shop_item_id, purchase_num, request_fingerprint, replay_expires_at, response_json, created_at) VALUES (@order_id, @user_id, @catalog_version, @shop_category, @scope_date, @shop_item_id, @purchase_num, @request_fingerprint, @replay_expires_at, @response_json, @created_at);";
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("order_id", orderId);
        command.Parameters.AddWithValue("user_id", request.UserId);
        command.Parameters.AddWithValue("catalog_version", NormalShopCatalog.Version);
        command.Parameters.AddWithValue("shop_category", request.ShopCategory);
        command.Parameters.AddWithValue("scope_date", scopeDate);
        command.Parameters.AddWithValue("shop_item_id", request.ShopItemId);
        command.Parameters.AddWithValue("purchase_num", request.PurchaseNum);
        command.Parameters.AddWithValue("request_fingerprint", requestFingerprint);
        command.Parameters.AddWithValue(
            "replay_expires_at",
            createdAtUtc + NormalShopCatalog.TransportReplayWindow);
        command.Parameters.AddWithValue("response_json", responseJson);
        command.Parameters.AddWithValue("created_at", createdAtUtc);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private NormalShopOffer? ResolveOffer(
        int shopCategory,
        int shopItemId,
        IReadOnlyList<NormalShopOffer> dailyOffers,
        NormalShopCatalog catalog) =>
        shopCategory switch
        {
            NormalShopCatalog.NormalShopCategory => catalog.FindNormalOffer(shopItemId),
            NormalShopCatalog.ItemShopCategory => catalog.FindItemOffer(shopItemId),
            NormalShopCatalog.MikujiShopCategory => catalog.FindMikujiOffer(shopItemId),
            NormalShopCatalog.DailyShopCategory =>
                dailyOffers.SingleOrDefault(offer => offer.ShopItemId == shopItemId),
            _ => null
        };

    private static DateOnly ScopeDate(int shopCategory, DateOnly serverDate) =>
        NormalShopCatalog.GetPurchaseLimitScopeDate(shopCategory, serverDate);

    private static string OperationFingerprint(NormalShopPurchaseRequest request) =>
        $"{ContentReleaseFingerprint(request)}{NormalShopCatalog.Version}:{request.ShopCategory}:{request.ShopItemId}:{request.PurchaseNum}";

    private static string ReplayFingerprint(NormalShopPurchaseRequest request, DateOnly scopeDate) =>
        $"{ContentReleaseFingerprint(request)}{NormalShopCatalog.Version}:{request.ShopCategory}:{scopeDate:yyyyMMdd}:{request.ShopItemId}:{request.PurchaseNum}";

    private static string[] ReplayFingerprints(
        NormalShopPurchaseRequest request,
        DateOnly scopeDate,
        string currentFingerprint)
    {
        var compatibleScopeDates = request.ShopCategory switch
        {
            NormalShopCatalog.NormalShopCategory =>
                new[]
                {
                    scopeDate,
                    scopeDate.AddDays(-1),
                    GameBusinessCalendar.GetWeekStart(scopeDate),
                    GameBusinessCalendar.GetWeekStart(scopeDate).AddDays(-7),
                    NormalShopCatalog.LegacyNormalLimitScopeDate
                },
            NormalShopCatalog.ItemShopCategory =>
                new[]
                {
                    scopeDate,
                    scopeDate.AddDays(-1),
                    GameBusinessCalendar.GetWeekStart(scopeDate),
                    GameBusinessCalendar.GetWeekStart(scopeDate).AddDays(-7),
                    NormalShopCatalog.LegacyNormalLimitScopeDate
                },
            NormalShopCatalog.DailyShopCategory =>
                new[] { scopeDate, scopeDate.AddDays(-1) },
            NormalShopCatalog.MikujiShopCategory => [scopeDate, scopeDate.AddMonths(-1)],
            _ => [scopeDate]
        };
        return compatibleScopeDates
            .Distinct()
            .Select(date => date == scopeDate
                ? currentFingerprint
                : ReplayFingerprint(request, date))
            .ToArray();
    }

    private static string ContentReleaseFingerprint(NormalShopPurchaseRequest request) =>
        request.ContentReleaseRevisionId is { } revisionId
            ? $"release:{revisionId:D}:"
            : string.Empty;

    private static Task PersistFailureAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        NormalShopPurchaseRequest request,
        string operationId,
        string operationFingerprint,
        string errorCode,
        string responseJson,
        CancellationToken cancellationToken) =>
        PostgresPlayerOperationStore.FailAsync(
            connection,
            transaction,
            request.UserId,
            NormalShopStore.OperationRoute,
            operationId,
            operationFingerprint,
            responseJson,
            errorCode,
            request.RequestedAtUtc,
            cancellationToken);

    private static NormalShopPurchaseStatus StoredFailureStatus(string? errorCode) =>
        errorCode switch
        {
            NormalShopStore.InsufficientCoinErrorCode =>
                NormalShopPurchaseStatus.InsufficientCoin,
            NormalShopStore.InsufficientFreeCoinErrorCode =>
                NormalShopPurchaseStatus.InsufficientFreeCoin,
            NormalShopStore.InsufficientMikujiErrorCode =>
                NormalShopPurchaseStatus.InsufficientMikuji,
            NormalShopStore.PurchaseLimitErrorCode =>
                NormalShopPurchaseStatus.LimitReached,
            NormalShopStore.ItemUnavailableErrorCode =>
                NormalShopPurchaseStatus.ItemUnavailable,
            NormalShopStore.QuantityOverflowErrorCode =>
                NormalShopPurchaseStatus.Overflow,
            _ => throw new InvalidOperationException(
                "The normal shop operation has an unsupported stored failure.")
        };

    private async Task<NpgsqlConnection> OpenAsync(CancellationToken cancellationToken)
    {
        var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        return connection;
    }

    private NormalShopCatalog RequireDefaultCatalog() =>
        defaultCatalog ?? throw new InvalidOperationException(
            "An explicit normal-shop product catalog is required.");
}
