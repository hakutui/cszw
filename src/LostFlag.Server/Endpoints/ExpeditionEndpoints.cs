using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Configuration;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Microsoft.Extensions.Options;

namespace LostFlag.Server.Endpoints;

public static class ExpeditionEndpoints
{
    public static IEndpointRouteBuilder MapLostFlagExpeditionEndpoints(
        this IEndpointRouteBuilder endpoints,
        string prefix)
    {
        var group = endpoints.MapGroup(prefix);

        group.MapPost(
            "/expedition/list",
            (
                HttpContext context,
                ProtocolCodec codec,
                IPlayerStore store,
                IExpeditionStore expeditionStore,
                IOptions<ExpeditionOptions> expeditionOptions,
                EventCompatibilitySnapshotAccessor compatibilitySnapshot,
                TimeProvider timeProvider,
                ILoggerFactory loggerFactory) =>
                ProtocolEndpointExecutor.ExecuteAsync(
                    context,
                    ProtocolKeyMode.Session,
                    codec,
                    store,
                    (request, cancellationToken) =>
                        ListAsync(
                            request,
                            expeditionStore,
                            expeditionOptions.Value,
                            ExpeditionCompatibilityClock.GetCurrent(compatibilitySnapshot, timeProvider),
                            cancellationToken),
                    loggerFactory));

        group.MapPost(
            "/expedition/accept",
            (
                HttpContext context,
                ProtocolCodec codec,
                IPlayerStore store,
                IExpeditionStore expeditionStore,
                IOptions<ExpeditionOptions> expeditionOptions,
                IOptions<RuntimeOptions> runtimeOptions,
                EventCompatibilitySnapshotAccessor compatibilitySnapshot,
                ContentReleaseRequestSnapshotAccessor contentReleaseSnapshots,
                TimeProvider timeProvider,
                ILoggerFactory loggerFactory) =>
                ProtocolEndpointExecutor.ExecuteAsync(
                    context,
                    ProtocolKeyMode.Session,
                    codec,
                    store,
                (request, cancellationToken) =>
                        AcceptAsync(
                            request,
                            expeditionStore,
                            expeditionOptions.Value,
                            runtimeOptions.Value,
                            ExpeditionCompatibilityClock.GetCurrent(compatibilitySnapshot, timeProvider),
                            contentReleaseSnapshots,
                            cancellationToken),
                    loggerFactory));

        group.MapPost(
            "/expedition/check_expired",
            (
                HttpContext context,
                ProtocolCodec codec,
                IPlayerStore store,
                IExpeditionStore expeditionStore,
                IOptions<ExpeditionOptions> expeditionOptions,
                EventCompatibilitySnapshotAccessor compatibilitySnapshot,
                TimeProvider timeProvider,
                ILoggerFactory loggerFactory) =>
                ProtocolEndpointExecutor.ExecuteAsync(
                    context,
                    ProtocolKeyMode.Session,
                    codec,
                    store,
                    (request, cancellationToken) =>
                        CheckExpiredAsync(
                            request,
                            expeditionStore,
                            expeditionOptions.Value,
                            ExpeditionCompatibilityClock.GetCurrent(compatibilitySnapshot, timeProvider),
                            cancellationToken),
                    loggerFactory));

        group.MapPost(
            "/expedition/finish",
            (
                HttpContext context,
                ProtocolCodec codec,
                IPlayerStore store,
                IExpeditionStore expeditionStore,
                IPlayerUnitSkillReader unitSkillReader,
                IOptions<ExpeditionOptions> expeditionOptions,
                IOptions<RuntimeOptions> runtimeOptions,
                EventCompatibilitySnapshotAccessor compatibilitySnapshot,
                ContentReleaseRequestSnapshotAccessor contentReleaseSnapshots,
                TimeProvider timeProvider,
                ILoggerFactory loggerFactory) =>
                ProtocolEndpointExecutor.ExecuteAsync(
                    context,
                    ProtocolKeyMode.Session,
                    codec,
                    store,
                    (request, cancellationToken) =>
                        FinishAsync(
                            request,
                            expeditionStore,
                            unitSkillReader,
                            expeditionOptions.Value,
                            runtimeOptions.Value,
                            ExpeditionCompatibilityClock.GetCurrent(compatibilitySnapshot, timeProvider),
                            contentReleaseSnapshots,
                            loggerFactory,
                            cancellationToken),
                    loggerFactory));

        group.MapPost(
            "/expedition/use_items",
            (
                HttpContext context,
                ProtocolCodec codec,
                IPlayerStore store,
                IExpeditionStore expeditionStore,
                IOptions<ExpeditionOptions> expeditionOptions,
                EventCompatibilitySnapshotAccessor compatibilitySnapshot,
                TimeProvider timeProvider,
                ILoggerFactory loggerFactory) =>
                ProtocolEndpointExecutor.ExecuteAsync(
                    context,
                    ProtocolKeyMode.Session,
                    codec,
                    store,
                    (request, cancellationToken) => UseItemsAsync(
                        request,
                        expeditionStore,
                        expeditionOptions.Value,
                        ExpeditionCompatibilityClock.GetCurrent(compatibilitySnapshot, timeProvider),
                        cancellationToken),
                    loggerFactory));

        group.MapPost("/expedition/accept_auto", (HttpContext context, ProtocolCodec codec,
            IPlayerStore store, IExpeditionStore expeditionStore, IOptions<ExpeditionOptions> options,
            IOptions<RuntimeOptions> runtimeOptions, EventCompatibilitySnapshotAccessor snapshot,
            ContentReleaseRequestSnapshotAccessor releases, TimeProvider timeProvider,
            ILoggerFactory loggerFactory) =>
            ProtocolEndpointExecutor.ExecuteAsync(context, ProtocolKeyMode.Session, codec, store,
                (request, ct) => AcceptAutoAsync(request, expeditionStore, options.Value, runtimeOptions.Value,
                    ExpeditionCompatibilityClock.GetCurrent(snapshot, timeProvider), releases, ct), loggerFactory));
        group.MapPost("/expedition/finish_auto", (HttpContext context, ProtocolCodec codec,
            IPlayerStore store, IExpeditionStore expeditionStore, IOptions<ExpeditionOptions> options,
            IPlayerUnitSkillReader unitSkillReader,
            IOptions<RuntimeOptions> runtimeOptions, EventCompatibilitySnapshotAccessor snapshot,
            ContentReleaseRequestSnapshotAccessor releases, TimeProvider timeProvider,
            ILoggerFactory loggerFactory) =>
            ProtocolEndpointExecutor.ExecuteAsync(context, ProtocolKeyMode.Session, codec, store,
                (request, ct) => FinishAutoAsync(request, expeditionStore, unitSkillReader, options.Value, runtimeOptions.Value,
                    ExpeditionCompatibilityClock.GetCurrent(snapshot, timeProvider), releases, ct), loggerFactory));
        group.MapPost("/expedition/discard", (HttpContext context, ProtocolCodec codec,
            IPlayerStore store, IExpeditionStore expeditionStore, IOptions<ExpeditionOptions> options,
            EventCompatibilitySnapshotAccessor snapshot, TimeProvider timeProvider,
            ILoggerFactory loggerFactory) =>
            ProtocolEndpointExecutor.ExecuteAsync(context, ProtocolKeyMode.Session, codec, store,
                (request, ct) => DiscardAsync(request, expeditionStore, options.Value,
                    ExpeditionCompatibilityClock.GetCurrent(snapshot, timeProvider), ct), loggerFactory));
        return endpoints;
    }

