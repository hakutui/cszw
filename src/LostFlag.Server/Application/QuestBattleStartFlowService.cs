using System.Globalization;
using System.Text.Json.Nodes;
using LostFlag.Server.Configuration;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Microsoft.Extensions.Options;

namespace LostFlag.Server.Application;

/// <summary>
/// Strict, opt-in bridge for recovered battle-start requests. Settlement-enabled
/// stages persist a frozen ticket; unsupported diagnostic stages keep using the
/// in-memory capture ticket without changing player progress.
/// </summary>
internal sealed class QuestBattleStartFlowService(
    IPlayerStore playerStore,
    IPlayerUnitSkillReader unitSkillReader,
    IPlayerEquipmentReader equipmentReader,
    IPlayerEquipmentWarehouseStore warehouseStore,
    EquipmentCatalogService equipmentCatalog,
    AlphaPlayableUnitCatalog unitCatalog,
    QuestCaptureFlowService captureFlow,
    QuestCaptureArtifactWriter artifactWriter,
    ActiveBattleTicketStore ticketStore,
    IBattleSettlementStore settlementStore,
    IStageMissionProgressReader stageMissionProgressReader,
    EventStageBattlePolicy eventStageBattlePolicy,
    IOptions<QuestOptions> optionsAccessor,
    StoryExhibitionBattlePolicy storyExhibitionBattlePolicy,
    IStoryExhibitionBattleStore storyExhibitionBattleStore,
    BattleSessionOperationLock battleSessionOperationLock,
    ContentReleaseRequestSnapshotAccessor contentReleaseSnapshots,
    MainlineStageLedgerCatalog mainlineStageLedger,
    OrdinaryBattleDropRollService ordinaryDropRollService,
    EventBattleDropRollService eventDropRollService,
    ILogger<QuestBattleStartFlowService> logger,
    RescueFlowService? rescueFlow = null)
{
    private const int MaxDeckPositions = 9;
    private const int MaxNativeEquipmentSlots = 4;
    private static readonly IReadOnlySet<string> RequiredTopLevelKeys =
        new HashSet<string>(StringComparer.Ordinal)
        {
            "user_id",
            "uuid",
            "stage_id",
            "deck",
            "prologue_unit_id"
        };
    private static readonly IReadOnlySet<string> RequiredDeckKeys =
        new HashSet<string>(StringComparer.Ordinal)
        {
            "pos",
            "unit_id",
            "equipments",
            "mercenary"
        };
    private static readonly IReadOnlySet<string> RequiredEquipmentKeys =
        new HashSet<string>(StringComparer.Ordinal)
        {
            "slot",
            "auth_id"
        };

    private readonly QuestOptions options = optionsAccessor.Value;

    public async Task<FlowResponse> StartAsync(
        ProtocolRequest request,
        CancellationToken cancellationToken)
    {
        if (!options.EnableBattleStartBridge)
        {
            return await captureFlow.CaptureBattleStartAsync(request, cancellationToken);
        }

        var authorizedPlayer = await RequireCurrentSessionAsync(request, cancellationToken);
        return await battleSessionOperationLock.RunAsync(
            authorizedPlayer.UserId,
            request.Header.SessionId,
            async lockedCancellationToken =>
            {
                var requestFingerprint = JsonSemanticFingerprint.Compute(request.Body);
                var replay = await TryReplayOrRejectExistingTicketAsync(
                    request,
                    authorizedPlayer,
                    requestFingerprint,
                    lockedCancellationToken);
                if (replay is not null)
                {
                    return replay;
                }

                var validated = await ValidateCapturedRequestAsync(
                    request.Body,
                    authorizedPlayer,
                    lockedCancellationToken);
                return await StartLockedAsync(
                    request,
                    authorizedPlayer,
                    validated,
                    requestFingerprint,
                    lockedCancellationToken);
            },
            cancellationToken);
    }

    private async Task<FlowResponse> StartLockedAsync(
        ProtocolRequest request,
        PlayerRecord authorizedPlayer,
        ValidatedBattleStart validated,
        string requestFingerprint,
        CancellationToken cancellationToken)
    {
        if (validated.StoryExhibitionBattle is not null)
        {
            if (ticketStore.TryGet(
                    authorizedPlayer.UserId,
                    request.Header.SessionId,
                    DateTimeOffset.UtcNow,
                    out var diagnosticTicket) &&
                diagnosticTicket?.IsCompleted == false)
            {
                throw BattleAlreadyActive();
            }

            if (options.EnableBattleSettlement)
            {
                var persistentTicket = await settlementStore.GetTicketAsync(
                    authorizedPlayer.UserId,
                    request.Header.SessionId,
                    DateTimeOffset.UtcNow,
                    cancellationToken);
                if (persistentTicket?.IsCompleted == false)
                {
                    throw BattleAlreadyActive();
                }
            }
        }
        else
        {
            var storyExhibitionAttempt = await storyExhibitionBattleStore.GetCurrentAsync(
                authorizedPlayer.UserId,
                request.Header.SessionId,
                DateTimeOffset.UtcNow,
                cancellationToken);
            if (storyExhibitionAttempt?.CurrentAttempt.State == StoryExhibitionBattleState.Pending)
            {
                throw BattleAlreadyActive();
            }
        }

        // Do not reserve the session when forensic persistence fails or the
        // request is cancelled before a success response can be produced.
        await artifactWriter.WriteAsync(
            "battle_start",
            request.RequestPath,
            request.DecryptedBody,
            authorizedPlayer.UserId,
            cancellationToken);

        var startedAtUtc = DateTimeOffset.UtcNow;
        BattleStageCombatSnapshot? combatSnapshot = null;
        EventBattleCombatSnapshot? eventCombatSnapshot = null;
        if (validated.StoryExhibitionBattle is not null)
        {
            _ = await storyExhibitionBattleStore.StartAsync(
                authorizedPlayer.UserId,
                validated.StoryExhibitionBattle.Episode.EpisodeId,
                validated.StoryExhibitionBattle.ExhibitionStage.ExhibitionStageId,
                request.Header.SessionId,
                validated.Deck
                    .Select(position => new StoryExhibitionDeckPosition(
                        position.Position,
                        position.UnitId))
                    .ToArray(),
                requestFingerprint,
                startedAtUtc,
                cancellationToken);
        }
        else if (options.EnableBattleSettlement &&
            (validated.StageId == QuestOptions.FirstNormalStageId ||
             options.IsSecondNormalSettlementEnabled(validated.StageId) ||
             IsContentReleasedMainlineStage(validated.StageId) ||
             validated.EventStage is not null))
        {
            var contentReleaseRevisionId = RequirePublishedBattleRevision(validated.StageId);
            combatSnapshot = BattleStageCombatSnapshotPolicy.ResolveMainline(
                validated.StageId,
                mainlineStageLedger);
            eventCombatSnapshot = validated.EventStage is null
                ? null
                : EventBattleCombatSnapshotPolicy.Resolve(validated.EventStage);
            var publishedGrowthRevision = contentReleaseSnapshots.Current?.Revision?.Snapshot
                .PlayerGrowthRevision;
            var growthRevision = string.Equals(
                publishedGrowthRevision,
                BattleGrowthCatalog.RevisionId,
                StringComparison.Ordinal)
                ? publishedGrowthRevision
                : null;
            var staminaCost = validated.EventStage?.Stage.Cost ??
                BattleSettlementStagePolicy.GetNormalStaminaCost(
                    validated.StageId,
                    (await stageMissionProgressReader.GetStageProgressAsync(
                        authorizedPlayer.UserId,
                        validated.StageId,
                        cancellationToken))?.IsCleared == true,
                    mainlineStageLedger);
            Func<OrdinaryBattleDropSnapshot>? dropSnapshotFactory = null;
            Func<IReadOnlyList<BattleDeckPositionSnapshot>, OrdinaryBattleDropSnapshot>? frozenDropFactory =
                validated.EventStage is not null && eventDropRollService.CanRoll(validated.StageId)
                    ? frozenDeck => eventDropRollService.Roll(validated.StageId, frozenDeck,
                        eventCombatSnapshot?.ActivityStartsAtUtc, eventCombatSnapshot?.ActivityEndsAtUtc, startedAtUtc)
                    : validated.EventStage is null && MainlineReleaseCatalog.IsManagedStage(validated.StageId) &&
                      ordinaryDropRollService.CanRoll(validated.StageId)
                        ? frozenDeck => ordinaryDropRollService.Roll(validated.StageId, frozenDeck)
                        : null;
            var ticketResult = await settlementStore.StartAsync(
                authorizedPlayer.UserId,
                request.Header.SessionId,
                validated.StageId,
                validated.Deck,
                requestFingerprint,
                startedAtUtc,
                cancellationToken,
                options.EnableSameSessionBattleRepeat,
                staminaCost,
                contentReleaseRevisionId,
                growthRevision,
                authorizedPlayer,
                combatSnapshot,
                dropSnapshotFactory,
                eventCombatSnapshot: eventCombatSnapshot,
                frozenDeckDropSnapshotFactory: frozenDropFactory);
            if (ticketResult.Status == PersistentBattleTicketStartStatus.AlreadyActive)
            {
                throw new ProtocolException(
                    "battle_already_active",
                    "A different battle request is already active for this session.");
            }

            if (ticketResult.Status == PersistentBattleTicketStartStatus.AlreadyCompleted)
            {
                throw BattleAlreadyFinished();
            }

            if (ticketResult.Status == PersistentBattleTicketStartStatus.InsufficientStamina)
            {
                throw new ProtocolException(
                    "battle_insufficient_stamina",
                    "This battle requires sufficient available stamina.");
            }

            if (ticketResult.Status == PersistentBattleTicketStartStatus.UnitStateUnavailable)
            {
                throw new ProtocolException(
                    "battle_start_unit_state_unavailable",
                    "角色或支援状态已发生变化，请重新进入编队选择后再试。");
            }

            if (ticketResult.Status == PersistentBattleTicketStartStatus.EquipmentUnavailable)
            {
                throw new ProtocolException(
                    "battle_start_equipment_unavailable",
                    "所选装备已不存在或状态发生变化，请重新编队后再试。");
            }

            if (ticketResult.Status == PersistentBattleTicketStartStatus.EquipmentInWarehouse)
            {
                throw new ProtocolException(
                    "battle_start_equipment_in_warehouse",
                    "仓库中的装备不能用于战斗，请先取出后重新编队。");
            }

        }
        else
        {
            var ticketResult = ticketStore.Start(
                authorizedPlayer.UserId,
                request.Header.SessionId,
                validated.StageId,
                validated.Deck,
                requestFingerprint,
                startedAtUtc);
            if (ticketResult == ActiveBattleTicketStartResult.AlreadyActive)
            {
                throw new ProtocolException(
                    "battle_already_active",
                    "A different battle request is already active for this session.");
            }

            if (ticketResult == ActiveBattleTicketStartResult.AlreadyCompleted)
            {
                throw BattleAlreadyFinished();
            }
        }

        return BuildStartResponse(
            authorizedPlayer,
            validated.AllyPrologue,
            combatSnapshot is null
                ? validated.EnemyPrologue
                : ResolveEnemyPrologue(combatSnapshot));
    }

    private async Task<FlowResponse?> TryReplayOrRejectExistingTicketAsync(
        ProtocolRequest request,
        PlayerRecord authorizedPlayer,
        string requestFingerprint,
        CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        if (ticketStore.TryGet(
                authorizedPlayer.UserId,
                request.Header.SessionId,
                now,
                out var diagnosticTicket) &&
            diagnosticTicket is not null)
        {
            if (diagnosticTicket.IsCompleted)
            {
                throw BattleAlreadyFinished();
            }

            if (!string.Equals(
                    diagnosticTicket.RequestFingerprint,
                    requestFingerprint,
                    StringComparison.Ordinal))
            {
                throw BattleAlreadyActive();
            }

            return BuildReplayResponse(
                request.Body,
                authorizedPlayer,
                diagnosticTicket.StageId,
                diagnosticTicket.Deck,
                combatSnapshot: null);
        }

        if (!options.EnableBattleSettlement)
        {
            return null;
        }

        var persistentTicket = await settlementStore.GetTicketAsync(
            authorizedPlayer.UserId,
            request.Header.SessionId,
            now,
            cancellationToken);
        if (persistentTicket is null)
        {
            return null;
        }

        if (persistentTicket.IsCompleted)
        {
            if (!options.EnableSameSessionBattleRepeat)
            {
                throw BattleAlreadyFinished();
            }

            return null;
        }

        if (!string.Equals(
                persistentTicket.RequestFingerprint,
                requestFingerprint,
                StringComparison.Ordinal))
        {
            throw BattleAlreadyActive();
        }

        return BuildReplayResponse(
            request.Body,
            authorizedPlayer,
            persistentTicket.StageId,
            persistentTicket.Deck,
            persistentTicket.CombatSnapshot);
    }

    private FlowResponse BuildReplayResponse(
        JsonObject body,
        PlayerRecord authorizedPlayer,
        int stageId,
        IReadOnlyList<BattleDeckPositionSnapshot> frozenDeck,
        BattleStageCombatSnapshot? combatSnapshot)
    {
        var prologueUnitId = RequireInt(
            body,
            "prologue_unit_id",
            "invalid_battle_start_body");
        var position = frozenDeck.SingleOrDefault(entry => entry.UnitId == prologueUnitId)
            ?? throw new ProtocolException(
                "invalid_battle_start_prologue_unit",
                "prologue_unit_id must identify a unit in the submitted deck.");
        var replayedPrologue = unitCatalog.TryGetBattleOpeningPerformanceId(
            prologueUnitId,
            out var performanceId)
            ? new BattleStartPrologueSnapshot(position.Position, prologueUnitId, performanceId)
            : ResolveFallbackPrologue53(frozenDeck);

        return BuildStartResponse(
            authorizedPlayer,
            replayedPrologue,
            combatSnapshot is null
                ? ResolveEnemyPrologue(stageId)
                : ResolveEnemyPrologue(combatSnapshot));
    }

    private BattleStartPrologueSnapshot ResolveFallbackPrologue53(
        IReadOnlyList<BattleDeckPositionSnapshot> deck)
    {
        foreach (var position in deck.OrderBy(entry => entry.Position).ThenBy(entry => entry.UnitId))
        {
            if (unitCatalog.TryGetBattleOpeningPerformanceId(position.UnitId, out var performanceId))
            {
                return new BattleStartPrologueSnapshot(position.Position, position.UnitId, performanceId);
            }
        }

        throw new ProtocolException(
            "unsupported_battle_start_prologue",
            "The submitted deck has no supported battle opening performance.");
    }

    private static FlowResponse BuildStartResponse(
        PlayerRecord authorizedPlayer,
        BattleStartPrologueSnapshot allyPrologue,
        BattleStartPrologueSnapshot? enemyPrologue)
    {
        var prologues = new JsonObject
        {
            ["enemy"] = enemyPrologue is null ? null : BuildPrologueObject(enemyPrologue),
            ["ally"] = BuildPrologueObject(allyPrologue)
        };
        return new FlowResponse(
            new JsonObject { ["prologues"] = prologues },
            authorizedPlayer);
    }

    private static JsonObject BuildPrologueObject(BattleStartPrologueSnapshot prologue) =>
        new()
        {
            ["pos"] = prologue.Position.ToString(CultureInfo.InvariantCulture),
            ["unit_id"] = prologue.UnitId.ToString(CultureInfo.InvariantCulture),
            ["prologue_performance_id"] = prologue.PerformanceId.ToString(
                CultureInfo.InvariantCulture)
        };

    private static BattleStartPrologueSnapshot? ResolveEnemyPrologue(int stageId) =>
        RecoveredBattlePrologueCatalog.TryGetEnemyPerformance(
            stageId,
            out var position,
            out var unitId,
            out var performanceId)
            ? new BattleStartPrologueSnapshot(position, unitId, performanceId)
            : null;

    private static BattleStartPrologueSnapshot? ResolveEnemyPrologue(
        BattleStageCombatSnapshot snapshot) =>
        snapshot.EnemyOpening is
        {
            Status: BattleStageCombatSnapshotPolicy.ResolvedOpeningStatus,
            PerformanceId: int performanceId
        } opening
            ? new BattleStartPrologueSnapshot(
                opening.Position,
                opening.UnitId,
                performanceId)
            : null;

    private Guid? RequirePublishedBattleRevision(int stageId)
    {
        var snapshot = contentReleaseSnapshots.Current;
        var release = snapshot?.Revision;
        if (snapshot?.RequiresPublishedRelease == true && release is null)
        {
            throw new ProtocolException(
                "content_release_reward_unavailable",
                "奖励内容版本暂不可用，请稍后重试。");
        }

        if (release is not null && !RewardReleaseCatalog.IsCurrent(
                release.Snapshot.RewardRevision))
        {
            throw new ProtocolException(
                "content_release_reward_unavailable",
                "奖励内容版本暂不可用，请稍后重试。");
        }

        if (MainlineReleaseCatalog.IsManagedStage(stageId) &&
            stageId != QuestOptions.FirstNormalStageId &&
            !MainlineReleaseCatalog.PublishesStage(
                release?.Snapshot.MainlineRevision,
                stageId) &&
            !options.IsSecondNormalSettlementEnabled(stageId))
        {
            throw new ProtocolException(
                "content_release_mainline_unavailable",
                "主线关卡版本暂不可用，请稍后重试。");
        }

        return release?.RevisionId;
    }

    private bool IsContentReleasedMainlineStage(int stageId) =>
        MainlineReleaseCatalog.PublishesStage(
            contentReleaseSnapshots.Current?.Revision?.Snapshot.MainlineRevision,
            stageId);

    private async Task<PlayerRecord> RequireCurrentSessionAsync(
        ProtocolRequest request,
        CancellationToken cancellationToken)
    {
        if (request.Player is null ||
            string.IsNullOrWhiteSpace(request.Header.SessionId) ||
            !long.TryParse(request.Header.UserId, out var headerUserId))
        {
            throw new ProtocolException(
                "unauthorized",
                "A valid login session is required for battle start.");
        }

        var authorizedPlayer = await playerStore.GetAuthorizedAsync(
            headerUserId,
            request.Header.AccessToken,
            request.Header.SessionId,
            requireSessionId: true,
            cancellationToken);
        return authorizedPlayer ?? throw new ProtocolException(
            "unauthorized",
            "The battle request session is not valid.");
    }

    private async Task<ValidatedBattleStart> ValidateCapturedRequestAsync(
        JsonObject body,
        PlayerRecord authorizedPlayer,
        CancellationToken cancellationToken)
    {
        RequireExactKeys(body, body.ContainsKey("rescue_info") ? new HashSet<string>(RequiredTopLevelKeys, StringComparer.Ordinal) { "rescue_info" } : RequiredTopLevelKeys, "invalid_battle_start_body");

        var bodyUserId = RequireInt(body, "user_id", "invalid_battle_start_body");
        var bodyUuid = RequireString(body, "uuid", "invalid_battle_start_body");
        if (bodyUserId != authorizedPlayer.UserId ||
            !string.Equals(bodyUuid, authorizedPlayer.DeviceUuid, StringComparison.Ordinal))
        {
            throw new ProtocolException(
                "invalid_battle_start_identity",
                "Battle start body identity must match the authorized player.");
        }

        var stageId = RequireInt(body, "stage_id", "invalid_battle_start_body");
        var activeEventStage = await eventStageBattlePolicy.ResolveActivePublishedStageAsync(
            stageId,
            cancellationToken);
        var activeStoryExhibitionBattle =
            await storyExhibitionBattlePolicy.ResolveActivePublishedStageAsync(
                stageId,
                cancellationToken);
        if (!options.IsStagePublished(stageId) &&
            !options.IsStageCapturePublished(stageId) &&
            !options.IsSecondNormalPracticePublished(stageId) &&
            !IsContentReleasedMainlineStage(stageId) &&
            activeEventStage is null &&
            activeStoryExhibitionBattle is null)
        {
            throw new ProtocolException(
                "invalid_battle_start_stage",
                "This diagnostic battle start supports only an explicitly published local stage.");
        }

        if (authorizedPlayer.IntroductionCheckpoint < TutorialProgression.CompatibilityInitialCheckpoint)
        {
            if (activeEventStage is not null || activeStoryExhibitionBattle is not null)
            {
                logger.LogWarning(
                    "Battle start rejected user={UserId} stage={StageId} code={Code} reason={Reason}",
                    authorizedPlayer.UserId,
                    stageId,
                    "battle_start_stage_locked",
                    "tutorial_checkpoint");
                throw new ProtocolException(
                    "battle_start_stage_locked",
                    "The event stage requires tutorial checkpoint 20 or later.");
            }

            logger.LogWarning(
                "Battle start rejected user={UserId} stage={StageId} code={Code} reason={Reason}",
                authorizedPlayer.UserId,
                stageId,
                "battle_start_tutorial_incomplete",
                "tutorial_checkpoint");
            throw new ProtocolException(
                "battle_start_tutorial_incomplete",
                "The first normal stage requires tutorial checkpoint 20 or later.");
        }

        if (activeEventStage is not null &&
            !await eventStageBattlePolicy.IsUnlockedAsync(
                authorizedPlayer.UserId,
                activeEventStage,
                cancellationToken))
        {
            logger.LogWarning(
                "Battle start rejected user={UserId} stage={StageId} code={Code} reason={Reason}",
                authorizedPlayer.UserId,
                stageId,
                "battle_start_stage_locked",
                "event_prerequisite");
            throw new ProtocolException(
                "battle_start_stage_locked",
                "The event stage prerequisites have not been met.");
        }

        if (activeStoryExhibitionBattle is not null &&
            !await storyExhibitionBattlePolicy.IsUnlockedAsync(
                authorizedPlayer.UserId,
                activeStoryExhibitionBattle,
                cancellationToken))
        {
            logger.LogWarning(
                "Battle start rejected user={UserId} stage={StageId} code={Code} reason={Reason}",
                authorizedPlayer.UserId,
                stageId,
                "battle_start_stage_locked",
                "story_exhibition_prerequisite");
            throw new ProtocolException(
                "battle_start_stage_locked",
                "The story exhibition battle requires its preceding event episode to be completed.");
        }

        if (MainlineReleaseCatalog.TryGetPrerequisiteStageId(
                stageId,
                out var prerequisiteStageId))
        {
            var prerequisite = await stageMissionProgressReader.GetStageProgressAsync(
                authorizedPlayer.UserId,
                prerequisiteStageId,
                cancellationToken);
            if (prerequisite?.IsCleared != true)
            {
                logger.LogWarning(
                    "Battle start rejected user={UserId} stage={StageId} code={Code} reason={Reason} prerequisite={PrerequisiteStageId}",
                    authorizedPlayer.UserId,
                    stageId,
                    "battle_start_stage_locked",
                    "mainline_prerequisite",
                    prerequisiteStageId);
                throw new ProtocolException(
                    "battle_start_stage_locked",
                    "The preceding normal stage must be cleared first.");
            }
        }

        var ownedEquipments = activeStoryExhibitionBattle is null
            ? (await equipmentReader.GetEquipmentsAsync(
                    authorizedPlayer.UserId,
                    cancellationToken))
                .ToDictionary(equipment => equipment.AuthId)
            : new Dictionary<int, PlayerEquipmentRecord>();
        var warehouseAuthIds = activeStoryExhibitionBattle is null
            ? (await warehouseStore.GetWarehouseEquipmentsAsync(
                    authorizedPlayer.UserId,
                    PlayerEquipmentWarehousePolicy.DefaultWarehouseId,
                    cancellationToken))
                .Select(equipment => equipment.AuthId)
                .ToHashSet()
            : new HashSet<int>();
        var unitSkillOverrides = activeStoryExhibitionBattle is null
            ? await unitSkillReader.GetUnitSkillsAsync(
                authorizedPlayer.UserId,
                cancellationToken)
            : [];
        var deck = ValidateDeck(
            body["deck"],
            authorizedPlayer,
            unitSkillOverrides,
            ownedEquipments,
            warehouseAuthIds,
            equipmentCatalog,
            unitCatalog,
            requireOwnedUnits: activeStoryExhibitionBattle is null,
            allowMercenary: activeStoryExhibitionBattle is null && options.EnableBattleSettlement &&
                settlementStore.ProviderName == "Postgres" &&
                (stageId == QuestOptions.FirstNormalStageId || options.IsSecondNormalSettlementEnabled(stageId) ||
                 IsContentReleasedMainlineStage(stageId) || activeEventStage is not null));
        if (body["rescue_info"] is not null)
        {
            if (!options.EnableBattleSettlement || settlementStore.ProviderName != "Postgres" || rescueFlow is null)
                throw new ProtocolException("rescue_requester_storage_unavailable", "请求者代行战斗需要持久化结算。");
            var rescue = await rescueFlow.ValidateRequesterStartAsync(authorizedPlayer.UserId, stageId, body, cancellationToken);
            if (rescue is not null) deck = deck.Select((position, index) => index == 0 ? position with { RescueCompletion = rescue } : position).ToArray();
        }
        if (activeStoryExhibitionBattle is not null &&
            !StoryExhibitionBattlePolicy.HasFixedRoster(
                activeStoryExhibitionBattle,
                deck.Select(position => new StoryExhibitionDeckPosition(
                        position.Position,
                        position.UnitId))
                    .ToArray()))
        {
            throw new ProtocolException(
                "invalid_battle_start_deck",
                "The story exhibition battle requires its recovered fixed roster.");
        }
        var prologueUnitId = RequireInt(body, "prologue_unit_id", "invalid_battle_start_body");
        var prologuePosition = deck.SingleOrDefault(position => position.UnitId == prologueUnitId);
        if (prologuePosition is null)
        {
            throw new ProtocolException(
                "invalid_battle_start_prologue_unit",
                "prologue_unit_id must identify a unit in the submitted deck.");
        }

        BattleStartPrologueSnapshot prologue;
        if (activeStoryExhibitionBattle is not null)
        {
            prologue = new BattleStartPrologueSnapshot(
                activeStoryExhibitionBattle.ExhibitionStage.ProloguePosition,
                activeStoryExhibitionBattle.ExhibitionStage.PrologueUnitId,
                activeStoryExhibitionBattle.ExhibitionStage.ProloguePerformanceId);
        }
        else
        {
            // Preserve the existing fallback for recovered units. Development
            // candidates have explicit Master rows and must keep their real
            // ally position: UpdateDirectPrologue dereferences that SetInfo.
            prologue = unitCatalog.TryGetBattleOpeningPerformanceId(
                prologueUnitId,
                out var prologuePerformanceId)
                ? new BattleStartPrologueSnapshot(
                    prologuePosition.Position,
                    prologueUnitId,
                    prologuePerformanceId)
                : ResolveFallbackPrologue53(deck);
        }

        return new ValidatedBattleStart(
            stageId,
            deck,
            activeEventStage,
            activeStoryExhibitionBattle,
            prologue,
            ResolveEnemyPrologue(stageId));
    }

    private static IReadOnlyList<BattleDeckPositionSnapshot> ValidateDeck(
        JsonNode? node,
        PlayerRecord authorizedPlayer,
        IReadOnlyList<PlayerUnitSkillRecord> unitSkillOverrides,
        IReadOnlyDictionary<int, PlayerEquipmentRecord> ownedEquipments,
        IReadOnlySet<int> warehouseAuthIds,
        EquipmentCatalogService equipmentCatalog,
        AlphaPlayableUnitCatalog unitCatalog,
        bool requireOwnedUnits,
        bool allowMercenary)
    {
        if (node is not JsonArray deck || deck.Count is 0 or > MaxDeckPositions)
        {
            throw new ProtocolException(
                "invalid_battle_start_deck",
                "Battle start deck must contain from one through nine positions.");
        }

        var ownedUnits = authorizedPlayer.Units.ToDictionary(unit => unit.UnitId);
        var positions = new HashSet<int>();
        var unitIds = new HashSet<int>();
        var equipmentAuthIds = new HashSet<int>();
        var snapshot = new List<BattleDeckPositionSnapshot>(deck.Count);
        var mercenaryCount = 0;
        // Guest identity is resolved under owner locks before the ticket is accepted.
        // The final frozen-deck validation below the storage boundary is authoritative.
        var participants = deck.OfType<JsonObject>().Select(position => position["mercenary"] is null
            ? RequireInt(position, "unit_id", "invalid_battle_start_deck")
            : MercenaryBattleSelectionParser.Parse(position, authorizedPlayer.UserId).UnitId).ToArray();
        foreach (var nodeValue in deck)
        {
            if (nodeValue is not JsonObject position)
            {
                throw new ProtocolException(
                    "invalid_battle_start_deck",
                    "Every battle start deck entry must be an object.");
            }

            RequireExactKeys(position, RequiredDeckKeys, "invalid_battle_start_deck");
            var pos = RequireInt(position, "pos", "invalid_battle_start_deck");
            var unitId = RequireInt(position, "unit_id", "invalid_battle_start_deck");
            if (pos is < 1 or > MaxDeckPositions || !positions.Add(pos))
            {
                throw new ProtocolException(
                    "invalid_battle_start_deck",
                    "Battle start deck positions must be unique integers from 1 through 9.");
            }

            // Native guest uses outer unit_id=0/equipments=[]; parse before owned-unit/gear rules.
            if (position["mercenary"] is not null)
            {
                if (!allowMercenary || ++mercenaryCount > 1)
                    throw new ProtocolException("unsupported_battle_start_mercenary", "此战斗模式或编队不支持所选支援。");
                var selected = MercenaryBattleSelectionParser.Parse(position, authorizedPlayer.UserId);
                if (!unitIds.Add(selected.UnitId) || !unitCatalog.TryGetUnit(selected.UnitId, out _))
                    throw new ProtocolException("invalid_battle_start_mercenary", "支援角色重复或不可用，请重新选择。");
                snapshot.Add(new BattleDeckPositionSnapshot(selected.Position, selected.UnitId)
                {
                    Mercenary = new(selected.OwnerUserId, selected.MercenaryId, selected.AuthId,
                        PostgresMercenaryBorrowSnapshotLoader.Revision)
                });
                continue;
            }

            if (unitId <= 0 || !unitIds.Add(unitId))
            {
                throw new ProtocolException(
                    "invalid_battle_start_deck",
                    "Battle start deck unit IDs must be unique positive integers.");
            }

            if (requireOwnedUnits && !ownedUnits.ContainsKey(unitId))
            {
                throw new ProtocolException(
                    "battle_start_unit_not_owned",
                    "Every battle start deck unit must be owned by the authorized player.");
            }

            var equipments = ValidateEquipments(
                position["equipments"],
                ownedUnits.GetValueOrDefault(unitId),
                ownedEquipments,
                warehouseAuthIds,
                equipmentAuthIds,
                equipmentCatalog,
                unitCatalog,
                requireOwnedUnits, BattleStartMechanismPolicy.ReceivesPotential(unitId, participants, unitCatalog));
            var ownedUnit = ownedUnits.GetValueOrDefault(unitId);
            snapshot.Add(
                new BattleDeckPositionSnapshot(pos, unitId)
                {
                    UnitState = ownedUnit is null
                        ? null
                        : BuildUnitStateSnapshot(ownedUnit, unitSkillOverrides),
                    Equipments = equipments
                });
        }

        return snapshot.OrderBy(position => position.Position).ToArray();
    }

    private static BattleUnitStateSnapshot BuildUnitStateSnapshot(
        PlayerUnitRecord unit,
        IReadOnlyList<PlayerUnitSkillRecord> skillOverrides) =>
        new(
            unit.UnitId,
            unit.Level,
            unit.Exp,
            unit.PromotionLevel,
            unit.UnitRank,
            unit.SkillMaxStep)
        {
            SkillOverrides = skillOverrides
                .Where(skill => skill.UnitId == unit.UnitId)
                .OrderBy(skill => skill.LearningType)
                .ThenBy(skill => skill.SkillSlot)
                .Select(skill => new BattleUnitSkillSnapshot(
                    skill.LearningType,
                    skill.SkillSlot,
                    skill.SkillId,
                    skill.SkillLevel))
                .ToArray()
        };

    internal static IReadOnlyList<BattleDeckEquipmentSnapshot> ValidateEquipments(
        JsonNode? node,
        PlayerUnitRecord? unit,
        IReadOnlyDictionary<int, PlayerEquipmentRecord> ownedEquipments,
        IReadOnlySet<int> warehouseAuthIds,
        ISet<int> deckEquipmentAuthIds,
        EquipmentCatalogService equipmentCatalog,
        AlphaPlayableUnitCatalog unitCatalog,
        bool requireOwnedUnits, bool releasePotential = false)
    {
        // Accept any subset of the four native slots rather than demanding all of
        // them. Empty slots carry no battle effect, and insisting on the full
        // placeholder set turned any deck the server itself had trimmed into a
        // hard battle start failure. The loop below still rejects duplicate or
        // out-of-range slots, so a short array cannot smuggle in extra gear.
        if (node is not JsonArray equipments || equipments.Count > MaxNativeEquipmentSlots)
        {
            throw UnsupportedEquipment();
        }

        var slots = new HashSet<int>();
        var snapshots = new List<BattleDeckEquipmentSnapshot>();
        foreach (var nodeValue in equipments)
        {
            if (nodeValue is not JsonObject equipment)
            {
                throw UnsupportedEquipment();
            }

            RequireExactKeys(equipment, RequiredEquipmentKeys, "unsupported_battle_start_equipment");
            var slot = RequireInt(equipment, "slot", "unsupported_battle_start_equipment");
            var authId = RequireInt(equipment, "auth_id", "unsupported_battle_start_equipment");
            if (slot < 1 || slot > MaxNativeEquipmentSlots || authId < 0 || !slots.Add(slot))
            {
                throw UnsupportedEquipment();
            }

            if (authId == 0)
            {
                continue;
            }

            if (warehouseAuthIds.Contains(authId))
            {
                throw new ProtocolException(
                    "battle_start_equipment_in_warehouse",
                    "仓库中的装备不能用于战斗，请先取出后重新编队。");
            }

            if (!requireOwnedUnits ||
                unit is null ||
                !ownedEquipments.TryGetValue(authId, out var ownedEquipment) ||
                !UnitRankEquipmentSlotPolicy.TryGetAllowedSlotCount(
                    unitCatalog,
                    unit.UnitId,
                    unit.UnitRank,
                    out var allowedSlotCount, releasePotential) ||
                slot > allowedSlotCount ||
                !deckEquipmentAuthIds.Add(authId))
            {
                throw UnsupportedEquipment();
            }

            var master = equipmentCatalog.FindBattleMasterItem(ownedEquipment.EquipmentId);
            if (master is null)
            {
                throw UnsupportedEquipment();
            }

            snapshots.Add(
                new BattleDeckEquipmentSnapshot(slot, authId)
                {
                    EquipmentId = ownedEquipment.EquipmentId,
                    Status = ownedEquipment.Status,
                    Level = ownedEquipment.Level,
                    Exp = ownedEquipment.Exp,
                    ExtendedCount = ownedEquipment.ExtendedCount,
                    MasterRevision = master.MasterRevision,
                    BasicMaxHp = master.BasicMaxHp,
                    BasicAttack = master.BasicAttack,
                    GrowthMaxHp = master.GrowthMaxHp,
                    GrowthAttack = master.GrowthAttack,
                    SkillIds = master.SkillIds.ToArray()
                });
        }

        return snapshots.OrderBy(equipment => equipment.Slot).ToArray();
    }

    private static void RequireExactKeys(
        JsonObject value,
        IReadOnlySet<string> requiredKeys,
        string code)
    {
        if (value.Count != requiredKeys.Count ||
            value.Any(property => !requiredKeys.Contains(property.Key)))
        {
            throw new ProtocolException(code, "The battle start request has an unsupported shape.");
        }
    }

    private static int RequireInt(JsonObject value, string propertyName, string code)
    {
        if (value[propertyName] is JsonValue scalar && scalar.TryGetValue<int>(out var integer))
        {
            return integer;
        }

        throw new ProtocolException(code, $"The battle start request requires integer '{propertyName}'.");
    }

    private static string RequireString(JsonObject value, string propertyName, string code)
    {
        if (value[propertyName] is JsonValue scalar &&
            scalar.TryGetValue<string>(out var text) &&
            !string.IsNullOrWhiteSpace(text))
        {
            return text;
        }

        throw new ProtocolException(code, $"The battle start request requires string '{propertyName}'.");
    }

    private static ProtocolException UnsupportedEquipment() =>
        new(
            "unsupported_battle_start_equipment",
            "Battle start equipment must use owned instances in unlocked slots plus native zero placeholders.");

    private static ProtocolException BattleAlreadyActive() =>
        new(
            "battle_already_active",
            "A different battle request is already active for this session.");

    private static ProtocolException BattleAlreadyFinished() =>
        new(
            "battle_already_finished",
            "This diagnostic session has already completed its battle ticket.");

    private sealed record ValidatedBattleStart(
        int StageId,
        IReadOnlyList<BattleDeckPositionSnapshot> Deck,
        ActiveEventStage? EventStage,
        ActiveStoryExhibitionBattle? StoryExhibitionBattle,
        BattleStartPrologueSnapshot AllyPrologue,
        BattleStartPrologueSnapshot? EnemyPrologue);

    private sealed record BattleStartPrologueSnapshot(
        int Position,
        int UnitId,
        int PerformanceId);
}
