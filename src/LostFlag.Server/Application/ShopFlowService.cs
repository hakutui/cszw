using System.Globalization;
using System.Text.Json.Nodes;
using LostFlag.Server.Configuration;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Microsoft.Extensions.Options;

namespace LostFlag.Server.Application;

/// <summary>
/// Serves authenticated shop projections and the bounded Alpha normal-shop flow.
/// </summary>
public sealed partial class ShopFlowService
{
    // Native TimeConversionHelper.IsNotLimitedTime recognizes 2037-12-31.
    // Keep both endpoints parseable, as in the permanent Koi-Koi catalog.
    private const string PermanentPeriodStart = "2018-01-01 00:00:00";
    private const string PermanentPeriodEnd = "2037-12-31 23:59:59";
    private const string StaminaSnapshotVersionKey = "_shop_stamina_snapshot_version";

    private readonly IPlayerStore playerStore;
    private readonly IPlayerStaminaReader staminaReader;
    private readonly IEventReleaseStore eventReleases;
    private readonly IEventShopStore eventShop;
    private readonly IOptions<PublicBetaOptions> publicBetaOptions;
    private readonly IOptions<LostFlagOptions> lostFlagOptions;
    private readonly ContentReleaseRequestSnapshotAccessor contentReleaseSnapshots;
    private readonly RecoveredEventCatalog eventCatalog;
    private readonly EventNativeCombatDependencyLedgerCatalog eventNativeCombatDependencies;
    private readonly LaunchEventStageCatalog? launchEventStages;
    private readonly Func<DateTimeOffset> utcNow;
    private readonly NormalShopCatalog normalShopCatalog;
    private readonly NormalShopStore normalShopStore;
    private readonly CompatibilityClock? compatibilityClock;
    private readonly EquipmentProtocolProjection equipmentProjection;
    private readonly IContentReleaseStore? contentReleases;
    private readonly IOptions<GameplayPublicationOptions> gameplayPublication;
    private readonly bool hasPostgresAssets;

    /// <summary>
    /// The compatibility time of the protocol request currently being served.
    ///
    /// Every timestamp the native client counts down against must come from the
    /// same clock as the response header's server_time, otherwise the client
    /// renders the negative difference as 99:59:59. Background jobs and tests
    /// outside a request fall back to the configured origin.
    /// </summary>
    private DateTimeOffset CompatibilityNow =>
        compatibilityClock?.Now ?? lostFlagOptions.Value.CompatibilityServerTime;

    public ShopFlowService(
        IPlayerStore playerStore,
        IEventReleaseStore eventReleases,
        IEventShopStore eventShop,
        IOptions<PublicBetaOptions> publicBetaOptions,
        IOptions<LostFlagOptions> lostFlagOptions,
        IPlayerAssetTransactionStore assetTransactions,
        IConfiguration configuration,
        ContentReleaseRequestSnapshotAccessor contentReleaseSnapshots,
        RecoveredEventCatalog eventCatalog,
        EventNativeCombatDependencyLedgerCatalog eventNativeCombatDependencies,
        EquipmentProtocolProjection equipmentProjection,
        IPlayerStaminaReader staminaReader,
        LaunchEventStageCatalog? launchEventStages = null,
        CompatibilityClock? compatibilityClock = null,
        IContentReleaseStore? contentReleases = null,
        IOptions<GameplayPublicationOptions>? gameplayPublication = null) :
        this(
            playerStore,
            eventReleases,
            eventShop,
            publicBetaOptions,
            lostFlagOptions,
            assetTransactions,
            configuration,
            contentReleaseSnapshots,
            eventCatalog,
            eventNativeCombatDependencies,
            equipmentProjection,
            staminaReader,
            () => DateTimeOffset.UtcNow,
            launchEventStages,
            compatibilityClock,
            contentReleases, gameplayPublication)
    {
    }

    internal ShopFlowService(
        IPlayerStore playerStore,
        IEventReleaseStore eventReleases,
        IEventShopStore eventShop,
        IOptions<PublicBetaOptions> publicBetaOptions,
        IOptions<LostFlagOptions> lostFlagOptions,
        IPlayerAssetTransactionStore assetTransactions,
        IConfiguration configuration,
        ContentReleaseRequestSnapshotAccessor contentReleaseSnapshots,
        RecoveredEventCatalog eventCatalog,
        EventNativeCombatDependencyLedgerCatalog eventNativeCombatDependencies,
        EquipmentProtocolProjection equipmentProjection,
        IPlayerStaminaReader staminaReader,
        Func<DateTimeOffset> utcNow,
        LaunchEventStageCatalog? launchEventStages = null,
        CompatibilityClock? compatibilityClock = null,
        IContentReleaseStore? contentReleases = null,
        IOptions<GameplayPublicationOptions>? gameplayPublication = null)
    {
        this.playerStore = playerStore;
        this.staminaReader = staminaReader;
        this.eventReleases = eventReleases;
        this.eventShop = eventShop;
        this.publicBetaOptions = publicBetaOptions;
        this.lostFlagOptions = lostFlagOptions;
        this.contentReleaseSnapshots = contentReleaseSnapshots;
        this.eventCatalog = eventCatalog;
        this.eventNativeCombatDependencies = eventNativeCombatDependencies;
        this.equipmentProjection = equipmentProjection;
        this.launchEventStages = launchEventStages;
        this.utcNow = utcNow;
        this.compatibilityClock = compatibilityClock;
        this.contentReleases = contentReleases;
        this.gameplayPublication = gameplayPublication ?? Options.Create(
            configuration.GetSection(GameplayPublicationOptions.SectionName).Get<GameplayPublicationOptions>() ?? new());
        hasPostgresAssets = assetTransactions is PostgresPlayerAssetStore;
        normalShopCatalog = new NormalShopCatalog();
        normalShopStore = new NormalShopStore(
            configuration,
            assetTransactions,
            normalShopCatalog);
    }