    private static async Task<FlowResponse> ListAsync(
        ProtocolRequest request,
        IExpeditionStore expeditionStore,
        ExpeditionOptions options,
        ExpeditionClock clock,
        CancellationToken cancellationToken)
    {
        var player = RequireSessionPlayer(request);
        ValidateListBody(request.Body, player);

        if (!options.EnablePermanentBeforeExpeditionProjection &&
            !options.EnablePermanentExpeditionLifecycle)
        {
            return EmptyList(player);
        }

        var states = options.EnablePermanentExpeditionLifecycle
            ? await expeditionStore.ListAsync(player.UserId, clock.RealNow, cancellationToken)
            : [];
        return new FlowResponse(
            new JsonObject
            {
                ["user_expedition_requests"] = BuildVisibleRequests(
                    player,
                    states,
                    options.EnablePermanentBeforeExpeditionProjection,
                    clock),
                ["user_expedition_decks"] = BuildDecks(states)
            },
            player);
    }

    private static async Task<FlowResponse> AcceptAsync(
        ProtocolRequest request,
        IExpeditionStore expeditionStore,
        ExpeditionOptions options,
        RuntimeOptions runtimeOptions,
        ExpeditionClock clock,
        ContentReleaseRequestSnapshotAccessor contentReleaseSnapshots,
        CancellationToken cancellationToken)
    {
        RequireLifecycleEnabled(options);
        var rewardRevision = RequirePublishedRewardRevision(
            contentReleaseSnapshots,
            runtimeOptions);
        var player = RequireSessionPlayer(request);
        var authId = ReadRequiredInt(request.Body, "auth_id");
        if (authId is < 1 or > int.MaxValue)
        {
            throw new ProtocolException(
                "invalid_expedition_body",
                "The expedition auth_id must be a supported positive integer.");
        }

        var guest = ExpeditionMercenaryPolicy.Parse(request.Body);
        var deckIdValue = ReadRequiredInt(request.Body, "deck_id");
        if (deckIdValue is < 1 or > int.MaxValue)
        {
            throw new ProtocolException(
                "invalid_expedition_body",
                "'deck_id' must be a supported positive integer.");
        }

        var deckId = (int)deckIdValue;
        // The native helper flattens SaveDeckRequestData.user_decks to body.decks.
        // PostgreSQL saves dirty entries and freezes the selected dedicated deck
        // in the same transaction as dispatch; diagnostic legacy fixtures stay separate.
        var nativePersistence = expeditionStore is PostgresExpeditionStore;
        if (!nativePersistence && guest is not null) RejectMercenaryUse(request.Body);
        var nativeDecks = nativePersistence && request.Body.ContainsKey("decks")
            ? ExpeditionDeckPolicy.Parse(request.Body["decks"])
            : Array.Empty<PlayerDeckRecord>();
        var decks = nativePersistence ? new JsonArray() : BuildCanonicalDeckSnapshot(request.Body, player, deckId);
        try
        {
            var result = await expeditionStore.AcceptAsync(
                new ExpeditionAcceptCommand(
                    player.UserId,
                    authId,
                    deckId,
                    decks.ToJsonString(),
                    CreateRequestFingerprint(request.Body),
                    rewardRevision,
                    clock.RealNow)
                {
                    NativeSession = nativePersistence
                        ? new(player.UserId, request.Header.AccessToken, request.Header.SessionId, player.DeviceUuid)
                        : null,
                    NativeDeckUpdates = nativeDecks,
                    Mercenary = guest
                },
                cancellationToken);
            var states = await expeditionStore.ListAsync(
                player.UserId,
                clock.RealNow,
                cancellationToken);
            return new FlowResponse(
                new JsonObject
                {
                    ["user_expedition_requests"] = BuildVisibleRequests(
                        player,
                        states,
                        options.EnablePermanentBeforeExpeditionProjection,
                        clock),
                    ["user_expedition_decks"] = BuildDecks(states)
                },
                player);
        }
        catch (ExpeditionStateException exception)
        {
            throw new ProtocolException(exception.Code, exception.Message);
        }
    }

    private static async Task<FlowResponse> CheckExpiredAsync(
        ProtocolRequest request,
        IExpeditionStore expeditionStore,
        ExpeditionOptions options,
        ExpeditionClock clock,
        CancellationToken cancellationToken)
    {
        var player = RequireSessionPlayer(request);
        if (ProtocolBodyGuard.DomainKeyCount(request.Body) != 0)
        {
            throw new ProtocolException(
                "invalid_expedition_check_expired_body",
                "The expedition expiry check request body must be empty.");
        }

        if (!options.EnablePermanentExpeditionLifecycle)
        {
            return new FlowResponse(
                new JsonObject { ["user_expedition_requests"] = new JsonArray() },
                player);
        }

        var states = await expeditionStore.CheckExpiredListAsync(
            player.UserId,
            clock.RealNow,
            cancellationToken,
            options.EnablePermanentBeforeExpeditionProjection);
        return new FlowResponse(
            new JsonObject
            {
                ["user_expedition_requests"] = BuildVisibleRequests(
                    player,
                    states,
                    options.EnablePermanentBeforeExpeditionProjection,
                    clock)
            },
            player);
    }

    private static async Task<FlowResponse> FinishAsync(
        ProtocolRequest request,
        IExpeditionStore expeditionStore,
        IPlayerUnitSkillReader unitSkillReader,
        ExpeditionOptions options,
        RuntimeOptions runtimeOptions,
        ExpeditionClock clock,
        ContentReleaseRequestSnapshotAccessor contentReleaseSnapshots,
        ILoggerFactory loggerFactory,
        CancellationToken cancellationToken)
    {
        RequireLifecycleEnabled(options);
        var rewardRevision = RequirePublishedRewardRevision(
            contentReleaseSnapshots,
            runtimeOptions);
        var player = RequireSessionPlayer(request);
        var logger = loggerFactory.CreateLogger("Expedition");
        if (request.Body["auth_id"] is null)
        {
            // Field names only. The claim payload carries no credentials, but the
            // executor never logs decrypted bodies, so keep values out of it too.
            logger.LogWarning(
                "Rejected expedition finish without auth_id user={UserId} fields={Fields}",
                player.UserId,
                string.Join(',', request.Body.Select(pair => pair.Key)));
            throw new ProtocolException(
                "invalid_expedition_finish_body",
                "The expedition finish request must contain auth_id.");
        }

        var authId = ReadRequiredInt(request.Body, "auth_id");
        var requestBody = request.Body;
        if (authId is < 1 or > int.MaxValue)
        {
            // Native Conquest.Controller.FinishRequest reads auth_id straight off
            // its cached UserExpeditionRequest row, and a row it failed to parse
            // claims with 0. The session already identifies the player, so auth_id
            // is only a selector: when exactly one trip is waiting to be claimed
            // there is no ambiguity about which one the button meant.
            var states = await expeditionStore.ListAsync(
                player.UserId,
                clock.RealNow,
                cancellationToken);
            var claimable = states
                .Where(state => state.Status == ExpeditionLifecycleStatus.Claimable)
                .ToList();
            if (claimable.Count != 1)
            {
                logger.LogWarning(
                    "Rejected expedition finish auth_id={AuthId} user={UserId} claimable={Claimable}",
                    authId,
                    player.UserId,
                    claimable.Count);
                throw new ProtocolException(
                    "invalid_expedition_finish_body",
                    "The expedition auth_id must be a supported positive integer.");
            }

            logger.LogWarning(
                "Recovered expedition finish auth_id={AuthId} user={UserId} claimed={ClaimedAuthId}",
                authId,
                player.UserId,
                claimable[0].AuthId);
            authId = (int)claimable[0].AuthId;
            // Replay is keyed on the request fingerprint, so the recovered id has
            // to be the one that keys it. Sharing the unparsed 0 across trips
            // would replay the first claim instead of settling the next one.
            requestBody = new JsonObject { ["auth_id"] = authId };
        }

        try
        {
            var unitSkills = await unitSkillReader.GetUnitSkillsAsync(player.UserId, cancellationToken);
            var result = await expeditionStore.FinishAsync(
                new ExpeditionFinishCommand(
                    player.UserId,
                    authId,
                    CreateRequestFingerprint(requestBody),
                    rewardRevision,
                    clock.RealNow,
                    outcome => BuildFinishResponse(
                        player,
                        outcome,
                        unitSkills,
                        options.EnablePermanentBeforeExpeditionProjection,
                        clock).ToJsonString()),
                cancellationToken);
            var body = JsonNode.Parse(result.ResponseJson)?.AsObject()
                ?? throw new InvalidOperationException(
                    "The stored permanent expedition response is not a JSON object.");
            RestoreLegacyEmptySkills(body, player, unitSkills);
            await RestoreRunningResponseRowsAsync(body, player, expeditionStore, clock, cancellationToken);
            RestoreElapsedOfferEndTimes(body, clock);
            return new FlowResponse(body, player);
        }
        catch (ExpeditionStateException exception)
        {
            throw new ProtocolException(exception.Code, exception.Message);
        }
    }

