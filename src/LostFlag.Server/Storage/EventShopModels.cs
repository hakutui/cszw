using System.Security.Cryptography;
using System.Text;

namespace LostFlag.Server.Storage;

/// <summary>
/// Explicitly local PublicBeta event-shop configuration. These offers are not
/// recovered Master data and must never be described as official prices,
/// currencies, or historical rewards.
/// </summary>
public static class EventShopPolicy
{
    public const string PublicBetaV1 = "public-beta-v1";
    public const string EventPointV2 = "event1-points-v2";
    public const string LaunchEvent1WikiV1 = "launch-event-1-wiki-v1";
    public const string LaunchEvent2WikiV1 = "launch-event-2-wiki-v1";
    public const string LaunchEvent3WikiV1 = "launch-event-3-wiki-v1";
    public const string LaunchEvent4WikiV1 = "launch-event-4-wiki-v1";
    public const string LaunchEvent5WikiV1 = "launch-event-5-wiki-v1";
    public const string LaunchEvent1SharedV2 = "launch-event-1-shared-v2";
    public const string LaunchEvent2SharedV2 = "launch-event-2-shared-v2";
    public const string LaunchEvent3SharedV2 = "launch-event-3-shared-v2";
    public const string LaunchEvent4SharedV2 = "launch-event-4-shared-v2";
    public const string LaunchEvent5SharedV2 = "launch-event-5-shared-v2";
    public const string Current = EventPointV2;
    public const string OperationRoute = "event_shop/buy_item";
    public const string LocalCurrencyType = "local_public_beta_event_currency";
    public const string EventPointCurrencyType = "event_point";
    public const int ShopCategory = 5;
    public const int ItemAssortmentType = 2201;
    public const int LocalPriceAssortmentType = 9101;
    // Internal ledger tag for the versioned local EventPoint rule. The native
    // EventShop DTO does not expose a price assortment type or asset id.
    public const int LocalEventPointLedgerAssortmentType = 9102;
    public const long InitialCurrencyBalance = 100;
    private const string LegacyRequestKeyPrefix = "legacy:";

    private static readonly Lazy<EventShopOffer[]> Beta = new(() =>
        CatalogInput.Read<EventShopOffer[]>("beta-shop"));
    private static readonly Lazy<EventShopOffer[]> Points = new(() =>
        CatalogInput.Read<EventShopOffer[]>("point-shop"));
    private static IReadOnlyList<EventShopOffer> PublicBetaV1Offers => Array.AsReadOnly(Beta.Value);
    private static IReadOnlyList<EventShopOffer> EventPointV2Offers => Array.AsReadOnly(Points.Value);

    public static bool IsKnownConfigVersion(string? value) =>
        string.Equals(value, PublicBetaV1, StringComparison.Ordinal) ||
        string.Equals(value, EventPointV2, StringComparison.Ordinal) ||
        LaunchEventShopCatalog.IsKnownConfigVersion(value);

    public static bool UsesEventPoints(string configVersion) =>
        string.Equals(configVersion, EventPointV2, StringComparison.Ordinal) ||
        LaunchEventShopCatalog.IsKnownConfigVersion(configVersion);

    public static bool IsPublishableGroup(int eventGroupId) =>
        EventReleasePolicy.IsPublishable(eventGroupId) ||
        LaunchEventShopCatalog.IsKnownEventGroup(eventGroupId);

    public static EventShopConfig GetConfig(string configVersion)
    {
        if (!IsKnownConfigVersion(configVersion))
        {
            throw new ArgumentOutOfRangeException(nameof(configVersion));
        }

        if (LaunchEventShopCatalog.IsKnownConfigVersion(configVersion))
        {
            return LaunchEventShopCatalog.GetConfig(configVersion);
        }

        return UsesEventPoints(configVersion)
            ? new EventShopConfig(
                EventPointV2,
                EventPointCurrencyType,
                0,
                EventPointV2Offers,
                1)
            : new EventShopConfig(
                PublicBetaV1,
                LocalCurrencyType,
                InitialCurrencyBalance,
                PublicBetaV1Offers,
                1);
    }

    public static EventShopConfig GetConfigForEventGroup(
        string configVersion, int eventGroupId, DateTimeOffset deploymentStartsAtUtc = default)
    {
        var config = GetConfig(configVersion);
        if (LaunchEventShopCatalog.IsKnownConfigVersion(configVersion) && config.EventGroupId != eventGroupId)
        {
            throw new ArgumentException(
                $"Event-shop config '{configVersion}' does not belong to event group {eventGroupId}.",
                nameof(configVersion));
        }

        var limited = EventEconomyPolicy.ApplyShopLimits(config, deploymentStartsAtUtc);
        return JourneyTokenShop.Append(EventEconomyPolicy.PriceMirrors(limited, deploymentStartsAtUtc), deploymentStartsAtUtc);
    }