    public async Task<FlowResponse> ListAsync(
        ProtocolRequest request,
        CancellationToken cancellationToken)
    {
        var player = await RequireAuthorizedSessionAsync(request, cancellationToken);
        RequireListBody(request.Body);
        var contentBinding = RequireShopContentBinding();
        var selectedNormalShopCatalog = GetNormalShopCatalog(contentBinding);

        var now = utcNow();
        var serverDate = ShopBusinessCalendar.GetBusinessDate(now);
        var normalState = await normalShopStore.GetStateAsync(
            player.UserId,
            serverDate,
            selectedNormalShopCatalog,
            cancellationToken);
        var eventSection = await BuildEventShopSectionAsync(
            player,
            request.Body,
            contentBinding,
            cancellationToken);
        var shopOffers = GetShopOffers(request.Body, selectedNormalShopCatalog);

        return new FlowResponse(
            new JsonObject
            {
                ["shop"] = shopOffers.Count == 0
                    ? EmptyShopSection()
                    : BuildNormalShopSection(shopOffers, normalState.Purchases),
                ["daily_shop"] = HasCategory(request.Body, NormalShopCatalog.DailyShopCategory)
                    ? BuildDailyShopSection(
                        normalState.DailyOffers,
                        normalState.Purchases,
                        serverDate)
                    : EmptyShopSection(),
                ["event_shop"] = eventSection
            },
            player);
    }

    public async Task<FlowResponse> BuyAsync(
        ProtocolRequest request,
        CancellationToken cancellationToken)
    {
        var player = await RequireAuthorizedSessionAsync(request, cancellationToken);
        var purchase = RequireBuyBody(request.Body);
        var contentBinding = RequireShopContentBinding();
        if (purchase.ShopCategory is NormalShopCatalog.NormalShopCategory or
            NormalShopCatalog.ItemShopCategory or
            NormalShopCatalog.MikujiShopCategory or
            NormalShopCatalog.DailyShopCategory)
        {
            return await BuyNormalShopItemAsync(
                player,
                purchase,
                ReadNormalShopOperationId(request),
                contentBinding,
                cancellationToken);
        }

        if (purchase.ShopCategory != EventShopPolicy.ShopCategory)
        {
            throw new ProtocolException(
                "invalid_shop_buy_body",
                "商店分类、商品编号和购买数量必须正确填写。");
        }

        return await BuyEventShopItemAsync(
            player,
            request,
            purchase,
            contentBinding,
            cancellationToken);
    }

    public async Task<FlowResponse> DailyUpdateAsync(
        ProtocolRequest request,
        CancellationToken cancellationToken)
    {
        var player = await RequireAuthorizedSessionAsync(request, cancellationToken);
        var contentBinding = RequireShopContentBinding();
        var selectedNormalShopCatalog = GetNormalShopCatalog(contentBinding);
        if (ProtocolBodyGuard.DomainKeyCount(request.Body) != 0)
        {
            throw new ProtocolException(
                "invalid_daily_shop_update_body",
                "每日商店刷新请求不能包含额外参数。");
        }

        var now = utcNow();
        var serverDate = ShopBusinessCalendar.GetBusinessDate(now);
        var state = await normalShopStore.RefreshDailyAsync(
            player.UserId,
            serverDate,
            selectedNormalShopCatalog,
            cancellationToken);
        return new FlowResponse(
            new JsonObject
            {
                ["daily_shop"] = BuildDailyShopSection(
                    state.DailyOffers,
                    state.Purchases,
                    serverDate)
            },
            player);
    }

    private static string? ReadNormalShopOperationId(ProtocolRequest request)
    {
        if (!request.Body.TryGetPropertyValue("request_id", out var node) || node is null)
            return request.OperationId;
        if (node is not JsonValue value || !value.TryGetValue<string>(out var id) ||
            !PlayerOperationIdPolicy.IsValid(id))
            throw new ProtocolException("operation_id_invalid", "操作编号格式无效。");
        return id;
    }

    private async Task<FlowResponse> BuyNormalShopItemAsync(
        PlayerRecord player,
        BuyRequest purchase,
        string? operationId,
        ShopContentBinding contentBinding,
        CancellationToken cancellationToken)
    {
        if (purchase.PurchaseNum <= 0)
        {
            throw new ProtocolException(
                "invalid_shop_buy_body",
                "购买数量必须为正整数。");
        }

        var now = utcNow();
        var serverDate = ShopBusinessCalendar.GetBusinessDate(now);
        var selectedNormalShopCatalog = GetNormalShopCatalog(contentBinding);
        var state = await normalShopStore.GetStateAsync(
            player.UserId,
            serverDate,
            selectedNormalShopCatalog,
            cancellationToken);
        var offer = purchase.ShopCategory switch
        {
            NormalShopCatalog.NormalShopCategory =>
                selectedNormalShopCatalog.FindNormalOffer(purchase.ShopItemId),
            NormalShopCatalog.ItemShopCategory =>
                selectedNormalShopCatalog.FindItemOffer(purchase.ShopItemId),
            NormalShopCatalog.MikujiShopCategory =>
                selectedNormalShopCatalog.FindMikujiOffer(purchase.ShopItemId),
            NormalShopCatalog.DailyShopCategory =>
                state.DailyOffers.SingleOrDefault(item => item.ShopItemId == purchase.ShopItemId),
            _ => null
        };
        var stamina = await staminaReader.GetStaminaAsync(player.UserId, cancellationToken);
        var responseFactory = offer is null
            ? null
            : new Func<PlayerAssetBalances, string>(afterAssets =>
                SerializePurchaseSnapshot(BuildNormalPurchaseResponse(
                    player,
                    offer,
                    serverDate,
                    now,
                    afterAssets,
                    stamina)));
        var responseSnapshot = offer is null
            ? new JsonObject()
            : BuildNormalPurchaseResponse(offer, serverDate, now);
        var result = await normalShopStore.PurchaseAsync(
            new NormalShopPurchaseRequest(
                player.UserId,
                purchase.ShopCategory,
                purchase.ShopItemId,
                purchase.PurchaseNum,
                serverDate,
                now,
                responseSnapshot,
                operationId,
                contentBinding.Release?.RevisionId,
                responseFactory),
            selectedNormalShopCatalog,
            cancellationToken);
        return result.Status switch
        {
            NormalShopPurchaseStatus.Completed or NormalShopPurchaseStatus.Replayed =>
                new FlowResponse(
                    result.ResponseJson is not null
                        ? ParseStoredShopResponse(result.ResponseJson, player, stamina)
                        : result.AfterAssets is not null && result.Offer is not null
                        ? BuildNormalPurchaseResponse(
                            player,
                            result.Offer,
                            serverDate,
                            now,
                            result.AfterAssets,
                            stamina)
                        : ParseStoredShopResponse(result.ResponseJson, player, stamina),
                    player),
            NormalShopPurchaseStatus.Conflict => throw new ProtocolException(
                "normal_shop_operation_conflict",
                "操作编号已用于另一笔购买。"),
            NormalShopPurchaseStatus.OperationInProgress => throw new ProtocolException(
                "normal_shop_operation_in_progress",
                "该操作正在处理中，请稍后重试。"),
            NormalShopPurchaseStatus.InsufficientCoin => throw new ProtocolException(
                NormalShopStore.InsufficientCoinErrorCode,
                NormalShopStore.InsufficientCoinErrorMessage),
            NormalShopPurchaseStatus.InsufficientFreeCoin => throw new ProtocolException(
                NormalShopStore.InsufficientFreeCoinErrorCode,
                NormalShopStore.InsufficientFreeCoinErrorMessage),
            NormalShopPurchaseStatus.InsufficientMikuji => throw new ProtocolException(
                NormalShopStore.InsufficientMikujiErrorCode,
                NormalShopStore.InsufficientMikujiErrorMessage),
            NormalShopPurchaseStatus.InsufficientMaterial => throw new ProtocolException(
                NormalShopStore.InsufficientMaterialErrorCode,
                NormalShopStore.InsufficientMaterialErrorMessage),
            NormalShopPurchaseStatus.LimitReached => throw new ProtocolException(
                NormalShopStore.PurchaseLimitErrorCode,
                NormalShopStore.PurchaseLimitErrorMessage),
            NormalShopPurchaseStatus.ItemUnavailable => throw new ProtocolException(
                NormalShopStore.ItemUnavailableErrorCode,
                NormalShopStore.ItemUnavailableErrorMessage),
            NormalShopPurchaseStatus.InvalidQuantity => throw new ProtocolException(
                "invalid_shop_buy_body",
                "购买数量必须为正整数。"),
            NormalShopPurchaseStatus.Overflow => throw new ProtocolException(
                NormalShopStore.QuantityOverflowErrorCode,
                NormalShopStore.QuantityOverflowErrorMessage),
            _ => throw new InvalidOperationException("Unknown normal shop purchase status.")
        };
    }

