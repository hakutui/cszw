using System.Text.Json.Nodes;
using LostFlag.Server.Configuration;
using Npgsql;

namespace LostFlag.Server.Storage;

public sealed class PostgresEventShopStore : IEventShopStore
{
    private readonly string connectionString;
    private readonly PostgresPlayerAssetStore playerAssets;
    private readonly GameplayPublicationOptions gameplayPublication;

    public PostgresEventShopStore(IConfiguration configuration)
        : this(configuration, null)
    {
    }

    internal PostgresEventShopStore(
        IConfiguration configuration,
        PostgresPlayerAssetStore? playerAssetStore = null,
        GameplayPublicationOptions? publication = null)
    {
        connectionString = configuration.GetConnectionString("LostFlag")
            ?? throw new InvalidOperationException("ConnectionStrings:LostFlag is required.");
        playerAssets = playerAssetStore ?? new PostgresPlayerAssetStore(configuration);
        gameplayPublication = publication ?? configuration.GetSection(GameplayPublicationOptions.SectionName)
            .Get<GameplayPublicationOptions>() ?? new();
    }

    public string ProviderName => "Postgres";

    public async Task InitializeAsync(CancellationToken cancellationToken)
    {
        const string readinessSql =
            """
            SELECT revision_id, event_group_id, config_version, state,
                   created_at, updated_at
            FROM event_shop_revisions LIMIT 0;
            SELECT user_id, event_group_id, currency_type, balance,
                   initialized_at, updated_at
            FROM event_shop_balances LIMIT 0;
            SELECT user_id, event_group_id, shop_item_id, purchase_count, updated_at
            FROM event_shop_purchase_limits LIMIT 0;
            SELECT order_id, user_id, revision_id, event_group_id, shop_item_id,
                   request_key, purchase_num, currency_cost, created_at
            FROM event_shop_orders LIMIT 0;
            SELECT ledger_id, order_id, user_id, event_group_id, entry_kind,
                   assortment_type, asset_id, delta, created_at
            FROM event_shop_ledger LIMIT 0;
            SELECT user_id, route, operation_id, request_fingerprint, state,
                   response_json, error_code, created_at, updated_at, completed_at
            FROM player_operations LIMIT 0;
            """;
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(readinessSql, connection);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<EventShopRevision> CreateDraftAsync(
        int eventGroupId,
        string configVersion,
        DateTimeOffset createdAtUtc,
        CancellationToken cancellationToken)
    {
        ValidateDraft(eventGroupId, configVersion);
        var revision = new EventShopRevision(
            Guid.NewGuid(), eventGroupId, configVersion,
            EventShopRevisionState.Draft, createdAtUtc, createdAtUtc);
        const string sql =
            """
            INSERT INTO event_shop_revisions
                (revision_id, event_group_id, config_version, state, created_at, updated_at)
            VALUES
                (@revision_id, @event_group_id, @config_version, 'Draft', @created_at, @updated_at);
            """;
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        AddRevisionParameters(command, revision);
        await command.ExecuteNonQueryAsync(cancellationToken);
        return revision;
    }

    public async Task<EventShopRevision> GetOrCreatePublishedPreparationAsync(
        int eventGroupId,
        string configVersion,
        DateTimeOffset publishedAtUtc,
        CancellationToken cancellationToken)
    {
        ValidateDraft(eventGroupId, configVersion);
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await PostgresContentPublicationCoordinator.AcquireAsync(
            connection,
            transaction,
            cancellationToken);

        var published = await ReadPublishedRevisionsForUpdateAsync(
            connection,
            transaction,
            eventGroupId,
            cancellationToken);
        if (published.Count > 1)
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

            await transaction.CommitAsync(cancellationToken);
            return existing;
        }

        var revision = new EventShopRevision(
            Guid.NewGuid(), eventGroupId, configVersion,
            EventShopRevisionState.Published, publishedAtUtc, publishedAtUtc);
        const string sql =
            """
            INSERT INTO event_shop_revisions
                (revision_id, event_group_id, config_version, state, created_at, updated_at)
            VALUES
                (@revision_id, @event_group_id, @config_version, 'Published', @created_at, @updated_at);
            """;
        await using (var command = new NpgsqlCommand(sql, connection, transaction))
        {
            AddRevisionParameters(command, revision);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
        return revision;
    }

    public async Task<EventShopRevision?> SetStateAsync(
        Guid revisionId,
        EventShopRevisionState state,
        DateTimeOffset updatedAtUtc,
        CancellationToken cancellationToken)
    {
        if (state is not (EventShopRevisionState.Published or EventShopRevisionState.Retired))
        {
            throw new ArgumentOutOfRangeException(nameof(state));
        }

        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await PostgresContentPublicationCoordinator.AcquireAsync(
            connection,
            transaction,
            cancellationToken);
        var current = await ReadRevisionForUpdateAsync(connection, transaction, revisionId, cancellationToken);
        if (current is null)
        {
            await transaction.CommitAsync(cancellationToken);
            return null;
        }

        if (state == EventShopRevisionState.Published)
        {
            const string retireExistingSql =
                "UPDATE event_shop_revisions SET state = 'Retired', updated_at = @updated_at WHERE event_group_id = @event_group_id AND state = 'Published' AND revision_id <> @revision_id;";
            await using var retire = new NpgsqlCommand(retireExistingSql, connection, transaction);
            retire.Parameters.AddWithValue("updated_at", updatedAtUtc);
            retire.Parameters.AddWithValue("event_group_id", current.EventGroupId);
            retire.Parameters.AddWithValue("revision_id", revisionId);
            await retire.ExecuteNonQueryAsync(cancellationToken);
        }

        const string updateSql =
            "UPDATE event_shop_revisions SET state = @state, updated_at = @updated_at WHERE revision_id = @revision_id;";
        await using (var update = new NpgsqlCommand(updateSql, connection, transaction))
        {
            update.Parameters.AddWithValue("state", StateName(state));
            update.Parameters.AddWithValue("updated_at", updatedAtUtc);
            update.Parameters.AddWithValue("revision_id", revisionId);
            await update.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
        return current with { State = state, UpdatedAtUtc = updatedAtUtc };
    }

    public async Task<EventShopPublicationCheckpoint?> PublishWithCheckpointAsync(
        Guid revisionId,
        DateTimeOffset publishedAtUtc,
        CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await PostgresContentPublicationCoordinator.AcquireAsync(
            connection,
            transaction,
            cancellationToken);
        var targetBefore = await ReadRevisionForUpdateAsync(
            connection,
            transaction,
            revisionId,
            cancellationToken);
        if (targetBefore is null)
        {
            await transaction.CommitAsync(cancellationToken);
            return null;
        }

        if (targetBefore.State != EventShopRevisionState.Draft)
        {
            throw new EventShopPublicationConflictException(
                $"Event-shop revision {revisionId:D} is no longer Draft.");
        }

        var published = await ReadPublishedRevisionsForUpdateAsync(
            connection,
            transaction,
            targetBefore.EventGroupId,
            cancellationToken);
        if (published.Count > 1)
        {
            throw new EventShopPublicationConflictException(
                $"Event-shop group {targetBefore.EventGroupId} has more than one Published revision.");
        }

        var displacedBefore = published.SingleOrDefault();
        EventShopRevision? displacedAfter = null;
        if (displacedBefore is not null)
        {
            displacedAfter = await UpdateRevisionStateAsync(
                connection,
                transaction,
                displacedBefore.RevisionId,
                EventShopRevisionState.Retired,
                publishedAtUtc,
                cancellationToken);
        }

        var targetAfter = await UpdateRevisionStateAsync(
            connection,
            transaction,
            targetBefore.RevisionId,
            EventShopRevisionState.Published,
            publishedAtUtc,
            cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new EventShopPublicationCheckpoint(
            targetBefore,
            targetAfter,
            displacedBefore,
            displacedAfter);
    }

    public async Task RestorePublicationCheckpointAsync(
        EventShopPublicationCheckpoint checkpoint,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(checkpoint);
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await PostgresContentPublicationCoordinator.AcquireAsync(
            connection,
            transaction,
            cancellationToken);
        var target = await ReadRevisionForUpdateAsync(
            connection,
            transaction,
            checkpoint.TargetAfterPublication.RevisionId,
            cancellationToken);
        var published = await ReadPublishedRevisionsForUpdateAsync(
            connection,
            transaction,
            checkpoint.TargetAfterPublication.EventGroupId,
            cancellationToken);
        var displaced = checkpoint.DisplacedAfterPublication is { } expectedDisplaced
            ? await ReadRevisionForUpdateAsync(
                connection,
                transaction,
                expectedDisplaced.RevisionId,
                cancellationToken)
            : null;

        if (target != checkpoint.TargetAfterPublication ||
            published.Count != 1 ||
            published[0] != checkpoint.TargetAfterPublication ||
            displaced != checkpoint.DisplacedAfterPublication)
        {
            throw new EventShopPublicationConflictException(
                "Event-shop publication checkpoint cannot be restored because the published state changed.");
        }

        await UpdateRevisionStateAsync(
            connection,
            transaction,
            checkpoint.TargetBeforePublication.RevisionId,
            checkpoint.TargetBeforePublication.State,
            checkpoint.TargetBeforePublication.UpdatedAtUtc,
            cancellationToken);
        if (checkpoint.DisplacedBeforePublication is { } displacedBefore)
        {
            await UpdateRevisionStateAsync(
                connection,
                transaction,
                displacedBefore.RevisionId,
                displacedBefore.State,
                displacedBefore.UpdatedAtUtc,
                cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<EventShopRevision>> ListRevisionsAsync(
        CancellationToken cancellationToken)
    {
        const string sql =
            "SELECT revision_id, event_group_id, config_version, state, created_at, updated_at FROM event_shop_revisions ORDER BY created_at DESC, revision_id DESC;";
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var results = new List<EventShopRevision>();
        while (await reader.ReadAsync(cancellationToken)) results.Add(ReadRevision(reader));
        return results;
    }

    public async Task<EventShopRevision?> GetPublishedAsync(
        int eventGroupId,
        CancellationToken cancellationToken)
    {
        const string sql =
            "SELECT revision_id, event_group_id, config_version, state, created_at, updated_at FROM event_shop_revisions WHERE event_group_id = @event_group_id AND state = 'Published';";
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("event_group_id", eventGroupId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadRevision(reader) : null;
    }

    public async Task<EventShopPlayerState> GetPlayerStateAsync(
        long userId,
        EventShopRevision revision,
        CancellationToken cancellationToken)
    {
        var config = EventShopPolicy.GetConfig(revision.ConfigVersion);
        await using var connection = await OpenAsync(cancellationToken);
        var balance = await ReadCurrencyBalanceAsync(
            connection, null, userId, revision, config,
            lockForUpdate: false, cancellationToken);
        var purchases = await ReadPurchaseLimitsAsync(
            connection, null, userId, revision.EventGroupId, lockForUpdate: false, cancellationToken);
        await MergeRaidTicketLimitsAsync(connection, null, userId, revision.EventGroupId, purchases, cancellationToken);
        return new EventShopPlayerState(balance, purchases)
        { TimedPurchases = await ReadTimedPurchasesAsync(connection, null, userId, revision, cancellationToken) };
    }

    public async Task<EventShopPlayerState> GetPlayerStateAsync(long userId, EventShopRevision revision,
        DateTimeOffset startsAtUtc, DateTimeOffset requestedAtUtc, DateTimeOffset endsAtUtc,
        CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var config = RaidTicketEventShopPolicy.Append(EventShopPolicy.GetConfigForEventGroup(
            revision.ConfigVersion, revision.EventGroupId, startsAtUtc), gameplayPublication,
            requestedAtUtc, startsAtUtc, endsAtUtc);
        var balance = await ReadCurrencyBalanceAsync(connection, null, userId, revision, config,
            false, cancellationToken);
        var purchases = await ReadPurchaseLimitsAsync(connection, null, userId, revision.EventGroupId,
            false, cancellationToken);
        await MergeRaidTicketLimitsAsync(connection, null, userId, revision.EventGroupId, purchases, cancellationToken);
        return new EventShopPlayerState(balance, purchases)
        {
            TimedPurchaseCounts = await ReadTimedPurchaseCountsAsync(connection, null, userId,
                revision, config, startsAtUtc, requestedAtUtc, endsAtUtc, cancellationToken)
        };
    }

    public async Task<EventShopCompletedReplay?> ReadCompletedReplayAsync(
        long userId,
        int eventGroupId,
        int shopItemId,
        int purchaseNum,
        string requestKey,
        CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        const string sql =
            """
            SELECT orders.order_id, orders.shop_item_id, orders.purchase_num,
                   operations.response_json
            FROM event_shop_orders orders
            JOIN player_operations operations
              ON operations.user_id = orders.user_id
             AND operations.route = @route
             AND operations.operation_id = @operation_id
             AND operations.state = 'completed'
            WHERE orders.user_id = @user_id
              AND orders.event_group_id = @event_group_id
              AND orders.request_key = @request_key;
            """;
        await using var query = new NpgsqlCommand(sql, connection);
        query.Parameters.AddWithValue("user_id", userId);
        query.Parameters.AddWithValue("event_group_id", eventGroupId);
        query.Parameters.AddWithValue("request_key", requestKey);
        query.Parameters.AddWithValue("route", EventShopPolicy.OperationRoute);
        query.Parameters.AddWithValue("operation_id", EventShopPolicy.BuildOperationId(eventGroupId, requestKey));
        await using var reader = await query.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        var orderId = reader.GetGuid(0);
        var status = reader.GetInt32(1) == shopItemId && reader.GetInt32(2) == purchaseNum
            ? EventShopPurchaseStatus.Replayed
            : EventShopPurchaseStatus.Conflict;
        var responseJson = reader.IsDBNull(3) ? null : reader.GetString(3);
        return new EventShopCompletedReplay(
            status,
            status == EventShopPurchaseStatus.Replayed && responseJson is not null
                ? ParseStoredPurchaseResponse(responseJson, orderId)
                : null);
    }

    public async Task<EventShopPurchaseResult> PurchaseAsync(
        EventShopPurchaseCommand command,
        CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        try
        {
            await PostgresPlayerAssetLock.AcquireAsync(
                connection,
                transaction,
                command.UserId,
                cancellationToken);

            var operationId = EventShopPolicy.BuildOperationId(command);
            var requestFingerprint = EventShopPolicy.BuildRequestFingerprint(command);
            var operation = await PostgresPlayerOperationStore.ClaimAsync(
                connection,
                transaction,
                command.UserId,
                EventShopPolicy.OperationRoute,
                operationId,
                requestFingerprint,
                command.RequestedAtUtc,
                cancellationToken);
            switch (operation.Status)
            {
                case PostgresPlayerOperationClaimStatus.Failed:
                    return await CompleteFailedReplayAsync(
                        connection,
                        transaction,
                        command,
                        operation.ErrorCode!,
                        cancellationToken);
                case PostgresPlayerOperationClaimStatus.Conflict:
                    if (!EventShopPolicy.IsLegacyRequestKey(command.RequestKey))
                    {
                        var priorOrder = await FindOrderAsync(connection, transaction, command, cancellationToken);
                        if (priorOrder is not null && priorOrder.ShopItemId == command.ShopItemId &&
                            priorOrder.PurchaseNum == command.PurchaseNum &&
                            await CanReplayAcrossLaunchVersionsAsync(connection, transaction, command, priorOrder, cancellationToken))
                        {
                            // Keep the original fingerprint, including deployment, item and quantity.
                            var priorCommand = command with { RevisionId = priorOrder.RevisionId };
                            var priorOperation = await PostgresPlayerOperationStore.ClaimAsync(
                                connection, transaction, command.UserId, EventShopPolicy.OperationRoute, operationId,
                                EventShopPolicy.BuildRequestFingerprint(priorCommand), command.RequestedAtUtc, cancellationToken);
                            if (priorOperation.Status == PostgresPlayerOperationClaimStatus.Replayed)
                                return await CompleteOrderReplayAsync(connection, transaction, priorCommand, priorOrder,
                                    cancellationToken, storedResponseJson: priorOperation.ResponseJson);
                        }
                    }
                    await transaction.CommitAsync(cancellationToken);
                    return new EventShopPurchaseResult(
                        EventShopPurchaseStatus.Conflict,
                        null,
                        null,
                        null,
                        null);
                case PostgresPlayerOperationClaimStatus.InProgress:
                    await transaction.CommitAsync(cancellationToken);
                    return new EventShopPurchaseResult(
                        EventShopPurchaseStatus.OperationInProgress,
                        null,
                        null,
                        null,
                        null);
                case PostgresPlayerOperationClaimStatus.Replayed:
                    var completedOrder = await FindOrderAsync(
                        connection,
                        transaction,
                        command,
                        cancellationToken)
                        ?? throw new InvalidOperationException(
                            "A completed event shop operation has no corresponding order.");
                    return await CompleteOrderReplayAsync(
                        connection,
                        transaction,
                        command,
                        completedOrder,
                        cancellationToken,
                        storedResponseJson: operation.ResponseJson);
                case PostgresPlayerOperationClaimStatus.Started:
                    break;
                default:
                    throw new InvalidOperationException(
                        "The event shop operation has an unsupported state.");
            }

            // A legacy successful order predates player_operations. Adopt it only
            // after the operation fingerprint has been claimed, so new retries
            // cannot bypass deployment/revision identity checks.
            var legacyOrder = await FindOrderAsync(
                connection,
                transaction,
                command,
                cancellationToken);
            if (legacyOrder is not null)
            {
                if (legacyOrder.RevisionId != command.RevisionId ||
                    legacyOrder.EventGroupId != command.EventGroupId ||
                    legacyOrder.ShopItemId != command.ShopItemId ||
                    legacyOrder.PurchaseNum != command.PurchaseNum)
                {
                    await transaction.RollbackAsync(cancellationToken);
                    return new EventShopPurchaseResult(
                        EventShopPurchaseStatus.Conflict,
                        null,
                        null,
                        null,
                        null);
                }

                return await CompleteOrderReplayAsync(
                    connection,
                    transaction,
                    command,
                    legacyOrder,
                    cancellationToken,
                    operationId,
                    requestFingerprint);
            }

            var deploymentStartsAtUtc = await ReadCurrentDeploymentStartForUpdateAsync(
                    connection,
                    transaction,
                    command.DeploymentId,
                    command.EventGroupId,
                    command.RevisionId,
                    command.ContentReleaseRevisionId,
                    cancellationToken);
            if (deploymentStartsAtUtc is null)
            {
                return await CompleteFailureAsync(
                    connection,
                    transaction,
                    command,
                    operationId,
                    requestFingerprint,
                    EventShopPurchaseStatus.Unavailable,
                    null,
                    null,
                    null,
                    cancellationToken);
            }

            var revision = await ReadRevisionForUpdateAsync(
                connection,
                transaction,
                command.RevisionId,
                cancellationToken);
            if (revision is null || revision.EventGroupId != command.EventGroupId ||
                revision.State != EventShopRevisionState.Published)
            {
                return await CompleteFailureAsync(
                    connection,
                    transaction,
                    command,
                    operationId,
                    requestFingerprint,
                    EventShopPurchaseStatus.Unavailable,
                    revision?.EventGroupId == command.EventGroupId ? revision : null,
                    null,
                    null,
                    cancellationToken);
            }

            var config = EventShopPolicy.GetShopConfigWithExchangeTiers(
                revision.ConfigVersion, revision.EventGroupId, deploymentStartsAtUtc.Value.Start);
            config = RaidTicketEventShopPolicy.Append(config, gameplayPublication, deploymentStartsAtUtc.Value.Now,
                deploymentStartsAtUtc.Value.Start, deploymentStartsAtUtc.Value.End);
            var offer = config.Offers.SingleOrDefault(item => item.ShopItemId == command.ShopItemId);
            if (offer is null || command.PurchaseNum <= 0)
            {
                var state = await ReadPlayerStateForUpdateAsync(
                    connection,
                    transaction,
                    command,
                    revision,
                    cancellationToken);
                return await CompleteFailureAsync(
                    connection,
                    transaction,
                    command,
                    operationId,
                    requestFingerprint,
                    offer is null
                        ? EventShopPurchaseStatus.ItemNotFound
                        : EventShopPurchaseStatus.InvalidQuantity,
                    revision,
                    offer,
                    state,
                    cancellationToken);
            }

            var usesEventPoints = EventShopPolicy.UsesEventPoints(revision.ConfigVersion);
            if (!usesEventPoints)
            {
                await EnsureBalanceRowAsync(
                    connection,
                    transaction,
                    command.UserId,
                    revision.EventGroupId,
                    config,
                    command.RequestedAtUtc,
                    cancellationToken);
            }

            await EnsureLimitRowAsync(
                connection,
                transaction,
                command.UserId,
                revision.EventGroupId,
                offer.ShopItemId,
                command.RequestedAtUtc,
                cancellationToken);
            var balance = await ReadCurrencyBalanceAsync(
                connection,
                transaction,
                command.UserId,
                revision,
                config,
                true,
                cancellationToken);
            var purchases = await ReadPurchaseLimitsAsync(
                connection,
                transaction,
                command.UserId,
                revision.EventGroupId,
                true,
                cancellationToken);
            var locallyPurchased = purchases.GetValueOrDefault(offer.ShopItemId);
            await MergeRaidTicketLimitsAsync(connection, transaction, command.UserId, revision.EventGroupId,
                purchases, cancellationToken);
            var purchased = purchases.GetValueOrDefault(offer.ShopItemId);
            // Locks can wait across the daily reset. Resolve the final stock
            // window before reading either the count or the ticket publication.
            if (RaidTicketEventShopPolicy.IsTicketOffer(offer.ShopItemId))
                command = command with { RequestedAtUtc =
                    await ReadDatabaseClockAsync(connection, transaction, cancellationToken) };
            var stateBeforePurchase = new EventShopPlayerState(balance, purchases)
            {
                TimedPurchaseCounts = await ReadTimedPurchaseCountsAsync(connection, transaction,
                    command.UserId, revision, config, deploymentStartsAtUtc.Value.Start,
                    command.RequestedAtUtc, deploymentStartsAtUtc.Value.End, cancellationToken)
            };
            if (RaidTicketEventShopPolicy.IsTicketOffer(offer.ShopItemId))
            {
                if (!RaidTicketEventShopPolicy.Append(
                    EventShopPolicy.GetConfigForEventGroup(revision.ConfigVersion, revision.EventGroupId,
                        deploymentStartsAtUtc.Value.Start), gameplayPublication,
                    command.RequestedAtUtc,
                    deploymentStartsAtUtc.Value.Start, deploymentStartsAtUtc.Value.End)
                    .Offers.Any(item => item.ShopItemId == offer.ShopItemId))
                    return await CompleteFailureAsync(connection, transaction, command, operationId, requestFingerprint,
                        EventShopPurchaseStatus.OfferUnavailable, revision, offer, stateBeforePurchase, cancellationToken);
            }
            if (!EventShopPolicy.IsOfferAvailable(
                    config,
                    offer,
                    stateBeforePurchase,
                    deploymentStartsAtUtc.Value.Start,
                    command.RequestedAtUtc, deploymentStartsAtUtc.Value.End))
            {
                return await CompleteFailureAsync(
                    connection,
                    transaction,
                    command,
                    operationId,
                    requestFingerprint,
                    EventShopPurchaseStatus.OfferUnavailable,
                    revision,
                    offer,
                    stateBeforePurchase,
                    cancellationToken);
            }
            long cost;
            try
            {
                cost = checked(offer.PriceAmount * command.PurchaseNum);
            }
            catch (OverflowException)
            {
                return await CompleteFailureAsync(
                    connection,
                    transaction,
                    command,
                    operationId,
                    requestFingerprint,
                    EventShopPurchaseStatus.InvalidQuantity,
                    revision,
                    offer,
                    new EventShopPlayerState(balance, purchases),
                    cancellationToken);
            }

            if (offer.HasAccountLimit &&
                command.PurchaseNum > offer.AccountLimit - EventShopPolicy.PurchasedCount(config, offer,
                    stateBeforePurchase, deploymentStartsAtUtc.Value.Start, command.RequestedAtUtc, deploymentStartsAtUtc.Value.End))
            {
                return await CompleteFailureAsync(
                    connection,
                    transaction,
                    command,
                    operationId,
                    requestFingerprint,
                    EventShopPurchaseStatus.LimitReached,
                    revision,
                    offer,
                    new EventShopPlayerState(balance, purchases),
                    cancellationToken);
            }

            if (balance < cost)
            {
                return await CompleteFailureAsync(
                    connection,
                    transaction,
                    command,
                    operationId,
                    requestFingerprint,
                    EventShopPurchaseStatus.InsufficientCurrency,
                    revision,
                    offer,
                    new EventShopPlayerState(balance, purchases),
                    cancellationToken);
            }

            var order = new EventShopOrder(
                Guid.NewGuid(),
                command.UserId,
                revision.RevisionId,
                revision.EventGroupId,
                offer.ShopItemId,
                command.PurchaseNum,
                cost,
                command.RequestedAtUtc);
            await InsertOrderAsync(
                connection,
                transaction,
                order,
                command.RequestKey,
                cancellationToken);
            if (usesEventPoints)
            {
                await UpdateEventPointBalanceAsync(
                    connection,
                    transaction,
                    command.UserId,
                    revision.EventGroupId,
                    balance - cost,
                    command.RequestedAtUtc,
                    cancellationToken);
            }
            else
            {
                await UpdateBalanceAsync(
                    connection,
                    transaction,
                    command.UserId,
                    revision.EventGroupId,
                    balance - cost,
                    command.RequestedAtUtc,
                    cancellationToken);
            }
            var eventProgress = usesEventPoints
                ? await ReadEventProgressAsync(
                    connection,
                    transaction,
                    command.UserId,
                    revision.EventGroupId,
                    lockForUpdate: false,
                    cancellationToken)
                    ?? throw new InvalidOperationException(
                        "The event-point shop progress disappeared during purchase.")
                : null;
            await UpdateLimitAsync(
                connection,
                transaction,
                command.UserId,
                revision.EventGroupId,
                offer.ShopItemId,
                locallyPurchased + command.PurchaseNum,
                command.RequestedAtUtc,
                cancellationToken);
            await InsertLedgerAsync(
                connection,
                transaction,
                order,
                "currency_debit",
                offer.PriceAssortmentType,
                offer.PriceAssetId,
                -cost,
                cancellationToken);
            var rewardAmount = checked(offer.RewardAmount * command.PurchaseNum);
            await InsertLedgerAsync(
                connection,
                transaction,
                order,
                "reward_credit",
                offer.RewardAssortmentType,
                offer.RewardAssetId,
                rewardAmount,
                cancellationToken);
            if (EventShopPolicy.IsNativeEquipmentInstance(
                    offer.RewardAssortmentType,
                    offer.RewardAssetId))
            {
                for (var index = 0; index < rewardAmount; index++)
                {
                    await PostgresPlayerEquipmentStore.InsertAsync(
                        connection,
                        transaction,
                        command.UserId,
                        checked((int)offer.RewardAssetId),
                        order.CreatedAtUtc,
                        cancellationToken);
                }
            }
            else
            {
                await playerAssets.InsertLedgerEntriesInTransactionAsync(
                    connection,
                    transaction,
                    [
                        new PlayerAssetLedgerEntry(
                            null,
                            command.UserId,
                            $"event_shop:{order.OrderId:D}:reward",
                            "event_shop",
                            offer.ShopItemId,
                            offer.RewardAssortmentType,
                            offer.RewardAssetId,
                            rewardAmount,
                            order.CreatedAtUtc)
                    ],
                    ignoreDuplicates: false,
                    cancellationToken);
            }
            var responseJson = command.ResponseFactory is null ? null : command.ResponseFactory(
                new EventShopPurchaseSnapshot(
                    revision,
                    offer,
                    await playerAssets.ReadInTransactionAsync(
                        connection, transaction, command.UserId, false, cancellationToken),
                    await PostgresPlayerEquipmentStore.ReadEquipmentsAsync(
                        connection, transaction, command.UserId, cancellationToken),
                    eventProgress));
            await PostgresPlayerOperationStore.CompleteAsync(
                connection,
                transaction,
                command.UserId,
                EventShopPolicy.OperationRoute,
                operationId,
                requestFingerprint,
                BuildCompletedOperationResponseJson(order, eventProgress, responseJson),
                command.RequestedAtUtc,
                cancellationToken);
            purchases[offer.ShopItemId] = purchased + command.PurchaseNum;
            var finalTimedCounts = stateBeforePurchase.TimedPurchaseCounts!.ToDictionary(pair => pair.Key, pair => pair.Value);
            if (finalTimedCounts.TryGetValue(offer.ShopItemId, out var timedCount))
                finalTimedCounts[offer.ShopItemId] = checked(timedCount + command.PurchaseNum);
            var finalState = new EventShopPlayerState(balance - cost, purchases)
            { TimedPurchaseCounts = finalTimedCounts };
            await transaction.CommitAsync(cancellationToken);
            return new EventShopPurchaseResult(
                EventShopPurchaseStatus.Completed,
                revision,
                offer,
                order,
                finalState)
            {
                EventProgress = eventProgress,
                ResponseJson = responseJson
            };
        }
        catch
        {
            await transaction.RollbackAsync(CancellationToken.None);
            throw;
        }
    }

    private async Task<EventShopPurchaseResult> CompleteOrderReplayAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        EventShopPurchaseCommand command,
        EventShopOrder replay,
        CancellationToken cancellationToken,
        string? operationId = null,
        string? requestFingerprint = null,
        string? storedResponseJson = null)
    {
        var revision = await ReadRevisionForUpdateAsync(
            connection,
            transaction,
            replay.RevisionId,
            cancellationToken)
            ?? throw new InvalidOperationException(
                "An event shop order references a missing revision.");
        var offer = EventShopPolicy.FindPurchasedOffer(revision.ConfigVersion, replay);
        var state = await ReadPlayerStateForUpdateAsync(
            connection,
            transaction,
            command,
            revision,
            cancellationToken);
        // Completed operations created before event-progress snapshots were added
        // returned no user_events field. Preserve that historical response shape
        // instead of filling it from mutable current progress during a replay.
        var eventProgress = EventShopPolicy.UsesEventPoints(revision.ConfigVersion)
            ? ParseStoredEventProgress(storedResponseJson, replay.OrderId)
            : null;
        var responseJson = ParseStoredPurchaseResponse(storedResponseJson, replay.OrderId);
        var status = replay.RevisionId == command.RevisionId &&
                     replay.EventGroupId == command.EventGroupId &&
                     replay.ShopItemId == command.ShopItemId &&
                     replay.PurchaseNum == command.PurchaseNum
            ? EventShopPurchaseStatus.Replayed
            : EventShopPurchaseStatus.Conflict;
        if (operationId is not null || requestFingerprint is not null)
        {
            if (status != EventShopPurchaseStatus.Replayed ||
                operationId is null || requestFingerprint is null)
            {
                throw new InvalidOperationException(
                    "A legacy event shop order cannot be adopted for a conflicting request.");
            }

            await PostgresPlayerOperationStore.CompleteAsync(
                connection,
                transaction,
                command.UserId,
                EventShopPolicy.OperationRoute,
                operationId,
                requestFingerprint,
                BuildCompletedOperationResponseJson(replay, eventProgress, responseJson),
                command.RequestedAtUtc,
                cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
        return new EventShopPurchaseResult(status, revision, offer, replay, state)
        {
            EventProgress = eventProgress,
            ResponseJson = responseJson
        };
    }

    private async Task<EventShopPurchaseResult> CompleteFailedReplayAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        EventShopPurchaseCommand command,
        string errorCode,
        CancellationToken cancellationToken)
    {
        var revision = await ReadRevisionForUpdateAsync(
            connection,
            transaction,
            command.RevisionId,
            cancellationToken);
        if (revision is not null && revision.EventGroupId != command.EventGroupId)
        {
            revision = null;
        }

        var offer = revision is null
            ? null
            : EventShopPolicy.FindOffer(revision.ConfigVersion, command.ShopItemId);
        var state = revision is null
            ? null
            : await ReadPlayerStateForUpdateAsync(
                connection,
                transaction,
                command,
                revision,
                cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new EventShopPurchaseResult(
            EventShopPolicy.StatusForErrorCode(errorCode),
            revision,
            offer,
            null,
            state);
    }

    private static async Task<EventShopPurchaseResult> CompleteFailureAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        EventShopPurchaseCommand command,
        string operationId,
        string requestFingerprint,
        EventShopPurchaseStatus status,
        EventShopRevision? revision,
        EventShopOffer? offer,
        EventShopPlayerState? state,
        CancellationToken cancellationToken)
    {
        if (EventShopPolicy.IsLegacyRequestKey(command.RequestKey))
        {
            await transaction.RollbackAsync(cancellationToken);
            return new EventShopPurchaseResult(status, revision, offer, null, state);
        }

        var failure = EventShopPolicy.GetFailure(status);
        await PostgresPlayerOperationStore.FailAsync(
            connection,
            transaction,
            command.UserId,
            EventShopPolicy.OperationRoute,
            operationId,
            requestFingerprint,
            failure.ResponseJson,
            failure.Code,
            command.RequestedAtUtc,
            cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new EventShopPurchaseResult(status, revision, offer, null, state);
    }

    private static void ValidateDraft(int eventGroupId, string configVersion)
    {
        if (!EventShopPolicy.IsPublishableGroup(eventGroupId)) throw new EventReleaseNotPublishableException(eventGroupId);
        _ = EventShopPolicy.GetConfigForEventGroup(configVersion, eventGroupId);
    }

    private static async Task<EventShopRevision?> ReadRevisionForUpdateAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid revisionId, CancellationToken cancellationToken)
    {
        const string sql = "SELECT revision_id, event_group_id, config_version, state, created_at, updated_at FROM event_shop_revisions WHERE revision_id = @revision_id FOR UPDATE;";
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("revision_id", revisionId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadRevision(reader) : null;
    }

    private static async Task<IReadOnlyList<EventShopRevision>> ReadPublishedRevisionsForUpdateAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        int eventGroupId,
        CancellationToken cancellationToken)
    {
        const string sql =
            "SELECT revision_id, event_group_id, config_version, state, created_at, updated_at FROM event_shop_revisions WHERE event_group_id = @event_group_id AND state = 'Published' ORDER BY revision_id FOR UPDATE;";
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("event_group_id", eventGroupId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var revisions = new List<EventShopRevision>();
        while (await reader.ReadAsync(cancellationToken))
        {
            revisions.Add(ReadRevision(reader));
        }

        return revisions;
    }

    private static async Task<EventShopRevision> UpdateRevisionStateAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid revisionId,
        EventShopRevisionState state,
        DateTimeOffset updatedAtUtc,
        CancellationToken cancellationToken)
    {
        const string sql =
            "UPDATE event_shop_revisions SET state = @state, updated_at = @updated_at WHERE revision_id = @revision_id RETURNING revision_id, event_group_id, config_version, state, created_at, updated_at;";
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("state", StateName(state));
        command.Parameters.AddWithValue("updated_at", updatedAtUtc);
        command.Parameters.AddWithValue("revision_id", revisionId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? ReadRevision(reader)
            : throw new EventShopPublicationConflictException(
                $"Event-shop revision {revisionId:D} disappeared during publication.");
    }

    internal static async Task<(DateTimeOffset Start, DateTimeOffset End, DateTimeOffset Now)?> ReadCurrentDeploymentStartForUpdateAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid deploymentId,
        int eventGroupId,
        Guid shopRevisionId,
        Guid? contentReleaseRevisionId,
        CancellationToken cancellationToken)
    {
        const string sql =
            """
            SELECT starts_at, ends_at, retired_at, revision_id, published_at
            FROM event_release_deployments
            WHERE deployment_id = @deployment_id
              AND event_group_id = @event_group_id
            FOR SHARE;
            """;
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("deployment_id", deploymentId);
        command.Parameters.AddWithValue("event_group_id", eventGroupId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        var startsAtUtc = reader.GetFieldValue<DateTimeOffset>(0);
        var endsAtUtc = reader.GetFieldValue<DateTimeOffset>(1);
        var retiredAtUtc = reader.IsDBNull(2)
            ? (DateTimeOffset?)null
            : reader.GetFieldValue<DateTimeOffset>(2);
        var activityRevisionId = reader.GetGuid(3);
        var publishedAtUtc = reader.GetFieldValue<DateTimeOffset>(4);
        await reader.CloseAsync();

        var databaseNow = await ReadDatabaseClockAsync(connection, transaction, cancellationToken);
        var deployment = new EventReleaseDeployment(deploymentId, activityRevisionId, eventGroupId,
            startsAtUtc, endsAtUtc, publishedAtUtc, retiredAtUtc, null);
        var grace = LostFlag.Server.Application.EventExchangePolicy.IsGrace(deployment, databaseNow);
        if (contentReleaseRevisionId is { } contentRevision)
        {
            if (grace)
            {
                await using var binding = new NpgsqlCommand(
                    "SELECT shop_revision FROM content_release_revisions WHERE revision_id=@revision " +
                    "AND published_at IS NOT NULL AND activity_revision=@activity AND NOT EXISTS " +
                    "(SELECT 1 FROM content_release_schedules WHERE COALESCE(activated_revision_id,revision_id)=@revision " +
                    "AND (cancelled_at IS NOT NULL OR activated_at IS NULL));", connection, transaction);
                binding.Parameters.AddWithValue("revision", contentRevision);
                binding.Parameters.AddWithValue("activity", activityRevisionId.ToString("D"));
                var shopBinding = await binding.ExecuteScalarAsync(cancellationToken) as string;
                if (!LostFlag.Server.Application.ShopReleaseRevisionBundle.TryParse(shopBinding, out var bundle) ||
                    bundle?.EventShopRevisionId != shopRevisionId) return null;
            }
            else
            {
                await using var expired = new NpgsqlCommand(
                    "SELECT EXISTS (SELECT 1 FROM content_release_schedules " +
                    "WHERE COALESCE(activated_revision_id, revision_id)=@revision " +
                    "AND activated_at IS NOT NULL AND cancelled_at IS NULL AND ends_at<=@now);",
                    connection, transaction);
                expired.Parameters.AddWithValue("revision", contentRevision);
                expired.Parameters.AddWithValue("now", databaseNow);
                if (await expired.ExecuteScalarAsync(cancellationToken) is true) return null;
            }
        }
        return LostFlag.Server.Application.EventExchangePolicy.IsShopOpen(deployment, databaseNow)
            ? (startsAtUtc, endsAtUtc, databaseNow)
            : null;
    }

    private static async Task<DateTimeOffset> ReadDatabaseClockAsync(NpgsqlConnection connection,
        NpgsqlTransaction transaction, CancellationToken cancellationToken)
    {
        await using var clock = new NpgsqlCommand("SELECT clock_timestamp();", connection, transaction);
        return await clock.ExecuteScalarAsync(cancellationToken) switch
        {
            DateTime value => new DateTimeOffset(DateTime.SpecifyKind(value, DateTimeKind.Utc)),
            DateTimeOffset value => value,
            _ => throw new InvalidOperationException("PostgreSQL did not return its UTC clock.")
        };
    }

    private static async Task<bool> CanReplayAcrossLaunchVersionsAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, EventShopPurchaseCommand command,
        EventShopOrder order, CancellationToken cancellationToken)
    {
        const string sql = "SELECT revision_id, config_version FROM event_shop_revisions WHERE event_group_id = @group AND revision_id IN (@original, @requested);";
        await using var query = new NpgsqlCommand(sql, connection, transaction);
        query.Parameters.AddWithValue("group", command.EventGroupId);
        query.Parameters.AddWithValue("original", order.RevisionId);
        query.Parameters.AddWithValue("requested", command.RevisionId);
        await using var reader = await query.ExecuteReaderAsync(cancellationToken);
        string? originalVersion = null, requestedVersion = null;
        while (await reader.ReadAsync(cancellationToken))
        {
            if (reader.GetGuid(0) == order.RevisionId) originalVersion = reader.GetString(1);
            if (reader.GetGuid(0) == command.RevisionId) requestedVersion = reader.GetString(1);
        }
        return EventShopPolicy.CanReplayAcrossLaunchVersions(originalVersion, requestedVersion);
    }

    private static async Task<EventShopOrder?> FindOrderAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, EventShopPurchaseCommand command, CancellationToken cancellationToken)
    {
        const string sql = "SELECT order_id, user_id, revision_id, event_group_id, shop_item_id, purchase_num, currency_cost, created_at FROM event_shop_orders WHERE user_id = @user_id AND event_group_id = @event_group_id AND request_key = @request_key FOR UPDATE;";
        await using var query = new NpgsqlCommand(sql, connection, transaction);
        query.Parameters.AddWithValue("user_id", command.UserId);
        query.Parameters.AddWithValue("event_group_id", command.EventGroupId);
        query.Parameters.AddWithValue("request_key", command.RequestKey);
        await using var reader = await query.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? new EventShopOrder(reader.GetGuid(0), reader.GetInt64(1), reader.GetGuid(2), reader.GetInt32(3), reader.GetInt32(4), reader.GetInt32(5), reader.GetInt64(6), reader.GetFieldValue<DateTimeOffset>(7)) : null;
    }

    private static async Task EnsureBalanceRowAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long userId, int eventGroupId, EventShopConfig config, DateTimeOffset now, CancellationToken cancellationToken)
    {
        const string sql = "INSERT INTO event_shop_balances (user_id, event_group_id, currency_type, balance, initialized_at, updated_at) VALUES (@user_id, @event_group_id, @currency_type, @balance, @now, @now) ON CONFLICT (user_id, event_group_id, currency_type) DO NOTHING;";
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("user_id", userId);
        command.Parameters.AddWithValue("event_group_id", eventGroupId);
        command.Parameters.AddWithValue("currency_type", config.CurrencyType);
        command.Parameters.AddWithValue("balance", config.InitialCurrencyBalance);
        command.Parameters.AddWithValue("now", now);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task EnsureLimitRowAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long userId, int eventGroupId, int shopItemId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        const string sql = "INSERT INTO event_shop_purchase_limits (user_id, event_group_id, shop_item_id, purchase_count, updated_at) VALUES (@user_id, @event_group_id, @shop_item_id, 0, @now) ON CONFLICT (user_id, event_group_id, shop_item_id) DO NOTHING;";
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("user_id", userId);
        command.Parameters.AddWithValue("event_group_id", eventGroupId);
        command.Parameters.AddWithValue("shop_item_id", shopItemId);
        command.Parameters.AddWithValue("now", now);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<long> ReadBalanceAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, long userId, int eventGroupId, long fallback, bool lockForUpdate, CancellationToken cancellationToken)
    {
        const string prefix = "SELECT balance FROM event_shop_balances WHERE user_id = @user_id AND event_group_id = @event_group_id AND currency_type = 'local_public_beta_event_currency'";
        await using var command = new NpgsqlCommand(prefix + (lockForUpdate ? " FOR UPDATE;" : ";"), connection, transaction);
        command.Parameters.AddWithValue("user_id", userId);
        command.Parameters.AddWithValue("event_group_id", eventGroupId);
        var value = await command.ExecuteScalarAsync(cancellationToken);
        return value is null or DBNull ? fallback : Convert.ToInt64(value);
    }

    private static Task<long> ReadCurrencyBalanceAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction? transaction,
        long userId,
        EventShopRevision revision,
        EventShopConfig config,
        bool lockForUpdate,
        CancellationToken cancellationToken) =>
        EventShopPolicy.UsesEventPoints(revision.ConfigVersion)
            ? ReadEventPointBalanceAsync(
                connection,
                transaction,
                userId,
                revision.EventGroupId,
                lockForUpdate,
                cancellationToken)
            : ReadBalanceAsync(
                connection,
                transaction,
                userId,
                revision.EventGroupId,
                config.InitialCurrencyBalance,
                lockForUpdate,
                cancellationToken);

    private static async Task<long> ReadEventPointBalanceAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction? transaction,
        long userId,
        int eventGroupId,
        bool lockForUpdate,
        CancellationToken cancellationToken) =>
        (await ReadEventProgressAsync(
            connection,
            transaction,
            userId,
            eventGroupId,
            lockForUpdate,
            cancellationToken))?.EventPoint ?? 0;

    private static async Task<PlayerEventProgressState?> ReadEventProgressAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction? transaction,
        long userId,
        int eventGroupId,
        bool lockForUpdate,
        CancellationToken cancellationToken)
    {
        eventGroupId = LaunchEventMissionCatalog.ResolveMissionFamily(eventGroupId);
        const string prefix =
            "SELECT event_point, total_event_point FROM player_event_progress " +
            "WHERE user_id = @user_id AND event_group_id = @event_group_id";
        await using var command = new NpgsqlCommand(
            prefix + (lockForUpdate ? " FOR UPDATE;" : ";"),
            connection,
            transaction);
        command.Parameters.AddWithValue("user_id", userId);
        command.Parameters.AddWithValue("event_group_id", eventGroupId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? new PlayerEventProgressState(
                eventGroupId,
                reader.GetInt64(0),
                reader.GetInt64(1))
            : null;
    }

    private static async Task<Dictionary<int, int>> ReadPurchaseLimitsAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction, long userId, int eventGroupId, bool lockForUpdate, CancellationToken cancellationToken)
    {
        const string prefix = "SELECT shop_item_id, purchase_count FROM event_shop_purchase_limits WHERE user_id = @user_id AND event_group_id = @event_group_id";
        await using var command = new NpgsqlCommand(prefix + (lockForUpdate ? " FOR UPDATE;" : ";"), connection, transaction);
        command.Parameters.AddWithValue("user_id", userId);
        command.Parameters.AddWithValue("event_group_id", eventGroupId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var result = new Dictionary<int, int>();
        while (await reader.ReadAsync(cancellationToken)) result[reader.GetInt32(0)] = reader.GetInt32(1);
        return result;
    }

    // Cheap tiers belong to one raid, even when ordinary events roll over. Keep
    // each event's paid currency ledger local and aggregate only ticket stock.
    private static async Task MergeRaidTicketLimitsAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction,
        long userId, int eventGroupId, Dictionary<int, int> limits, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            "SELECT shop_item_id,purchase_count FROM event_shop_purchase_limits " +
            "WHERE user_id=@user AND shop_item_id BETWEEN @first AND @last;", connection, transaction);
        command.Parameters.AddWithValue("user", userId);
        command.Parameters.AddWithValue("first", RaidTicketEventShopPolicy.FirstOfferId);
        command.Parameters.AddWithValue("last", RaidTicketEventShopPolicy.LastOfferId);
        var totals = new Dictionary<int, int>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var source = reader.GetInt32(0);
            if (!RaidTicketEventShopPolicy.IsTicketOffer(source)) continue;
            var target = 982_000_000 + RaidTicketEventShopPolicy.RaidId(source) * 10_000 +
                eventGroupId * 10 + source % 10;
            totals[target] = checked(totals.GetValueOrDefault(target) + reader.GetInt32(1));
        }
        foreach (var (id, count) in totals) limits[id] = count;
    }