    internal static EventShopConfig GetShopConfigWithExchangeTiers(
        string configVersion, int eventGroupId, DateTimeOffset deploymentStartsAtUtc)
    {
        var config = GetConfigForEventGroup(configVersion, eventGroupId, deploymentStartsAtUtc);
        // Use the event's opening time,
        // so older shops keep their original stock during their grace period.
        var firstEligibleStart = new DateTimeOffset(2026, 12, 10, 16, 0, 0, TimeSpan.Zero);
        return deploymentStartsAtUtc >= firstEligibleStart ? EventPtShopSupplements.ExpandExchangeTiers(config) : config;
    }

    public static EventShopOffer? FindOffer(string configVersion, int shopItemId) =>
        JourneyTokenShop.Receipt(configVersion, shopItemId) ??
        GetConfig(configVersion).Offers.SingleOrDefault(offer => offer.ShopItemId == shopItemId);

    internal static EventShopOffer? FindPurchasedOffer(string configVersion, EventShopOrder order)
    {
        if (JourneyTokenShop.Receipt(configVersion, order.ShopItemId) is { } token) return token;
        var config = GetConfig(configVersion);
        foreach (var offer in config.Offers)
        {
            if (offer.ShopItemId == order.ShopItemId)
                return offer with { PriceAmount = order.CurrencyCost / order.PurchaseNum };
        }
        return EventPtShopSupplements.FindPurchasedTier(config, order);
    }

    // Recovered Master uses 2501 both for native equipment and growth-mirror
    // stack assets. Only these ordinary equipment identities have the native
    // instance contract in the launch rows.
    public static bool IsNativeEquipmentInstance(int assortmentType, long assetId) =>
        assortmentType == 2501 &&
        (assetId is 31008 or 31016 or 31020 or 31024 or 31027 ||
         LaunchEventShopCatalog.IsFollowupMappedEquipmentAsset(assetId) ||
         EventPtShopSupplements.IsMirror(assetId));

    public static bool IsOfferAvailable(
        EventShopConfig config,
        EventShopOffer offer,
        EventShopPlayerState state,
        DateTimeOffset deploymentStartsAtUtc,
        DateTimeOffset requestedAtUtc,
        DateTimeOffset deploymentEndsAtUtc = default)
    {
        if (offer.UnavailableReason is not null ||
            offer.AvailableAfterDeploymentStart is { } delay &&
            (deploymentStartsAtUtc == default || requestedAtUtc < deploymentStartsAtUtc +
                ScaleDelay(config.EventGroupId, delay, deploymentStartsAtUtc, deploymentEndsAtUtc)))
        {
            return false;
        }

        if (offer.PrerequisiteShopItemId is not { } prerequisiteId)
        {
            return true;
        }

        var prerequisite = config.Offers.SingleOrDefault(item => item.ShopItemId == prerequisiteId);
        return prerequisite is not null && prerequisite.HasAccountLimit &&
               PurchasedCount(config, prerequisite, state, deploymentStartsAtUtc, requestedAtUtc, deploymentEndsAtUtc) >= prerequisite.AccountLimit;
    }

    public static int PurchasedCount(EventShopConfig config, EventShopOffer offer, EventShopPlayerState state,
        DateTimeOffset startsAtUtc, DateTimeOffset now, DateTimeOffset endsAtUtc = default)
    {
        if (EventEconomyPolicy.UsesSingleRecruitmentAllowance(config, startsAtUtc) &&
            EventEconomyPolicy.IsUniversalRecruitmentTicket(offer))
        {
            // Purchases from either old row consume the same allowance. Existing
            // holdings, receipts and database counters are never rewritten.
            var used = config.Offers.Where(EventEconomyPolicy.IsUniversalRecruitmentTicket)
                .Sum(ticket => (long)state.PurchasedByItemId.GetValueOrDefault(ticket.ShopItemId));
            return (int)Math.Min(EventEconomyPolicy.RecruitmentAllowance, used);
        }
        if (!offer.ResetsDaily && offer.StockResetsAfter is null)
            return state.PurchasedByItemId.GetValueOrDefault(offer.ShopItemId);
        if (state.TimedPurchaseCounts is { } counts && counts.TryGetValue(offer.ShopItemId, out var count))
            return count;
        var since = PurchaseWindowStart(config, offer, startsAtUtc, now, endsAtUtc);
        return checked(state.TimedPurchases.Where(o =>
            (o.ShopItemId == offer.ShopItemId || RaidTicketEventShopPolicy.SameStock(o.ShopItemId, offer.ShopItemId)) &&
            o.CreatedAtUtc >= since && o.CreatedAtUtc <= now).Sum(o => o.PurchaseNum));
    }