    private async Task<FlowResponse> BuyEventShopItemAsync(
        PlayerRecord player,
        ProtocolRequest request,
        BuyRequest purchase,
        ShopContentBinding contentBinding,
        CancellationToken cancellationToken)
    {
        if (!publicBetaOptions.Value.EventShopEnabled)
        {
            throw new ProtocolException("event_shop_unavailable", "The local PublicBeta event shop is disabled.");
        }

        string requestKey;
        try
        {
            requestKey = EventShopPolicy.NormalizeRequestKey(
                request.Body["request_id"]?.GetValue<string>() ?? request.OperationId,
                purchase.ShopItemId,
                purchase.PurchaseNum);
        }
        catch (ReservedEventShopRequestKeyException)
        {
            throw new ProtocolException(
                "invalid_shop_buy_body",
                "request_id 不能使用服务器保留前缀 legacy:。");
        }
        catch (ArgumentException)
        {
            throw new ProtocolException("invalid_shop_buy_body", "request_id is invalid.");
        }

        var resolved = await ResolveEventShopAsync(contentBinding, cancellationToken);
        EventExchangeSelection? exchangeSelection = null;
        if (EventExchangePolicy.FindOfferGroup(purchase.ShopItemId) is { } offerGroup &&
            resolved?.Deployment.EventGroupId != offerGroup)
        {
            var exchange = (await ResolveExchangeShopsAsync(contentBinding, cancellationToken))
                .FirstOrDefault(item => item.Selection.Deployment.EventGroupId == offerGroup);
            if (exchange.Selection is not null)
            {
                exchangeSelection = exchange.Selection;
                resolved = (exchange.Selection.Deployment, exchange.Revision);
            }
            else resolved = null;
        }
        if (resolved is null)
        {
            // Deployment resolution can fail after expiry, but a completed
            // order still replays its original response. Resolve the immutable
            // offer's original group; never retry against the new event's money.
            if ((EventExchangePolicy.FindOfferGroup(purchase.ShopItemId) ??
                await ResolveBoundEventGroupIdAsync(contentBinding, cancellationToken)) is { } eventGroupId)
            {
                var completedReplay = await eventShop.ReadCompletedReplayAsync(
                    player.UserId,
                    eventGroupId,
                    purchase.ShopItemId,
                    purchase.PurchaseNum,
                    requestKey,
                    cancellationToken);
                if (completedReplay is { Status: EventShopPurchaseStatus.Conflict })
                {
                    throw new ProtocolException(
                        "event_shop_request_conflict",
                        "请求编号已用于另一笔活动购买。");
                }

                if (completedReplay is { Status: EventShopPurchaseStatus.Replayed, ResponseJson: not null })
                {
                    var replayStamina = await staminaReader.GetStaminaAsync(player.UserId, cancellationToken);
                    return new FlowResponse(
                        ParseStoredShopResponse(completedReplay.ResponseJson, player, replayStamina),
                        player);
                }
            }

            if (contentBinding.Release is not null ||
                contentBinding.RequiresPublishedRelease)
            {
                throw new ProtocolException(
                    "content_release_shop_unavailable",
                    "活动商店内容版本暂不可用，请稍后重试。");
            }

            throw new ProtocolException("event_shop_unavailable", "There is no active published event shop.");
        }

        var (deployment, revision) = resolved.Value;

        var stamina = await staminaReader.GetStaminaAsync(player.UserId, cancellationToken);

        // The store checks the database clock before a new purchase. An old
        // request snapshot cannot spend after exchange expiry; persisted orders still replay.
        var result = await eventShop.PurchaseAsync(
            new EventShopPurchaseCommand(
                player.UserId,
                deployment.DeploymentId,
                revision.RevisionId,
                deployment.EventGroupId,
                purchase.ShopItemId,
                purchase.PurchaseNum,
                requestKey,
                utcNow(),
                deployment.StartsAtUtc,
                snapshot => SerializePurchaseSnapshot(BuildEventPurchaseResponse(player, deployment, snapshot, stamina)))
            {
                ContentReleaseRevisionId = exchangeSelection?.ContentRelease?.RevisionId ?? contentBinding.Release?.RevisionId
            },
            cancellationToken);
        switch (result.Status)
        {
            case EventShopPurchaseStatus.Completed:
            case EventShopPurchaseStatus.Replayed:
                break;
            case EventShopPurchaseStatus.InsufficientCurrency:
                throw new ProtocolException(
                    "event_shop_insufficient_currency",
                    "活动货币不足，无法购买该商品。");
            case EventShopPurchaseStatus.LimitReached:
                throw new ProtocolException(
                    "event_shop_purchase_limit_reached",
                    "该活动商品已达到购买上限。");
            case EventShopPurchaseStatus.ItemNotFound:
                throw new ProtocolException(
                    "event_shop_item_not_found",
                    "活动商品不存在或当前未上架。");
            case EventShopPurchaseStatus.OfferUnavailable:
                throw new ProtocolException(
                    "event_shop_item_unavailable",
                    "活动商品尚未解锁或当前未上架。");
            case EventShopPurchaseStatus.InvalidQuantity:
                throw new ProtocolException(
                    "invalid_shop_buy_body",
                    "购买数量必须为正整数。");
            case EventShopPurchaseStatus.Conflict:
                throw new ProtocolException(
                    "event_shop_request_conflict",
                    "请求编号已用于另一笔活动购买。");
            case EventShopPurchaseStatus.OperationInProgress:
                throw new ProtocolException(
                    "event_shop_request_in_progress",
                    "该活动购买正在处理中，请稍后重试。");
            default:
                throw new ProtocolException(
                    "event_shop_unavailable",
                    "活动商店当前不可用，请稍后再试。");
        }

        if (result.ResponseJson is not null)
        {
            return new FlowResponse(ParseStoredShopResponse(result.ResponseJson, player, stamina), player);
        }

        var currentRevision = result.Revision
            ?? throw new InvalidOperationException("Successful event shop purchase lost its revision.");
        var offer = result.Offer
            ?? throw new InvalidOperationException("Successful event shop purchase lost its offer.");
        var body = new JsonObject
        {
            ["shop_item"] = null,
            ["daily_item"] = null,
            ["event_item"] = BuildEventItem(currentRevision, offer, deployment),
            ["shop_category"] = EventShopPolicy.ShopCategory.ToString()
        };
        if (result.EventProgress is not null)
        {
            body["user_events"] = EventProgressProtocolProjection.BuildUserEvents(
                [result.EventProgress]);
        }

        return new FlowResponse(ShopPurchaseResponseCompatibility.EnsureShopItem(body), player);
    }

