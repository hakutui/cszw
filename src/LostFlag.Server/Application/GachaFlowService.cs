using System.Globalization;
using System.Text.Json.Nodes;
using LostFlag.Server.Configuration;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Microsoft.Extensions.Options;

namespace LostFlag.Server.Application;

public sealed class GachaFlowService(
    IPlayerStore playerStore,
    ITutorialGachaCompletionStore tutorialCompletionStore,
    IOptions<LostFlagOptions> options,
    IOptions<GachaOptions> gachaOptions,
    IOptions<RuntimeOptions> runtimeOptions,
    NormalGachaPrizeCatalog normalGachaPrizes,
    NormalGachaPoolRevisionCatalog normalGachaRevisions,
    NormalGachaPrizeDrawService normalGachaDraws,
    INormalGachaAlphaStore normalGachaStore,
    AlphaPlayableUnitCatalog playableUnits,
    IPlayerAssetReader playerAssets,
    TimeProvider timeProvider,
    ILogger<GachaFlowService> logger,
    ContentReleaseRequestSnapshotAccessor contentReleaseSnapshots,
    EquipmentProtocolProjection equipmentProjection,
    GachaPresentationSelector? gachaPresentationSelector = null,
    LaunchGachaPublicationService? launchPublication = null,
    EventCompatibilitySnapshotAccessor? eventSnapshots = null,
    UnitSkillLevelUpCatalog? skillCatalog = null,
    IOptionsMonitor<GachaOptions>? liveGachaOptions = null,
    IPlayerUnitSkillReader? unitSkillReader = null,
    IHttpContextAccessor? httpContextAccessor = null)
{
    private const int TutorialGachaButtonId = 4000101;
    private const int HomeTutorialFunctionId = 10;

    /// <summary>
    /// The compatibility time reported by this request's response header. The
    /// configured origin is frozen while the header advances with real time, so
    /// projecting the origin into user_status put its timestamps days behind
    /// the header.
    /// </summary>
    private DateTimeOffset CompatibilityNow =>
        eventSnapshots?.Current?.ServerTime ?? options.Value.CompatibilityServerTime;

    private static readonly TutorialPrize[] TutorialPrizes =
    [
        new("40001018", "2501", "21001"),
        new("40001019", "2501", "21002"),
        new("40001025", "2501", "11010"),
        new("40001026", "2501", "11001"),
        new("40001027", "2501", "11002"),
        new("40001028", "2501", "11003"),
        new("40001029", "2501", "11004"),
        new("40001030", "2501", "11005"),
        new("40001036", "2102", "2101"),
        new("40001035", "2102", "2201")
    ];

    public async Task<FlowResponse> TopAsync(
        ProtocolRequest request,
        CancellationToken cancellationToken)
    {
        var player = RequireSessionPlayer(request);
        var tutorialComplete = IsTutorialComplete(player);
        var homeAvailable = player.CheckedFunctionIds.Contains(HomeTutorialFunctionId);
        logger.LogInformation(
            "Serving final-Master Gacha bridge for user={UserId} complete={Complete} homeAvailable={HomeAvailable}",
            player.UserId,
            tutorialComplete,
            homeAvailable);

        var normalRevision = ResolveNormalGachaRevision();
        var eventPools = ResolveLaunchPools();
        var assets = (normalRevision is not null || eventPools.Count > 0) && tutorialComplete
            ? await playerAssets.GetAssetsAsync(player.UserId, cancellationToken)
            : PlayerAssetBalances.Empty;
        return new FlowResponse(BuildTopBody(player, assets, normalRevision, eventPools), player);
    }

    public async Task<FlowResponse> PlayAsync(
        ProtocolRequest request,
        CancellationToken cancellationToken)
    {
        var player = RequireSessionPlayer(request);
        var buttonId = RequireInt32(request.Body, "gacha_button_id");
        if (buttonId != TutorialGachaButtonId)
        {
            return await PlayNormalAsync(
                player,
                buttonId,
                ReadNormalGachaOperationId(request),
                request.Body,
                cancellationToken);
        }

        // Restoration checkpoint 20 means a cache-warm client is replaying
        // the draw even when the legacy played marker was never persisted.
        var completedBeforeRequest = IsTutorialComplete(player);
        var rewardRevision = RequireTutorialCompletionRewardRevision();
        var completion = await tutorialCompletionStore.CompleteAsync(
            new TutorialGachaCompletionRequest(
                player.UserId,
                request.Header.AccessToken,
                request.Header.SessionId,
                player.DeviceUuid,
                rewardRevision,
                timeProvider.GetUtcNow()),
            cancellationToken);
        if (!completion.IsAuthorized || completion.Player is null)
        {
            throw new ProtocolException("unauthorized", "The account session is not valid.");
        }

        logger.LogInformation(
            "Serving tutorial completion settlement for user={UserId} replay={Replay} rewardGranted={RewardGranted}",
            player.UserId,
            !completion.IsFirstCompletion,
            completion.IsRewardGranted);

        return new FlowResponse(
            BuildPlayBody(
                completion,
                includePrizes: completion.IsFirstCompletion && !completedBeforeRequest),
            completion.Player);
    }

    /// <summary>
    /// Returns the client-proven box_groups -> boxes -> prizes DTO. The tutorial
    /// pool remains empty; the published ordinary pool is projected from the
    /// immutable official Master 57201 catalog.
    /// </summary>
    public Task<FlowResponse> PrizeListAsync(
        ProtocolRequest request,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var player = RequireSessionPlayer(request);

        if (!request.Body.TryGetPropertyValue("user_id", out var userIdNode) ||
            !request.Body.TryGetPropertyValue("gacha_id", out var gachaIdNode) ||
            !TryReadInt32(userIdNode, out var bodyUserId) ||
            !TryReadInt32(gachaIdNode, out var gachaId) ||
            bodyUserId != player.UserId)
        {
            throw new ProtocolException(
                "invalid_gacha_prize_list_body",
                "The gacha prize-list request must contain the current user_id and gacha_id.");
        }

        var extraKeys = request.Body
            .Select(property => property.Key)
            .Where(key => key is not ("user_id" or "gacha_id"))
            .OrderBy(key => key, StringComparer.Ordinal)
            .ToArray();
        if (extraKeys.Length > 0)
        {
            logger.LogInformation(
                "Gacha prize_list extra body keys user={UserId} gacha={GachaId} keys={ExtraKeys}",
                player.UserId,
                gachaId,
                string.Join(',', extraKeys));
        }

        var normalRevision = ResolveNormalGachaRevision();
        var launchPool = ResolveLaunchPools().SingleOrDefault(p => p.Pool.PoolId == gachaId);
        var isNormalPrizeList = gachaId == NormalGachaAlphaPolicy.PoolId &&
            normalRevision is not null &&
            IsTutorialComplete(player);
        if (gachaId != 40001 && !isNormalPrizeList && (launchPool is null || !IsTutorialComplete(player)))
        {
            throw new ProtocolException(
                "unsupported_gacha_prize_list",
                "The requested gacha prize list is not currently published.");
        }

        return Task.FromResult(new FlowResponse(
            new JsonObject
            {
                ["box_groups"] = launchPool is not null && IsTutorialComplete(player)
                    ? BuildLaunchPrizeGroup(launchPool.Pool)
                    : isNormalPrizeList
                    ? BuildNormalPrizeGroups(normalRevision!)
                    : new JsonArray()
            },
            player));
    }

    private JsonObject BuildTopBody(
        PlayerRecord player,
        PlayerAssetBalances assets,
        NormalGachaPoolRevision? normalRevision,
        IReadOnlyList<PublishedLaunchGacha> eventPools)
    {
        var played = IsTutorialComplete(player);
        if (played && (normalRevision is not null || eventPools.Count > 0))
        {
            return new JsonObject
            {
                ["gachas"] = BuildPublishedCatalogue(normalRevision is not null, eventPools, assets),
                ["user_have_prices"] = BuildNormalUserHavePrices(assets),
                ["user_gacha_stamp_cards"] = new JsonArray()
            };
        }

        var exposeCatalogue = !played ||
                              player.CheckedFunctionIds.Contains(HomeTutorialFunctionId);
        return new JsonObject
        {
            ["gachas"] = exposeCatalogue
                ? BuildGachaCatalogue(played)
                : new JsonArray(),
            ["user_have_prices"] = BuildUserHavePrices(played),
            ["user_gacha_stamp_cards"] = new JsonArray()
        };
    }

    private bool IsTutorialComplete(PlayerRecord player)
    {
        return player.TutorialGachaPlayed ||
               player.IntroductionCheckpoint >= TutorialProgress.CompatibilityPostGachaCheckpoint ||
               (options.Value.TutorialMode == TutorialRunMode.Restoration &&
                player.IntroductionCheckpoint >= TutorialProgression.CompatibilityInitialCheckpoint);
    }

    private IReadOnlyList<PublishedLaunchGacha> ResolveLaunchPools() =>
        launchPublication?.Resolve(contentReleaseSnapshots.Current, eventSnapshots?.Current,
            contentReleaseSnapshots.Current?.ResolvedAtUtc ?? timeProvider.GetUtcNow(),
            httpContextAccessor?.HttpContext is { } context
                ? LostFlag.Server.Endpoints.ClientVersionFilter.ReadVersion(context.Request) : 0) ?? [];

    internal static string? ReadNormalGachaOperationId(ProtocolRequest request)
    {
        if (!request.Body.TryGetPropertyValue("request_id", out var node) || node is null)
            return request.OperationId;
        if (node is not JsonValue value || !value.TryGetValue<string>(out var bodyOperationId) ||
            !PlayerOperationIdPolicy.IsValid(bodyOperationId))
            throw new ProtocolException("operation_id_invalid", "操作编号格式无效。");
        if (request.OperationId is not null &&
            !string.Equals(request.OperationId, bodyOperationId, StringComparison.Ordinal))
            throw new ProtocolException("normal_gacha_request_conflict", "请求中的操作编号不一致。");
        return bodyOperationId;
    }

    private async Task<FlowResponse> PlayNormalAsync(
        PlayerRecord player, int buttonId, string? operationId, JsonObject requestBody,
        CancellationToken cancellationToken)
    {
        NormalGachaAlphaButtonDefinition button;
        try { button = NormalGachaAlphaPolicy.GetButton(buttonId); }
        catch (ArgumentOutOfRangeException)
        {
            throw new ProtocolException("unsupported_gacha_button", $"抽卡按钮 {buttonId} 当前未发布。");
        }
        if (!IsTutorialComplete(player))
            throw new ProtocolException("unsupported_gacha_button", "请先完成教程抽卡。");
        var poolId = buttonId / 100;
        if (requestBody.TryGetPropertyValue("gacha_id", out var requestedPool) &&
            (!TryReadInt32(requestedPool, out var id) || id != poolId))
            throw new ProtocolException("normal_gacha_request_conflict", "卡池和抽卡按钮不一致。");
        string? explicitRevision = null;
        if (requestBody.TryGetPropertyValue("pool_revision", out var requestedRevision))
        {
            if (requestedRevision is not JsonValue value || !value.TryGetValue<string>(out explicitRevision) ||
                string.IsNullOrWhiteSpace(explicitRevision))
                throw new ProtocolException("normal_gacha_request_conflict", "卡池版本无效。");
        }
        var now = timeProvider.GetUtcNow();
        var replay = await normalGachaStore.ReplayAsync(
            new NormalGachaReplayRequest(player.UserId, buttonId, operationId, now, explicitRevision), cancellationToken);
        if (replay is not null)
            return await ReadNormalResultAsync(player, replay, cancellationToken, buttonId);

        var normalRevision = ResolveNormalGachaRevision();
        var eventPools = ResolveLaunchPools();
        var selected = poolId == NormalGachaAlphaPolicy.PoolId ? normalRevision
            : eventPools.SingleOrDefault(p => p.Pool.PoolId == poolId)?.Pool.ToRevision();
        if (selected is null)
            throw new ProtocolException("unsupported_gacha_button", "该卡池尚未开放、已经结束或资源未就绪。");
        if (explicitRevision is not null && explicitRevision != selected.Id)
            throw new ProtocolException("normal_gacha_request_conflict", "卡池版本已变化，请返回后重试。");
        var fingerprint = poolId == NormalGachaAlphaPolicy.PoolId
            ? NormalGachaRequestFingerprint(buttonId, selected.Id)
            : $"gacha:v3:pool:{selected.Id}:button:{buttonId}:currency:{(button.UsesUniversalTicket ? "2201/5000001" : "1002/0")}:cost:{(button.UsesUniversalTicket ? button.UniversalTicketCost : button.FreePreciousCoinCost)}";
        // Read once per new request. Replays above keep their original frozen outcome.
        var enablePity = selected.LaunchPool is not null &&
            (liveGachaOptions?.CurrentValue ?? gachaOptions.Value).EnablePickupPity;
        var result = await normalGachaStore.SettleAsync(
            new NormalGachaAlphaSettleCommand(player.UserId, buttonId, null, fingerprint, now,
                settlement => BuildNormalPlayBody(player, settlement, normalRevision is not null, eventPools).ToJsonString(),
                operationId, selected.Id, () => normalGachaDraws.Draw(buttonId, selected), poolId,
                enablePity, enablePity ? kind => normalGachaDraws.DrawPickup(selected, kind) : null),
            cancellationToken);
        return await ReadNormalResultAsync(player, result, cancellationToken, buttonId);
    }

    private async Task<FlowResponse> ReadNormalResultAsync(
        PlayerRecord player, NormalGachaAlphaSettlementResult result, CancellationToken cancellationToken, int buttonId)
    {
        switch (result.Status)
        {
            case NormalGachaAlphaSettlementStatus.Completed:
            case NormalGachaAlphaSettlementStatus.Replayed: break;
            case NormalGachaAlphaSettlementStatus.InsufficientBalance:
                throw new ProtocolException(NormalGachaAlphaPolicy.InsufficientBalanceErrorCode,
                    NormalGachaAlphaPolicy.GetButton(buttonId).UsesUniversalTicket
                        ? "通用招募券不足，无法进行招募。" : NormalGachaAlphaPolicy.InsufficientBalanceErrorMessage);
            case NormalGachaAlphaSettlementStatus.Conflict:
                throw new ProtocolException("normal_gacha_request_conflict", "抽卡请求状态已变化，请返回后重试。");
            default:
                throw new ProtocolException("normal_gacha_unavailable", "卡池当前不可用，请稍后重试。");
        }
        var body = JsonNode.Parse(result.ResponseJson
            ?? throw new InvalidOperationException("Missing gacha response snapshot."))!.AsObject();
        var refreshed = await playerStore.GetByUserIdAsync(player.UserId, cancellationToken)
            ?? throw new InvalidOperationException("Missing gacha player.");
        // The native client treats user_units as the complete owned-unit cache.
        // The settlement snapshot intentionally contains only newly acquired rows,
        // so project the committed player state after both fresh draws and replays.
        var skills = unitSkillReader is null
            ? null
            : await unitSkillReader.GetUnitSkillsAsync(refreshed.UserId, cancellationToken);
        body["user_units"] = PlayerProtocolProjection.BuildUserUnits(
            refreshed,
            skillOverrides: skills);
        // The receipt freezes prizes, not the spendable balance after later exchanges.
        // This also prevents replaying a pre-193 receipt from restoring a stale zero.
        var latestAssets = await playerAssets.GetAssetsAsync(player.UserId, cancellationToken);
        if (body["user_status"] is JsonObject status)
            status["gacha_reduction_point"] = latestAssets.GachaReductionPoint.ToString(CultureInfo.InvariantCulture);
        return new FlowResponse(body, refreshed);
    }

    private NormalGachaPoolRevision? ResolveNormalGachaRevision()
    {
        if (!gachaOptions.Value.IsAlphaPublicationEnabled)
        {
            return null;
        }

        var release = contentReleaseSnapshots.Current?.Revision;
        var revisionId = release?.Snapshot.GachaRevision;
        if (revisionId is null)
        {
            if (runtimeOptions.Value.Tier != RuntimeTier.Diagnostic)
            {
                return null;
            }

            revisionId = gachaOptions.Value.PublishedAlphaRevision;
        }

        return normalGachaRevisions.TryGet(revisionId, out var revision) ? revision : null;
    }

    private string NormalGachaRequestFingerprint(int buttonId, string poolRevision)
    {
        var release = contentReleaseSnapshots.Current?.Revision;
        return release is null
            ? $"normal-gacha:v2:pool:{poolRevision}:button:{buttonId}"
            : $"normal-gacha:v2:release:{release.RevisionId:D}:button:{buttonId}";
    }

    private string RequireTutorialCompletionRewardRevision()
    {
        var rewardRevision = contentReleaseSnapshots.Current?.Revision?.Snapshot.RewardRevision ??
            RewardReleaseCatalog.Revision;
        if (!RewardReleaseCatalog.IsCurrent(rewardRevision))
        {
            throw new ProtocolException(
                "content_release_reward_unavailable",
                "奖励内容版本暂不可用，请稍后重试。");
        }

        return rewardRevision;
    }

    private JsonObject BuildNormalPlayBody(
        PlayerRecord player,
        NormalGachaAlphaSettlement settlement, bool includeNormal,
        IReadOnlyList<PublishedLaunchGacha> eventPools)
    {
        var body = new JsonObject
        {
            ["prizes"] = BuildNormalPrizes(settlement.PrizeAcquisitions, settlement.TubeJade),
            ["gachas"] = BuildPublishedCatalogue(includeNormal, eventPools, settlement.AfterAssets, settlement.ButtonId),
            ["user_have_prices"] = BuildNormalUserHavePrices(settlement.AfterAssets),
            ["user_deposit_amount"] = PlayerProtocolProjection.BuildUserDepositAmount(settlement.AfterAssets),
            ["user_units"] = BuildAcquiredUnits(settlement),
            ["user_equipments"] = equipmentProjection.Build(
                settlement.PrizeAcquisitions
                    .Where(value => value.Kind == NormalGachaAlphaAcquisitionKind.Equipment && !value.PostedToPresentbox)
                    .Select(value => new PlayerEquipmentRecord(
                        value.EquipmentAuthId!.Value, value.EquipmentId!.Value,
                        0, 1, 0, 0, settlement.RequestedAtUtc)).ToArray()),
            ["user_items"] = PlayerProtocolProjection.BuildUserItems(player, settlement.AfterAssets),
            ["user_gacha_stamp_card"] = null,
            ["user_status"] = PlayerProtocolProjection.BuildUserStatus(
                player,
                CompatibilityNow,
                assets: settlement.AfterAssets,
                playerRank: options.Value.CompatibilityPlayerRank)
        };

        AddNormalGachaPresentation(
            body, settlement, gachaPresentationSelector,
            gachaOptions.Value.LegacyPresentationUserId,
            gachaOptions.Value.EnableCustomPresentation);
        return body;
    }

    private JsonArray BuildAcquiredUnits(NormalGachaAlphaSettlement settlement)
    {
        // These are the newly inserted rows from this transaction, not the
        // player's pre-draw cache or mutable state read after commit. Freeze
        // the same catalog initial rank as InsertNewUnitsAsync in the order response.
        var result = new JsonArray();
        foreach (var acquisition in settlement.PrizeAcquisitions.Where(
                     value => value.Kind == NormalGachaAlphaAcquisitionKind.Unit))
        {
            if (!playableUnits.TryGetUnit(acquisition.UnitId!.Value, out var unit) || unit is null)
                throw new InvalidOperationException("Missing acquired gacha unit definition.");
            var record = new PlayerUnitRecord(
                unit.UnitId, settlement.RequestedAtUtc,
                CompatibilityPlayerDefaults.StarterLevel,
                CompatibilityPlayerDefaults.StarterExp,
                CompatibilityPlayerDefaults.StarterPromotionLevel,
                unit.BasicRank,
                CompatibilityPlayerDefaults.StarterSkillMaxStep,
                false, 0, 0);
            var skills = Enumerable.Range(1, 2)
                .Select(slot => new PlayerUnitSkillRecord(unit.UnitId, 0, slot, unit.SkillIds[slot - 1], 1))
                .ToList();
            if ((skillCatalog ?? UnitSkillLevelUpCatalog.EmbeddedDefault)
                .TryGetRankPassive(unit.UnitId, unit.BasicRank, out var passive) && passive is not null)
            {
                skills.Add(new PlayerUnitSkillRecord(
                    unit.UnitId, passive.LearningType, passive.SkillSlot, passive.SkillId, 1));
            }
            result.Add(PlayerProtocolProjection.BuildUserUnit(record, skillOverrides: skills));
        }
        return result;
    }

    internal static void AddNormalGachaPresentation(
        JsonObject body,
        NormalGachaAlphaSettlement settlement,
        GachaPresentationSelector? selector,
        long? legacyPresentationUserId = null,
        bool enableCustomPresentation = false)
    {
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(settlement);

        // Absence preserves the native timeline, including the section-8 movie.
        // Do not send an empty queue: it still activates the custom PV bridge.
        if (!enableCustomPresentation)
        {
            return;
        }

        // The diagnostic account may still opt out of an enabled custom bridge.
        if (legacyPresentationUserId is > 0 &&
            legacyPresentationUserId == settlement.UserId)
        {
            return;
        }

        var presentation = selector?.Select(settlement);
        // The shipped PV bridge uses an explicit empty queue to skip stock
        // random movies and continue the actual prizes. Absence opts back
        // into legacy presentation (absent selector or diagnostic account).
        if (presentation is not null)
        {
            body["lf_gacha_presentation"] = presentation.ToJsonObject();
        }
    }

    internal static JsonArray BuildNormalPrizes(
        IReadOnlyList<NormalGachaAlphaPrizeAcquisition> acquisitions, TubeJadeAward? tubeJade = null)
    {
        var jadeIndexes = tubeJade?.DrawIndexes.ToHashSet() ?? [];
        if (tubeJade is not null && (jadeIndexes.Count != tubeJade.DrawIndexes.Count ||
            tubeJade.Amount != (long)jadeIndexes.Count * TubeJadePolicy.PerDuplicate ||
            jadeIndexes.Any(index => !acquisitions.Any(a => a.DrawIndex + 1 == index &&
                a.Kind == NormalGachaAlphaAcquisitionKind.DuplicateSegment))))
            throw new InvalidOperationException("Invalid frozen tube jade prize linkage.");
        var prizes = new JsonArray();
        foreach (var acquisition in acquisitions.OrderBy(value => value.DrawIndex))
        {
            var prize = BuildNormalPrize(acquisition);
            if (acquisition.Kind == NormalGachaAlphaAcquisitionKind.DuplicateSegment)
            {
                // Native 7.4.0 creates a visible prize only when original_uq is
                // empty, then attaches exchange rows by matching it to uq.
                // Keep the character as the base so its fan remains behind the item.
                var original = (JsonObject)prize.DeepClone();
                // Mirror uq is its positive inventory auth ID. Negative IDs below
                // the native -1 sentinel avoid cross-linking a character to a mirror.
                var originalUq = (-(acquisition.DrawIndex + 2)).ToString(CultureInfo.InvariantCulture);
                original["any_type"] = AlphaPlayableUnitCatalog.HistoricalGachaPrizeAnyType
                    .ToString(CultureInfo.InvariantCulture);
                original["any_id"] = (acquisition.CharacterVariationId
                    ?? throw new InvalidOperationException("Missing duplicate gacha character variation."))
                    .ToString(CultureInfo.InvariantCulture);
                original["any_num"] = "1";
                original["added_num"] = "0";
                original["is_exchanged_from_unit"] = "0";
                original["uq"] = originalUq;
                prizes.Add(original);

                prize["is_exchanged_to_item"] = "0";
                prize["original_uq"] = originalUq;
            }

            prizes.Add(prize);
            if (jadeIndexes.Contains(acquisition.DrawIndex + 1))
            {
                // A second replacement attached to the same character fan. Native
                // PrizeInfo.ExchangeWith keeps both the soul and reduction-point slots.
                var jade = prize.DeepClone().AsObject();
                jade["any_type"] = TubeJadePolicy.CurrencyType.ToString(CultureInfo.InvariantCulture);
                jade["any_id"] = "0";
                jade["any_num"] = TubeJadePolicy.PerDuplicate.ToString(CultureInfo.InvariantCulture);
                jade["added_num"] = TubeJadePolicy.PerDuplicate.ToString(CultureInfo.InvariantCulture);
                jade["uq"] = (-(1000 + acquisition.DrawIndex)).ToString(CultureInfo.InvariantCulture);
                prizes.Add(jade);
            }
        }

        return prizes;
    }

    private static JsonObject BuildNormalPrize(NormalGachaAlphaPrizeAcquisition acquisition)
    {
        var duplicate = acquisition.Kind == NormalGachaAlphaAcquisitionKind.DuplicateSegment;
        var sortNo = (acquisition.DrawIndex + 1).ToString(CultureInfo.InvariantCulture);
        var uniqueId = acquisition.EquipmentAuthId?.ToString(CultureInfo.InvariantCulture) ?? sortNo;
        return new JsonObject
        {
            ["is_exchanged_to_item"] = duplicate ? "1" : "0",
            ["is_exchanged_from_unit"] = duplicate ? "1" : "0",
            ["any_type"] = acquisition.AwardAnyType.ToString(CultureInfo.InvariantCulture),
            ["any_id"] = acquisition.AwardAnyId.ToString(CultureInfo.InvariantCulture),
            ["any_num"] = acquisition.AwardAmount.ToString(CultureInfo.InvariantCulture),
            ["added_num"] = acquisition.PostedToPresentbox ? "0" : acquisition.AwardAmount.ToString(CultureInfo.InvariantCulture),
            ["posted_num"] = acquisition.PostedToPresentbox ? acquisition.AwardAmount.ToString(CultureInfo.InvariantCulture) : "0",
            ["discarded_num"] = "0",
            ["is_skipped"] = "0",
            ["is_first_time"] = acquisition.IsFirstAcquisition ? "1" : "0",
            ["uq"] = uniqueId,
            ["original_uq"] = string.Empty,
            ["is_activated_now"] = "0",
            ["is_level_max"] = "0",
            ["is_hidden"] = "0",
            ["treasure_element_id"] = "0",
            ["assortment_group_id"] = "0",
            ["assortment_id"] = "0",
            ["gacha_prize_id"] = acquisition.SourcePrizeId.ToString(CultureInfo.InvariantCulture),
            ["sort_no"] = sortNo,
            ["is_stamp_card"] = "0"
        };
    }

    private JsonArray BuildNormalPrizeGroups(NormalGachaPoolRevision revision) =>
        new()
        {
            BuildNormalPrizeGroup(normalGachaPrizes.GetNormalTierWeights(), revision),
            BuildNormalPrizeGroup(normalGachaPrizes.GetGuaranteedTierWeights(), revision)
        };

    private JsonObject BuildNormalPrizeGroup(
        IReadOnlyList<NormalGachaTierWeight> tierWeights,
        NormalGachaPoolRevision revision)
    {
        var groupIds = tierWeights
            .Select(weight => weight.GachaBoxGroupId)
            .Distinct()
            .ToArray();
        if (groupIds.Length != 1)
        {
            throw new InvalidOperationException("A normal gacha prize projection mixed box groups.");
        }

        var groupWeight = tierWeights.Sum(weight => weight.LotWeight);
        var boxes = new JsonArray();
        foreach (var tierWeight in tierWeights)
        {
            var tierPrizes = revision.Prizes
                .Where(prize => prize.Tier == tierWeight.Tier)
                .ToArray();
            var prizeWeight = tierPrizes.Sum(prize => prize.LotWeight);
            if (prizeWeight <= 0)
            {
                throw new InvalidOperationException("A published normal gacha prize tier is empty.");
            }

            var projectedPrizes = new JsonArray();
            foreach (var prize in tierPrizes)
            {
                projectedPrizes.Add(new JsonObject
                {
                    ["id"] = prize.GachaPrizeId.ToString(CultureInfo.InvariantCulture),
                    ["percent"] = FormatPercent(
                        checked(tierWeight.LotWeight * prize.LotWeight),
                        checked(groupWeight * prizeWeight)),
                    ["any_type"] = prize.AnyType.ToString(CultureInfo.InvariantCulture),
                    ["any_id"] = prize.AnyId.ToString(CultureInfo.InvariantCulture),
                    ["any_num"] = prize.AnyNum.ToString(CultureInfo.InvariantCulture)
                });
            }

            boxes.Add(new JsonObject
            {
                ["id"] = tierWeight.GachaBoxId.ToString(CultureInfo.InvariantCulture),
                ["type"] = PrizeBoxType(tierWeight.Tier).ToString(CultureInfo.InvariantCulture),
                ["percent"] = FormatPercent(tierWeight.LotWeight, groupWeight),
                ["prizes"] = projectedPrizes
            });
        }

        return new JsonObject
        {
            ["gacha_box_group_id"] = groupIds[0].ToString(CultureInfo.InvariantCulture),
            ["boxes"] = boxes
        };
    }

    private static string FormatPercent(int weight, int totalWeight)
    {
        if (weight <= 0 || totalWeight <= 0 || weight > totalWeight)
        {
            throw new InvalidOperationException("Normal gacha percentage weights are invalid.");
        }

        // No original response capture survives. Four decimal places follow the
        // official Master attention text and are versioned as the local v1 wire rule.
        return (100m * weight / totalWeight).ToString("0.0000", CultureInfo.InvariantCulture);
    }

    private static int PrizeBoxType(NormalGachaPrizeTier tier) =>
        tier switch
        {
            NormalGachaPrizeTier.CharacterThreeStar or
            NormalGachaPrizeTier.CharacterTwoStar or
            NormalGachaPrizeTier.CharacterOneStar => 1,
            NormalGachaPrizeTier.EquipmentThreeStar or
            NormalGachaPrizeTier.EquipmentTwoStar or
            NormalGachaPrizeTier.EquipmentOneStar => 2,
            _ => throw new ArgumentOutOfRangeException(nameof(tier), tier, "Unknown normal gacha tier.")
        };

    private static JsonArray BuildPublishedCatalogue(bool includeNormal, IReadOnlyList<PublishedLaunchGacha> events,
        PlayerAssetBalances assets, int? retainedButtonId = null)
    {
        var result = includeNormal ? BuildNormalGachaCatalogue(assets, retainedButtonId) : new JsonArray();
        foreach (var entry in events)
            result.Add(new JsonObject
            {
                ["gacha_id"] = entry.Pool.PoolId.ToString(CultureInfo.InvariantCulture),
                ["buttons"] = BuildPublishedButtons(entry.Pool.PoolId, assets, retainedButtonId),
                ["override_period_end_time"] = ProtocolTime.Format(entry.ClientEndsAt)
            });
        return result;
    }

    private JsonArray BuildLaunchPrizeGroup(LaunchGachaPool pool)
    {
        var boxes = new JsonArray();
        foreach (var box in pool.Boxes)
        {
            var prizeWeight = box.Prizes.Sum(p => p.LotWeight);
            decimal boxPercent;
            if (pool.UsesNativeBoxWeights)
            {
                boxPercent = 100m * box.LotWeight / pool.Boxes.Sum(b => b.LotWeight);
            }
            else
            {
                var tierPercent = normalGachaPrizes.GetNormalTierWeights().Single(w => w.Tier == box.Tier).LotWeight;
                var tierBoxWeight = pool.Boxes.Where(b => b.Tier == box.Tier).Sum(b => b.LotWeight);
                boxPercent = (decimal)tierPercent * box.LotWeight / tierBoxWeight;
            }
            var prizes = new JsonArray();
            foreach (var prize in box.Prizes)
                prizes.Add(new JsonObject
                {
                    ["id"] = prize.GachaPrizeId.ToString(CultureInfo.InvariantCulture),
                    ["percent"] = (boxPercent * prize.LotWeight / prizeWeight).ToString("0.0000", CultureInfo.InvariantCulture),
                    ["any_type"] = prize.AnyType.ToString(CultureInfo.InvariantCulture),
                    ["any_id"] = prize.AnyId.ToString(CultureInfo.InvariantCulture),
                    ["any_num"] = prize.AnyNum.ToString(CultureInfo.InvariantCulture)
                });
            boxes.Add(new JsonObject
            {
                ["id"] = box.BoxId.ToString(CultureInfo.InvariantCulture),
                ["type"] = PrizeBoxType(box.Tier).ToString(CultureInfo.InvariantCulture),
                ["percent"] = boxPercent.ToString("0.0000", CultureInfo.InvariantCulture),
                ["prizes"] = prizes
            });
        }
        return new JsonArray(new JsonObject
        {
            ["gacha_box_group_id"] = pool.BoxGroupId.ToString(CultureInfo.InvariantCulture), ["boxes"] = boxes
        });
    }

    private static JsonArray BuildNormalGachaCatalogue(PlayerAssetBalances assets, int? retainedButtonId = null) =>
        new()
        {
            new JsonObject
            {
                ["gacha_id"] = NormalGachaAlphaPolicy.PoolId.ToString(CultureInfo.InvariantCulture),
                ["buttons"] = BuildPublishedButtons(NormalGachaAlphaPolicy.PoolId, assets, retainedButtonId),
                ["override_period_end_time"] = null
            }
        };

    private static JsonArray BuildPublishedButtons(int poolId, PlayerAssetBalances assets, int? retainedButtonId)
    {
        var (single, ten) = NormalGachaAlphaPolicy.GetUniversalTicketButtonIds(poolId);
        // Native CreateActivePageData indexes fixed button lists by wire-array
        // position. Keep the existing two entries, selecting tickets per draw
        // size. The result retains the charged button for safe repeat draws.
        var singleId = Select(single, poolId * 100 + 1);
        var tenId = Select(ten, poolId * 100 + 2);
        return new JsonArray(BuildNormalButton(singleId == single ? 2 : 1, singleId, assets),
            BuildNormalButton(tenId == ten ? 3 : 2, tenId, assets));

        int Select(int ticket, int jewel)
        {
            if (retainedButtonId == ticket || retainedButtonId == jewel) return retainedButtonId.Value;
            return NormalGachaAlphaPolicy.GetButton(ticket).CanAfford(assets) ? ticket : jewel;
        }
    }

    private static JsonObject BuildNormalButton(int slot, int buttonId, PlayerAssetBalances assets) =>
        new()
        {
            ["slot"] = slot.ToString(CultureInfo.InvariantCulture),
            ["id"] = buttonId.ToString(CultureInfo.InvariantCulture),
            // Native jewel buttons rely on this flag for the shortage dialog;
            // user_have_prices alone does not prevent result-screen repeat draws.
            ["is_playable"] = NormalGachaAlphaPolicy.GetButton(buttonId).CanAfford(assets) ? "1" : "0",
            ["is_reached_limit"] = "0",
            ["is_overflow_alert"] = "0"
        };

    private static JsonArray BuildNormalUserHavePrices(PlayerAssetBalances assets) =>
        new()
        {
            new JsonObject
            {
                // Master buttons price ordinary jewels as aggregate type 1000.
                // The local ledger debits the free-jewel component 1002/0.
                ["any_type"] = "1000",
                ["any_id"] = "0",
                ["any_num"] = assets.FreeCoin.ToString(CultureInfo.InvariantCulture)
            },
            new JsonObject
            {
                ["any_type"] = "2201",
                ["any_id"] = NormalGachaAlphaPolicy.UniversalTicketItemId.ToString(CultureInfo.InvariantCulture),
                ["any_num"] = assets.Items.Where(item => item.ItemId == NormalGachaAlphaPolicy.UniversalTicketItemId)
                    .Sum(item => item.Amount).ToString(CultureInfo.InvariantCulture)
            }
        };

    private JsonObject BuildPlayBody(
        TutorialGachaRewardCompletion completion,
        bool includePrizes)
    {
        var player = completion.Player
            ?? throw new InvalidOperationException("Authorized tutorial completion has no player.");
        return new JsonObject
        {
            ["prizes"] = includePrizes
                ? BuildTutorialPrizes()
                : new JsonArray(),
            // Returning a catalogue here makes the tutorial result consumer
            // start the forced draw a second time. Home exposes its exhausted
            // catalogue through a later /gacha/top request.
            ["gachas"] = new JsonArray(),
            ["user_have_prices"] = new JsonArray(),
            ["user_gacha_stamp_card"] = null,
            ["user_status"] = PlayerProtocolProjection.BuildUserStatus(
                player,
                CompatibilityNow,
                playerRank: options.Value.CompatibilityPlayerRank),
            ["user_tutorial"] = PlayerProtocolProjection.BuildUserTutorial(player)
        };
    }

    private static JsonArray BuildGachaCatalogue(bool played)
    {
        return new JsonArray
        {
            new JsonObject
            {
                ["gacha_id"] = "40001",
                ["buttons"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["slot"] = "1",
                        ["id"] = TutorialGachaButtonId.ToString(),
                        ["is_playable"] = played ? "0" : "1",
                        ["is_reached_limit"] = played ? "1" : "0",
                        ["is_overflow_alert"] = "0"
                    }
                },
                ["override_period_end_time"] = null
            }
        };
    }

    private static JsonArray BuildUserHavePrices(bool played)
    {
        var prices = new JsonArray();
        if (!played)
        {
            prices.Add(
                new JsonObject
                {
                    ["any_type"] = "2201",
                    ["any_id"] = "5000003",
                    ["any_num"] = "1"
                });
        }

        return prices;
    }

    private static JsonArray BuildTutorialPrizes()
    {
        var prizes = new JsonArray();
        for (var index = 0; index < TutorialPrizes.Length; index++)
        {
            var prize = TutorialPrizes[index];
            var sortNo = (index + 1).ToString();
            prizes.Add(
                new JsonObject
                {
                    ["is_exchanged_to_item"] = "0",
                    ["is_exchanged_from_unit"] = "0",
                    ["any_type"] = prize.AnyType,
                    ["any_id"] = prize.AnyId,
                    ["any_num"] = "1",
                    ["added_num"] = "1",
                    ["posted_num"] = "0",
                    ["discarded_num"] = "0",
                    ["is_skipped"] = "0",
                    ["is_first_time"] = "1",
                    ["uq"] = sortNo,
                    ["original_uq"] = string.Empty,
                    ["is_activated_now"] = "0",
                    ["is_level_max"] = "0",
                    ["is_hidden"] = "0",
                    ["treasure_element_id"] = "0",
                    ["assortment_group_id"] = "0",
                    ["assortment_id"] = "0",
                    ["gacha_prize_id"] = prize.GachaPrizeId,
                    ["sort_no"] = sortNo,
                    ["is_stamp_card"] = "0"
                });
        }

        return prizes;
    }

    private static PlayerRecord RequireSessionPlayer(ProtocolRequest request)
    {
        if (request.Player is null || string.IsNullOrEmpty(request.Header.SessionId))
        {
            throw new ProtocolException("unauthorized", "A valid login session is required.");
        }

        return request.Player;
    }

    private static int RequireInt32(JsonObject body, string name)
    {
        if (TryReadInt32(body[name], out var result))
        {
            return result;
        }

        throw new ProtocolException(
            "invalid_gacha_button_id",
            $"The request body must include integer '{name}'.");
    }

    private static bool TryReadInt32(JsonNode? node, out int result)
    {
        if (node is JsonValue value && value.TryGetValue<int>(out result))
        {
            return true;
        }

        result = default;
        return false;
    }

    private sealed record TutorialPrize(
        string GachaPrizeId,
        string AnyType,
        string AnyId);
}