    private static async Task<FlowResponse> UseItemsAsync(
        ProtocolRequest request,
        IExpeditionStore expeditionStore,
        ExpeditionOptions options,
        ExpeditionClock clock,
        CancellationToken cancellationToken)
    {
        var player = RequireSessionPlayer(request);
        RequireLifecycleEnabled(options);
        var items = ReadUseItems(request.Body, player);
        // Normalize native numeric/string forms and selection order. Session credentials
        // are deliberately not part of a permanent operation's business fingerprint.
        var canonicalItems = string.Join(";", items.OrderBy(item => item.AuthId).Select(item =>
            FormattableString.Invariant($"{item.AuthId}:{item.ItemId}:{item.Amount}")));
        var fingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonicalItems)));
        try
        {
            var result = await expeditionStore.UseItemsAsync(
                new ExpeditionUseItemsCommand(
                    player.UserId,
                    items,
                    request.OperationId,
                    fingerprint,
                    clock.RealNow,
                    outcome => new JsonObject
                    {
                        ["user_items"] = PlayerProtocolProjection.BuildUserItems(
                            player, outcome.AfterAssets, outcome.BeforeAssets.Items.Select(item => item.ItemId)),
                        ["user_expedition_requests"] = BuildVisibleRequests(
                            player,
                            outcome.Requests,
                            options.EnablePermanentBeforeExpeditionProjection,
                            clock)
                    }.ToJsonString()),
                cancellationToken);
            var body = JsonNode.Parse(result.ResponseJson)?.AsObject()
                ?? throw new InvalidOperationException("The expedition item-use response is invalid.");
            await RestoreRunningResponseRowsAsync(body, player, expeditionStore, clock, cancellationToken);
            RestoreElapsedOfferEndTimes(body, clock);
            return new FlowResponse(body, player);
        }
        catch (ExpeditionStateException exception)
        {
            throw new ProtocolException(exception.Code, exception.Message);
        }
    }

    private static IReadOnlyList<ExpeditionItemUseSelection> ReadUseItems(
        JsonObject body,
        PlayerRecord player)
    {
        // 7.4.0 ConquestCollectUseItem { int auth_id; List<ConquestListUserItem> items; }
        // ConquestListUserItem { int item_id; int item_num; }, not flattened item_infos.
        //
        // The native client appends the session envelope (user_id + uuid) to this body,
        // so an exact top-level key count rejected every real acceleration request with
        // invalid_expedition_use_items. Whitelist the envelope the same way
        // ValidateListBody does instead of counting keys; the business payload itself
        // stays under the strict per-entry shape checks below.
        if (body["item_infos"] is not JsonArray { Count: > 0 } targets ||
            body.Any(entry => entry.Key is not ("item_infos" or "user_id" or "uuid")))
        {
            throw InvalidUseItems();
        }

        if (body["user_id"] is not null && ReadRequiredInt(body, "user_id") != player.UserId)
        {
            throw new ProtocolException(
                "expedition_auth_mismatch",
                "The expedition item-use user_id is not valid.");
        }

        if (body["uuid"] is not null &&
            (body["uuid"] is not JsonValue uuidValue ||
             !uuidValue.TryGetValue<string>(out var uuid) ||
             string.IsNullOrWhiteSpace(uuid)))
        {
            throw InvalidUseItems();
        }

        var selections = new List<ExpeditionItemUseSelection>();
        foreach (var node in targets)
        {
            if (node is not JsonObject target || target.Count != 2 ||
                target["items"] is not JsonArray { Count: 1 } entries ||
                entries[0] is not JsonObject item || item.Count != 2)
            {
                throw InvalidUseItems();
            }

            selections.Add(new ExpeditionItemUseSelection(
                ReadUseItemInteger(target, "auth_id"),
                ReadUseItemInteger(item, "item_id"),
                ReadUseItemInteger(item, "item_num")));
        }

        return selections;
    }

    private static int ReadUseItemInteger(JsonObject body, string field)
    {
        try
        {
            var value = ReadRequiredInt(body, field);
            return value is > 0 and <= int.MaxValue ? (int)value : throw InvalidUseItems();
        }
        catch (ProtocolException)
        {
            throw InvalidUseItems();
        }
    }

    private static ProtocolException InvalidUseItems() =>
        new("invalid_expedition_use_items", "远征加速参数无效，请重新选择道具和数量。");

    private static async Task<FlowResponse> AcceptAutoAsync(ProtocolRequest request, IExpeditionStore store,
        ExpeditionOptions options, RuntimeOptions runtimeOptions, ExpeditionClock clock,
        ContentReleaseRequestSnapshotAccessor releases, CancellationToken ct)
    {
        RequireLifecycleEnabled(options);
        var player = RequireSessionPlayer(request);
        var input = ExpeditionBatchAcceptPolicy.Parse(request.Body);
        if (store is not PostgresExpeditionStore pg)
            throw new ProtocolException("expedition_auto_requires_persistence", "批量远征派遣需要持久化服务，请检查存储配置。");
        try
        {
            var response = await pg.AcceptBatchAsync(new(
                new(player.UserId, request.Header.AccessToken, request.Header.SessionId, player.DeviceUuid),
                input, request.OperationId, RequirePublishedRewardRevision(releases, runtimeOptions), clock.RealNow,
                states => new JsonObject
                {
                    ["user_expedition_requests"] = BuildVisibleRequests(player, states, options.EnablePermanentBeforeExpeditionProjection, clock),
                    ["user_expedition_decks"] = BuildDecks(states)
                }.ToJsonString()), ct);
            var body = JsonNode.Parse(response)!.AsObject();
            await RestoreRunningResponseRowsAsync(body, player, store, clock, ct);
            RestoreElapsedOfferEndTimes(body, clock);
            return new FlowResponse(body, player);
        }
        catch (ExpeditionStateException exception)
        {
            throw new ProtocolException(exception.Code, exception.Message);
        }
    }

    private static async Task<FlowResponse> FinishAutoAsync(ProtocolRequest request, IExpeditionStore store,
        IPlayerUnitSkillReader unitSkillReader,
        ExpeditionOptions options, RuntimeOptions runtimeOptions, ExpeditionClock clock,
        ContentReleaseRequestSnapshotAccessor releases, CancellationToken ct)
    {
        RequireLifecycleEnabled(options);
        var player = RequireSessionPlayer(request);
        var ids = ExpeditionBatchFinishPolicy.Parse(request.Body);
        if (store is not PostgresExpeditionStore pg)
            throw new ProtocolException("expedition_auto_requires_persistence", "批量远征领奖需要持久化服务，请检查存储配置。");
        try
        {
            var unitSkills = await unitSkillReader.GetUnitSkillsAsync(player.UserId, ct);
            var response = await pg.FinishBatchAsync(new(
                new(player.UserId, request.Header.AccessToken, request.Header.SessionId, player.DeviceUuid),
                ids, request.OperationId, RequirePublishedRewardRevision(releases, runtimeOptions), clock.RealNow,
                id => CreateRequestFingerprint(new JsonObject { ["auth_id"] = id }),
                outcome => BuildFinishResponse(player, outcome, unitSkills, options.EnablePermanentBeforeExpeditionProjection, clock).ToJsonString(),
                outcome => BuildBatchFinishResponse(player, outcome, unitSkills, options.EnablePermanentBeforeExpeditionProjection, clock).ToJsonString()), ct);
            var body = JsonNode.Parse(response)!.AsObject();
            RestoreBatchFinishBoostRows(body);
            RestoreLegacyEmptySkills(body, player, unitSkills);
            await RestoreRunningResponseRowsAsync(body, player, store, clock, ct);
            RestoreElapsedOfferEndTimes(body, clock);
            return new FlowResponse(body, player);
        }
        catch (ExpeditionStateException exception)
        {
            throw new ProtocolException(exception.Code, exception.Message);
        }
    }

    internal static void RestoreBatchFinishBoostRows(JsonObject body)
    {
        if (body["reward"] is not JsonObject reward || reward["unit_exp_info"] is not JsonArray unitExp)
            return;
        if (reward["boost_unit_exp_info"] is not JsonArray boostExp)
            reward["boost_unit_exp_info"] = boostExp = new JsonArray();
        // The native batch result finds the boost row by auth_id and reads it
        // without a null check, including for requests with no EXP boost. Repair
        // only this outbound copy so old persisted receipts replay safely too.
        foreach (var entry in unitExp)
        {
            var authId = entry!["auth_id"]!.GetValue<string>();
            if (boostExp.Any(row => row!["auth_id"]!.GetValue<string>() == authId))
                continue;
            boostExp.Add(new JsonObject { ["auth_id"] = authId, ["unit_exp"] = "0" });
        }
    }

    private static JsonObject BuildBatchFinishResponse(PlayerRecord player, ExpeditionBatchFinishOutcome outcome,
        IReadOnlyList<PlayerUnitSkillRecord> unitSkills,
        bool includePermanentOffer, ExpeditionClock clock)
    {
        var result = BuildFinishResponse(player, new(outcome.CompletedRequests[0], outcome.BeforeAssets,
            outcome.AfterAssets, outcome.Grants, outcome.RemainingRequests), unitSkills, includePermanentOffer, clock);
        var rewardTemplate = result["rewards"]![0]!.AsObject();
        var rewards = new JsonArray();
        foreach (var state in outcome.CompletedRequests)
        foreach (var grant in outcome.Grants.Where(g => g.AssortmentType == FirstNormalStageSettlementPolicy.ItemAssortmentType &&
                     g.SourceKey == $"expedition:{state.RunId:D}:item:{PermanentExpeditionRewardPolicy.ResolveFixedReward(state.RequestId).ItemId}"))
        {
            var row = rewardTemplate.DeepClone().AsObject();
            row["request_auth_id"] = state.AuthId.ToString(CultureInfo.InvariantCulture);
            row["any_id"] = grant.AssetId.ToString(CultureInfo.InvariantCulture);
            row["any_num"] = grant.Delta.ToString(CultureInfo.InvariantCulture);
            row["added_num"] = grant.Delta.ToString(CultureInfo.InvariantCulture);
            rewards.Add(row);
        }
        result.Remove("success_type");
        result["success_info"] = new JsonArray(outcome.Settlements.Select(s => new JsonObject
            { ["auth_id"] = s.State.AuthId.ToString(CultureInfo.InvariantCulture),
              ["success_type"] = s.SuccessType.ToString(CultureInfo.InvariantCulture) }).ToArray());
        result["reward"] = new JsonObject
        {
            ["ordinary_coin"] = (outcome.AfterAssets.OrdinaryCoin - outcome.BeforeAssets.OrdinaryCoin -
                outcome.Grants.Where(row => row.SourceKind == BattleStartMechanismPolicy.CoinBonusSource).Sum(row => row.Delta))
                .ToString(CultureInfo.InvariantCulture),
            ["boost_ordinary_coin"] = outcome.Grants.Where(row => row.SourceKind == BattleStartMechanismPolicy.CoinBonusSource)
                .Sum(row => row.Delta).ToString(CultureInfo.InvariantCulture),
            // ExpeditionFinishAutoResponseRewardData reports the EXP per settled request
            // rather than one lump sum, because the level cap can clamp a later request
            // in the same batch down to zero. Both of these used to be published empty,
            // so batch claiming showed no EXP and no conquest points at all.
            ["unit_exp_info"] = new JsonArray(outcome.UnitExpInfo.Select(entry => new JsonObject
            {
                ["auth_id"] = entry.AuthId.ToString(CultureInfo.InvariantCulture),
                ["unit_exp"] = entry.UnitExp.ToString(CultureInfo.InvariantCulture)
            }).ToArray()),
            ["boost_unit_exp_info"] = new JsonArray(outcome.Settlements.Where(entry => entry.BoostUnitExp > 0).Select(entry => new JsonObject
            {
                ["auth_id"] = entry.State.AuthId.ToString(CultureInfo.InvariantCulture),
                ["unit_exp"] = entry.BoostUnitExp.ToString(CultureInfo.InvariantCulture)
            }).ToArray()),
            ["conquest_point"] = (outcome.AfterAssets.ConquestPoint - outcome.BeforeAssets.ConquestPoint)
                .ToString(CultureInfo.InvariantCulture)
        };
        // BuildFinishResponse only saw the first request's settlement, so its unit
        // snapshots miss whatever the rest of the batch credited to the same units.
        result["before_user_units"] = BuildUnitSnapshot(player, outcome.BeforeUnits, unitSkills);
        result["user_units"] = BuildUnitSnapshot(player, outcome.AfterUnits, unitSkills);
        result["rewards"] = rewards;
        foreach (var settlement in outcome.Settlements)
            foreach (var extra in settlement.ExtraRewards)
            {
                var row = BuildExtraExpeditionReward(extra);
                row["request_auth_id"] = settlement.State.AuthId.ToString(CultureInfo.InvariantCulture);
                rewards.Add(row);
            }
        // The batch response carries ExtendRewardAutoData instead, whose member is the
        // plural list event_points (RewardAutoEventPointData). BuildFinishResponse just
        // wrote the singular member, so it has to be replaced rather than inherited.
        result["extends_rewards"] = new JsonObject { ["event_points"] = new JsonArray(outcome.Settlements
            .Where(s => s.EventPoints is not null)
            .GroupBy(s => (s.EventPoints!.EventGroupId, s.EventPointsDiscarded)).Select(g =>
            {
                var point = BuildExpeditionEventPoint(g.First())!;
                point.Remove("time_reward");
                point["event_group_id"] = g.Key.EventGroupId.ToString(CultureInfo.InvariantCulture);
                point["stage_reward"] = g.Sum(s => s.EventPoints!.BaseReward).ToString(CultureInfo.InvariantCulture);
                point["effective_reward"] = g.Sum(s => s.EventPoints!.BonusReward).ToString(CultureInfo.InvariantCulture);
                return (JsonNode)point;
            }).ToArray()) };
        if (outcome.Settlements.Any(s => s.EventPoints is not null))
            result["user_events"] = EventProgressProtocolProjection.BuildUserEvents(outcome.Settlements
                .Where(s => s.EventPoints is not null).GroupBy(s => s.EventPoints!.EventGroupId)
                .Select(g => g.Last().EventPoints!.After));
        result["before_user_expedition_decks"] = BuildDecks(outcome.BeforeRequests);
        result["user_expedition_requests"] = BuildVisibleRequests(player,
            outcome.RemainingRequests.Concat(outcome.CompletedRequests).ToArray(), includePermanentOffer, clock);
        return result;
    }

    private static async Task<FlowResponse> DiscardAsync(ProtocolRequest request, IExpeditionStore store,
        ExpeditionOptions options, ExpeditionClock clock, CancellationToken ct)
    {
        RequireLifecycleEnabled(options);
        var player = RequireSessionPlayer(request);
        if (request.Body.Any(p => p.Key is not ("auth_id" or "user_id" or "uuid")))
            throw new ProtocolException("invalid_expedition_discard", "绘马废弃参数不正确，请重新选择。");
        try
        {
            var response = await store.DiscardAsync(new ExpeditionDiscardCommand(player.UserId,
                ReadRequiredInt(request.Body, "auth_id"), options.EnablePermanentBeforeExpeditionProjection,
                clock.RealNow, request.OperationId, states => new JsonObject
                {
                    ["user_expedition_requests"] = BuildVisibleRequests(player, states,
                        options.EnablePermanentBeforeExpeditionProjection, clock)
                }.ToJsonString())
            {
                Session = new(player.UserId, request.Header.AccessToken, request.Header.SessionId, player.DeviceUuid)
            }, ct);
            var body = JsonNode.Parse(response)!.AsObject();
            await RestoreRunningResponseRowsAsync(body, player, store, clock, ct);
            RestoreElapsedOfferEndTimes(body, clock);
            return new FlowResponse(body, player);
        }
        catch (ExpeditionStateException exception)
        {
            throw new ProtocolException(exception.Code, exception.Message);
        }
    }

    private static FlowResponse EmptyList(PlayerRecord player) =>
        new(
            new JsonObject
            {
                ["user_expedition_requests"] = new JsonArray(),
                ["user_expedition_decks"] = new JsonArray()
            },
            player);

    private static void ValidateListBody(JsonObject body, PlayerRecord player)
    {
        if (body.Count == 0)
        {
            return;
        }

        var unexpected = body.Select(entry => entry.Key)
            .Except(new[] { "user_id", "uuid" }, StringComparer.Ordinal)
            .ToArray();
        if (unexpected.Length > 0)
        {
            throw new ProtocolException(
                "invalid_expedition_list_body",
                "The expedition list request contains unsupported fields.");
        }

        if (body["user_id"] is not null &&
            ReadRequiredInt(body, "user_id") != player.UserId)
        {
            throw new ProtocolException(
                "expedition_auth_mismatch",
                "The expedition list user_id is not valid.");
        }

        if (body["uuid"] is not null &&
            (body["uuid"] is not JsonValue uuidValue ||
             !uuidValue.TryGetValue<string>(out var uuid) ||
             string.IsNullOrWhiteSpace(uuid)))
        {
            throw new ProtocolException(
                "invalid_expedition_list_body",
                "The expedition list uuid must be a non-empty string.");
        }
    }

    private static JsonObject BuildFinishResponse(
        PlayerRecord player,
        ExpeditionSettlementOutcome outcome,
        IReadOnlyList<PlayerUnitSkillRecord> unitSkills,
        bool includePermanentOffer,
        ExpeditionClock clock)
    {
        var beforeStatus = PlayerProtocolProjection.BuildUserStatus(
            player,
            clock.CompatibilityNow,
            assets: outcome.BeforeAssets);
        var afterStatus = PlayerProtocolProjection.BuildUserStatus(
            player,
            clock.CompatibilityNow,
            assets: outcome.AfterAssets);
        var fixedReward = PermanentExpeditionRewardPolicy.ResolveFixedReward(
            outcome.State.RequestId);
        var result = new JsonObject
        {
            ["success_type"] = outcome.SuccessType.ToString(CultureInfo.InvariantCulture),
            ["user_items"] = PlayerProtocolProjection.BuildUserItems(player, outcome.AfterAssets),
            ["reward"] = new JsonObject
            {
                // ExpeditionFinishResponseRewardData carries five fields. Publishing only
                // the two coin ones left the result screen showing "Exp +0" for every unit
                // and a blank conquest-point counter, because the client renders whatever
                // the payload omits as zero.
                ["unit_exp"] = fixedReward.UnitExp.ToString(CultureInfo.InvariantCulture),
                ["boost_unit_exp"] = outcome.BoostUnitExp.ToString(CultureInfo.InvariantCulture),
                ["ordinary_coin"] = fixedReward.OrdinaryCoin.ToString(CultureInfo.InvariantCulture),
                ["boost_ordinary_coin"] = outcome.Grants.Where(row => row.SourceKind == BattleStartMechanismPolicy.CoinBonusSource)
                    .Sum(row => row.Delta).ToString(CultureInfo.InvariantCulture),
                ["conquest_point"] = fixedReward.ConquestPoint.ToString(CultureInfo.InvariantCulture)
            },
            ["rewards"] = new JsonArray
            {
                new JsonObject
                {
                    ["is_effective"] = "1",
                    // reward_type is RewardTypeID (10/20/30 mission, 40 complete, 50 drop),
                    // NOT the AssortmentTypeID that the master table's identically named
                    // reward_type column holds. Publishing 2201 here put a value outside the
                    // enum into ResultRewardItem.SwitchType, which then activated no label
                    // sprite at all and drew the reward tile as a white box. The assortment
                    // belongs in any_type, which already carries it.
                    ["reward_type"] = "40",
                    ["any_type"] = "2201",
                    ["any_id"] = fixedReward.ItemId.ToString(CultureInfo.InvariantCulture),
                    ["any_num"] = fixedReward.ItemAmount.ToString(CultureInfo.InvariantCulture),
                    ["added_num"] = fixedReward.ItemAmount.ToString(CultureInfo.InvariantCulture),
                    ["posted_num"] = "0",
                    ["discarded_num"] = "0",
                    ["is_boost_skill_base"] = "0",
                    ["is_fixed"] = "1"
                }
            },
            ["user_status"] = afterStatus,
            ["before_user_status"] = beforeStatus,
            // Both lists used to project the same pre-settlement player record, so the
            // result screen could never show growth. Project the settlement's own
            // snapshots instead; they differ exactly by the EXP just credited.
            ["before_user_units"] = BuildUnitSnapshot(player, outcome.BeforeUnits, unitSkills),
            ["user_units"] = BuildUnitSnapshot(player, outcome.AfterUnits, unitSkills),
            ["user_expedition_requests"] = BuildVisibleRequests(
                player,
                outcome.RemainingRequests.Append(outcome.State).ToArray(),
                includePermanentOffer,
                clock),
            // The single-claim response carries ExtendRewardData, whose one member is the
            // singular object event_point (RewardEventPointData). Publishing the plural
            // array event_points here was the finish_auto shape (ExtendRewardAutoData), so
            // the client deserialised event_point as null and any event points the claim
            // granted were dropped silently. The battle settlement already publishes the
            // singular member; see EventProgressProtocolProjection.BuildExtendedRewards.
            // Permanent expeditions grant no event points, so the member stays null.
            ["extends_rewards"] = new JsonObject { ["event_point"] = BuildExpeditionEventPoint(outcome) }
        };
        foreach (var reward in outcome.ExtraRewards)
            result["rewards"]!.AsArray().Add(BuildExtraExpeditionReward(reward));
        if (outcome.EventPoints is { } points)
            result["user_events"] = EventProgressProtocolProjection.BuildUserEvents([points.After]);
        return result;
    }

    private static JsonObject BuildExtraExpeditionReward(RedWhiteExpeditionRewards.Reward reward) => new()
    {
        ["is_effective"] = "1", ["reward_type"] = "50",
        ["any_type"] = reward.AnyType.ToString(CultureInfo.InvariantCulture),
        ["any_id"] = reward.AnyId.ToString(CultureInfo.InvariantCulture),
        ["any_num"] = reward.Amount.ToString(CultureInfo.InvariantCulture),
        ["added_num"] = reward.AnyType == 2202 && reward.GrantedAuthId is null ? "0" : reward.Amount.ToString(CultureInfo.InvariantCulture),
        ["discarded_num"] = reward.AnyType == 2202 && reward.GrantedAuthId is null ? reward.Amount.ToString(CultureInfo.InvariantCulture) : "0",
        ["posted_num"] = "0", ["is_boost_skill_base"] = "0", ["is_fixed"] = "0"
    };

    private static JsonObject? BuildExpeditionEventPoint(ExpeditionSettlementOutcome outcome)
    {
        if (outcome.EventPoints is not { } points) return null;
        var row = EventProgressProtocolProjection.BuildExtendedRewards(points)["event_point"]!.DeepClone().AsObject();
        row["is_discarded"] = outcome.EventPointsDiscarded ? "1" : "0";
        return row;
    }

    /// <summary>
    /// Projects a settlement unit snapshot, falling back to the session player's own
    /// roster when the store could not settle growth (no growth catalog configured).
    /// </summary>
    private static JsonArray BuildUnitSnapshot(
        PlayerRecord player,
        IReadOnlyList<PlayerUnitRecord> units,
        IReadOnlyList<PlayerUnitSkillRecord> unitSkills)
    {
        if (units.Count == 0)
        {
            return PlayerProtocolProjection.BuildUserUnits(player, skillOverrides: unitSkills);
        }

        var projected = new JsonArray();
        foreach (var unit in units.OrderBy(entry => entry.UnitId))
        {
            projected.Add(PlayerProtocolProjection.BuildUserUnit(unit, skillOverrides: unitSkills));
        }

        return projected;
    }

    // Pre-fix receipts remain valid reward/EXP snapshots. Repair only their empty
    // skill lists at the response boundary, without settling or rewriting a claim.
    private static void RestoreLegacyEmptySkills(JsonObject body, PlayerRecord player,
        IReadOnlyList<PlayerUnitSkillRecord> unitSkills)
    {
        var skillsByUnit = PlayerProtocolProjection.BuildUserUnits(player, skillOverrides: unitSkills)
            .ToDictionary(unit => unit!["unit_id"]!.GetValue<string>(), unit => unit!["skills"]!.AsArray());
        foreach (var field in new[] { "before_user_units", "user_units" })
        {
            if (body[field] is not JsonArray units) continue;
            foreach (var unit in units.OfType<JsonObject>())
            {
                if (unit["skills"] is JsonArray { Count: 0 } &&
                    unit["unit_id"] is JsonValue id && id.TryGetValue<string>(out var unitId) &&
                    skillsByUnit.TryGetValue(unitId, out var skills) && skills.Count > 0)
                    unit["skills"] = skills.DeepClone();
            }
        }
    }

    private static JsonArray BuildCanonicalDeckSnapshot(
        JsonObject body,
        PlayerRecord player,
        int deckId)
    {
        var savedDeck = player.Decks.SingleOrDefault(deck => deck.DeckId == deckId)
            ?? throw new ProtocolException(
                "invalid_expedition_deck",
                "The selected expedition deck is not saved for this player.");
        var deckInfo = body["deckInfo"] as JsonObject ?? body["deck_info"] as JsonObject;
        var suppliedDecks = deckInfo?["user_decks"] as JsonArray ?? deckInfo?["decks"] as JsonArray;
        if (suppliedDecks is null)
        {
            return new JsonArray(
                DeckFlowService.BuildUserDecks(player)
                    .Single(deck => ReadRequiredInt(deck!.AsObject(), "deck_id") == deckId)!
                    .DeepClone());
        }
        var matching = suppliedDecks
            .Select(node => node as JsonObject ?? throw new ProtocolException(
                "invalid_expedition_deck",
                "deckInfo user_decks entries must be objects."))
            .Where(deck => ReadRequiredInt(deck, "deck_id") == deckId)
            .ToArray();
        if (matching.Length != 1)
        {
            throw new ProtocolException(
                "invalid_expedition_deck",
                "deckInfo must contain exactly one selected deck.");
        }

        ValidateDeckMatchesSavedDeck(matching[0], savedDeck, player);
        var canonical = DeckFlowService.BuildUserDecks(player)
            .Single(deck => ReadRequiredInt(deck!.AsObject(), "deck_id") == deckId);
        return new JsonArray(canonical!.DeepClone());
    }

    private static void ValidateDeckMatchesSavedDeck(
        JsonObject supplied,
        PlayerDeckRecord saved,
        PlayerRecord player)
    {
        if (supplied["positions"] is not JsonArray positions ||
            positions.Count > PermanentExpeditionPolicy.MaxParticipants)
        {
            throw new ProtocolException(
                "invalid_expedition_deck",
                "The selected expedition deck has an invalid position list.");
        }

        var ownedUnits = player.Units.Select(unit => unit.UnitId).ToHashSet();
        var suppliedPositions = new List<PlayerDeckPositionRecord>();
        var seenPositions = new HashSet<int>();
        var seenUnits = new HashSet<int>();
        foreach (var node in positions)
        {
            if (node is not JsonObject position)
            {
                throw new ProtocolException(
                    "invalid_expedition_deck",
                    "The selected expedition deck has an invalid position.");
            }

            var positionId = ReadRequiredInt(position, "pos");
            var unitId = ReadRequiredInt(position, "unit_id");
            if (positionId is < 1 or > 9 || unitId <= 0 ||
                !seenPositions.Add((int)positionId) ||
                !seenUnits.Add((int)unitId) ||
                !ownedUnits.Contains((int)unitId))
            {
                throw new ProtocolException(
                    "invalid_expedition_deck",
                    "The selected expedition deck contains an invalid unit position.");
            }

            suppliedPositions.Add(new PlayerDeckPositionRecord((int)positionId, (int)unitId));
        }

        var expected = saved.Positions
            .OrderBy(position => position.Pos)
            .Select(position => (position.Pos, position.UnitId));
        var actual = suppliedPositions
            .OrderBy(position => position.Pos)
            .Select(position => (position.Pos, position.UnitId));
        if (!expected.SequenceEqual(actual))
        {
            throw new ProtocolException(
                "invalid_expedition_deck",
                "The selected expedition deck does not match the saved deck.");
        }
    }

    private static void RejectMercenaryUse(JsonObject body)
    {
        foreach (var name in new[] { "mercenaryData", "originalMercenaryData", "mercenaryUseInfo",
                     "mercenary_info", "original_mercenary_info", "mercenary_use_info" })
        {
            switch (body[name])
            {
                case null:
                    break;
                case JsonArray { Count: 0 }:
                case JsonObject { Count: 0 }:
                    break;
                default:
                    throw new ProtocolException(
                        "unsupported_expedition_mercenary",
                        "远征支援借用尚未接入，请先使用自有角色派遣。");
            }
        }
    }

    internal static JsonArray BuildVisibleRequestsForStartup(
        PlayerRecord player,
        IReadOnlyList<ExpeditionRequestState> states,
        bool includePermanentOffer,
        DateTimeOffset realNow,
        DateTimeOffset compatibilityNow) =>
        BuildVisibleRequests(player, states, includePermanentOffer,
            new ExpeditionClock(realNow.ToUniversalTime(), compatibilityNow));

    private static JsonArray BuildVisibleRequests(
        PlayerRecord player,
        IReadOnlyList<ExpeditionRequestState> states,
        bool includePermanentOffer,
        ExpeditionClock clock)
    {
        var requests = new List<(int Position, long AuthId, JsonObject Request)>();
        requests.AddRange(ExpeditionDiscardPolicy.ForNativeProjection(states, false).Select(state => (
            state.Position,
            state.AuthId,
            BuildRequest(state, clock))));
        if (includePermanentOffer && requests.Count == 0)
        {
            var empty = BuildPermanentBeforeExpeditionRequest(player, clock.CompatibilityNow);
            empty["status"] = ((int)ExpeditionLifecycleStatus.Discarded).ToString(CultureInfo.InvariantCulture);
            requests.Add((PermanentExpeditionPolicy.Position, PermanentExpeditionPolicy.ResolveAuthId(player.UserId), empty));
        }
        var result = new JsonArray();
        foreach (var request in requests
                     .OrderBy(request => request.Position)
                     .ThenBy(request => request.AuthId))
        {
            result.Add(request.Request);
        }

        return result;
    }

    private static JsonArray BuildDecks(IReadOnlyList<ExpeditionRequestState> states)
    {
        var result = new JsonArray();
        foreach (var state in states
                     .OrderBy(state => state.Position)
                     .ThenBy(state => state.AuthId))
        {
            var decks = JsonNode.Parse(state.DeckJson) as JsonArray
                ?? throw new InvalidOperationException(
                    "The stored expedition deck snapshot is not a JSON array.");
            BattleMechanismSnapshot.RemovePrivateState(decks);
            foreach (var deck in decks.OfType<JsonObject>()) deck.Remove(ExpeditionStrengthSnapshot.Field);
            foreach (var deck in decks)
            {
                result.Add(deck?.DeepClone());
            }
        }

        return result;
    }

    private static JsonObject BuildRequest(
        ExpeditionRequestState state,
        ExpeditionClock clock) =>
        new()
        {
            ["user_id"] = state.UserId.ToString(CultureInfo.InvariantCulture),
            // Native30 + elapsed end_time enables the claim button. Native50
            // means already completed/empty, not the internal Claimable50.
            ["status"] = state.Status switch
            {
                ExpeditionLifecycleStatus.Claimable => "30",
                ExpeditionLifecycleStatus.Claimed => "50",
                _ => ((int)state.Status).ToString(CultureInfo.InvariantCulture)
            },
            ["position"] = state.Position.ToString(CultureInfo.InvariantCulture),
            ["auth_id"] = state.AuthId.ToString(CultureInfo.InvariantCulture),
            ["event_id"] = state.EventId.ToString(CultureInfo.InvariantCulture),
            ["expedition_request_id"] = state.RequestId.ToString(CultureInfo.InvariantCulture),
            ["deck_id"] = state.DeckId.ToString(CultureInfo.InvariantCulture),
            ["strength"] = state.Strength.ToString(CultureInfo.InvariantCulture),
            ["order_available_time"] = FormatCompatibilityTime(
                clock.Project(state.OrderAvailableAtUtc),
                clock),
            ["received_time"] = FormatCompatibilityTime(
                clock.Project(state.ReceivedAtUtc),
                clock),
            ["reduced_time"] = state.ReducedTime.ToString(CultureInfo.InvariantCulture),
            ["end_time"] = FormatCompatibilityTime(
                ProjectEndTime(state, clock),
                clock),
            // Native means "expired request was discarded", not elapsed travel.
            ["is_expired"] = state.Status == ExpeditionLifecycleStatus.Discarded && state.IsExpired ? "1" : "0",
            ["mercenary"] = BuildMercenary(state, clock)
        };

    private static JsonObject? BuildMercenary(ExpeditionRequestState state, ExpeditionClock clock)
    {
        if (state.MercenaryJson is null) return null;
        var guest = JsonNode.Parse(state.MercenaryJson)!.AsObject();
        guest["end_time"] = FormatCompatibilityTime(
            ProjectEndTime(state, clock),
            clock);
        return guest;
    }

    /// <summary>
    /// How far behind the compatibility clock a finished trip's end_time is
    /// projected. Any elapsed value tells the client the trip is over, so the
    /// exact amount carries no meaning — it only has to stay well inside the
    /// countdown widget's range.
    /// </summary>
    private const int ElapsedEndTimeFloorSeconds = 60;

    private static async Task RestoreRunningResponseRowsAsync(JsonObject body, PlayerRecord player,
        IExpeditionStore store, ExpeditionClock clock, CancellationToken cancellationToken)
    {
        if (body["user_expedition_requests"] is not JsonArray requests ||
            !requests.OfType<JsonObject>().Any(row => row["status"]?.ToString() == "30")) return;

        // Persisted receipts use the compatibility clock from the original request.
        // Reproject live trips on the outgoing copy, including other trips carried
        // by a finish/discard receipt. Never reschedule a trip or rewrite a receipt.
        if (store is not PostgresExpeditionStore postgres) return;
        var states = await postgres.ReadRunningResponseStatesAsync(player.UserId, cancellationToken);
        var current = states.ToDictionary(state => state.AuthId);
        var refreshed = false;
        for (var index = 0; index < requests.Count; index++)
        {
            if (requests[index] is not JsonObject row || row["status"]?.ToString() != "30" ||
                !long.TryParse(row["auth_id"]?.ToString(), CultureInfo.InvariantCulture, out var authId) ||
                !current.TryGetValue(authId, out var state)) continue;
            // A permanent offer reuses auth_id for later runs. Refresh its whole
            // display row and decks together, never mix an old team with a new deadline.
            var projected = BuildRequest(state, clock);
            projected["position"] = row["position"]?.DeepClone();
            requests[index] = projected;
            refreshed = true;
        }
        if (refreshed && body.ContainsKey("user_expedition_decks"))
            body["user_expedition_decks"] = BuildDecks(states);
    }

    private static void RestoreElapsedOfferEndTimes(JsonObject body, ExpeditionClock clock)
    {
        // Old persisted responses can still contain future deadlines for deck0
        // offers. Repair only the outgoing parsed copy; keep stored receipts,
        // running deadlines and reward snapshots intact. Already elapsed values
        // stay identical when a successful operation is replayed later.
        if (body["user_expedition_requests"] is not JsonArray requests) return;
        // Historical receipts can retain sparse display slots. Repair only the
        // parsed outgoing copy, including finish/finish_auto replay responses.
        for (var index = 0; index < requests.Count; index++)
            if (requests[index] is JsonObject request)
                request["position"] = (index + 1).ToString(CultureInfo.InvariantCulture);
        foreach (var node in requests)
        {
            if (node is not JsonObject row || row["status"]?.ToString() is not ("20" or "40")) continue;
            RestoreEndTime(row);
            if (row["mercenary"] is JsonObject guest) RestoreEndTime(guest);
        }

        void RestoreEndTime(JsonObject row)
        {
            // Protocol timestamps carry no offset; compare the wall time used
            // by the compatibility header rather than the host's local zone.
            if (DateTime.TryParseExact(row["end_time"]?.ToString(), ProtocolCodec.ServerTimeFormat,
                    CultureInfo.InvariantCulture, DateTimeStyles.None, out var end) &&
                end >= clock.CompatibilityNow.DateTime)
                row["end_time"] = FormatCompatibilityTime(
                    clock.CompatibilityNow.AddSeconds(-ElapsedEndTimeFloorSeconds), clock);
        }
    }

    /// <summary>
    /// Projects a deadline onto the compatibility clock, keeping it inside the
    /// range the native countdown can render.
    ///
    /// The widget shows end_time minus the response header's server_time and
    /// cannot express more than 100 hours. A running trip projects to its true
    /// remaining travel time, which is always under one trip length, so it
    /// renders as-is. A finished trip only has to read as elapsed, and a
    /// deployment that has been up for days would otherwise project it far
    /// enough into the past to overflow the widget the other way, so it is
    /// pinned just behind now instead.
    ///
    /// Claim eligibility is decided from the stored deadline on the real clock,
    /// never from this projection, so pinning cannot make an unfinished trip
    /// claimable.
    /// </summary>
    private static DateTimeOffset ProjectEndTime(
        ExpeditionRequestState state,
        ExpeditionClock clock)
    {
        var floor = clock.CompatibilityNow.AddSeconds(-ElapsedEndTimeFloorSeconds);
        // SaveRepatriation treats every future end_time as a running trip and
        // Dictionary.Adds deck_id. Undispatched/discarded offers have deck0 and
        // no return trip; their availability is carried by order_available_time.
        if (state.Status is ExpeditionLifecycleStatus.Before or ExpeditionLifecycleStatus.Discarded)
            return floor;
        var projected = clock.Project(state.EndAtUtc);
        return projected < floor ? floor : projected;
    }

    private static string FormatCompatibilityTime(
        DateTimeOffset value,
        ExpeditionClock clock) =>
        value.ToOffset(clock.CompatibilityNow.Offset).ToString(
            ProtocolCodec.ServerTimeFormat,
            CultureInfo.InvariantCulture);

    private static JsonObject BuildPermanentBeforeExpeditionRequest(
        PlayerRecord player,
        DateTimeOffset compatibilityServerTime) =>
        new()
        {
            ["user_id"] = player.UserId.ToString(CultureInfo.InvariantCulture),
            ["status"] = ((int)ExpeditionLifecycleStatus.Before).ToString(CultureInfo.InvariantCulture),
            ["position"] = PermanentExpeditionPolicy.Position.ToString(CultureInfo.InvariantCulture),
            ["auth_id"] = PermanentExpeditionPolicy.ResolveAuthId(player.UserId)
                .ToString(CultureInfo.InvariantCulture),
            ["event_id"] = PermanentExpeditionPolicy.EventId.ToString(CultureInfo.InvariantCulture),
            ["expedition_request_id"] = PermanentExpeditionPolicy.RequestId.ToString(CultureInfo.InvariantCulture),
            ["deck_id"] = "0",
            ["strength"] = "0",
            ["order_available_time"] = PermanentExpeditionPolicy.LocalProtocolAvailabilityHorizonUtc
                .ToOffset(compatibilityServerTime.Offset)
                .ToString(ProtocolCodec.ServerTimeFormat, CultureInfo.InvariantCulture),
            ["received_time"] = compatibilityServerTime.ToString(ProtocolCodec.ServerTimeFormat, CultureInfo.InvariantCulture),
            ["reduced_time"] = "0",
            // An offer that has not been dispatched has no deadline yet, so end_time
            // must read as elapsed. InitRequestInfo skips end_time for Before rows,
            // but ApplyResponseRequest feeds every row to GetReminededTime; a future
            // value there rendered the undispatched offer as a running trip, and
            // recomputing it from each response's server_time restarted that
            // countdown at the full trip length on every refresh.
            ["end_time"] = compatibilityServerTime
                .AddSeconds(-ElapsedEndTimeFloorSeconds)
                .ToString(ProtocolCodec.ServerTimeFormat, CultureInfo.InvariantCulture),
            ["is_expired"] = "0",
            ["mercenary"] = null
        };

    /// <summary>
    /// The two clocks an expedition needs at once.
    ///
    /// A trip is scheduled and settled on the real clock: its deadline is a real
    /// instant, so restarting the server cannot move it. Every timestamp the
    /// client sees is then projected onto the compatibility clock the 7.4.0
    /// protocol expects, preserving the interval to now. The countdown widget
    /// renders end_time minus the response header's server_time, so projecting
    /// this way makes it show the true remaining travel time.
    ///
    /// Storing deadlines on the compatibility clock instead made a restart reset
    /// the origin underneath them: finished trips reappeared days in the future
    /// and overflowed the widget to 99:59:59.
    /// </summary>
    private readonly record struct ExpeditionClock(
        DateTimeOffset RealNow,
        DateTimeOffset CompatibilityNow)
    {
        public DateTimeOffset Project(DateTimeOffset realInstant) =>
            CompatibilityNow + (realInstant - RealNow);
    }

    private static class ExpeditionCompatibilityClock
    {
        public static ExpeditionClock GetCurrent(
            EventCompatibilitySnapshotAccessor snapshotAccessor,
            TimeProvider timeProvider) =>
            new(
                timeProvider.GetUtcNow().ToUniversalTime(),
                snapshotAccessor.Current?.ServerTime ?? throw new InvalidOperationException(
                    "Expedition endpoints require the current protocol compatibility time."));
    }

    private static string RequirePublishedRewardRevision(
        ContentReleaseRequestSnapshotAccessor contentReleaseSnapshots,
        RuntimeOptions runtimeOptions)
    {
        var snapshot = contentReleaseSnapshots.Current;
        var release = snapshot?.Revision;
        var rewardRevision = release?.Snapshot.RewardRevision ?? RewardReleaseCatalog.Revision;
        if ((snapshot?.RequiresPublishedRelease == true && release is null) ||
            !RewardReleaseCatalog.IsCurrent(rewardRevision))
        {
            throw new ProtocolException(
                "content_release_reward_unavailable",
                "奖励内容版本暂不可用，请稍后重试。");
        }

        return rewardRevision;
    }

    private static string CreateRequestFingerprint(JsonObject body) =>
        Canonicalize(body).ToJsonString(new JsonSerializerOptions { WriteIndented = false });

    private static JsonNode Canonicalize(JsonNode node) =>
        node switch
        {
            JsonObject source => new JsonObject(
                source
                    .OrderBy(entry => entry.Key, StringComparer.Ordinal)
                    .Select(entry => KeyValuePair.Create(
                        entry.Key,
                        entry.Value is null ? null : Canonicalize(entry.Value)))),
            JsonArray source => new JsonArray(
                source.Select(entry => entry is null ? null : Canonicalize(entry)).ToArray()),
            _ => node.DeepClone()
        };

    private static PlayerRecord RequireSessionPlayer(ProtocolRequest request) =>
        request.Player is not null && !string.IsNullOrWhiteSpace(request.Header.SessionId)
            ? request.Player
            : throw new ProtocolException("unauthorized", "A valid login session is required.");

    private static void RequireLifecycleEnabled(ExpeditionOptions options)
    {
        if (!options.EnablePermanentExpeditionLifecycle)
        {
            throw new ProtocolException(
                "expedition_disabled",
                "Permanent expedition lifecycle is not enabled for this runtime.");
        }
    }

    private static long ReadRequiredInt(JsonObject body, string name)
    {
        var node = body[name]
            ?? throw new ProtocolException("invalid_expedition_body", $"'{name}' is required.");
        if (node is JsonValue value && value.TryGetValue<long>(out var number))
        {
            return number;
        }

        if (node is JsonValue stringValue && stringValue.TryGetValue<string>(out var text) &&
            long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out number))
        {
            return number;
        }

        throw new ProtocolException("invalid_expedition_body", $"'{name}' must be an integer.");
    }
}
