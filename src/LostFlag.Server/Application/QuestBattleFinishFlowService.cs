using System.Globalization;
using System.Text.Json.Nodes;
using LostFlag.Server.Configuration;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace LostFlag.Server.Application;

/// <summary>
/// Opt-in bridge for the captured first-stage finish request. It validates the
/// request against the active ticket, keeps the diagnostic mode zero-change,
/// and uses the persistent settlement store when that separate gate is enabled.
/// </summary>
internal sealed class QuestBattleFinishFlowService(
    IPlayerStore playerStore,
    IStoryStore storyStore,
    QuestCaptureFlowService captureFlow,
    QuestCaptureArtifactWriter artifactWriter,
    ActiveBattleTicketStore ticketStore,
    IBattleSettlementStore settlementStore,
    IPlayerUnitSkillReader unitSkillReader,
    StoryExhibitionBattlePolicy storyExhibitionBattlePolicy,
    IOptions<QuestOptions> questOptionsAccessor,
    IOptions<LostFlagOptions> lostFlagOptionsAccessor,
    IStoryExhibitionBattleStore storyExhibitionBattleStore,
    IContentReleaseStore contentReleases,
    MainlineStageLedgerCatalog mainlineStageLedger,
    EventStageBattlePolicy eventStageBattlePolicy,
    BattleSessionOperationLock battleSessionOperationLock,
    ILogger<QuestBattleFinishFlowService> logger,
    CompatibilityClock? compatibilityClock = null,
    EventActivityProfileCatalog? activityProfiles = null,
    AlphaPlayableUnitCatalog? unitCatalog = null)
{
    /// <summary>
    /// The compatibility time this request's response header reports as
    /// server_time. The configured origin stays frozen while the header
    /// advances with real time, so user_status must not project the origin.
    /// </summary>
    private DateTimeOffset CompatibilityNow =>
        compatibilityClock?.Now ?? lostFlagOptions.CompatibilityServerTime;

    private static readonly IReadOnlySet<string> RequiredTopLevelKeys =
        new HashSet<string>(StringComparer.Ordinal)
        {
            "user_id",
            "uuid",
            "battle_result_type",
            "elapsed_time",
            "total_bring_damage",
            "units",
            "enemies",
            "summoned_units"
        };
    private static readonly IReadOnlySet<string> RequiredSecondNormalPracticeTopLevelKeys =
        new HashSet<string>(RequiredTopLevelKeys, StringComparer.Ordinal)
        {
            "skip_stage_ids"
        };
    private static readonly IReadOnlySet<string> RequiredUnitKeys =
        new HashSet<string>(StringComparer.Ordinal)
        {
            "unit_id",
            "pos",
            "hp",
            "life"
        };
    private static readonly IReadOnlySet<string> RequiredEnemyKeys =
        new HashSet<string>(StringComparer.Ordinal)
        {
            "pos",
            "hp"
        };
    private static readonly IReadOnlySet<int> CapturedEnemyPositions =
        new HashSet<int> { 1, 3 };
    private static readonly int[] CapturedSecondNormalPracticeEnemyPositions = [2, 5, 3];

    private readonly QuestOptions questOptions = questOptionsAccessor.Value;
    private readonly LostFlagOptions lostFlagOptions = lostFlagOptionsAccessor.Value;
    private readonly EventActivityProfileCatalog profiles =
        activityProfiles ?? EventActivityProfileCatalog.Default;

    public async Task<FlowResponse> FinishAsync(
        ProtocolRequest request,
        CancellationToken cancellationToken)
    {
        if (!questOptions.EnableBattleFinishBridge)
        {
            return await captureFlow.CaptureBattleFinishAsync(request, cancellationToken);
        }

        var authorizedPlayer = await RequireCurrentSessionAsync(request, cancellationToken);
        return await battleSessionOperationLock.RunAsync(
            authorizedPlayer.UserId,
            request.Header.SessionId,
            lockedCancellationToken => FinishLockedAsync(
                request,
                authorizedPlayer,
                lockedCancellationToken),
            cancellationToken);
    }

    private async Task<FlowResponse> FinishLockedAsync(
        ProtocolRequest request,
        PlayerRecord authorizedPlayer,
        CancellationToken cancellationToken)
    {
        var unitSkills = await unitSkillReader.GetUnitSkillsAsync(
            authorizedPlayer.UserId,
            cancellationToken);
        var now = DateTimeOffset.UtcNow;
        var requestFingerprint = JsonSemanticFingerprint.Compute(request.Body);
        _ = ticketStore.TryGet(
                authorizedPlayer.UserId,
                request.Header.SessionId,
                now,
                out var diagnosticTicket);
        BattleTicketSnapshot? persistentTicket = null;
        if (questOptions.EnableBattleSettlement)
        {
            persistentTicket = await settlementStore.GetTicketAsync(
                authorizedPlayer.UserId,
                request.Header.SessionId,
                now,
                cancellationToken);
        }

        var storyExhibitionAttempt = await storyExhibitionBattleStore.GetCurrentAsync(
            authorizedPlayer.UserId,
            request.Header.SessionId,
            now,
            cancellationToken);

        if (diagnosticTicket?.IsCompleted == true &&
            string.Equals(
                diagnosticTicket.CompletedRequestFingerprint,
                requestFingerprint,
                StringComparison.Ordinal))
        {
            return await FinishDiagnosticAsync(
                request,
                authorizedPlayer,
                unitSkills,
                diagnosticTicket,
                now,
                cancellationToken);
        }

        if (persistentTicket?.IsCompleted == true &&
            string.Equals(
                persistentTicket.CompletedRequestFingerprint,
                requestFingerprint,
                StringComparison.Ordinal))
        {
            return await FinishPersistentAsync(
                request,
                authorizedPlayer,
                unitSkills,
                persistentTicket,
                now,
                cancellationToken);
        }

        if (storyExhibitionAttempt?.CurrentAttempt.State == StoryExhibitionBattleState.Victory &&
            string.Equals(
                storyExhibitionAttempt.CurrentAttempt.FinishRequestFingerprint,
                requestFingerprint,
                StringComparison.Ordinal))
        {
            return await FinishStoryExhibitionAsync(
                request,
                authorizedPlayer,
                unitSkills,
                storyExhibitionAttempt,
                storyExhibitionBattleStore,
                now,
                cancellationToken);
        }

        if (diagnosticTicket?.IsCompleted == false)
        {
            if (diagnosticTicket.StageId == QuestOptions.SecondNormalStageId &&
                !questOptions.IsSecondNormalPracticePublished(diagnosticTicket.StageId))
            {
                return await captureFlow.CaptureBattleFinishAsync(request, cancellationToken);
            }

            return await FinishDiagnosticAsync(
                request,
                authorizedPlayer,
                unitSkills,
                diagnosticTicket,
                now,
                cancellationToken);
        }

        if (persistentTicket?.IsCompleted == false)
        {
            return await FinishPersistentAsync(
                request,
                authorizedPlayer,
                unitSkills,
                persistentTicket,
                now,
                cancellationToken);
        }

        if (storyExhibitionAttempt?.CurrentAttempt.State == StoryExhibitionBattleState.Pending)
        {
            return await FinishStoryExhibitionAsync(
                request,
                authorizedPlayer,
                unitSkills,
                storyExhibitionAttempt,
                storyExhibitionBattleStore,
                now,
                cancellationToken);
        }

        if (diagnosticTicket is not null ||
            persistentTicket is not null ||
            storyExhibitionAttempt is not null)
        {
            throw new ProtocolException(
                "battle_already_finished",
                "A different result has already completed this battle.");
        }

        throw new ProtocolException(
            "battle_not_active",
            "The current session has no active battle to finish.");
    }

    private async Task<FlowResponse> FinishStoryExhibitionAsync(
        ProtocolRequest request,
        PlayerRecord authorizedPlayer,
        IReadOnlyList<PlayerUnitSkillRecord> unitSkills,
        StoryExhibitionBattleRecord attempt,
        IStoryExhibitionBattleStore storyExhibitionBattleStore,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        // The server persisted a session-bound, time-limited attempt after the
        // start publication gate. A calendar cutover must not invalidate its finish.
        var startedStage = storyExhibitionBattlePolicy.ResolveStartedStage(attempt.ExhibitionStageId, attempt.EpisodeId);
        if (!StoryExhibitionBattleStages.IsSupported(attempt.ExhibitionStageId) ||
            startedStage is null)
        {
            throw new ProtocolException(
                "battle_not_active",
                "The current session has no supported story exhibition battle to finish.");
        }

        ValidateStoryExhibitionFinish(
            request.Body,
            authorizedPlayer,
            attempt.CurrentAttempt.Deck,
            startedStage);
        var response = BuildDiagnosticResponse(
            authorizedPlayer,
            unitSkills,
            attempt.ExhibitionStageId);
        var requestFingerprint = JsonSemanticFingerprint.Compute(request.Body);
        await artifactWriter.WriteAsync(
            "battle_finish",
            request.RequestPath,
            request.DecryptedBody,
            authorizedPlayer.UserId,
            cancellationToken);

        var result = await storyExhibitionBattleStore.FinishVictoryAsync(
            authorizedPlayer.UserId,
            attempt.EpisodeId,
            attempt.ExhibitionStageId,
            request.Header.SessionId,
            requestFingerprint,
            response.ToJsonString(),
            now,
            cancellationToken);
        if (result.Status == StoryExhibitionBattleFinishStatus.AlreadyFinished)
        {
            throw new ProtocolException(
                "battle_already_finished",
                "A different result has already completed this battle.");
        }

        if (result.Status == StoryExhibitionBattleFinishStatus.Missing)
        {
            throw new ProtocolException(
                "battle_not_active",
                "The active battle expired before it could be finished.");
        }

        var storedResponse = JsonNode.Parse(result.StoredResponseJson ?? string.Empty) as JsonObject
            ?? throw new InvalidOperationException(
                "A completed story exhibition battle has no stored response object.");
        return new FlowResponse(storedResponse, authorizedPlayer);
    }

    private async Task<FlowResponse> FinishDiagnosticAsync(
        ProtocolRequest request,
        PlayerRecord authorizedPlayer,
        IReadOnlyList<PlayerUnitSkillRecord> unitSkills,
        ActiveBattleTicketSnapshot ticket,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        _ = ValidateCapturedRequest(
            request.Body,
            authorizedPlayer,
            ticket.StageId,
            ticket.Deck,
            ticket.StartedAtUtc,
            now,
            combatSnapshot: null);
        var frozenUnits = BuildFrozenUnitProjection(
            authorizedPlayer,
            unitSkills,
            ticket.Deck);
        var response = BuildDiagnosticResponse(
            frozenUnits.Player,
            frozenUnits.SkillOverrides,
            ticket.StageId);
        var requestFingerprint = JsonSemanticFingerprint.Compute(request.Body);

        await artifactWriter.WriteAsync(
            "battle_finish",
            request.RequestPath,
            request.DecryptedBody,
            authorizedPlayer.UserId,
            cancellationToken);

        var completeResult = ticketStore.Complete(
            authorizedPlayer.UserId,
            request.Header.SessionId,
            ticket.TicketId,
            requestFingerprint,
            DateTimeOffset.UtcNow);
        if (completeResult is ActiveBattleTicketCompleteResult.Missing or
            ActiveBattleTicketCompleteResult.Superseded)
        {
            throw new ProtocolException(
                "battle_not_active",
                "The active battle expired before it could be finished.");
        }

        if (completeResult == ActiveBattleTicketCompleteResult.AlreadyCompleted)
        {
            throw new ProtocolException(
                "battle_already_finished",
                "A different result has already completed this battle.");
        }

        return new FlowResponse(response, authorizedPlayer);
    }

    private async Task<FlowResponse> FinishPersistentAsync(
        ProtocolRequest request,
        PlayerRecord authorizedPlayer,
        IReadOnlyList<PlayerUnitSkillRecord> unitSkills,
        BattleTicketSnapshot ticket,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        if (ticket.IsCompleted)
        {
            if (BattleResponseRetentionPolicy.IsExpiredResponse(ticket.StoredResponseJson))
            {
                throw new ProtocolException(
                    "battle_already_finished",
                    "本次战斗已结算，结果明细已过期，请刷新关卡。");
            }
            var completedResponse = JsonNode.Parse(ticket.StoredResponseJson ?? string.Empty)
                as JsonObject ?? throw new InvalidOperationException(
                "A completed battle ticket has no stored response object.");
            return new FlowResponse(completedResponse, authorizedPlayer);
        }

        if (BattleSettlementStagePolicy.IsEventStage(ticket.StageId))
        {
            if (!EventBattleCombatSnapshotPolicy.IsComplete(
                    ticket.EventCombatSnapshot,
                    ticket.StageId))
            {
                throw new ProtocolException(
                    "invalid_event_battle_combat_snapshot",
                    "The active event battle has no complete frozen combat snapshot.");
            }
        }
        else if (MainlineReleaseCatalog.IsManagedStage(ticket.StageId) &&
                 ticket.StageId != QuestOptions.FirstNormalStageId &&
                 !await IsMainlineSettlementAvailableAsync(ticket, cancellationToken))
        {
            throw new ProtocolException(
                "battle_not_active",
                "The current session has no active battle to finish.");
        }

        var rescuedCompletion = RescueFlowService.ValidateRequesterFinish(ticket.Deck, request.Body);
        var missionMask = ValidateCapturedRequest(
            request.Body,
            authorizedPlayer,
            ticket.StageId,
            ticket.Deck,
            ticket.StartedAtUtc,
            now,
            ticket.CombatSnapshot,
            ticket.EventCombatSnapshot?
                .EnemySlots
                .Where(slot => slot.EnemyId != 0)
                .Select(slot => slot.Position)
                .ToHashSet(),
            allowDefeat: rescuedCompletion || !BattleSettlementStagePolicy.IsEventStage(ticket.StageId) ||
                ticket.EventGroupId is int eventGroupId && profiles.TryGet(eventGroupId, out _),
            elapsedTimeLimitSeconds: GetFrozenElapsedTimeLimitSeconds(ticket.CombatSnapshot, ticket.Deck, unitCatalog));
        var skippedStageIds = ReadValidatedMainlineSkipStageIds(request.Body, ticket.StageId);
        var reportedVictory = RequireInt(request.Body, "battle_result_type", "invalid_battle_finish_body") == 1;
        var isVictory = reportedVictory || rescuedCompletion;
        if (!reportedVictory && rescuedCompletion) missionMask = 1;
        var requestFingerprint = JsonSemanticFingerprint.Compute(request.Body);
        await artifactWriter.WriteAsync(
            "battle_finish",
            request.RequestPath,
            request.DecryptedBody,
            authorizedPlayer.UserId,
            cancellationToken);
        var eventReleasedStageIds = isVictory && BattleSettlementStagePolicy.IsEventStage(ticket.StageId)
            ? await eventStageBattlePolicy.ListStagesReleasedByClearAsync(
                authorizedPlayer.UserId, ticket.StageId, cancellationToken)
            : Array.Empty<int>();
        var storyReleaseState = isVictory
            ? await LoadStoryReleaseStateAsync(authorizedPlayer.UserId, cancellationToken)
            : null;
        string BuildResponse(BattleSettlementOutcome outcome)
        {
            var frozenUnits = BuildFrozenUnitProjection(
                authorizedPlayer,
                outcome.UnitSkills,
                ticket.Deck);
            return BuildSettlementResponse(
                frozenUnits.Player,
                frozenUnits.SkillOverrides,
                outcome,
                isVictory ? ticket.DropSnapshot : null,
                ticket.StageId,
                ticket.Deck,
                isVictory,
                eventReleasedStageIds,
                storyReleaseState?.CompletedEpisodeIds,
                storyReleaseState?.ReleasedEpisodeIds,
                ticket.EventCombatSnapshot).ToJsonString();
        }

        // Only victories enter the completed transition (including the unit-win trigger).
        // Defeat stores a replayable response and releases the reservation without rewards.
        var result = isVictory
            ? await settlementStore.FinishAsync(
                authorizedPlayer.UserId,
                request.Header.SessionId,
                ticket.TicketId,
                requestFingerprint,
                missionMask,
                DateTimeOffset.UtcNow,
                BuildResponse,
                cancellationToken,
                authorizedPlayer,
                skippedStageIds)
            : await settlementStore.FinishDefeatAsync(
                authorizedPlayer.UserId,
                request.Header.SessionId,
                ticket.TicketId,
                requestFingerprint,
                DateTimeOffset.UtcNow,
                BuildResponse,
                cancellationToken,
                authorizedPlayer);
        if (result.Status is PersistentBattleFinishStatus.Missing or
            PersistentBattleFinishStatus.Superseded)
        {
            throw new ProtocolException(
                "battle_not_active",
                "The active battle expired before it could be finished.");
        }

        if (result.Status == PersistentBattleFinishStatus.AlreadyCompleted)
        {
            throw new ProtocolException(
                "battle_already_finished",
                "A different result has already completed this battle.");
        }

        var response = JsonNode.Parse(result.StoredResponseJson ?? string.Empty) as JsonObject
            ?? throw new InvalidOperationException("A completed battle ticket has no stored response object.");
        return new FlowResponse(response, authorizedPlayer);
    }

    internal static int? GetFrozenElapsedTimeLimitSeconds(
        BattleStageCombatSnapshot? combatSnapshot,
        IReadOnlyList<BattleDeckPositionSnapshot> deck, AlphaPlayableUnitCatalog? catalog = null)
    {
        if (combatSnapshot is null) return null;

        // Native milliseconds include positive and negative effects and skill growth.
        // Round only this validation ceiling upward; retain the independent ticket lifetime.
        var milliseconds = checked((long)combatSnapshot.TimeLimitSeconds * 1000 +
            BattleStartMechanismPolicy.TimeExtensionMilliseconds(deck, catalog));
        return checked((int)Math.Max(0, (milliseconds + 999) / 1000));
    }

    private async Task<bool> IsMainlineSettlementAvailableAsync(
        BattleTicketSnapshot ticket,
        CancellationToken cancellationToken)
    {
        if (ticket.ContentReleaseRevisionId is not { } revisionId)
        {
            return questOptions.IsSecondNormalSettlementEnabled(ticket.StageId);
        }

        var release = await contentReleases.GetAsync(revisionId, cancellationToken);
        return release is not null &&
               release.State is ContentReleaseState.Published or ContentReleaseState.Retired &&
               MainlineReleaseCatalog.PublishesStage(
                   release.Snapshot.MainlineRevision,
                   ticket.StageId);
    }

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
                "A valid login session is required for battle finish.");
        }

        return await playerStore.GetAuthorizedAsync(
            headerUserId,
            request.Header.AccessToken,
            request.Header.SessionId,
            requireSessionId: true,
            cancellationToken)
            ?? throw new ProtocolException(
                "unauthorized",
                "The battle finish session is not valid.");
    }

    private int ValidateCapturedRequest(
        JsonObject body,
        PlayerRecord authorizedPlayer,
        int ticketStageId,
        IReadOnlyList<BattleDeckPositionSnapshot> ticketDeck,
        DateTimeOffset ticketStartedAtUtc,
        DateTimeOffset now,
        BattleStageCombatSnapshot? combatSnapshot,
        IReadOnlySet<int>? eventEnemyPositions = null,
        bool allowDefeat = false,
        int? elapsedTimeLimitSeconds = null)
    {
        var isSecondNormalPractice = ticketStageId == QuestOptions.SecondNormalStageId;
        var isLedgerValidatedMainlineStage =
            (combatSnapshot is not null || MainlineReleaseCatalog.IsManagedStage(ticketStageId)) &&
            ticketStageId is not QuestOptions.FirstNormalStageId and
                not QuestOptions.SecondNormalStageId;
        var isEventStage = BattleSettlementStagePolicy.IsEventStage(ticketStageId);
        if (combatSnapshot is not null &&
            !BattleStageCombatSnapshotPolicy.IsComplete(combatSnapshot, ticketStageId))
        {
            throw new ProtocolException(
                "invalid_battle_combat_snapshot",
                "The active battle has an incomplete frozen combat snapshot.");
        }

        if (ticketStageId != QuestOptions.FirstNormalStageId &&
            !isSecondNormalPractice &&
            !isLedgerValidatedMainlineStage &&
            !isEventStage)
        {
            throw new ProtocolException(
                "unsupported_battle_finish_stage",
                "Only recovered normal-stage finish shapes are supported by this bridge.");
        }

        var expectedKeys = new HashSet<string>((isSecondNormalPractice || isLedgerValidatedMainlineStage) && body.ContainsKey("skip_stage_ids")
            ? RequiredSecondNormalPracticeTopLevelKeys : RequiredTopLevelKeys, StringComparer.Ordinal);
        if (body.ContainsKey("rescue_info")) expectedKeys.Add("rescue_info");
        if (ticketDeck.Any(position => position.RescueCompletion is not null) && body.ContainsKey("skip_stage_ids"))
        {
            expectedKeys.Add("skip_stage_ids");
            if (!isSecondNormalPractice && !isLedgerValidatedMainlineStage && body["skip_stage_ids"] is not null &&
                (body["skip_stage_ids"] is not JsonArray rescuedSkipped || rescuedSkipped.Count != 0)) throw InvalidSkipStages();
        }
        RequireExactKeys(body, expectedKeys, "invalid_battle_finish_body");

        var bodyUserId = RequireInt(body, "user_id", "invalid_battle_finish_body");
        var bodyUuid = RequireString(body, "uuid", "invalid_battle_finish_body");
        if (bodyUserId != authorizedPlayer.UserId ||
            !string.Equals(bodyUuid, authorizedPlayer.DeviceUuid, StringComparison.Ordinal))
        {
            throw new ProtocolException(
                "invalid_battle_finish_identity",
                "Battle finish body identity must match the authorized player.");
        }

        var resultType = RequireInt(body, "battle_result_type", "invalid_battle_finish_body");
        var isVictory = resultType == 1;
        // Native 7.4.0 BattleStatus_Result sends the winning Battle.Teams value:
        // Player=1 / Enemy=2. Unknown values must never release a live ticket.
        if (!isVictory && !(allowDefeat && resultType == 2))
        {
            throw new ProtocolException(
                "unsupported_battle_finish_result",
                "The battle result must be a supported native winning-team value.");
        }

        var elapsedTime = RequireInt(body, "elapsed_time", "invalid_battle_finish_body");
        var maxReportedElapsedSeconds = elapsedTimeLimitSeconds ??
            ActiveBattleTicketStore.TicketLifetime.TotalSeconds;
        if (elapsedTime < 0 ||
            elapsedTime > ActiveBattleTicketStore.TicketLifetime.TotalSeconds ||
            elapsedTime > maxReportedElapsedSeconds)
        {
            logger.LogWarning(
                "Battle finish time rejected user_id={UserId} stage_id={StageId} elapsed_time={ElapsedTime} base_limit_seconds={BaseLimitSeconds} effective_limit_seconds={EffectiveLimitSeconds} ticket_limit_seconds={TicketLimitSeconds}",
                authorizedPlayer.UserId,
                ticketStageId,
                elapsedTime,
                combatSnapshot?.TimeLimitSeconds,
                elapsedTimeLimitSeconds,
                ActiveBattleTicketStore.TicketLifetime.TotalSeconds);
            throw new ProtocolException(
                "invalid_battle_finish_elapsed_time",
                "Battle finish elapsed_time must fit within the active ticket lifetime.")
            {
                DiagnosticRule = elapsedTime < 0 ? "elapsed_negative" :
                    elapsedTime > ActiveBattleTicketStore.TicketLifetime.TotalSeconds
                        ? "elapsed_ticket_limit" : "elapsed_effective_limit"
            };
        }

        if (RequireLong(body, "total_bring_damage", "invalid_battle_finish_body") < 0)
        {
            throw new ProtocolException(
                "invalid_battle_finish_damage",
                "Battle finish total_bring_damage cannot be negative.");
        }

        var survivorCount = ValidateUnits(
            body["units"],
            ticketDeck,
            requireSurvivor: isVictory,
            onRelaxed: ReportUnitValidationRelaxation);
        if (!isVictory)
        {
            var expectedPositions = combatSnapshot is not null
                ? combatSnapshot.Enemies.Select(enemy => enemy.Position).ToHashSet()
                : isSecondNormalPractice
                    ? CapturedSecondNormalPracticeEnemyPositions.ToHashSet()
                    : isLedgerValidatedMainlineStage
                        ? GetMainlineEnemyPositions(ticketStageId)
                        : isEventStage
                            ? eventEnemyPositions ?? new HashSet<int>()
                            : CapturedEnemyPositions;
            ValidateEnemies(body["enemies"], expectedPositions, requireDefeated: false);
            // A failed battle cannot claim linked-stage clears.
            if (body["skip_stage_ids"] is not null &&
                (body["skip_stage_ids"] is not JsonArray skipped || skipped.Count != 0))
            {
                throw InvalidSkipStages();
            }
        }
        else if (combatSnapshot is not null)
        {
            ValidateEnemies(
                body["enemies"],
                combatSnapshot.Enemies.Select(enemy => enemy.Position).ToHashSet());
            ValidateFrozenSkipStageIds(body["skip_stage_ids"], combatSnapshot);
        }
        else if (isSecondNormalPractice)
        {
            ValidateSecondNormalPracticeEnemies(body["enemies"]);
            ValidateSecondNormalPracticeSkipStageIds(body["skip_stage_ids"]);
        }
        else if (isLedgerValidatedMainlineStage)
        {
            ValidateEnemies(body["enemies"], GetMainlineEnemyPositions(ticketStageId));
            ValidateMainlineSkipStageIds(body["skip_stage_ids"], ticketStageId);
        }
        else
        {
            ValidateEnemies(
                body["enemies"],
                isEventStage
                    ? eventEnemyPositions ?? new HashSet<int>()
                    : CapturedEnemyPositions);
        }

        ValidateSummonedUnits(body["summoned_units"], ticketDeck);

        if (!isVictory)
        {
            return 0;
        }

        if (combatSnapshot is null)
        {
            // Official master data gives every mainline (423) and event (54) stage the same
            // three missions: victory, >=3 survivors, >=4 survivors. A missing combat snapshot
            // costs us the per-stage condition rows, but the survivor count is still
            // authoritative, so score all three instead of capping the clear at one star.
            return isEventStage
                ? BattleSettlementStagePolicy.ResolveEventMissionMaskWithoutCombatSnapshot(
                    ticketStageId,
                    survivorCount)
                : FirstNormalStageSettlementPolicy.EvaluateMissionMask(survivorCount);
        }

        return BattleStageCombatSnapshotPolicy.EvaluateMissionMask(
            combatSnapshot,
            survivorCount);
    }

    private IReadOnlySet<int> GetMainlineEnemyPositions(int stageId)
    {
        if (!mainlineStageLedger.TryGetCompleteStage(stageId, out var stage) || stage is null)
        {
            throw new ProtocolException(
                "unsupported_battle_finish_stage",
                "The mainline stage has no complete enemy snapshot.");
        }

        return stage.EnemyDeck.Slots
            .Where(slot => slot.EnemyId != 0)
            .Select(slot => slot.Slot)
            .ToHashSet();
    }

    private static void ValidateMainlineSkipStageIds(JsonNode? node, int stageId) =>
        ValidateMainlineSkipStageIds(
            node,
            MainlineReleaseCatalog.GetBatchClearableStageIds(stageId).ToArray());

    private static void ValidateFrozenSkipStageIds(
        JsonNode? node,
        BattleStageCombatSnapshot snapshot)
    {
        if (string.Equals(
                snapshot.SkipStageIdsMode,
                BattleStageCombatSnapshotPolicy.SkipStageIdsForbidden,
                StringComparison.Ordinal))
        {
            if (node is not null)
            {
                throw InvalidSkipStages();
            }

            return;
        }

        if (string.Equals(
                snapshot.SkipStageIdsMode,
                BattleStageCombatSnapshotPolicy.SkipStageIdsRequiredExact,
                StringComparison.Ordinal))
        {
            // Existing Q102 tickets retain the historical linked-clear shape.
            // A normal 7.4.0 clear omits skip_stage_ids altogether.
            if (snapshot.StageId == QuestOptions.SecondNormalStageId && node is null)
            {
                return;
            }

            if (node is not JsonArray required ||
                !required.Select(ReadSkipStageId).SequenceEqual(snapshot.RequiredSkipStageIds))
            {
                throw InvalidSkipStages();
            }

            return;
        }

        if (!string.Equals(
                snapshot.SkipStageIdsMode,
                BattleStageCombatSnapshotPolicy.SkipStageIdsOptionalSubset,
                StringComparison.Ordinal))
        {
            throw InvalidSkipStages();
        }

        // Keep earlier same-difficulty native reports, including previous chapters.
        // Automatic boss derivation remains limited to the current chapter.
        ValidateMainlineSkipStageIds(
            node,
            snapshot.AllowedSkipStageIds
                .Concat(MainlineReleaseCatalog.GetBatchClearableStageIds(snapshot.StageId))
                .Where(MainlineReleaseCatalog.GetBatchClearableStageIds(snapshot.StageId).Contains)
                .ToArray());
    }

    private static int ReadSkipStageId(JsonNode? node)
    {
        if (node is not JsonValue value || !value.TryGetValue<int>(out var stageId))
        {
            throw InvalidSkipStages();
        }

        return stageId;
    }

    private static void ValidateMainlineSkipStageIds(
        JsonNode? node,
        IReadOnlyCollection<int> allowedStageIds)
    {
        if (node is null)
        {
            return;
        }

        if (node is not JsonArray skipStageIds)
        {
            throw InvalidSkipStages();
        }

        var allowed = allowedStageIds.ToHashSet();
        var seen = new HashSet<int>();
        foreach (var value in skipStageIds)
        {
            if (value is not JsonValue jsonValue ||
                !jsonValue.TryGetValue<int>(out var skippedStageId) ||
                !allowed.Contains(skippedStageId) ||
                !seen.Add(skippedStageId))
            {
                throw InvalidSkipStages();
            }
        }
    }

    private static IReadOnlyList<int> ReadValidatedMainlineSkipStageIds(
        JsonObject body,
        int ticketStageId)
    {
        if (!MainlineReleaseCatalog.IsManagedStage(ticketStageId) ||
            RequireInt(body, "battle_result_type", "invalid_battle_finish_body") != 1)
            return Array.Empty<int>();
        try
        {
            return MainlineChapterBatchClearPolicy.ResolveStageIds(
                ticketStageId,
                (body["skip_stage_ids"] as JsonArray)?.Select(ReadSkipStageId).ToArray(),
                null);
        }
        catch (ArgumentOutOfRangeException)
        {
            throw InvalidSkipStages();
        }
    }

    private static ProtocolException InvalidSkipStages() =>
        new(
            "invalid_battle_finish_skip_stages",
            "Skipped stages must be distinct earlier stages from the same mainline difficulty.");

    private static void ValidateStoryExhibitionFinish(
        JsonObject body,
        PlayerRecord authorizedPlayer,
        IReadOnlyList<StoryExhibitionDeckPosition> frozenDeck,
        RecoveredExhibitionStage exhibitionStage)
    {
        RequireExactKeys(body, RequiredTopLevelKeys, "invalid_battle_finish_body");

        var bodyUserId = RequireInt(body, "user_id", "invalid_battle_finish_body");
        var bodyUuid = RequireString(body, "uuid", "invalid_battle_finish_body");
        if (bodyUserId != authorizedPlayer.UserId ||
            !string.Equals(bodyUuid, authorizedPlayer.DeviceUuid, StringComparison.Ordinal))
        {
            throw new ProtocolException(
                "invalid_battle_finish_identity",
                "Battle finish body identity must match the authorized player.");
        }

        if (RequireInt(body, "battle_result_type", "invalid_battle_finish_body") != 1)
        {
            throw new ProtocolException(
                "unsupported_battle_finish_result",
                "The story exhibition bridge supports only the player-team result.");
        }

        var elapsedTime = RequireInt(body, "elapsed_time", "invalid_battle_finish_body");
        if (elapsedTime < 0 || elapsedTime > exhibitionStage.TimeLimitSeconds)
        {
            throw new ProtocolException(
                "invalid_battle_finish_elapsed_time",
                "Story exhibition elapsed_time must fit within the recovered time limit.");
        }

        if (RequireLong(body, "total_bring_damage", "invalid_battle_finish_body") < 0)
        {
            throw new ProtocolException(
                "invalid_battle_finish_damage",
                "Battle finish total_bring_damage cannot be negative.");
        }

        if (!HasFixedStoryExhibitionRoster(frozenDeck, exhibitionStage.FixedRoster))
        {
            throw InvalidUnits();
        }

        ValidateUnits(
            body["units"],
            frozenDeck.Select(unit => new BattleDeckPositionSnapshot(unit.Position, unit.UnitId)).ToArray());
        ValidateEnemies(body["enemies"], exhibitionStage.EnemyPositions.ToHashSet());

        if (body["summoned_units"] is not JsonArray summonedUnits || summonedUnits.Count != 0)
        {
            throw new ProtocolException(
                "unsupported_battle_finish_summons",
                "The story exhibition finish contains no summoned units.");
        }
    }

    internal static bool HasFixedStoryExhibitionRoster(
        IReadOnlyList<StoryExhibitionDeckPosition> frozenDeck,
        IReadOnlyList<RecoveredExhibitionUnit> recoveredRoster)
    {
        if (frozenDeck.Count == 0 ||
            frozenDeck.Count != recoveredRoster.Count ||
            recoveredRoster.Any(unit =>
                unit.Position is < 1 or > 9 ||
                unit.UnitId <= 0) ||
            recoveredRoster.Select(unit => unit.Position).Distinct().Count() != recoveredRoster.Count ||
            frozenDeck.Any(unit =>
                unit.Position is < 1 or > 9 ||
                unit.UnitId <= 0) ||
            frozenDeck.Select(unit => unit.Position).Distinct().Count() != frozenDeck.Count)
        {
            return false;
        }

        var recoveredByPosition = recoveredRoster.ToDictionary(unit => unit.Position);
        return frozenDeck.All(
            unit => recoveredByPosition.TryGetValue(unit.Position, out var recovered) &&
                    recovered.UnitId == unit.UnitId) &&
               recoveredByPosition.Count == frozenDeck.Count;
    }

    /// <summary>
    /// Validates the reported per-unit result against the frozen start deck.
    /// </summary>
    /// <remarks>
    /// The native client reports each unit's remaining HP together with a rescue
    /// counter. Settlement only consumes the survivor count, so a value the limited
    /// capture set never produced - a non-integral HP after a percentage buff, or a
    /// rescue counter above zero - must not reject an otherwise valid finish. Those
    /// two are accepted and reported through <paramref name="onRelaxed"/> instead;
    /// the deck-shape checks remain exact.
    /// </remarks>
    private static int ValidateUnits(
        JsonNode? node,
        IReadOnlyList<BattleDeckPositionSnapshot> ticketDeck,
        bool requireSurvivor = true,
        Action<string>? onRelaxed = null)
    {
        if (node is not JsonArray units || units.Count != ticketDeck.Count)
        {
            throw InvalidUnits("units.count");
        }

        var expectedByPosition = ticketDeck.ToDictionary(entry => entry.Position);
        var seenPositions = new HashSet<int>();
        var survivorCount = 0;
        var fractionalHpCount = 0;
        var lifeAboveZeroCount = 0;
        var maximumLife = 0d;
        foreach (var nodeValue in units)
        {
            if (nodeValue is not JsonObject unit)
            {
                throw InvalidUnits("units.entry_shape");
            }

            if (unit.Count != RequiredUnitKeys.Count ||
                unit.Any(property => !RequiredUnitKeys.Contains(property.Key)))
            {
                throw InvalidUnits("units.keys");
            }

            if (!TryReadNumber(unit["pos"], out var positionValue, out var positionWasFractional) ||
                positionWasFractional ||
                positionValue is < 1 or > 9)
            {
                throw InvalidUnits("units.pos");
            }

            if (!TryReadNumber(unit["unit_id"], out var unitIdValue, out var unitIdWasFractional) ||
                unitIdWasFractional ||
                unitIdValue is < 1 or > int.MaxValue)
            {
                throw InvalidUnits("units.unit_id_value");
            }

            if (!TryReadNumber(unit["hp"], out var hp, out var hpWasFractional) || hp < 0)
            {
                throw InvalidUnits("units.hp");
            }

            if (!TryReadNumber(unit["life"], out var life, out _) || life < 0)
            {
                throw InvalidUnits("units.life");
            }

            if (hpWasFractional)
            {
                fractionalHpCount++;
            }

            if (life > 0)
            {
                lifeAboveZeroCount++;
                maximumLife = Math.Max(maximumLife, life);
            }

            var position = (int)positionValue;
            if (!seenPositions.Add(position) ||
                !expectedByPosition.TryGetValue(position, out var expected) ||
                expected.UnitId != (int)unitIdValue)
            {
                throw InvalidUnits("units.deck_mismatch");
            }

            if (hp > 0)
            {
                survivorCount++;
            }
        }

        if (requireSurvivor && survivorCount == 0)
        {
            throw InvalidUnits("units.survivors");
        }

        if (onRelaxed is not null && (fractionalHpCount > 0 || lifeAboveZeroCount > 0))
        {
            onRelaxed(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"fractionalHp={fractionalHpCount} lifeAboveZero={lifeAboveZeroCount} maxLife={maximumLife}"));
        }

        return survivorCount;
    }

    /// <summary>
    /// Reports which captured-shape assumption a real finish had to relax. Carries
    /// only counters, never the request body, unit values or credentials.
    /// </summary>
    private void ReportUnitValidationRelaxation(string summary)
    {
        logger.LogWarning(
            "Battle finish units required a relaxed check: {Summary}",
            summary);
    }

    private static void ValidateEnemies(
        JsonNode? node,
        IReadOnlySet<int> expectedPositions,
        bool requireDefeated = true)
    {
        if (expectedPositions.Count == 0 ||
            node is not JsonArray enemies ||
            enemies.Count != expectedPositions.Count)
        {
            throw InvalidEnemies();
        }

        var positions = new HashSet<int>();
        foreach (var nodeValue in enemies)
        {
            if (nodeValue is not JsonObject enemy)
            {
                throw InvalidEnemies();
            }

            RequireExactKeys(enemy, RequiredEnemyKeys, "invalid_battle_finish_enemies");
            var position = RequireInt(enemy, "pos", "invalid_battle_finish_enemies");
            var hp = RequireLong(enemy, "hp", "invalid_battle_finish_enemies");
            if (position is < 1 or > 9 || !positions.Add(position) || hp < 0 ||
                (requireDefeated && hp != 0))
            {
                throw InvalidEnemies();
            }
        }

        if (!positions.SetEquals(expectedPositions))
        {
            throw InvalidEnemies();
        }
    }

    private static void ValidateSecondNormalPracticeEnemies(JsonNode? node)
    {
        if (node is not JsonArray enemies ||
            enemies.Count != CapturedSecondNormalPracticeEnemyPositions.Length)
        {
            throw InvalidEnemies();
        }

        for (var index = 0; index < CapturedSecondNormalPracticeEnemyPositions.Length; index++)
        {
            if (enemies[index] is not JsonObject enemy)
            {
                throw InvalidEnemies();
            }

            RequireExactKeys(enemy, RequiredEnemyKeys, "invalid_battle_finish_enemies");
            var position = RequireInt(enemy, "pos", "invalid_battle_finish_enemies");
            var hp = RequireLong(enemy, "hp", "invalid_battle_finish_enemies");
            if (position != CapturedSecondNormalPracticeEnemyPositions[index] || hp != 0)
            {
                throw InvalidEnemies();
            }
        }
    }

    private static void ValidateSecondNormalPracticeSkipStageIds(JsonNode? node)
    {
        if (node is null)
        {
            return;
        }

        if (node is not JsonArray skipStageIds ||
            skipStageIds.Count != 1 ||
            skipStageIds[0] is not JsonValue value ||
            !value.TryGetValue<int>(out var skippedStageId) ||
            skippedStageId != QuestOptions.FirstNormalStageId)
        {
            throw new ProtocolException(
                "invalid_battle_finish_skip_stages",
                "The recorded second-stage victory skips only the first normal stage.");
        }
    }

    private JsonObject BuildDiagnosticResponse(
        PlayerRecord player,
        IReadOnlyList<PlayerUnitSkillRecord> unitSkills,
        int stageId)
    {
        JsonObject status() => PlayerProtocolProjection.BuildUserStatus(
            player,
            CompatibilityNow,
            playerRank: lostFlagOptions.CompatibilityPlayerRank);
        JsonArray units() => PlayerProtocolProjection.BuildUserUnits(
            player,
            questOptions.EnableStarterSkillCompatibilityProjection,
            unitSkills);

        return new JsonObject
        {
            ["reward"] = new JsonObject
            {
                ["user_exp"] = "0",
                ["unit_exp"] = "0",
                ["ordinary_coin"] = "0",
                ["skill_point"] = "0",
                ["boost_user_exp"] = "0",
                ["boost_unit_exp"] = "0",
                ["boost_ordinary_coin"] = "0",
                ["boost_skill_point"] = "0"
            },
            ["rewards"] = new JsonArray(),
            ["user_status"] = status(),
            ["before_user_status"] = status(),
            ["before_user_units"] = units(),
            ["user_units"] = units(),
            ["user_items"] = new JsonArray(),
            // The projected Q102 stage always has three mission slots. Keep
            // that list shape on the zero-settlement practice result so the
            // client does not replace it with an unusable empty list while
            // returning to the quest screen.
            ["stage_mission_statuses"] = stageId == QuestOptions.SecondNormalStageId
                ? BuildMissionStatuses(0)
                : new JsonArray(),
            // This response settles nothing, so it must not announce unlocks
            // either: the client would open content the server never recorded
            // as cleared. Only BuildSettlementResponse reports them.
            ["released_stage_ids"] = new JsonArray(),
            ["released_episode_ids"] = new JsonArray(),
            ["is_first_clear"] = "0",
            ["skipped_stage_info"] = new JsonArray(),
            ["extends_rewards"] = null
        };
    }

    private static FrozenBattleUnitProjection BuildFrozenUnitProjection(
        PlayerRecord player,
        IReadOnlyList<PlayerUnitSkillRecord> currentSkillOverrides,
        IReadOnlyList<BattleDeckPositionSnapshot> frozenDeck)
    {
        // Borrowed units are battle participants, never part of this player's owned-unit response.
        var ownedDeck = frozenDeck.Where(position => position.Mercenary is null).ToArray();
        var frozenStates = ownedDeck
            .Where(position => position.UnitState is not null)
            .ToDictionary(position => position.UnitId, position => position.UnitState!);
        if (frozenStates.Count == 0)
        {
            return new FrozenBattleUnitProjection(player, currentSkillOverrides);
        }

        if (frozenStates.Count != ownedDeck.Length ||
            frozenStates.Keys.Any(unitId => player.Units.All(unit => unit.UnitId != unitId)))
        {
            throw new InvalidOperationException(
                "The battle ticket has an incomplete frozen unit-state snapshot.");
        }

        var projectedPlayer = player with
        {
            Units = player.Units
                .Select(unit => frozenStates.TryGetValue(unit.UnitId, out var frozen)
                    ? unit with
                    {
                        Level = frozen.Level,
                        Exp = frozen.Exp,
                        PromotionLevel = frozen.PromotionLevel,
                        UnitRank = frozen.UnitRank,
                        SkillMaxStep = frozen.SkillMaxStep
                    }
                    : unit)
                .ToArray()
        };
        var frozenUnitIds = frozenStates.Keys.ToHashSet();
        var projectedSkills = currentSkillOverrides
            .Where(skill => !frozenUnitIds.Contains(skill.UnitId))
            .Concat(frozenStates.Values.SelectMany(state =>
                state.SkillOverrides.Select(skill => new PlayerUnitSkillRecord(
                    state.UnitId,
                    skill.LearningType,
                    skill.SkillSlot,
                    skill.SkillId,
                    skill.SkillLevel))))
            .OrderBy(skill => skill.UnitId)
            .ThenBy(skill => skill.LearningType)
            .ThenBy(skill => skill.SkillSlot)
            .ToArray();
        return new FrozenBattleUnitProjection(projectedPlayer, projectedSkills);
    }

    private JsonObject BuildSettlementResponse(
        PlayerRecord player,
        IReadOnlyList<PlayerUnitSkillRecord> frozenUnitSkills,
        BattleSettlementOutcome outcome,
        OrdinaryBattleDropSnapshot? dropSnapshot,
        int stageId,
        IReadOnlyList<BattleDeckPositionSnapshot> participatingDeck,
        bool isVictory = true,
        IReadOnlyList<int>? eventReleasedStageIds = null,
        IReadOnlySet<int>? completedEpisodeIds = null,
        IReadOnlySet<int>? releasedEpisodeIds = null,
        EventBattleCombatSnapshot? eventCombatSnapshot = null)
    {
        var growth = outcome.GrowthSettlement;
        var beforePlayer = ApplyGrowthProjection(player, growth, useAfterState: false);
        var afterPlayer = ApplyGrowthProjection(player, growth, useAfterState: true);
        JsonObject status(
            PlayerRecord projectedPlayer,
            BattleStaminaState stamina,
            PlayerAssetBalances assets) => PlayerProtocolProjection.BuildUserStatus(
            projectedPlayer,
            CompatibilityNow,
            stamina,
            assets,
            lostFlagOptions.CompatibilityPlayerRank);
        // ResultMainView derives its repeat-sweep cost from this response list,
        // not from the account's selected deck. Unselected owned units must not
        // contribute their battle-cost reduction to the result page.
        var participatingUnitIds = participatingDeck
            .Where(position => position.Mercenary is null)
            .Select(position => position.UnitId).ToHashSet();
        JsonArray units(PlayerRecord projectedPlayer) => PlayerProtocolProjection.BuildUserUnits(
            projectedPlayer with
            {
                Units = projectedPlayer.Units.Where(unit => participatingUnitIds.Contains(unit.UnitId)).ToArray()
            },
            questOptions.EnableStarterSkillCompatibilityProjection,
            frozenUnitSkills);
        var stageSkillPoints = outcome.GrantedAssets
            .Where(grant =>
                grant.SourceKind == "stage" &&
                grant.AssortmentType == FirstNormalStageSettlementPolicy.SkillPointAssortmentType)
            .Sum(grant => grant.Delta);
        var stageOrdinaryCoin = outcome.GrantedAssets
            .Where(grant =>
                grant.SourceKind == "stage" &&
                grant.AssortmentType == FirstNormalStageSettlementPolicy.OrdinaryCoinAssortmentType)
            .Sum(grant => grant.Delta);
        var boostCoin = outcome.GrantedAssets.Where(grant => grant.SourceKind == BattleStartMechanismPolicy.CoinBonusSource).Sum(grant => grant.Delta);
        var eventPoint = outcome.EventPointSettlement;

        var body = new JsonObject
        {
            ["reward"] = new JsonObject
            {
                ["user_exp"] = ((growth?.RewardUserExperience ?? 0) - (growth?.BoostUserExperience ?? 0)).ToString(
                    CultureInfo.InvariantCulture),
                ["unit_exp"] = ((growth?.RewardUnitExperience ?? 0) - (growth?.BoostUnitExperience ?? 0)).ToString(
                    CultureInfo.InvariantCulture),
                ["ordinary_coin"] = stageOrdinaryCoin.ToString(CultureInfo.InvariantCulture),
                ["skill_point"] = stageSkillPoints.ToString(CultureInfo.InvariantCulture),
                ["boost_user_exp"] = (growth?.BoostUserExperience ?? 0).ToString(CultureInfo.InvariantCulture),
                ["boost_unit_exp"] = (growth?.BoostUnitExperience ?? 0).ToString(CultureInfo.InvariantCulture),
                ["boost_ordinary_coin"] = boostCoin.ToString(CultureInfo.InvariantCulture),
                ["boost_skill_point"] = "0"
            },
            ["rewards"] = BuildGrantedBattleRewards(outcome.GrantedAssets, dropSnapshot, eventCombatSnapshot),
            ["user_status"] = status(afterPlayer, outcome.AfterStamina, outcome.AfterAssets),
            ["before_user_status"] = status(
                beforePlayer,
                outcome.BeforeStamina,
                outcome.BeforeAssets),
            ["before_user_units"] = units(beforePlayer),
            ["user_units"] = units(afterPlayer),
            ["user_items"] = PlayerProtocolProjection.BuildUserItems(
                afterPlayer,
                outcome.AfterAssets),
            ["stage_mission_statuses"] = BuildMissionStatuses(outcome.MissionMask),
            ["released_stage_ids"] = isVictory
                ? BattleSettlementStagePolicy.IsEventStage(stageId)
                    ? new JsonArray((outcome.IsFirstClear ? eventReleasedStageIds ?? [] : [])
                        .Select(id => (JsonNode?)JsonValue.Create(id.ToString(CultureInfo.InvariantCulture)))
                        .ToArray())
                    : StageClearUnlockProjection.BuildReleasedStageIds(
                        stageId,
                        questOptions.GetPublishedStageIds())
                : new JsonArray(),
            ["released_episode_ids"] = isVictory
                ? StageClearUnlockProjection.BuildReleasedEpisodeIds(
                    stageId,
                    completedEpisodeIds,
                    releasedEpisodeIds)
                : new JsonArray(),
            ["is_first_clear"] = outcome.IsFirstClear ? "1" : "0",
            ["skipped_stage_info"] = new JsonArray(outcome.SkippedStages.Select(stage =>
                (JsonNode?)new JsonObject
                {
                    ["stage_id"] = stage.StageId.ToString(CultureInfo.InvariantCulture),
                    ["stage_mission_statuses"] = BuildMissionStatuses(stage.MissionMask)
                }).ToArray()),
            ["extends_rewards"] = eventPoint is null
                ? null
                : EventProgressProtocolProjection.BuildExtendedRewards(eventPoint)
        };
        if (eventPoint is not null)
        {
            body["user_events"] = EventProgressProtocolProjection.BuildUserEvents([eventPoint.After]);
        }
        if (dropSnapshot?.Grants.Any(grant => grant.AnyType == 10201) == true)
            body["user_treasures"] = RuinInventoryProtocolProjection.BuildUserTreasures(outcome.AfterAssets);

        return body;
    }

    private static PlayerRecord ApplyGrowthProjection(
        PlayerRecord player,
        BattleGrowthSettlement? growth,
        bool useAfterState)
    {
        if (growth is null)
        {
            return player;
        }

        var playerState = useAfterState ? growth.AfterPlayer : growth.BeforePlayer;
        return player with
        {
            UserRank = playerState.Rank,
            UserExp = playerState.Exp,
            Units = (useAfterState ? growth.AfterUnits : growth.BeforeUnits).ToArray()
        };
    }

    internal static JsonArray BuildGrantedMissionRewards(
        IReadOnlyList<PlayerAssetLedgerEntry> grantedAssets,
        EventBattleCombatSnapshot? eventCombatSnapshot = null)
    {
        var rewards = new JsonArray();
        foreach (var grant in grantedAssets)
        {
            var sourceKind = MainlineChapterBatchClearPolicy.CanonicalSourceKind(grant.SourceKind);
            var rewardType = (sourceKind, grant.SourceId) switch
            {
                ("mission", FirstNormalStageSettlementPolicy.VictoryMissionId) => 10,
                ("mission", FirstNormalStageSettlementPolicy.ThreeSurvivorsMissionId) => 20,
                ("mission", FirstNormalStageSettlementPolicy.FourSurvivorsMissionId) => 30,
                ("mission_all", _) => 40,
                _ => 0
            };
            if (sourceKind == "mission" && eventCombatSnapshot?.MissionRewards is { } frozenMissions)
                rewardType = (frozenMissions.FirstOrDefault(mission => mission.MissionId == grant.SourceId)?.Slot ?? 0) * 10;
            if (rewardType == 0)
            {
                if (sourceKind is "mission" or "mission_all")
                {
                    throw new InvalidOperationException(
                        $"Unsupported mission reward source {grant.SourceKind}/{grant.SourceId}.");
                }

                continue;
            }

            rewards.Add(new JsonObject
            {
                ["reward_type"] = rewardType.ToString(CultureInfo.InvariantCulture),
                ["any_type"] = grant.AssortmentType.ToString(CultureInfo.InvariantCulture),
                ["any_id"] = grant.AssetId.ToString(CultureInfo.InvariantCulture),
                ["any_num"] = grant.Delta.ToString(CultureInfo.InvariantCulture),
                ["added_num"] = "0",
                ["is_boost_skill_base"] = "0",
                ["is_hidden"] = "0"
            });
        }

        return rewards;
    }

    internal static JsonArray BuildGrantedBattleRewards(
        IReadOnlyList<PlayerAssetLedgerEntry> grantedAssets,
        OrdinaryBattleDropSnapshot? dropSnapshot,
        EventBattleCombatSnapshot? eventCombatSnapshot = null)
    {
        var rewards = BuildGrantedMissionRewards(grantedAssets, eventCombatSnapshot);
        if (dropSnapshot is null)
        {
            return rewards;
        }

        foreach (var grant in dropSnapshot.Grants.OrderBy(grant => grant.Ordinal))
        {
            if (ExpeditionDrawingSelectionPolicy.IsDisabled(grant.AnyType, grant.AnyId)) continue;
            var bonus = grantedAssets.SingleOrDefault(row => row.SourceKind == BattleStartMechanismPolicy.CoinBonusSource &&
                row.SourceKey.EndsWith($":drop:{grant.Ordinal}:{grant.BoxId}:{grant.ElementId}:skill-coin", StringComparison.Ordinal));
            rewards.Add(new JsonObject
            {
                ["reward_type"] = grant.IsAdditionalSkillReward ? "70" : grant.EventBonusDrawOrdinal > 0 ? "60" : "50",
                ["any_type"] = grant.AnyType.ToString(CultureInfo.InvariantCulture),
                ["any_id"] = grant.AnyId.ToString(CultureInfo.InvariantCulture),
                ["any_num"] = grant.AnyNum.ToString(CultureInfo.InvariantCulture),
                ["added_num"] = "0",
                ["is_boost_skill_base"] = bonus is null ? "0" : "1",
                ["is_hidden"] = "0"
            });
            if (bonus is not null)
                rewards.Add(new JsonObject
                {
                    ["reward_type"] = grant.EventBonusDrawOrdinal > 0 ? "80" : "70",
                    ["any_type"] = bonus.AssortmentType.ToString(CultureInfo.InvariantCulture),
                    ["any_id"] = bonus.AssetId.ToString(CultureInfo.InvariantCulture),
                    ["any_num"] = bonus.Delta.ToString(CultureInfo.InvariantCulture),
                    ["added_num"] = "0", ["is_boost_skill_base"] = "0", ["is_hidden"] = "0"
                });
        }

        return rewards;
    }

    private sealed record FrozenBattleUnitProjection(
        PlayerRecord Player,
        IReadOnlyList<PlayerUnitSkillRecord> SkillOverrides);

    private static JsonArray BuildMissionStatuses(int missionMask) =>
        new(
            FirstNormalStageSettlementPolicy
                .ToMissionStatuses(missionMask)
                .Select(status => (JsonNode?)JsonValue.Create(status))
                .ToArray());

    private static void RequireExactKeys(
        JsonObject value,
        IReadOnlySet<string> requiredKeys,
        string code)
    {
        if (value.Count != requiredKeys.Count ||
            value.Any(property => !requiredKeys.Contains(property.Key)))
        {
            throw new ProtocolException(code, "The battle finish request has an unsupported shape.");
        }
    }

    private static int RequireInt(JsonObject value, string propertyName, string code)
    {
        if (value[propertyName] is JsonValue scalar && scalar.TryGetValue<int>(out var integer))
        {
            return integer;
        }

        throw new ProtocolException(code, $"The battle finish request requires integer '{propertyName}'.");
    }

    private static long RequireLong(JsonObject value, string propertyName, string code)
    {
        if (value[propertyName] is JsonValue scalar)
        {
            if (scalar.TryGetValue<long>(out var longValue))
            {
                return longValue;
            }

            if (scalar.TryGetValue<int>(out var intValue))
            {
                return intValue;
            }
        }

        throw new ProtocolException(code, $"The battle finish request requires integer '{propertyName}'.");
    }

    internal static void ValidateSummonedUnits(JsonNode? node, IReadOnlyList<BattleDeckPositionSnapshot> deck)
    {
        if (node is not JsonArray summons) throw InvalidSummons();
        var participants = deck.Select(position => position.UnitId).ToHashSet();
        foreach (var entry in summons)
        {
            if (entry is not JsonObject unit || unit.Count != 4 ||
                unit.Any(property => property.Key is not ("summoner_unit_id" or "unit_id" or "life" or "hp")) ||
                !TryReadNumber(unit["summoner_unit_id"], out var summoner, out var fractionalSummoner) ||
                fractionalSummoner || summoner is < 1 or > int.MaxValue ||
                !participants.Contains((int)summoner) ||
                !TryReadNumber(unit["unit_id"], out var summoned, out var fractionalUnit) ||
                fractionalUnit || summoned is < 1 or > int.MaxValue ||
                !NativeBattleSummonPolicy.IsAllowed((int)summoner, (int)summoned) ||
                !TryReadNumber(unit["hp"], out var hp, out _) || hp < 0 ||
                !TryReadNumber(unit["life"], out var life, out _) || life < 0)
                throw InvalidSummons();
        }
        // Summons are combat results only. Owned-unit growth and mission survivor
        // counts continue to use the frozen starting deck, never these entries.
    }

    private static ProtocolException InvalidSummons() => new(
        "unsupported_battle_finish_summons", "召唤结果与本场冻结队伍或原生召唤关系不一致。");

    /// <summary>
    /// Reads a finite JSON number without truncating its sign or positive fraction.
    /// Identity fields reject <paramref name="wasFractional"/>; HP and rescue
    /// counters retain fractional values for validation and survivor counting.
    /// </summary>
    private static bool TryReadNumber(JsonNode? node, out double value, out bool wasFractional)
    {
        value = 0;
        wasFractional = false;
        if (node is not JsonValue scalar)
        {
            return false;
        }

        if (scalar.TryGetValue<int>(out var intValue))
        {
            value = intValue;
            return true;
        }

        if (scalar.TryGetValue<long>(out var longValue))
        {
            value = longValue;
            return true;
        }

        if (!scalar.TryGetValue<double>(out var doubleValue) ||
            double.IsNaN(doubleValue) ||
            double.IsInfinity(doubleValue) ||
            doubleValue < long.MinValue ||
            doubleValue > long.MaxValue)
        {
            return false;
        }

        value = doubleValue;
        wasFractional = doubleValue != Math.Truncate(doubleValue);
        return true;
    }

    private static string RequireString(JsonObject value, string propertyName, string code)
    {
        if (value[propertyName] is JsonValue scalar &&
            scalar.TryGetValue<string>(out var text) &&
            !string.IsNullOrWhiteSpace(text))
        {
            return text;
        }

        throw new ProtocolException(code, $"The battle finish request requires string '{propertyName}'.");
    }

    private async Task<StoryReleaseState> LoadStoryReleaseStateAsync(
        long userId,
        CancellationToken cancellationToken)
    {
        var progressTask = storyStore.ListProgressAsync(userId, cancellationToken);
        var catalogTask = storyStore.ListChaptersAsync(cancellationToken);
        var progress = await progressTask;
        var catalog = await catalogTask;
        return new StoryReleaseState(
            progress.Where(entry => entry.IsCompleted)
                .Select(entry => entry.EpisodeId)
                .ToHashSet(),
            catalog.SelectMany(chapter => chapter.Episodes)
                .Where(episode => episode.IsReleased)
                .Select(episode => episode.EpisodeId)
                .ToHashSet());
    }

    private sealed record StoryReleaseState(
        IReadOnlySet<int> CompletedEpisodeIds,
        IReadOnlySet<int> ReleasedEpisodeIds);

    // The rule names which structural assumption failed. It is a static name only;
    // request values never reach the log.
    private static ProtocolException InvalidUnits(string? rule = null) =>
        new(
            "invalid_battle_finish_units",
            "Battle finish units must exactly match the frozen start deck and captured result shape.")
        {
            DiagnosticRule = rule
        };

    private static ProtocolException InvalidEnemies() =>
        new(
            "invalid_battle_finish_enemies",
            "The captured player-team result requires unique enemy positions with zero HP.");
}