    private JsonObject BuildEventPurchaseResponse(
        PlayerRecord player,
        EventReleaseDeployment deployment,
        EventShopPurchaseSnapshot snapshot,
        BattleStaminaState stamina)
    {
        var response = new JsonObject
        {
            ["shop_item"] = null,
            ["daily_item"] = null,
            ["event_item"] = BuildEventItem(snapshot.Revision, snapshot.Offer, deployment),
            ["shop_category"] = EventShopPolicy.ShopCategory.ToString(),
            ["user_equipments"] = equipmentProjection.Build(snapshot.Equipments),
            ["user_growth_equipments"] = PlayerGrowthEquipmentProtocolProjection.Build(
                snapshot.Assets.GrowthEquipments.Select(item =>
                    new PlayerGrowthEquipmentRecord(checked((int)item.EquipmentId), item.Amount)).ToArray())
        };
        AddPurchaseAssets(response, player, snapshot.Assets, stamina);
        if (snapshot.EventProgress is not null)
        {
            response["user_events"] = EventProgressProtocolProjection.BuildUserEvents(
                [snapshot.EventProgress]);
        }
        return ShopPurchaseResponseCompatibility.EnsureShopItem(response);
    }

    private async Task<PlayerRecord> RequireAuthorizedSessionAsync(
        ProtocolRequest request,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (request.Player is null || string.IsNullOrWhiteSpace(request.Header.SessionId))
        {
            throw new ProtocolException(
                "unauthorized",
                "A valid login session is required.");
        }

        var player = await playerStore.GetAuthorizedAsync(
            request.Player.UserId,
            request.Header.AccessToken,
            request.Header.SessionId,
            requireSessionId: true,
            cancellationToken);
        if (player is null)
        {
            throw new ProtocolException(
                "unauthorized",
                "The shop request session is not valid.");
        }

        return player;
    }

    private static void RequireListBody(JsonObject body)
    {
        if (body["shop_categories"] is not JsonArray categories)
        {
            throw new ProtocolException(
                "invalid_shop_list_body",
                "商店列表请求必须包含 shop_categories 数组。");
        }

        foreach (var category in categories)
        {
            if (!TryReadCategory(category, out _))
            {
                throw new ProtocolException(
                    "invalid_shop_list_body",
                    "shop_categories 必须只包含整数。");
            }
        }
    }