    internal static DateTimeOffset PurchaseWindowStart(EventShopConfig config, EventShopOffer offer,
        DateTimeOffset startsAtUtc, DateTimeOffset now, DateTimeOffset endsAtUtc)
    {
        var since = DateTimeOffset.MinValue;
        if (offer.ResetsDaily)
        {
            var day = LostFlag.Server.Application.ShopBusinessCalendar.GetBusinessDate(now);
            since = LostFlag.Server.Application.ShopBusinessCalendar.GetNextResetUtc(day.AddDays(-1));
        }
        if (offer.StockResetsAfter is { } reset && startsAtUtc != default)
        {
            var resetAt = startsAtUtc + ScaleDelay(config.EventGroupId, reset, startsAtUtc, endsAtUtc);
            if (now >= resetAt && resetAt > since) since = resetAt;
        }
        return since;
    }

    private static TimeSpan ScaleDelay(int group, TimeSpan delay, DateTimeOffset start, DateTimeOffset end) =>
        end > start && start != default
            ? EventActivityProfileCatalog.Default.GetRequired(group).ScaleDelay(
                new EventReleaseDeployment(Guid.Empty, Guid.Empty, group, start, end, start, null, null), delay)
            : delay;

    public static string NormalizeRequestKey(string? requestId, int shopItemId, int purchaseNum)
    {
        var normalized = requestId?.Trim() ?? string.Empty;
        if (normalized.Length == 0)
        {
            // The native request has no operation identifier. PublicBeta v1
            // therefore exposes only one purchase per offer; the semantic key
            // makes the only valid purchase safe to retry.
            return $"{LegacyRequestKeyPrefix}{shopItemId}:{purchaseNum}";
        }

        if (normalized.StartsWith(LegacyRequestKeyPrefix, StringComparison.Ordinal))
        {
            throw new ReservedEventShopRequestKeyException(nameof(requestId));
        }

        if (normalized.Length > 128 || normalized.Any(char.IsControl))
        {
            throw new ArgumentException("Invalid event shop request identifier.", nameof(requestId));
        }

        return normalized;
    }

    public static string BuildOperationId(EventShopPurchaseCommand command) =>
        BuildOperationId(command.EventGroupId, command.RequestKey);

    public static string BuildOperationId(int eventGroupId, string requestKey) =>
        $"event-shop-{Hash($"{eventGroupId}:{requestKey}")}";

    public static string BuildRequestFingerprint(EventShopPurchaseCommand command) =>
        Hash(string.Join(
            ":",
            command.DeploymentId.ToString("D"),
            command.RevisionId.ToString("D"),
            command.EventGroupId,
            command.ShopItemId,
            command.PurchaseNum,
            command.RequestKey));

    public static bool IsLegacyRequestKey(string requestKey) =>
        requestKey.StartsWith(LegacyRequestKeyPrefix, StringComparison.Ordinal);

    public static bool CanReplayAcrossLaunchVersions(string? originalVersion, string? requestedVersion) =>
        originalVersion != requestedVersion &&
        LaunchEventShopCatalog.IsKnownConfigVersion(originalVersion) &&
        LaunchEventShopCatalog.IsKnownConfigVersion(requestedVersion) &&
        GetConfig(originalVersion!).EventGroupId == GetConfig(requestedVersion!).EventGroupId;

    internal static EventShopFailure GetFailure(EventShopPurchaseStatus status) => status switch
    {
        EventShopPurchaseStatus.Unavailable => new(
            "event_shop_unavailable",
            "活动商店当前不可用，请稍后再试。"),
        EventShopPurchaseStatus.ItemNotFound => new(
            "event_shop_item_not_found",
            "活动商品不存在或当前未上架。"),
        EventShopPurchaseStatus.OfferUnavailable => new(
            "event_shop_item_unavailable",
            "活动商品尚未解锁或当前未上架。"),
        EventShopPurchaseStatus.InvalidQuantity => new(
            "invalid_shop_buy_body",
            "购买数量必须为正整数。"),
        EventShopPurchaseStatus.InsufficientCurrency => new(
            "event_shop_insufficient_currency",
            "活动货币不足，无法购买该商品。"),
        EventShopPurchaseStatus.LimitReached => new(
            "event_shop_purchase_limit_reached",
            "该活动商品已达到购买上限。"),
        EventShopPurchaseStatus.OperationInProgress => new(
            "event_shop_request_in_progress",
            "该活动购买正在处理中，请稍后重试。"),
        EventShopPurchaseStatus.Conflict => new(
            "event_shop_request_conflict",
            "请求编号已用于另一笔活动购买。"),
        _ => throw new ArgumentOutOfRangeException(nameof(status), status, null)
    };