    private static async Task<IReadOnlyDictionary<int, int>> ReadTimedPurchaseCountsAsync(
        NpgsqlConnection connection, NpgsqlTransaction? transaction, long userId,
        EventShopRevision revision, EventShopConfig config, DateTimeOffset startsAtUtc,
        DateTimeOffset now, DateTimeOffset endsAtUtc, CancellationToken cancellationToken)
    {
        var offers = config.Offers.Where(offer => offer.ResetsDaily || offer.StockResetsAfter is not null).ToArray();
        var result = offers.ToDictionary(offer => offer.ShopItemId, _ => 0);
        if (offers.Length == 0) return result;
        var targetIds = new List<int>();
        var sourceIds = new List<int>();
        var since = new List<DateTimeOffset>();
        foreach (var offer in offers)
        {
            var window = EventShopPolicy.PurchaseWindowStart(config, offer, startsAtUtc, now, endsAtUtc);
            IEnumerable<int> sources = RaidTicketEventShopPolicy.IsTicketOffer(offer.ShopItemId)
                ? Enumerable.Range(1, 94).Select(group => 982_000_000 +
                    RaidTicketEventShopPolicy.RaidId(offer.ShopItemId) * 10_000 + group * 10 + offer.ShopItemId % 10)
                : [offer.ShopItemId];
            foreach (var source in sources)
            {
                targetIds.Add(offer.ShopItemId);
                sourceIds.Add(source);
                since.Add(window);
            }
        }
        await using var command = new NpgsqlCommand("""
            SELECT stock_window.target_id, SUM(purchase.purchase_num)::integer
            FROM unnest(@targets::integer[],@sources::integer[],@since::timestamptz[])
                AS stock_window(target_id,source_id,since)
            JOIN event_shop_orders AS purchase ON purchase.user_id=@user
                AND purchase.shop_item_id=stock_window.source_id
                AND purchase.created_at>=stock_window.since AND purchase.created_at<=@now
                AND (purchase.event_group_id=@group OR stock_window.target_id BETWEEN @first AND @last)
            GROUP BY stock_window.target_id;
            """, connection, transaction);
        command.Parameters.AddWithValue("targets", targetIds.ToArray());
        command.Parameters.AddWithValue("sources", sourceIds.ToArray());
        command.Parameters.AddWithValue("since", since.ToArray());
        command.Parameters.AddWithValue("user", userId);
        command.Parameters.AddWithValue("group", revision.EventGroupId);
        command.Parameters.AddWithValue("now", now);
        command.Parameters.AddWithValue("first", RaidTicketEventShopPolicy.FirstOfferId);
        command.Parameters.AddWithValue("last", RaidTicketEventShopPolicy.LastOfferId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) result[reader.GetInt32(0)] = reader.GetInt32(1);
        return result;
    }