    // The client stringifies every integer it sends, so shop_categories arrives as
    // ["1","2",...]. Accept both forms, the same way the other flows read numeric fields.
    private static bool TryReadCategory(JsonNode? node, out int category)
    {
        category = 0;
        if (node is not JsonValue value)
        {
            return false;
        }

        if (value.TryGetValue<int>(out category))
        {
            return true;
        }

        return value.TryGetValue<string>(out var text) &&
            int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out category);
    }

    internal async Task<CharacterShopEventBinding?> ResolveCharacterShopEventAsync(
        int eventGroupId, CancellationToken cancellationToken)
    {
        if (!publicBetaOptions.Value.EventShopEnabled) return null;
        var binding = RequireShopContentBinding();
        var current = await ResolveEventShopAsync(binding, cancellationToken);
        if (current is { } active && active.Deployment.EventGroupId == eventGroupId)
            return new(active.Deployment, active.Revision, binding.Release?.RevisionId);
        var exchange = (await ResolveExchangeShopsAsync(binding, cancellationToken))
            .FirstOrDefault(item => item.Selection.Deployment.EventGroupId == eventGroupId);
        return exchange.Selection is null ? null :
            new(exchange.Selection.Deployment, exchange.Revision, exchange.Selection.ContentRelease?.RevisionId);
    }

    private async Task<JsonObject> BuildEventShopSectionAsync(
        PlayerRecord player,
        JsonObject body,
        ShopContentBinding contentBinding,
        CancellationToken cancellationToken)
    {
        if (!publicBetaOptions.Value.EventShopEnabled ||
            !HasCategory(body, EventShopPolicy.ShopCategory))
        {
            return EmptyShopSection();
        }

        var resolved = await ResolveEventShopAsync(contentBinding, cancellationToken);
        var exchanges = await ResolveExchangeShopsAsync(contentBinding, cancellationToken);
        if (resolved is null)
        {
            if (contentBinding.Release is not null && exchanges.Count == 0 &&
                contentReleaseSnapshots.Current?.ActivityExpired != true)
            {
                throw new ProtocolException(
                    "content_release_shop_unavailable",
                    "活动商店内容版本暂不可用，请稍后重试。");
            }

            if (exchanges.Count == 0) return EmptyShopSection();
        }
        var section = EmptyShopSection();
        var shops = new List<(EventReleaseDeployment Deployment, EventShopRevision Revision)>();
        if (resolved is { } current) shops.Add(current);
        shops.AddRange(exchanges.Where(item => !shops.Any(shop => shop.Deployment.EventGroupId == item.Selection.Deployment.EventGroupId))
            .Select(item => (item.Selection.Deployment, item.Revision)));
        foreach (var (deployment, revision) in shops)
        {
            var requestedAt = contentReleaseSnapshots.Current?.ResolvedAtUtc ?? utcNow();
            var state = await eventShop.GetPlayerStateAsync(player.UserId, revision,
                deployment.StartsAtUtc, requestedAt, deployment.EndsAtUtc, cancellationToken);
            var projected = BuildEventShopSection(revision, state, deployment, requestedAt);
            foreach (var key in new[] { "items", "user_limit_items", "enable_item_ids" })
                foreach (var item in projected[key]!.AsArray()) section[key]!.AsArray().Add(item?.DeepClone());
        }
        return section;
    }

    private async Task<IReadOnlyList<(EventExchangeSelection Selection, EventShopRevision Revision)>> ResolveExchangeShopsAsync(
        ShopContentBinding binding, CancellationToken ct)
    {
        var result = new List<(EventExchangeSelection, EventShopRevision)>();
        foreach (var selection in await EventExchangePolicy.ResolveAsync(eventReleases, eventCatalog, contentReleases,
                     utcNow(), binding.RequiresPublishedRelease || binding.Release is not null, ct))
        {
            var revision = await eventShop.GetPublishedAsync(selection.Deployment.EventGroupId, ct);
            if (revision is null || !EventShopPolicy.IsKnownConfigVersion(revision.ConfigVersion)) continue;
            if (selection.ContentRelease is { } release &&
                (!ShopReleaseRevisionBundle.TryParse(release.Snapshot.ShopRevision, out var bundle) ||
                 bundle?.EventShopRevisionId != revision.RevisionId)) continue;
            if (!IsLaunchEventGameplayReady(selection.Revision)) continue;
            result.Add((selection, revision));
        }
        return result;
    }

    private ShopContentBinding RequireShopContentBinding()
    {
        var snapshot = contentReleaseSnapshots.Current;
        var release = snapshot?.Revision;
        if (release is null)
        {
            return new ShopContentBinding(
                null,
                null,
                snapshot?.RequiresPublishedRelease == true);
        }

        if (!ShopReleaseRevisionBundle.TryParse(release.Snapshot.ShopRevision, out var bundle) ||
            bundle is null)
        {
            throw new ProtocolException(
                "content_release_shop_unavailable",
                "商店内容版本暂不可用，请稍后重试。");
        }

        return new ShopContentBinding(
            release,
            bundle,
            snapshot?.RequiresContentRelease == true);
    }

    private NormalShopCatalog GetNormalShopCatalog(ShopContentBinding contentBinding)
    {
        var catalog = contentBinding.Bundle is null ? normalShopCatalog
            : NormalShopCatalog.ForProductRevision(contentBinding.Bundle.ProductRevision);
        var options = gameplayPublication.Value;
        var now = utcNow();
        int? raid = null;
        if (options.IsPublished(GameplayMode.Raid, now))
        {
            var id = options.EnableRaidMonthlyCalendar && options.EnforceWindow
                ? RaidCalendar.CurrentId(options, now) : options.RaidId;
            if (id is >= 1 and <= RaidCalendar.PeriodCount &&
                (!(options.EnableRaidMonthlyCalendar && options.EnforceWindow) ||
                 RaidCalendar.Window(options, id).IsCombat(now))) raid = id;
        }
        return catalog.ForRaidTickets(raid);
    }

    private async Task<(EventReleaseDeployment Deployment, EventShopRevision Revision)?>
        ResolveEventShopAsync(
            ShopContentBinding contentBinding,
            CancellationToken cancellationToken)
    {
        if (contentReleaseSnapshots.Current?.ActivityExpired == true)
        {
            return null;
        }

        if (contentBinding.Release is null && contentBinding.RequiresPublishedRelease)
        {
            return null;
        }

        EventReleaseDeployment? deployment;
        EventReleaseRevision? eventRevision = null;
        if (contentBinding.Release is null)
        {
            deployment = await eventReleases.GetCurrentAsync(contentReleaseSnapshots.Current?.ResolvedAtUtc ?? utcNow(), cancellationToken);
        }
        else
        {
            if (!Guid.TryParseExact(
                    contentBinding.Release.Snapshot.ActivityRevision,
                    "D",
                    out var activityRevisionId) ||
                activityRevisionId == Guid.Empty)
            {
                return null;
            }

            deployment = await eventReleases.GetCurrentAsync(contentReleaseSnapshots.Current?.ResolvedAtUtc ?? utcNow(), cancellationToken);
            var selection = await EventReleaseSelectionResolver.ResolveSnapshotAsync(
                eventReleases,
                eventCatalog,
                new EventCompatibilitySnapshot(
                    utcNow(),
                    deployment,
                    contentBinding.Release.RevisionId,
                    activityRevisionId,
                    RequiresContentRelease: true),
                cancellationToken);
            if (!selection.IsResolved)
            {
                return null;
            }

            deployment = selection.Deployment;
            eventRevision = selection.Revision;
        }

        if (deployment is null || !EventShopPolicy.IsPublishableGroup(deployment.EventGroupId))
        {
            return null;
        }

        if (deployment.EventGroupId == EventNativeCombatDependencyLedgerCatalog.EventGroupId)
        {
            eventRevision ??= await eventReleases.GetRevisionAsync(
                deployment.RevisionId,
                cancellationToken);
            if (!IsEvent1GameplayReady(eventRevision) && !IsLaunchEventGameplayReady(eventRevision))
            {
                return null;
            }
        }

        var revision = await eventShop.GetPublishedAsync(
            deployment.EventGroupId,
            cancellationToken);
        if (revision is null ||
            contentBinding.Bundle is not null &&
            revision.RevisionId != contentBinding.Bundle.EventShopRevisionId)
        {
            return null;
        }

        if (LaunchEventShopCatalog.IsKnownConfigVersion(revision.ConfigVersion))
        {
            eventRevision ??= await eventReleases.GetRevisionAsync(
                deployment.RevisionId,
                cancellationToken);
            if (!IsLaunchEventGameplayReady(eventRevision))
            {
                return null;
            }
        }

        return (deployment, revision);
    }

    private async Task<int?> ResolveBoundEventGroupIdAsync(
        ShopContentBinding contentBinding,
        CancellationToken cancellationToken)
    {
        if (contentBinding.Release is null ||
            !Guid.TryParseExact(
                contentBinding.Release.Snapshot.ActivityRevision,
                "D",
                out var activityRevisionId) ||
            activityRevisionId == Guid.Empty)
        {
            return null;
        }

        var activityRevision = await eventReleases.GetRevisionAsync(
            activityRevisionId,
            cancellationToken);
        return activityRevision?.EventGroupId;
    }

    private bool IsEvent1GameplayReady(EventReleaseRevision? revision) =>
        revision is
        {
            EventGroupId: EventNativeCombatDependencyLedgerCatalog.EventGroupId
        } &&
        EventReleasePolicy.IsReadyForProjection(revision) &&
        revision.PublishedStageIds.Count > 0 &&
        eventNativeCombatDependencies.IsPublishedStageSetClosed(
            revision.EventGroupId,
            revision.PublishedStageIds);

    private bool IsLaunchEventGameplayReady(EventReleaseRevision? revision) =>
        revision is not null &&
        LaunchEventShopCatalog.IsKnownEventGroup(revision.EventGroupId) &&
        EventReleasePolicy.IsReadyForProjection(revision) &&
        revision.PublishedStageIds.Count > 0 &&
        launchEventStages?.IsPublishedStageSetClosed(
            revision.EventGroupId,
            revision.PublishedStageIds) == true;

    private static BuyRequest RequireBuyBody(JsonObject body)
    {
        if (!TryReadInt(body, "shop_category", out var category) ||
            !TryReadInt(body, "shop_item_id", out var itemId) ||
            !TryReadInt(body, "purchase_num", out var purchaseNum))
        {
            throw new ProtocolException(
                "invalid_shop_buy_body",
                "商店分类、商品编号和购买数量必须正确填写。");
        }

        return new BuyRequest(category, itemId, purchaseNum);
    }

    private static bool TryReadInt(JsonObject body, string propertyName, out int value)
    {
        value = default;
        return body[propertyName] is JsonValue node && node.TryGetValue(out value);
    }

    private JsonObject BuildEventShopSection(
        EventShopRevision revision,
        EventShopPlayerState state,
        EventReleaseDeployment deployment,
        DateTimeOffset requestedAtUtc)
    {
        var config = EventShopPolicy.GetShopConfigWithExchangeTiers(
            revision.ConfigVersion,
            revision.EventGroupId,
            deployment.StartsAtUtc);
        config = RaidTicketEventShopPolicy.Append(config, gameplayPublication.Value, requestedAtUtc,
            deployment.StartsAtUtc, deployment.EndsAtUtc);
        var availableOffers = config.Offers.Where(offer => EventShopPolicy.IsOfferAvailable(
            config,
            offer,
            state,
            deployment.StartsAtUtc,
            requestedAtUtc, deployment.EndsAtUtc)).ToArray();
        var items = new JsonArray(availableOffers.Select(offer =>
            (JsonNode)BuildEventItem(revision, offer, deployment)).ToArray());
        var limits = new JsonArray(availableOffers.Select(offer =>
            (JsonNode)new JsonObject
            {
                ["event_shop_item_id"] = offer.ShopItemId.ToString(),
                ["count"] = EventShopPolicy.PurchasedCount(config, offer, state, deployment.StartsAtUtc,
                    requestedAtUtc, deployment.EndsAtUtc).ToString()
            }).ToArray());
        return new JsonObject
        {
            ["items"] = items,
            ["user_limit_items"] = limits,
            ["enable_item_ids"] = new JsonArray(availableOffers.Select(offer =>
                (JsonNode)offer.ShopItemId.ToString()).ToArray())
        };
    }

    private static JsonObject BuildNormalShopSection(
        IReadOnlyList<NormalShopOffer> offers,
        IReadOnlyDictionary<int, NormalShopPurchaseState> purchases)
    {
        var items = new JsonArray(offers.Select(offer =>
            (JsonNode)BuildNormalShopItem(
                offer,
                purchases.GetValueOrDefault(offer.ShopItemId)?.PurchaseCount ?? 0)).ToArray());
        var limits = new JsonArray(offers.Select(offer =>
            (JsonNode)new JsonObject
            {
                ["shop_item_id"] = offer.ShopItemId.ToString(),
                ["count"] = purchases.GetValueOrDefault(offer.ShopItemId)?.PurchaseCount.ToString() ?? "0"
            }).ToArray());
        return new JsonObject
        {
            ["items"] = items,
            ["user_limit_items"] = limits,
            ["enable_item_ids"] = new JsonArray(offers.Select(offer =>
                (JsonNode)offer.ShopItemId.ToString()).ToArray())
        };
    }

    private IReadOnlyList<NormalShopOffer> GetShopOffers(
        JsonObject body,
        NormalShopCatalog catalog)
    {
        var offers = new List<NormalShopOffer>();
        if (HasCategory(body, NormalShopCatalog.NormalShopCategory))
        {
            offers.AddRange(catalog.GetNormalOffers());
        }

        if (HasCategory(body, NormalShopCatalog.ItemShopCategory))
        {
            offers.AddRange(catalog.GetItemOffers());
        }

        if (HasCategory(body, NormalShopCatalog.MikujiShopCategory))
            offers.AddRange(catalog.GetMikujiOffers());

        return offers;
    }

    private static JsonObject BuildDailyShopSection(
        IReadOnlyList<NormalShopOffer> offers,
        IReadOnlyDictionary<int, NormalShopPurchaseState> purchases,
        DateOnly serverDate)
    {
        var items = new JsonArray(offers.Select(offer =>
            (JsonNode)BuildDailyShopItem(
                offer,
                purchases.GetValueOrDefault(offer.ShopItemId)?.LastPurchaseAtUtc,
                serverDate,
                purchases.GetValueOrDefault(offer.ShopItemId)?.PurchaseCount ?? 0)).ToArray());
        var limits = new JsonArray(offers.Select(offer =>
            (JsonNode)new JsonObject
            {
                ["daily_shop_item_id"] = offer.ShopItemId.ToString(),
                ["count"] = purchases.GetValueOrDefault(offer.ShopItemId)?.PurchaseCount.ToString() ?? "0",
                // Native DailyShopItemResponseData does not contain dates;
                // ShopItemData reads expiry from UserDailyShopLimitItem.
                ["last_purchase_date"] = FormatShopTime(
                    purchases.GetValueOrDefault(offer.ShopItemId)?.LastPurchaseAtUtc),
                ["expired_time"] = FormatDailyExpiry(serverDate)
            }).ToArray());
        return new JsonObject
        {
            ["items"] = items,
            ["user_limit_items"] = limits,
            ["enable_item_ids"] = new JsonArray(offers.Select(offer =>
                (JsonNode)offer.ShopItemId.ToString()).ToArray())
        };
    }

    private static JsonObject BuildNormalPurchaseResponse(
        NormalShopOffer offer,
        DateOnly serverDate,
        DateTimeOffset purchasedAtUtc) =>
        ShopPurchaseResponseCompatibility.EnsureShopItem(new JsonObject
        {
            ["shop_item"] = offer.ShopCategory is NormalShopCatalog.NormalShopCategory or
                NormalShopCatalog.ItemShopCategory or NormalShopCatalog.MikujiShopCategory
                ? BuildNormalShopItem(offer)
                : null,
            ["daily_item"] = offer.ShopCategory == NormalShopCatalog.DailyShopCategory
                ? BuildDailyShopItem(offer, purchasedAtUtc, serverDate)
                : null,
            ["event_item"] = null,
            ["shop_category"] = offer.ShopCategory.ToString()
        });

    private JsonObject BuildNormalPurchaseResponse(
        PlayerRecord player,
        NormalShopOffer offer,
        DateOnly serverDate,
        DateTimeOffset purchasedAtUtc,
        PlayerAssetBalances afterAssets,
        BattleStaminaState stamina)
    {
        var response = BuildNormalPurchaseResponse(offer, serverDate, purchasedAtUtc);
        AddPurchaseAssets(response, player, afterAssets, stamina);
        if (offer.RewardAssortmentType == PlayerAssetPolicy.GrowthEquipmentAssortmentType)
            response["user_growth_equipments"] = PlayerGrowthEquipmentProtocolProjection.Build(
                afterAssets.GrowthEquipments.Select(item => new PlayerGrowthEquipmentRecord(
                    checked((int)item.EquipmentId), item.Amount)).ToArray());
        return response;
    }

    private void AddPurchaseAssets(
        JsonObject response, PlayerRecord player, PlayerAssetBalances afterAssets, BattleStaminaState stamina)
    {
        response["user_status"] = PlayerProtocolProjection.BuildUserStatus(
            player,
            CompatibilityNow,
            stamina: stamina,
            assets: afterAssets,
            playerRank: lostFlagOptions.Value.CompatibilityPlayerRank);
        response["user_deposit_amount"] = PlayerProtocolProjection.BuildUserDepositAmount(afterAssets);
        response["user_items"] = PlayerProtocolProjection.BuildUserItems(player, afterAssets);
        response["user_treasures"] = RuinInventoryProtocolProjection.BuildUserTreasures(afterAssets);
    }

    private static JsonObject BuildNormalShopItem(
        NormalShopOffer offer,
        int boughtCount = 0) =>
        new()
        {
            ["id"] = offer.ShopItemId.ToString(),
            ["shop_item_id"] = offer.ShopItemId.ToString(),
            ["name"] = offer.Name,
            ["description"] = offer.Description + (offer.ShopItemId == NormalShopCatalog.HonorExchangeShopItemId || offer.ShopItemId is >= 831001 and <= 831017 ? ""
                : offer.ShopCategory == NormalShopCatalog.MikujiShopCategory
                ? (offer.PlayerLimit > 0 ? "\n每月1日北京时间05:00重置购买次数。" : "")
                : "\n每日北京时间05:00重置购买次数并补满库存，商品和价格保持不变。"),
            ["sort_no"] = ShopItemSortPolicy.ForWire(offer.SortNo, offer.RewardAssortmentType),
            ["image_path"] = ShopImagePathPolicy.ForWire(
                offer.ImagePath, offer.RewardAssortmentType),
            ["shop_category"] = offer.ShopCategory.ToString(),
            ["use_item_type"] = offer.PaymentAssortmentType.ToString(),
            ["use_item_id"] = offer.PaymentAssetId.ToString(),
            ["use_item_price"] = offer.OrdinaryCoinPrice.ToString(),
            ["use_ordinary_coin"] = offer.PaymentAssortmentType ==
                NormalShopCatalog.OrdinaryCoinAssortmentType
                    ? offer.OrdinaryCoinPrice.ToString()
                    : "0",
            ["sale_any_type"] = offer.RewardAssortmentType.ToString(),
            ["sale_any_id"] = offer.RewardItemId.ToString(),
            ["sale_any_num"] = offer.RewardAmount.ToString(),
            ["limit_count"] = offer.PlayerLimit.ToString(),
            ["reset_type"] = offer.ShopCategory == NormalShopCatalog.MikujiShopCategory && offer.PlayerLimit > 0 ? "3" : "0",
            // Detail/countdown paths parse these as dates. "0" is not a
            // valid unlimited period, even with period display disabled.
            ["public_period_view_type"] = "0",
            ["period_start_time"] = PermanentPeriodStart,
            ["period_end_time"] = PermanentPeriodEnd,
            ["event_group_id"] = "0",
            ["description_detail"] = string.Empty,
            ["expired_time"] = string.Empty,
            ["raid_id"] = "0",
            ["totalwar_id"] = "0",
            ["device_type"] = "0",
            ["purchase_type"] = "0",
            ["product_item_id"] = string.Empty,
            ["product_item_price"] = "0",
            ["charged_coin"] = "0",
            ["free_coin"] = "0",
            ["bonus_any_type"] = "0",
            ["bonus_any_id"] = "0",
            ["bonus_any_num"] = "0",
            ["bought_count"] = boughtCount.ToString(CultureInfo.InvariantCulture),
            ["enable_item"] = "1"
        };

    private static JsonObject BuildDailyShopItem(
        NormalShopOffer offer,
        DateTimeOffset? lastPurchaseAtUtc,
        DateOnly serverDate,
        int boughtCount = 0) =>
        new()
        {
            ["daily_shop_item_id"] = offer.ShopItemId.ToString(),
            ["name"] = offer.Name,
            ["description"] = offer.Description,
            ["sort_no"] = offer.SortNo.ToString(),
            ["image_path"] = ShopImagePathPolicy.ForWire(
                offer.ImagePath, NormalShopCatalog.ItemAssortmentType),
            ["use_item_type"] = NormalShopCatalog.OrdinaryCoinAssortmentType.ToString(),
            ["use_item_id"] = "0",
            ["use_item_price"] = offer.OrdinaryCoinPrice.ToString(),
            ["use_ordinary_coin"] = offer.OrdinaryCoinPrice.ToString(),
            ["sale_any_type"] = NormalShopCatalog.ItemAssortmentType.ToString(),
            ["sale_any_id"] = offer.RewardItemId.ToString(),
            ["sale_any_num"] = offer.RewardAmount.ToString(),
            ["limit_count"] = offer.PlayerLimit.ToString(),
            ["last_purchase_date"] = FormatShopTime(lastPurchaseAtUtc),
            ["expired_time"] = FormatDailyExpiry(serverDate),
            // Retain compatibility fields; native daily dates are on the limit row.
            ["id"] = offer.ShopItemId.ToString(),
            ["reset_type"] = "0",
            ["public_period_view_type"] = "0",
            ["period_start_time"] = PermanentPeriodStart,
            ["period_end_time"] = PermanentPeriodEnd,
            ["event_group_id"] = "0",
            ["description_detail"] = string.Empty,
            ["raid_id"] = "0",
            ["totalwar_id"] = "0",
            ["device_type"] = "0",
            ["purchase_type"] = "0",
            ["product_item_id"] = string.Empty,
            ["product_item_price"] = "0",
            ["charged_coin"] = "0",
            ["free_coin"] = "0",
            ["bonus_any_type"] = "0",
            ["bonus_any_id"] = "0",
            ["bonus_any_num"] = "0",
            ["bought_count"] = boughtCount.ToString(CultureInfo.InvariantCulture),
            ["enable_item"] = "1"
        };

    /// <summary>
    /// Formats a shop timestamp the way the native client parses it, i.e. in the
    /// JST business offset rather than UTC. Only an absent purchase history
    /// uses "0"; never use it for a product availability period.
    /// </summary>
    private static string FormatShopTime(DateTimeOffset? value) =>
        ProtocolTime.FormatOrZero(value);

    private static string FormatDailyExpiry(DateOnly serverDate) =>
        ProtocolTime.Format(ShopBusinessCalendar.GetNextResetUtc(serverDate));

    private static bool HasCategory(JsonObject body, int category) =>
        body["shop_categories"] is JsonArray categories &&
        categories.Any(node => TryReadCategory(node, out var valueCategory) &&
            valueCategory == category);

    private static string SerializePurchaseSnapshot(JsonObject response)
    {
        // This marker is persisted with the receipt, never sent to the client.
        response[StaminaSnapshotVersionKey] = 1;
        return response.ToJsonString();
    }

    private JsonObject ParseStoredShopResponse(
        string? responseJson, PlayerRecord player, BattleStaminaState stamina) =>
        RestorePurchaseSnapshot(responseJson, PlayerProtocolProjection.BuildUserStatus(
            player, CompatibilityNow, stamina: stamina));

    internal static JsonObject RestorePurchaseSnapshot(string? responseJson, JsonObject currentStatus)
    {
        var response = responseJson is null
            ? null
            : JsonNode.Parse(responseJson) as JsonObject;
        if (response is null)
            throw new InvalidOperationException(
                "Successful shop transaction lost its response snapshot.");
        // Receipts from before the stamina fix used the projection's default
        // 40/40. Correct only their outgoing display; never rewrite settlement
        // history or infer receipt age from a legitimate 40/40 player state.
        if (!response.ContainsKey(StaminaSnapshotVersionKey) &&
            response["user_status"] is JsonObject status)
        {
            foreach (var key in new[] { "stamina", "max_stamina",
                         "stamina_last_recovery_time", "stamina_full_recovery_time" })
                status[key] = currentStatus[key]!.DeepClone();
        }
        response.Remove(StaminaSnapshotVersionKey);
        return ShopPurchaseResponseCompatibility.EnsureShopItem(response);
    }

    // Native shop periods share the response header's compatibility clock.
    // Real UTC remains authoritative in both stores, including at grace expiry.
    private JsonObject BuildEventItem(
        EventShopRevision revision,
        EventShopOffer offer,
        EventReleaseDeployment deployment) =>
        JourneyTokenShop.Details(new()
        {
            ["id"] = offer.ShopItemId.ToString(),
            ["event_group_id"] = LaunchEventMissionCatalog.ResolveMissionFamily(revision.EventGroupId).ToString(),
            ["name"] = offer.Name,
            ["description"] = offer.ResetsDaily
                ? offer.Description + "\n每日北京时间 05:00 刷新兑换次数。"
                : offer.Description,
            ["sort_no"] = ShopItemSortPolicy.ForWire(offer.SortNo, offer.RewardAssortmentType),
            ["image_path"] = ShopImagePathPolicy.ForWire(
                offer.ImagePath, offer.RewardAssortmentType),
            ["shop_category"] = EventShopPolicy.ShopCategory.ToString(),
            ["use_item_price"] = offer.PriceAmount.ToString(),
            ["sale_any_type"] = offer.RewardAssortmentType.ToString(),
            ["sale_any_id"] = offer.RewardAssetId.ToString(),
            ["sale_any_num"] = offer.RewardAmount.ToString(),
            ["limit_count"] = offer.HasAccountLimit ? offer.AccountLimit.ToString() : "0",
            ["reset_type"] = offer.ResetsDaily ? "1" : "0",
            ["public_period_view_type"] = "0",
            ["period_start_time"] = FormatShopTime(CompatibilityNow.Add(deployment.StartsAtUtc - utcNow())),
            ["period_end_time"] = FormatShopTime(CompatibilityNow.Add(
                (RaidTicketEventShopPolicy.IsTicketOffer(offer.ShopItemId)
                    ? new[] { deployment.EndsAtUtc, RaidCalendar.Window(gameplayPublication.Value,
                        RaidTicketEventShopPolicy.RaidId(offer.ShopItemId)).BattleEnd }.Min()
                    : EventExchangePolicy.EndsAt(deployment)) - utcNow()))
        });

    private static JsonObject EmptyShopSection() =>
        new()
        {
            ["items"] = new JsonArray(),
            ["user_limit_items"] = new JsonArray(),
            ["enable_item_ids"] = new JsonArray()
        };

    private sealed record BuyRequest(int ShopCategory, int ShopItemId, int PurchaseNum);

    private sealed record ShopContentBinding(
        ContentReleaseRevision? Release,
        ShopReleaseRevisionBundle? Bundle,
        bool RequiresPublishedRelease);
}
