namespace LostFlag.Server.Storage;

public sealed class InMemoryEventShopStore(
    IEventShopAssetGrantStore? assetGrantStore = null,
    IEventReleaseStore? eventReleaseStore = null) : IEventShopStore
{
    private readonly object sync = new();
    private readonly Dictionary<Guid, EventShopRevision> revisions = [];
    private readonly Dictionary<(long UserId, int EventGroupId), long> balances = [];
    private readonly Dictionary<(long UserId, int EventGroupId, string RequestKey), EventShopOrder> orders = [];
    private readonly Dictionary<(long UserId, int EventGroupId, string OperationId), StoredOperation>
        operations = [];
    private readonly Dictionary<(long UserId, int EventGroupId, int ShopItemId), int> purchaseLimits = [];
    private readonly List<EventShopLedgerEntry> ledger = [];

    public string ProviderName => "InMemory";

    public Task InitializeAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.CompletedTask;
    }

    public Task<EventShopRevision> CreateDraftAsync(
        int eventGroupId,
        string configVersion,
        DateTimeOffset createdAtUtc,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ValidateDraft(eventGroupId, configVersion);
        lock (sync)
        {
            var revision = new EventShopRevision(
                Guid.NewGuid(), eventGroupId, configVersion,
                EventShopRevisionState.Draft, createdAtUtc, createdAtUtc);
            revisions.Add(revision.RevisionId, revision);
            return Task.FromResult(revision);
        }
    }

    public async Task<EventShopRevision> GetOrCreatePublishedPreparationAsync(
        int eventGroupId,
        string configVersion,
        DateTimeOffset publishedAtUtc,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ValidateDraft(eventGroupId, configVersion);
        await InMemoryEventCommerceCoordinator.Gate.WaitAsync(cancellationToken);
        try
        {
            lock (sync)
            {
                var published = revisions.Values
                    .Where(item => item.EventGroupId == eventGroupId &&
                                   item.State == EventShopRevisionState.Published)
                    .ToArray();
                if (published.Length > 1)
                {
                    throw new EventShopPublicationConflictException(
                        $"Event-shop group {eventGroupId} has more than one Published revision.");
                }

                if (published.SingleOrDefault() is { } existing)
                {
                    if (!string.Equals(existing.ConfigVersion, configVersion, StringComparison.Ordinal))
                    {
                        throw new EventShopPublicationConflictException(
                            $"Event-shop group {eventGroupId} already publishes config '{existing.ConfigVersion}'.");
                    }

                    return existing;
                }

                var revision = new EventShopRevision(
                    Guid.NewGuid(), eventGroupId, configVersion,
                    EventShopRevisionState.Published, publishedAtUtc, publishedAtUtc);
                revisions.Add(revision.RevisionId, revision);
                return revision;
            }
        }
        finally
        {
            InMemoryEventCommerceCoordinator.Gate.Release();
        }
    }

    public async Task<EventShopRevision?> SetStateAsync(
        Guid revisionId,
        EventShopRevisionState state,
        DateTimeOffset updatedAtUtc,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (state is not (EventShopRevisionState.Published or EventShopRevisionState.Retired))
        {
            throw new ArgumentOutOfRangeException(nameof(state));
        }

        await InMemoryEventCommerceCoordinator.Gate.WaitAsync(cancellationToken);
        try
        {
            lock (sync)
            {
                if (!revisions.TryGetValue(revisionId, out var current))
                {
                    return null;
                }

                if (state == EventShopRevisionState.Published)
                {
                    foreach (var existing in revisions.Values
                                 .Where(item => item.EventGroupId == current.EventGroupId &&
                                                item.State == EventShopRevisionState.Published)
                                 .ToArray())
                    {
                        revisions[existing.RevisionId] = existing with
                        {
                            State = EventShopRevisionState.Retired,
                            UpdatedAtUtc = updatedAtUtc
                        };
                    }
                }

                var updated = current with { State = state, UpdatedAtUtc = updatedAtUtc };
                revisions[revisionId] = updated;
                return updated;
            }
        }
        finally
        {
            InMemoryEventCommerceCoordinator.Gate.Release();
        }
    }

    public async Task<EventShopPublicationCheckpoint?> PublishWithCheckpointAsync(
        Guid revisionId,
        DateTimeOffset publishedAtUtc,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await InMemoryEventCommerceCoordinator.Gate.WaitAsync(cancellationToken);
        try
        {
            lock (sync)
            {
                if (!revisions.TryGetValue(revisionId, out var targetBefore))
                {
                    return null;
                }

                if (targetBefore.State != EventShopRevisionState.Draft)
                {
                    throw new EventShopPublicationConflictException(
                        $"Event-shop revision {revisionId:D} is no longer Draft.");
                }

                var published = revisions.Values
                    .Where(item => item.EventGroupId == targetBefore.EventGroupId &&
                                   item.State == EventShopRevisionState.Published)
                    .ToArray();
                if (published.Length > 1)
                {
                    throw new EventShopPublicationConflictException(
                        $"Event-shop group {targetBefore.EventGroupId} has more than one Published revision.");
                }

                var displacedBefore = published.SingleOrDefault();
                var displacedAfter = displacedBefore is null
                    ? null
                    : displacedBefore with
                    {
                        State = EventShopRevisionState.Retired,
                        UpdatedAtUtc = publishedAtUtc
                    };
                var targetAfter = targetBefore with
                {
                    State = EventShopRevisionState.Published,
                    UpdatedAtUtc = publishedAtUtc
                };

                if (displacedAfter is not null)
                {
                    revisions[displacedAfter.RevisionId] = displacedAfter;
                }

                revisions[targetAfter.RevisionId] = targetAfter;
                return new EventShopPublicationCheckpoint(
                    targetBefore,
                    targetAfter,
                    displacedBefore,
                    displacedAfter);
            }
        }
        finally
        {
            InMemoryEventCommerceCoordinator.Gate.Release();
        }
    }

    public async Task RestorePublicationCheckpointAsync(
        EventShopPublicationCheckpoint checkpoint,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(checkpoint);
        cancellationToken.ThrowIfCancellationRequested();
        await InMemoryEventCommerceCoordinator.Gate.WaitAsync(cancellationToken);
        try
        {
            lock (sync)
            {
                var target = revisions.GetValueOrDefault(
                    checkpoint.TargetAfterPublication.RevisionId);
                var published = revisions.Values
                    .Where(item =>
                        item.EventGroupId == checkpoint.TargetAfterPublication.EventGroupId &&
                        item.State == EventShopRevisionState.Published)
                    .ToArray();
                var displaced = checkpoint.DisplacedAfterPublication is { } expectedDisplaced
                    ? revisions.GetValueOrDefault(expectedDisplaced.RevisionId)
                    : null;

                if (target != checkpoint.TargetAfterPublication ||
                    published.Length != 1 ||
                    published[0] != checkpoint.TargetAfterPublication ||
                    displaced != checkpoint.DisplacedAfterPublication)
                {
                    throw new EventShopPublicationConflictException(
                        "Event-shop publication checkpoint cannot be restored because the published state changed.");
                }

                revisions[checkpoint.TargetBeforePublication.RevisionId] =
                    checkpoint.TargetBeforePublication;
                if (checkpoint.DisplacedBeforePublication is { } displacedBefore)
                {
                    revisions[displacedBefore.RevisionId] = displacedBefore;
                }
            }
        }
        finally
        {
            InMemoryEventCommerceCoordinator.Gate.Release();
        }
    }

    public Task<IReadOnlyList<EventShopRevision>> ListRevisionsAsync(
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (sync)
        {
            return Task.FromResult<IReadOnlyList<EventShopRevision>>(
                revisions.Values
                    .OrderByDescending(item => item.CreatedAtUtc)
                    .ThenByDescending(item => item.RevisionId)
                    .ToArray());
        }
    }

    public Task<EventShopRevision?> GetPublishedAsync(
        int eventGroupId,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (sync)
        {
            return Task.FromResult<EventShopRevision?>(
                revisions.Values.SingleOrDefault(item =>
                    item.EventGroupId == eventGroupId &&
                    item.State == EventShopRevisionState.Published));
        }
    }

    public Task<EventShopPlayerState> GetPlayerStateAsync(
        long userId,
        EventShopRevision revision,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (sync)
        {
            return Task.FromResult(BuildPlayerState(userId, revision));
        }
    }

    public Task<EventShopCompletedReplay?> ReadCompletedReplayAsync(
        long userId,
        int eventGroupId,
        int shopItemId,
        int purchaseNum,
        string requestKey,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (sync)
        {
            if (!orders.TryGetValue((userId, eventGroupId, requestKey), out var order))
            {
                return Task.FromResult<EventShopCompletedReplay?>(null);
            }

            var operationId = EventShopPolicy.BuildOperationId(eventGroupId, requestKey);
            if (!operations.TryGetValue((userId, eventGroupId, operationId), out var operation) ||
                operation.Status != EventShopPurchaseStatus.Completed)
            {
                return Task.FromResult<EventShopCompletedReplay?>(null);
            }

            var status = order.ShopItemId == shopItemId && order.PurchaseNum == purchaseNum
                ? EventShopPurchaseStatus.Replayed
                : EventShopPurchaseStatus.Conflict;
            return Task.FromResult<EventShopCompletedReplay?>(new(
                status,
                status == EventShopPurchaseStatus.Replayed ? operation.ResponseJson : null));
        }
    }

    public Task<EventShopPurchaseResult> PurchaseAsync(
        EventShopPurchaseCommand command,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        InMemoryEventCommerceCoordinator.Gate.Wait(cancellationToken);
        try
        {
            lock (sync)
            {
                var operationId = EventShopPolicy.BuildOperationId(command);
                var requestFingerprint = EventShopPolicy.BuildRequestFingerprint(command);
                var operationKey = (command.UserId, command.EventGroupId, operationId);
                var hasStoredOperation = operations.TryGetValue(
                    operationKey,
                    out var storedOperation);
                if (hasStoredOperation)
                {
                    if (storedOperation!.Status == EventShopPurchaseStatus.Completed &&
                        !EventShopPolicy.IsLegacyRequestKey(command.RequestKey) &&
                        orders.TryGetValue((command.UserId, command.EventGroupId, command.RequestKey), out var priorOrder) &&
                        priorOrder.ShopItemId == command.ShopItemId && priorOrder.PurchaseNum == command.PurchaseNum &&
                        EventShopPolicy.CanReplayAcrossLaunchVersions(
                            revisions.GetValueOrDefault(priorOrder.RevisionId)?.ConfigVersion,
                            revisions.GetValueOrDefault(command.RevisionId)?.ConfigVersion))
                    {
                        var priorCommand = command with { RevisionId = priorOrder.RevisionId };
                        var priorFingerprint = EventShopPolicy.BuildRequestFingerprint(priorCommand);
                        if (storedOperation.RequestFingerprint == priorFingerprint)
                        {
                            command = priorCommand;
                            requestFingerprint = priorFingerprint;
                        }
                    }
                    if (!string.Equals(
                            storedOperation!.RequestFingerprint,
                            requestFingerprint,
                            StringComparison.Ordinal))
                    {
                        return Task.FromResult(new EventShopPurchaseResult(
                            EventShopPurchaseStatus.Conflict,
                            null,
                            null,
                            null,
                            null));
                    }

                    if (storedOperation.Status != EventShopPurchaseStatus.Completed)
                    {
                        var failedRevision = revisions.GetValueOrDefault(command.RevisionId);
                        if (failedRevision is not null &&
                            failedRevision.EventGroupId != command.EventGroupId)
                        {
                            failedRevision = null;
                        }

                        return Task.FromResult(new EventShopPurchaseResult(
                            storedOperation.Status,
                            failedRevision,
                            failedRevision is null
                                ? null
                                : EventShopPolicy.FindOffer(
                                    failedRevision.ConfigVersion,
                                    command.ShopItemId),
                            null,
                            failedRevision is null
                                ? null
                                : BuildPlayerState(command.UserId, failedRevision)));
                    }
                }

                var replayKey = (command.UserId, command.EventGroupId, command.RequestKey);
                if (orders.TryGetValue(replayKey, out var replay))
                {
                    var replayRevision = revisions.GetValueOrDefault(replay.RevisionId)
                        ?? throw new InvalidOperationException(
                            "An event shop order references a missing revision.");
                    var replayOffer = EventShopPolicy.FindPurchasedOffer(replayRevision.ConfigVersion, replay);
                    var status = replay.RevisionId == command.RevisionId &&
                                 replay.EventGroupId == command.EventGroupId &&
                                 replay.ShopItemId == command.ShopItemId &&
                                 replay.PurchaseNum == command.PurchaseNum
                        ? EventShopPurchaseStatus.Replayed
                        : EventShopPurchaseStatus.Conflict;
                    return Task.FromResult(new EventShopPurchaseResult(
                        status,
                        replayRevision,
                        replayOffer,
                        replay,
                        BuildPlayerState(command.UserId, replayRevision))
                    {
                        EventProgress = storedOperation?.EventProgress ??
                            ReadCurrentEventProgress(command.UserId, replayRevision),
                        ResponseJson = storedOperation?.ResponseJson
                    });
                }

                if (hasStoredOperation)
                {
                    throw new InvalidOperationException(
                        "A completed event shop operation has no corresponding order.");
                }

                var deploymentStartsAtUtc = command.DeploymentStartsAtUtc;
                var deploymentEndsAtUtc = default(DateTimeOffset);
                if (eventReleaseStore is not null)
                {
                    var deployment = eventReleaseStore
                        .ListDeploymentHistoryAsync(cancellationToken)
                        .GetAwaiter()
                        .GetResult().SingleOrDefault(item => item.DeploymentId == command.DeploymentId);
                    if (deployment is null ||
                        !LostFlag.Server.Application.EventExchangePolicy.IsShopOpen(deployment, command.RequestedAtUtc) ||
                        deployment.DeploymentId != command.DeploymentId ||
                        deployment.EventGroupId != command.EventGroupId)
                    {
                        return Task.FromResult(RecordFailure(
                            command,
                            operationId,
                            requestFingerprint,
                            EventShopPurchaseStatus.Unavailable,
                            null,
                            null,
                            null));
                    }
                    deploymentStartsAtUtc = deployment.StartsAtUtc;
                    deploymentEndsAtUtc = deployment.EndsAtUtc;
                }

                if (!revisions.TryGetValue(command.RevisionId, out var revision) ||
                    revision.EventGroupId != command.EventGroupId ||
                    revision.State != EventShopRevisionState.Published)
                {
                    return Task.FromResult(RecordFailure(
                        command,
                        operationId,
                        requestFingerprint,
                        EventShopPurchaseStatus.Unavailable,
                        revision?.EventGroupId == command.EventGroupId ? revision : null,
                        null,
                        null));
                }

                var config = EventShopPolicy.GetShopConfigWithExchangeTiers(
                    revision.ConfigVersion, revision.EventGroupId, deploymentStartsAtUtc);
                var offer = config.Offers.SingleOrDefault(item => item.ShopItemId == command.ShopItemId);
                if (offer is null)
                {
                    return Task.FromResult(RecordFailure(
                        command,
                        operationId,
                        requestFingerprint,
                        EventShopPurchaseStatus.ItemNotFound,
                        revision,
                        null,
                        BuildPlayerState(command.UserId, revision)));
                }

                if (command.PurchaseNum <= 0)
                {
                    return Task.FromResult(RecordFailure(
                        command,
                        operationId,
                        requestFingerprint,
                        EventShopPurchaseStatus.InvalidQuantity,
                        revision,
                        offer,
                        BuildPlayerState(command.UserId, revision)));
                }

                var stateBeforePurchase = BuildPlayerState(command.UserId, revision);
                if (!EventShopPolicy.IsOfferAvailable(
                        config,
                        offer,
                        stateBeforePurchase,
                        deploymentStartsAtUtc,
                        command.RequestedAtUtc, deploymentEndsAtUtc))
                {
                    return Task.FromResult(RecordFailure(
                        command,
                        operationId,
                        requestFingerprint,
                        EventShopPurchaseStatus.OfferUnavailable,
                        revision,
                        offer,
                        stateBeforePurchase));
                }

                var limitKey = (command.UserId, command.EventGroupId, command.ShopItemId);
                var purchased = purchaseLimits.GetValueOrDefault(limitKey);
                if (offer.HasAccountLimit &&
                    command.PurchaseNum > offer.AccountLimit - EventShopPolicy.PurchasedCount(config, offer,
                        stateBeforePurchase, deploymentStartsAtUtc, command.RequestedAtUtc, deploymentEndsAtUtc))
                {
                    return Task.FromResult(RecordFailure(
                        command,
                        operationId,
                        requestFingerprint,
                        EventShopPurchaseStatus.LimitReached,
                        revision,
                        offer,
                        BuildPlayerState(command.UserId, revision)));
                }

                var balanceKey = (command.UserId, command.EventGroupId);
                var usesEventPoints = EventShopPolicy.UsesEventPoints(revision.ConfigVersion);
                var balance = GetCurrencyBalance(command.UserId, revision, config);
                long cost;
                try { cost = checked(offer.PriceAmount * command.PurchaseNum); }
                catch (OverflowException)
                {
                    return Task.FromResult(RecordFailure(
                        command,
                        operationId,
                        requestFingerprint,
                        EventShopPurchaseStatus.InvalidQuantity,
                        revision,
                        offer,
                        BuildPlayerState(command.UserId, revision)));
                }

                if (balance < cost)
                {
                    return Task.FromResult(RecordFailure(
                        command,
                        operationId,
                        requestFingerprint,
                        EventShopPurchaseStatus.InsufficientCurrency,
                        revision,
                        offer,
                        BuildPlayerState(command.UserId, revision)));
                }

                var order = new EventShopOrder(
                    Guid.NewGuid(), command.UserId, revision.RevisionId, command.EventGroupId,
                    command.ShopItemId, command.PurchaseNum, cost, command.RequestedAtUtc);
                var purchasedAfter = checked(purchased + command.PurchaseNum);
                var rewardAmount = checked(offer.RewardAmount * command.PurchaseNum);
                // The in-memory store has no equipment-instance store.  It may
                // not report success by turning a native equipment into a stack.
                if (EventShopPolicy.IsNativeEquipmentInstance(
                        offer.RewardAssortmentType,
                        offer.RewardAssetId))
                {
                    return Task.FromResult(RecordFailure(
                        command,
                        operationId,
                        requestFingerprint,
                        EventShopPurchaseStatus.OfferUnavailable,
                        revision,
                        offer,
                        BuildPlayerState(command.UserId, revision)));
                }

                EventShopAssetGrantResult? assetGrant = null;
                if (assetGrantStore is not null)
                {
                    assetGrant = assetGrantStore.GrantEventShopAsync(
                            command.UserId,
                            usesEventPoints ? LaunchEventMissionCatalog.ResolveMissionFamily(command.EventGroupId) : command.EventGroupId,
                            order.OrderId,
                            usesEventPoints ? cost : 0,
                            [new EventShopAssetGrant(
                            offer.RewardAssortmentType,
                            offer.RewardAssetId,
                            rewardAmount,
                            offer.ShopItemId)],
                            command.RequestedAtUtc,
                            CancellationToken.None,
                            command.ResponseFactory is null ? null : grant =>
                            {
                                var response = command.ResponseFactory(new EventShopPurchaseSnapshot(
                                    revision, offer, grant.Assets, [],
                                    usesEventPoints ? grant.EventProgress : null));
                                if (System.Text.Json.Nodes.JsonNode.Parse(response) is not
                                    System.Text.Json.Nodes.JsonObject)
                                    throw new InvalidOperationException("Invalid event shop purchase response.");
                                return response;
                            })
                        .GetAwaiter()
                        .GetResult();
                }

                if (usesEventPoints && assetGrant is null)
                {
                    return Task.FromResult(RecordFailure(
                        command,
                        operationId,
                        requestFingerprint,
                        EventShopPurchaseStatus.InsufficientCurrency,
                        revision,
                        offer,
                        BuildPlayerState(command.UserId, revision)));
                }

                if (!usesEventPoints)
                {
                    balances[balanceKey] = balance - cost;
                }
                purchaseLimits[limitKey] = purchasedAfter;
                orders.Add(replayKey, order);
                var responseJson = assetGrant?.ResponseJson;
                operations[operationKey] = new(
                    requestFingerprint,
                    EventShopPurchaseStatus.Completed,
                    usesEventPoints ? assetGrant?.EventProgress : null,
                    responseJson);
                ledger.Add(new EventShopLedgerEntry(order.OrderId, command.UserId, command.EventGroupId,
                    "currency_debit", offer.PriceAssortmentType, offer.PriceAssetId, -cost,
                    command.RequestedAtUtc));
                ledger.Add(new EventShopLedgerEntry(order.OrderId, command.UserId, command.EventGroupId,
                    "reward_credit", offer.RewardAssortmentType, offer.RewardAssetId,
                    rewardAmount, command.RequestedAtUtc));
                return Task.FromResult(new EventShopPurchaseResult(
                    EventShopPurchaseStatus.Completed, revision, offer, order,
                    BuildPlayerState(command.UserId, revision))
                {
                    EventProgress = usesEventPoints ? assetGrant?.EventProgress : null,
                    ResponseJson = responseJson
                });
            }
        }
        finally
        {
            InMemoryEventCommerceCoordinator.Gate.Release();
        }
    }

    private EventShopPurchaseResult RecordFailure(
        EventShopPurchaseCommand command,
        string operationId,
        string requestFingerprint,
        EventShopPurchaseStatus status,
        EventShopRevision? revision,
        EventShopOffer? offer,
        EventShopPlayerState? state)
    {
        if (!EventShopPolicy.IsLegacyRequestKey(command.RequestKey))
        {
            operations[(command.UserId, command.EventGroupId, operationId)] = new(
                requestFingerprint,
                status);
        }

        return new EventShopPurchaseResult(status, revision, offer, null, state);
    }

    private EventShopPlayerState BuildPlayerState(long userId, EventShopRevision revision)
    {
        var config = EventShopPolicy.GetConfig(revision.ConfigVersion);
        var balance = GetCurrencyBalance(userId, revision, config);
        return new EventShopPlayerState(
            balance,
            purchaseLimits
                .Where(entry => entry.Key.UserId == userId &&
                                entry.Key.EventGroupId == revision.EventGroupId)
                .ToDictionary(entry => entry.Key.ShopItemId, entry => entry.Value))
        { TimedPurchases = orders.Values.Where(o => o.UserId == userId &&
            (o.EventGroupId == revision.EventGroupId || RaidTicketEventShopPolicy.IsTicketOffer(o.ShopItemId))).ToArray() };
    }

    private long GetCurrencyBalance(
        long userId,
        EventShopRevision revision,
        EventShopConfig config)
    {
        if (!EventShopPolicy.UsesEventPoints(revision.ConfigVersion))
        {
            return balances.GetValueOrDefault(
                (userId, revision.EventGroupId),
                config.InitialCurrencyBalance);
        }

        return assetGrantStore?
            .GetEventProgressAsync(userId, LaunchEventMissionCatalog.ResolveMissionFamily(revision.EventGroupId), CancellationToken.None)
            .GetAwaiter()
            .GetResult()?
            .EventPoint ?? 0;
    }

    private PlayerEventProgressState? ReadCurrentEventProgress(
        long userId,
        EventShopRevision revision) =>
        EventShopPolicy.UsesEventPoints(revision.ConfigVersion)
            ? assetGrantStore?
                .GetEventProgressAsync(
                    userId,
                    LaunchEventMissionCatalog.ResolveMissionFamily(revision.EventGroupId),
                    CancellationToken.None)
                .GetAwaiter()
                .GetResult()
            : null;

    private static void ValidateDraft(int eventGroupId, string configVersion)
    {
        if (!EventShopPolicy.IsPublishableGroup(eventGroupId))
        {
            throw new EventReleaseNotPublishableException(eventGroupId);
        }

        _ = EventShopPolicy.GetConfigForEventGroup(configVersion, eventGroupId);
    }

    private sealed record EventShopLedgerEntry(
        Guid OrderId,
        long UserId,
        int EventGroupId,
        string EntryKind,
        int AssortmentType,
        long AssetId,
        long Delta,
        DateTimeOffset CreatedAtUtc);

    private sealed record StoredOperation(
        string RequestFingerprint,
        EventShopPurchaseStatus Status,
        PlayerEventProgressState? EventProgress = null,
        string? ResponseJson = null);
}