    private static async Task<IReadOnlyList<EventShopOrder>> ReadTimedPurchasesAsync(
        NpgsqlConnection connection, NpgsqlTransaction? transaction, long userId,
        EventShopRevision revision, CancellationToken cancellationToken)
    {
        var resetOffers = EventShopPolicy.GetConfig(revision.ConfigVersion).Offers
            .Where(o => o.ResetsDaily || o.StockResetsAfter is not null).Select(o => o.ShopItemId).ToArray();
        await using var command = new NpgsqlCommand(
            "SELECT order_id,shop_item_id,purchase_num,created_at,revision_id,event_group_id FROM event_shop_orders " +
            "WHERE user_id=@u AND ((event_group_id=@g AND shop_item_id=ANY(@ids)) " +
            "OR shop_item_id BETWEEN @first AND @last);", connection, transaction);
        command.Parameters.AddWithValue("u", userId);
        command.Parameters.AddWithValue("g", revision.EventGroupId);
        command.Parameters.AddWithValue("ids", resetOffers);
        command.Parameters.AddWithValue("first", RaidTicketEventShopPolicy.FirstOfferId);
        command.Parameters.AddWithValue("last", RaidTicketEventShopPolicy.LastOfferId);
        var result = new List<EventShopOrder>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            result.Add(new(reader.GetGuid(0), userId, reader.GetGuid(4), reader.GetInt32(5),
                reader.GetInt32(1), reader.GetInt32(2), 0, reader.GetFieldValue<DateTimeOffset>(3)));
        return result;
    }