    internal static EventShopPurchaseStatus StatusForErrorCode(string errorCode) => errorCode switch
    {
        "event_shop_unavailable" => EventShopPurchaseStatus.Unavailable,
        "event_shop_item_not_found" => EventShopPurchaseStatus.ItemNotFound,
        "event_shop_item_unavailable" => EventShopPurchaseStatus.OfferUnavailable,
        "invalid_shop_buy_body" => EventShopPurchaseStatus.InvalidQuantity,
        "event_shop_insufficient_currency" => EventShopPurchaseStatus.InsufficientCurrency,
        "event_shop_purchase_limit_reached" => EventShopPurchaseStatus.LimitReached,
        "event_shop_request_conflict" => EventShopPurchaseStatus.Conflict,
        _ => throw new InvalidOperationException(
            $"Unknown event shop operation error code '{errorCode}'.")
    };

    private static string Hash(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
}

internal sealed class ReservedEventShopRequestKeyException : ArgumentException
{
    public ReservedEventShopRequestKeyException(string parameterName)
        : base("Event shop request identifiers beginning with 'legacy:' are reserved.", parameterName)
    {
    }
}

internal sealed record EventShopFailure(string Code, string Message)
{
    public string ResponseJson =>
        $"{{\"code\":\"{Code}\",\"mes\":\"{Message}\"}}";
}

public enum EventShopRevisionState
{
    Draft,
    Published,
    Retired
}

public enum EventShopPurchaseStatus
{
    Completed,
    Replayed,
    Unavailable,
    ItemNotFound,
    InvalidQuantity,
    InsufficientCurrency,
    LimitReached,
    OfferUnavailable,
    Conflict,
    OperationInProgress
}

public sealed record EventShopConfig(
    string ConfigVersion,
    string CurrencyType,
    long InitialCurrencyBalance,
    IReadOnlyList<EventShopOffer> Offers,
    int EventGroupId = 1);

public sealed record EventShopOffer(
    int ShopItemId,
    string Name,
    string Description,
    int SortNo,
    string ImagePath,
    int RewardAssortmentType,
    long RewardAssetId,
    long RewardAmount,
    int PriceAssortmentType,
    long PriceAssetId,
    long PriceAmount,
    int AccountLimit,
    bool IsUnlimitedStock = false,
    int? PrerequisiteShopItemId = null,
    TimeSpan? AvailableAfterDeploymentStart = null,
    string? UnavailableReason = null,
    bool ResetsDaily = false,
    TimeSpan? StockResetsAfter = null)
{
    public bool HasAccountLimit => !IsUnlimitedStock;
}

public sealed record EventShopRevision(
    Guid RevisionId,
    int EventGroupId,
    string ConfigVersion,
    EventShopRevisionState State,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset UpdatedAtUtc);

public sealed record EventShopPublicationCheckpoint(
    EventShopRevision TargetBeforePublication,
    EventShopRevision TargetAfterPublication,
    EventShopRevision? DisplacedBeforePublication,
    EventShopRevision? DisplacedAfterPublication);

public sealed class EventShopPublicationConflictException(string message)
    : InvalidOperationException(message);

public sealed record EventShopPlayerState(
    long CurrencyBalance,
    IReadOnlyDictionary<int, int> PurchasedByItemId)
{
    public IReadOnlyList<EventShopOrder> TimedPurchases { get; init; } = [];

    // Counts scoped to the deployment window and request time supplied to the
    // window-aware store read. Legacy callers retain the receipt-list contract.
    public IReadOnlyDictionary<int, int>? TimedPurchaseCounts { get; init; }
}

public sealed record EventShopPurchaseCommand(
    long UserId,
    Guid DeploymentId,
    Guid RevisionId,
    int EventGroupId,
    int ShopItemId,
    int PurchaseNum,
    string RequestKey,
    DateTimeOffset RequestedAtUtc,
    DateTimeOffset DeploymentStartsAtUtc = default,
    Func<EventShopPurchaseSnapshot, string>? ResponseFactory = null)
{
    public Guid? ContentReleaseRevisionId { get; init; }
}

public sealed record EventShopPurchaseSnapshot(
    EventShopRevision Revision,
    EventShopOffer Offer,
    PlayerAssetBalances Assets,
    IReadOnlyList<PlayerEquipmentRecord> Equipments,
    PlayerEventProgressState? EventProgress);

public sealed record EventShopOrder(
    Guid OrderId,
    long UserId,
    Guid RevisionId,
    int EventGroupId,
    int ShopItemId,
    int PurchaseNum,
    long CurrencyCost,
    DateTimeOffset CreatedAtUtc);

public sealed record EventShopPurchaseResult(
    EventShopPurchaseStatus Status,
    EventShopRevision? Revision,
    EventShopOffer? Offer,
    EventShopOrder? Order,
    EventShopPlayerState? PlayerState)
{
    public PlayerEventProgressState? EventProgress { get; init; }
    public string? ResponseJson { get; init; }
}

/// <summary>
/// A completed event-shop order that can be replayed without resolving the
/// currently published deployment.  The response is the original protocol
/// body, so replay does not reconstruct mutable player state.
/// </summary>
public sealed record EventShopCompletedReplay(
    EventShopPurchaseStatus Status,
    string? ResponseJson);

public sealed record EventShopAssetGrant(
    int AssortmentType,
    long AssetId,
    long Amount,
    long SourceId);

public sealed record EventShopAssetGrantResult(
    PlayerAssetBalances Assets,
    PlayerEventProgressState EventProgress)
{
    public string? ResponseJson { get; init; }
}

public interface IEventShopAssetGrantStore : IPlayerEventProgressReader
{
    Task<EventShopAssetGrantResult?> GrantEventShopAsync(
        long userId,
        int eventGroupId,
        Guid orderId,
        long eventPointCost,
        IReadOnlyList<EventShopAssetGrant> rewards,
        DateTimeOffset createdAtUtc,
        CancellationToken cancellationToken,
        Func<EventShopAssetGrantResult, string>? responseFactory = null);
}

public interface IEventShopStore
{
    string ProviderName { get; }