    private async Task<EventShopPlayerState> ReadPlayerStateForUpdateAsync(NpgsqlConnection connection,
        NpgsqlTransaction transaction, EventShopPurchaseCommand purchase, EventShopRevision revision,
        CancellationToken cancellationToken)
    {
        // Replays/failures also need a bounded state read. The original receipt
        // response remains authoritative even when its deployment is retired.
        var startsAt = default(DateTimeOffset);
        var endsAt = default(DateTimeOffset);
        await using (var deployment = new NpgsqlCommand(
            "SELECT starts_at,ends_at FROM event_release_deployments WHERE deployment_id=@id;", connection, transaction))
        {
            deployment.Parameters.AddWithValue("id", purchase.DeploymentId);
            await using var reader = await deployment.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken))
            {
                startsAt = reader.GetFieldValue<DateTimeOffset>(0);
                endsAt = reader.GetFieldValue<DateTimeOffset>(1);
            }
        }
        var config = RaidTicketEventShopPolicy.Append(EventShopPolicy.GetConfigForEventGroup(
            revision.ConfigVersion, revision.EventGroupId, startsAt), gameplayPublication,
            purchase.RequestedAtUtc, startsAt, endsAt);
        var balance = await ReadCurrencyBalanceAsync(
            connection,
            transaction,
            purchase.UserId,
            revision,
            config,
            true,
            cancellationToken);
        var limits = await ReadPurchaseLimitsAsync(connection, transaction, purchase.UserId, revision.EventGroupId, true, cancellationToken);
        await MergeRaidTicketLimitsAsync(connection, transaction, purchase.UserId, revision.EventGroupId, limits, cancellationToken);
        return new EventShopPlayerState(balance, limits)
        {
            TimedPurchaseCounts = await ReadTimedPurchaseCountsAsync(connection, transaction, purchase.UserId,
                revision, config, startsAt, purchase.RequestedAtUtc, endsAt, cancellationToken)
        };
    }

    private static async Task InsertOrderAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, EventShopOrder order, string requestKey, CancellationToken cancellationToken)
    {
        const string sql = "INSERT INTO event_shop_orders (order_id, user_id, revision_id, event_group_id, shop_item_id, request_key, purchase_num, currency_cost, created_at) VALUES (@order_id, @user_id, @revision_id, @event_group_id, @shop_item_id, @request_key, @purchase_num, @currency_cost, @created_at);";
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("order_id", order.OrderId);
        command.Parameters.AddWithValue("user_id", order.UserId);
        command.Parameters.AddWithValue("revision_id", order.RevisionId);
        command.Parameters.AddWithValue("event_group_id", order.EventGroupId);
        command.Parameters.AddWithValue("shop_item_id", order.ShopItemId);
        command.Parameters.AddWithValue("request_key", requestKey);
        command.Parameters.AddWithValue("purchase_num", order.PurchaseNum);
        command.Parameters.AddWithValue("currency_cost", order.CurrencyCost);
        command.Parameters.AddWithValue("created_at", order.CreatedAtUtc);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task UpdateBalanceAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long userId, int eventGroupId, long balance, DateTimeOffset now, CancellationToken cancellationToken)
    {
        const string sql = "UPDATE event_shop_balances SET balance = @balance, updated_at = @now WHERE user_id = @user_id AND event_group_id = @event_group_id AND currency_type = 'local_public_beta_event_currency';";
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("balance", balance);
        command.Parameters.AddWithValue("now", now);
        command.Parameters.AddWithValue("user_id", userId);
        command.Parameters.AddWithValue("event_group_id", eventGroupId);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task UpdateEventPointBalanceAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long userId,
        int eventGroupId,
        long balance,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        eventGroupId = LaunchEventMissionCatalog.ResolveMissionFamily(eventGroupId);
        const string sql =
            "UPDATE player_event_progress SET event_point = @balance, updated_at = @now " +
            "WHERE user_id = @user_id AND event_group_id = @event_group_id;";
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("balance", balance);
        command.Parameters.AddWithValue("now", now);
        command.Parameters.AddWithValue("user_id", userId);
        command.Parameters.AddWithValue("event_group_id", eventGroupId);
        if (await command.ExecuteNonQueryAsync(cancellationToken) != 1)
        {
            throw new InvalidOperationException(
                "The event-point shop balance disappeared during purchase.");
        }
    }

    private static async Task UpdateLimitAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, long userId, int eventGroupId, int shopItemId, int purchased, DateTimeOffset now, CancellationToken cancellationToken)
    {
        const string sql = "UPDATE event_shop_purchase_limits SET purchase_count = @purchase_count, updated_at = @now WHERE user_id = @user_id AND event_group_id = @event_group_id AND shop_item_id = @shop_item_id;";
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("purchase_count", purchased);
        command.Parameters.AddWithValue("now", now);
        command.Parameters.AddWithValue("user_id", userId);
        command.Parameters.AddWithValue("event_group_id", eventGroupId);
        command.Parameters.AddWithValue("shop_item_id", shopItemId);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task InsertLedgerAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, EventShopOrder order, string entryKind, int assortmentType, long assetId, long delta, CancellationToken cancellationToken)
    {
        const string sql = "INSERT INTO event_shop_ledger (order_id, user_id, event_group_id, entry_kind, assortment_type, asset_id, delta, created_at) VALUES (@order_id, @user_id, @event_group_id, @entry_kind, @assortment_type, @asset_id, @delta, @created_at);";
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("order_id", order.OrderId);
        command.Parameters.AddWithValue("user_id", order.UserId);
        command.Parameters.AddWithValue("event_group_id", order.EventGroupId);
        command.Parameters.AddWithValue("entry_kind", entryKind);
        command.Parameters.AddWithValue("assortment_type", assortmentType);
        command.Parameters.AddWithValue("asset_id", assetId);
        command.Parameters.AddWithValue("delta", delta);
        command.Parameters.AddWithValue("created_at", order.CreatedAtUtc);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static string BuildCompletedOperationResponseJson(
        EventShopOrder order,
        PlayerEventProgressState? eventProgress,
        string? purchaseResponseJson = null)
    {
        var response = new JsonObject
        {
            ["order_id"] = order.OrderId.ToString("D")
        };
        if (purchaseResponseJson is not null)
        {
            response["purchase_response"] = JsonNode.Parse(purchaseResponseJson) as JsonObject
                ?? throw new InvalidOperationException("Invalid event shop purchase response.");
        }
        if (eventProgress is not null)
        {
            response["event_progress"] = new JsonObject
            {
                ["event_group_id"] = eventProgress.EventGroupId,
                ["event_point"] = eventProgress.EventPoint,
                ["total_event_point"] = eventProgress.TotalEventPoint
            };
        }

        return response.ToJsonString();
    }

    private static string? ParseStoredPurchaseResponse(string? responseJson, Guid expectedOrderId)
    {
        if (string.IsNullOrWhiteSpace(responseJson)) return null;
        var response = JsonNode.Parse(responseJson) as JsonObject
            ?? throw new InvalidOperationException("Invalid event shop response snapshot.");
        if (!Guid.TryParse(response["order_id"]?.GetValue<string>(), out var orderId) ||
            orderId != expectedOrderId)
            throw new InvalidOperationException("Event shop response references a different order.");
        return (response["purchase_response"] as JsonObject)?.ToJsonString();
    }

    private static PlayerEventProgressState? ParseStoredEventProgress(
        string? responseJson,
        Guid expectedOrderId)
    {
        if (string.IsNullOrWhiteSpace(responseJson))
        {
            return null;
        }

        var response = JsonNode.Parse(responseJson) as JsonObject
            ?? throw new InvalidOperationException(
                "An event shop operation has an invalid response snapshot.");
        if (!Guid.TryParse(response["order_id"]?.GetValue<string>(), out var orderId) ||
            orderId != expectedOrderId)
        {
            throw new InvalidOperationException(
                "An event shop operation response references a different order.");
        }

        return response["event_progress"] is JsonObject progress
            ? new PlayerEventProgressState(
                progress["event_group_id"]!.GetValue<int>(),
                progress["event_point"]!.GetValue<long>(),
                progress["total_event_point"]!.GetValue<long>())
            : null;
    }

    private static EventShopRevision ReadRevision(NpgsqlDataReader reader) => new(reader.GetGuid(0), reader.GetInt32(1), reader.GetString(2), ParseState(reader.GetString(3)), reader.GetFieldValue<DateTimeOffset>(4), reader.GetFieldValue<DateTimeOffset>(5));

    private static EventShopRevisionState ParseState(string value) => Enum.TryParse<EventShopRevisionState>(value, out var state) ? state : throw new InvalidOperationException("Unknown event shop revision state.");

    private static string StateName(EventShopRevisionState state) => state.ToString();

    private static void AddRevisionParameters(NpgsqlCommand command, EventShopRevision revision)
    {
        command.Parameters.AddWithValue("revision_id", revision.RevisionId);
        command.Parameters.AddWithValue("event_group_id", revision.EventGroupId);
        command.Parameters.AddWithValue("config_version", revision.ConfigVersion);
        command.Parameters.AddWithValue("created_at", revision.CreatedAtUtc);
        command.Parameters.AddWithValue("updated_at", revision.UpdatedAtUtc);
    }

    private async Task<NpgsqlConnection> OpenAsync(CancellationToken cancellationToken)
    {
        var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        return connection;
    }
}