    Task InitializeAsync(CancellationToken cancellationToken);

    Task<EventShopRevision> CreateDraftAsync(
        int eventGroupId,
        string configVersion,
        DateTimeOffset createdAtUtc,
        CancellationToken cancellationToken);

    Task<EventShopRevision> GetOrCreatePublishedPreparationAsync(
        int eventGroupId,
        string configVersion,
        DateTimeOffset publishedAtUtc,
        CancellationToken cancellationToken) =>
        throw new NotSupportedException(
            "This event-shop store does not support atomic preparation publication.");

    Task<EventShopRevision?> SetStateAsync(
        Guid revisionId,
        EventShopRevisionState state,
        DateTimeOffset updatedAtUtc,
        CancellationToken cancellationToken);

    Task<EventShopPublicationCheckpoint?> PublishWithCheckpointAsync(
        Guid revisionId,
        DateTimeOffset publishedAtUtc,
        CancellationToken cancellationToken);

    Task RestorePublicationCheckpointAsync(
        EventShopPublicationCheckpoint checkpoint,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<EventShopRevision>> ListRevisionsAsync(
        CancellationToken cancellationToken);

    Task<EventShopRevision?> GetPublishedAsync(
        int eventGroupId,
        CancellationToken cancellationToken);

    Task<EventShopPlayerState> GetPlayerStateAsync(
        long userId,
        EventShopRevision revision,
        CancellationToken cancellationToken);

    Task<EventShopPlayerState> GetPlayerStateAsync(long userId, EventShopRevision revision,
        DateTimeOffset startsAtUtc, DateTimeOffset requestedAtUtc, DateTimeOffset endsAtUtc,
        CancellationToken cancellationToken) => GetPlayerStateAsync(userId, revision, cancellationToken);

    Task<EventShopPurchaseResult> PurchaseAsync(
        EventShopPurchaseCommand command,
        CancellationToken cancellationToken);

    /// <summary>
    /// Reads a completed order for an expired or otherwise unavailable content
    /// window.  Implementations must only return a replay for the exact event
    /// group, request key, item and quantity; null means no completed replay.
    /// </summary>
    Task<EventShopCompletedReplay?> ReadCompletedReplayAsync(
        long userId,
        int eventGroupId,
        int shopItemId,
        int purchaseNum,
        string requestKey,
        CancellationToken cancellationToken) =>
        Task.FromResult<EventShopCompletedReplay?>(null);
}
