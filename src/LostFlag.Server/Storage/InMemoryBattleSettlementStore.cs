using LostFlag.Server.Application;

namespace LostFlag.Server.Storage;

internal sealed class InMemoryBattleSettlementStore(
    IInMemoryPlayerSessionGate? playerSessionGate = null,
    Func<long, PlayerAssetBalances>? initialAssetsFactory = null,
    RecoveredEventCatalog? recoveredEventCatalog = null,
    RecoveredEventPointCatalog? recoveredEventPointCatalog = null,
    MainlineStageLedgerCatalog? mainlineStageLedger = null,
    OrdinaryMainlineDropCatalog? ordinaryMainlineDropCatalog = null,
    BattleGrowthCatalog? battleGrowthCatalog = null,
    TimeProvider? timeProvider = null,
    UnitSkillLevelUpCatalog? skillCatalog = null,
    EventBattleDropCatalog? eventDropCatalog = null,
    EventActivityProfileCatalog? activityProfiles = null) :
    IBattleSettlementStore,
    IUnitSkillLevelUpStore,
    IUnitExpItemUseStore,
    IUnitRankUpStore,
    IUnitPromotionStore,
    IPlayerAssetTransactionStore,
    IPlayerGrowthEquipmentReader,
    IEventShopAssetGrantStore,
    IPlayerStaminaRecoveryStore,
    IOrdinaryBattleSkipStore,
    IExpeditionStore
{
    private sealed record Ticket(
        Guid TicketId,
        long UserId,
        string SessionFingerprint,
        int StageId,
        IReadOnlyList<BattleDeckPositionSnapshot> Deck,
        string RequestFingerprint,
        DateTimeOffset StartedAtUtc,
        int ReservedStamina,
        int? EventGroupId,
        int EventPointDelta,
        BattleStageRewardSnapshot? RewardSnapshot,
        Guid? ContentReleaseRevisionId,
        string? GrowthRevision,
        BattleStageCombatSnapshot? CombatSnapshot,
        EventBattleCombatSnapshot? EventCombatSnapshot,
        OrdinaryBattleDropSnapshot? DropSnapshot,
        bool IsCompleted,
        string? CompletedRequestFingerprint,
        string? StoredResponseJson,
        DateTimeOffset? CompletedAtUtc);

    private sealed record StoredAssetTransaction(
        string RequestFingerprint,
        PlayerAssetBalances BeforeAssets,
        PlayerAssetBalances AfterAssets,
        string ResponseJson);

    private sealed record StoredBattleSkipOperation(
        Guid OperationId,
        long UserId,
        string? ClientOperationId,
        string RequestFingerprint,
        string ResponseJson,
        DateTimeOffset CompletedAtUtc);

    private sealed record StoredExpeditionItemUseOperation(
        string RequestFingerprint, string ResponseJson, DateTimeOffset CreatedAtUtc, string? LegacyRunPrefix);

    private readonly object sync = new();
    private readonly Dictionary<(long UserId, string SessionFingerprint), Ticket> tickets = [];
    private readonly Dictionary<long, (int Max, int Current, int Reserved)> stamina = [];

    /// <summary>
    /// Natural-recovery bookkeeping, kept beside <see cref="stamina"/> rather
    /// than inside it so the tuple shape every settlement path already uses
    /// stays unchanged. Mirrors the player_battle_stamina.updated_at column the
    /// Postgres store settles against.
    /// </summary>
    private readonly Dictionary<long, (DateTimeOffset Anchor, int ElapsedSeconds)>
        staminaRecovery = [];
    private readonly Dictionary<Guid, StoredBattleSkipOperation> battleSkipOperations = [];
    private readonly Dictionary<
        (long UserId, int StageId),
        (int ClearCount, int MissionMask, DateTimeOffset FirstClearedAt, DateTimeOffset UpdatedAt)> stageProgress = [];
    private readonly Dictionary<(long UserId, int EventGroupId), PlayerEventProgressState> eventProgress = [];
    private readonly Dictionary<(long UserId, long AuthId), ExpeditionRequestState> expeditionRequests = [];
    private readonly Dictionary<(long UserId, string Key), (long AuthId, Guid RunId, string Response)> expeditionDiscards = [];
    private readonly List<BattleRewardLedgerEntry> rewardLedger = [];
    private readonly List<PlayerAssetLedgerEntry> assetLedger = [];
    private readonly HashSet<(long UserId, string SourceKey)> assetLedgerSources = [];
    private readonly Dictionary<(long UserId, int AssortmentType, long AssetId), long> assetBalances = [];
    private readonly HashSet<long> materializedAssetUsers = [];
    private readonly Dictionary<(long UserId, string OperationKey), StoredAssetTransaction>
        assetTransactions = [];
    private readonly Dictionary<(long UserId, string OperationId), StoredExpeditionItemUseOperation>
        expeditionItemUseOperations = [];
    private readonly Dictionary<(long UserId, int UnitId, int LearningType, int SkillSlot), PlayerUnitSkillRecord>
        unitSkills = [];
    private readonly Dictionary<(long UserId, string OperationId), StoredUnitSkillLevelUpOperation>
        skillLevelUpOperations = [];
    private readonly Dictionary<(long UserId, string OperationId), StoredUnitExpItemUseOperation>
        expItemOperations = [];
    private readonly Dictionary<(long UserId, string OperationId), StoredUnitRankUpOperation>
        rankUpOperations = [];
    private readonly Dictionary<(long UserId, string OperationId), StoredUnitPromotionOperation>
        promotionOperations = [];
    private readonly Dictionary<(long UserId, string OperationId), StoredStaminaRecoveryOperation>
        staminaRecoveryOperations = [];
    private readonly Dictionary<
        (long UserId, string RequestFingerprint),
        StoredStaminaRecoveryOperation> staminaRecoveryLegacyReplays = [];

    /// <summary>
    /// Completed precious-coin charges, the in-memory stand-in for the journal's
    /// (user_id, business_date, precious_coin_count) columns. Keyed by operation so a
    /// replayed request is counted once.
    /// </summary>
    private readonly HashSet<(long UserId, DateOnly BusinessDate, string OperationId, int Charges)>
        staminaRecoveryPreciousCoinCharges = [];
    private readonly TimeProvider clock = timeProvider ?? TimeProvider.System;
    private UnitSkillLevelUpCatalog SkillCatalog =>
        skillCatalog ?? UnitSkillLevelUpCatalog.EmbeddedDefault;
    private EventActivityProfileCatalog ActivityProfiles =>
        activityProfiles ?? EventActivityProfileCatalog.Default;
    private long nextExpeditionAuthId = 1_000_000_000;

    public string ProviderName => "InMemory";

    public Task InitializeAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.CompletedTask;
    }

    public Task<PersistentBattleTicketStartResult> StartAsync(
        long userId,
        string sessionId,
        int stageId,
        IReadOnlyList<BattleDeckPositionSnapshot> deck,
        string requestFingerprint,
        DateTimeOffset startedAtUtc,
        CancellationToken cancellationToken,
        bool allowSameSessionRepeat = false,
        int? staminaCost = null,
        Guid? contentReleaseRevisionId = null,
        string? growthRevision = null,
        PlayerRecord? playerSnapshot = null,
        BattleStageCombatSnapshot? combatSnapshot = null,
        Func<OrdinaryBattleDropSnapshot>? dropSnapshotFactory = null,
        bool importLegacyTicketWithoutDropSnapshot = false,
        EventBattleCombatSnapshot? eventCombatSnapshot = null,
        Func<IReadOnlyList<BattleDeckPositionSnapshot>, OrdinaryBattleDropSnapshot>? frozenDeckDropSnapshotFactory = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!BattleSettlementStagePolicy.IsSupported(stageId, mainlineStageLedger))
        {
            throw new ArgumentOutOfRangeException(nameof(stageId));
        }

        lock (sync)
        {
            ExpireTickets(startedAtUtc);
            var key = (userId, Fingerprint(sessionId));
            ReleaseOtherSessionTickets(userId, key.Item2);
            if (tickets.TryGetValue(key, out var existing) && !existing.IsCompleted)
            {
                return Task.FromResult(new PersistentBattleTicketStartResult(
                    string.Equals(existing.RequestFingerprint, requestFingerprint, StringComparison.Ordinal)
                        ? PersistentBattleTicketStartStatus.Replayed
                        : PersistentBattleTicketStartStatus.AlreadyActive,
                    existing.TicketId));
            }

            if (existing?.IsCompleted == true && !allowSameSessionRepeat)
            {
                return Task.FromResult(new PersistentBattleTicketStartResult(
                    PersistentBattleTicketStartStatus.AlreadyCompleted,
                    existing.TicketId));
            }

            var current = ResolveStartStamina(
                userId,
                growthRevision,
                playerSnapshot,
                battleGrowthCatalog);
            var effectiveStaminaCost = BattleSettlementStagePolicy.ResolveStaminaCost(
                stageId,
                stageProgress.TryGetValue((userId, stageId), out var progress) &&
                progress.ClearCount > 0,
                staminaCost,
                recoveredEventCatalog,
                mainlineStageLedger);
            effectiveStaminaCost = BattleStartMechanismPolicy.StaminaCost(
                effectiveStaminaCost, deck.Select(position => position.UnitId));
            if (current.Current - current.Reserved < effectiveStaminaCost)
            {
                return Task.FromResult(new PersistentBattleTicketStartResult(
                    PersistentBattleTicketStartStatus.InsufficientStamina,
                    null));
            }

            var ticketId = Guid.NewGuid();
            var eventPointRule = recoveredEventPointCatalog?.TryGetStage(stageId, out var recoveredRule) == true
                ? recoveredRule
                : null;
            if (BattleSettlementStagePolicy.IsEventStage(stageId) && eventPointRule is null)
            {
                throw new InvalidOperationException(
                    "A recovered event stage cannot start without its exact settlement rule.");
            }
            if (eventPointRule is not null && eventCombatSnapshot is not null)
            {
                var pointBreakdown = EventPointBonusPolicy.CalculateBreakdown(
                    eventPointRule,
                    deck,
                    ActivityProfiles,
                    eventCombatSnapshot.ActivityStartsAtUtc);
                eventCombatSnapshot = eventCombatSnapshot with
                {
                    BaseEventPoint = pointBreakdown.BaseReward,
                    BonusEventPoint = pointBreakdown.BonusReward
                };
            }
            var rewardSnapshot = BattleSettlementStagePolicy.ResolveRewardSnapshot(
                stageId,
                recoveredEventPointCatalog,
                mainlineStageLedger);
            combatSnapshot ??= BattleStageCombatSnapshotPolicy.ResolveMainline(
                stageId,
                mainlineStageLedger);
            if (combatSnapshot is not null &&
                !BattleStageCombatSnapshotPolicy.IsComplete(combatSnapshot, stageId))
            {
                throw new InvalidOperationException(
                    "A battle start supplied an incomplete combat snapshot.");
            }

            if (contentReleaseRevisionId is not null &&
                MainlineReleaseCatalog.IsManagedStage(stageId) &&
                combatSnapshot is null)
            {
                throw new InvalidOperationException(
                    "A published mainline battle cannot start without its combat snapshot.");
            }

            if (BattleSettlementStagePolicy.IsEventStage(stageId) &&
                !EventBattleCombatSnapshotPolicy.IsComplete(eventCombatSnapshot, stageId))
            {
                throw new InvalidOperationException(
                    "A recovered event battle cannot start without its combat snapshot.");
            }

            if (!BattleSettlementStagePolicy.IsEventStage(stageId) &&
                eventCombatSnapshot is not null)
            {
                throw new InvalidOperationException(
                    "Only a recovered event battle may carry an event combat snapshot.");
            }

            var isPublishedMainline = contentReleaseRevisionId is not null &&
                MainlineReleaseCatalog.IsManagedStage(stageId);
            // The ordinary-drop Master does not cover every natively published
            // stage. A published stage outside that slice grants no items, so it
            // legitimately starts without a drop snapshot.
            var carriesOrdinaryDrops = isPublishedMainline &&
                ordinaryMainlineDropCatalog is not null &&
                ordinaryMainlineDropCatalog.TryGetStage(stageId, out _);
            var carriesEventDrops = eventDropCatalog?.TryGetStage(stageId, out _) == true;
            if (importLegacyTicketWithoutDropSnapshot &&
                (!isPublishedMainline || dropSnapshotFactory is not null))
            {
                throw new InvalidOperationException(
                    "Only an imported published-mainline fixture may omit its drop snapshot.");
            }

            if (carriesOrdinaryDrops &&
                dropSnapshotFactory is null &&
                frozenDeckDropSnapshotFactory is null &&
                !importLegacyTicketWithoutDropSnapshot)
            {
                throw new InvalidOperationException(
                    "A published mainline battle cannot start without its ordinary-drop snapshot.");
            }

            if (carriesEventDrops && dropSnapshotFactory is null && frozenDeckDropSnapshotFactory is null)
            {
                throw new InvalidOperationException(
                    "An event battle cannot start without its event-drop snapshot.");
            }

            var dropSnapshot = frozenDeckDropSnapshotFactory?.Invoke(deck) ?? dropSnapshotFactory?.Invoke();
            if (dropSnapshot is not null && !IsCompleteDropSnapshot(dropSnapshot, stageId))
            {
                throw new InvalidOperationException(
                    "A battle start supplied an incomplete drop snapshot.");
            }

            // A completed ticket remains replayable until the client starts a
            // new attempt. The recovered wire has no attempt ID, so the newest
            // start becomes the sole finish target for this session.
            tickets[key] = new Ticket(
                ticketId,
                userId,
                key.Item2,
                stageId,
                ActiveBattleTicketStore.CloneDeck(deck),
                requestFingerprint,
                startedAtUtc,
                effectiveStaminaCost,
                eventPointRule is null ? null : LaunchEventMissionCatalog.ResolveMissionFamily(eventPointRule.EventGroupId),
                EventPointBonusPolicy.Calculate(eventPointRule, deck, ActivityProfiles,
                    eventCombatSnapshot?.ActivityStartsAtUtc, eventCombatSnapshot?.ActivityEndsAtUtc, startedAtUtc),
                rewardSnapshot,
                contentReleaseRevisionId,
                growthRevision,
                combatSnapshot is null
                    ? null
                    : BattleStageCombatSnapshotPolicy.Clone(combatSnapshot),
                eventCombatSnapshot is null
                    ? null
                    : EventBattleCombatSnapshotPolicy.Clone(eventCombatSnapshot),
                dropSnapshot is null
                    ? null
                    : OrdinaryBattleDropSnapshotPolicy.Clone(dropSnapshot),
                false,
                null,
                null,
                null);
            stamina[userId] = (
                current.Max,
                current.Current,
                current.Reserved + effectiveStaminaCost);
            return Task.FromResult(new PersistentBattleTicketStartResult(
                PersistentBattleTicketStartStatus.Created,
                ticketId));
        }
    }

    public Task<BattleTicketSnapshot?> GetTicketAsync(
        long userId,
        string sessionId,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (sync)
        {
            ExpireTickets(nowUtc);
            var key = (userId, Fingerprint(sessionId));
            if (!tickets.TryGetValue(key, out var ticket))
            {
                return Task.FromResult<BattleTicketSnapshot?>(null);
            }

            return Task.FromResult<BattleTicketSnapshot?>(Snapshot(ticket));
        }
    }

    public Task<PersistentBattleFinishResult> FinishAsync(
        long userId,
        string sessionId,
        Guid ticketId,
        string requestFingerprint,
        int missionMask,
        DateTimeOffset finishedAtUtc,
        Func<BattleSettlementOutcome, string> responseFactory,
        CancellationToken cancellationToken,
        PlayerRecord? playerSnapshot = null,
        IReadOnlyCollection<int>? skippedStageIds = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(responseFactory);
        if ((missionMask & ~7) != 0 || (missionMask & 1) == 0)
        {
            throw new ArgumentOutOfRangeException(nameof(missionMask));
        }

        if (playerSnapshot is not null)
        {
            if (playerSessionGate is not IInMemoryPlayerMutationSessionGate mutationGate)
            {
                throw new InvalidOperationException(
                    "Player-aware in-memory battle settlement requires the player mutation gate.");
            }

            return mutationGate.ExecuteAuthorizedPlayerMutationAsync(
                userId,
                playerSnapshot.AccessToken,
                sessionId,
                playerSnapshot.DeviceUuid,
                player =>
                {
                    lock (sync)
                    {
                        var completed = FinishLocked(
                            userId,
                            sessionId,
                            ticketId,
                            requestFingerprint,
                            missionMask,
                            finishedAtUtc,
                            responseFactory,
                            player,
                            skippedStageIds);
                        return new InMemoryAuthorizedPlayerMutation<PersistentBattleFinishResult>(
                            completed.UpdatedPlayer ?? player,
                            completed.Result);
                    }
                },
                () => new PersistentBattleFinishResult(
                    PersistentBattleFinishStatus.Missing,
                    null,
                    null),
                cancellationToken);
        }

        lock (sync)
        {
            return Task.FromResult(FinishLocked(
                userId,
                sessionId,
                ticketId,
                requestFingerprint,
                missionMask,
                finishedAtUtc,
                responseFactory,
                player: null,
                skippedStageIds: skippedStageIds).Result);
        }
    }

    public Task<PersistentBattleFinishResult> FinishDefeatAsync(
        long userId,
        string sessionId,
        Guid ticketId,
        string requestFingerprint,
        DateTimeOffset finishedAtUtc,
        Func<BattleSettlementOutcome, string> responseFactory,
        CancellationToken cancellationToken,
        PlayerRecord? playerSnapshot = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(responseFactory);

        if (playerSnapshot is not null)
        {
            if (playerSessionGate is not IInMemoryPlayerMutationSessionGate mutationGate)
            {
                throw new InvalidOperationException(
                    "Player-aware in-memory battle settlement requires the player mutation gate.");
            }

            return mutationGate.ExecuteAuthorizedPlayerMutationAsync(
                userId,
                playerSnapshot.AccessToken,
                sessionId,
                playerSnapshot.DeviceUuid,
                player =>
                {
                    lock (sync)
                    {
                        return new InMemoryAuthorizedPlayerMutation<PersistentBattleFinishResult>(
                            player,
                            FinishDefeatLocked(
                                userId,
                                sessionId,
                                ticketId,
                                requestFingerprint,
                                finishedAtUtc,
                                responseFactory));
                    }
                },
                () => new PersistentBattleFinishResult(
                    PersistentBattleFinishStatus.Missing,
                    null,
                    null),
                cancellationToken);
        }

        lock (sync)
        {
            return Task.FromResult(FinishDefeatLocked(
                userId,
                sessionId,
                ticketId,
                requestFingerprint,
                finishedAtUtc,
                responseFactory));
        }
    }

    private PersistentBattleFinishResult FinishDefeatLocked(
        long userId,
        string sessionId,
        Guid ticketId,
        string requestFingerprint,
        DateTimeOffset finishedAtUtc,
        Func<BattleSettlementOutcome, string> responseFactory)
    {
        ExpireTickets(finishedAtUtc);
        var key = (userId, Fingerprint(sessionId));
        if (!tickets.TryGetValue(key, out var ticket))
        {
            return new PersistentBattleFinishResult(
                PersistentBattleFinishStatus.Missing,
                null,
                null);
        }

        if (ticket.TicketId != ticketId)
        {
            return new PersistentBattleFinishResult(
                PersistentBattleFinishStatus.Superseded,
                null,
                null);
        }

        if (ticket.IsCompleted)
        {
            var isReplay = string.Equals(
                ticket.CompletedRequestFingerprint,
                requestFingerprint,
                StringComparison.Ordinal);
            return new PersistentBattleFinishResult(
                isReplay ? PersistentBattleFinishStatus.Replayed : PersistentBattleFinishStatus.AlreadyCompleted,
                isReplay ? ticket.StoredResponseJson : null,
                null);
        }

        var current = GetStamina(userId);
        if (current.Current < ticket.ReservedStamina || current.Reserved < ticket.ReservedStamina)
        {
            throw new InvalidOperationException(
                "The active battle ticket has no valid stamina reservation.");
        }

        var before = ToState(current, userId);
        var after = new BattleStaminaState(
            current.Max,
            current.Current,
            current.Reserved - ticket.ReservedStamina,
            before.RecoveryElapsedSeconds);
        var assets = GetAssets(userId);
        var missionMask = stageProgress.TryGetValue((userId, ticket.StageId), out var progress)
            ? progress.MissionMask
            : 0;
        var outcome = new BattleSettlementOutcome(
            false,
            before,
            after,
            missionMask,
            assets,
            assets,
            Array.Empty<PlayerAssetLedgerEntry>(),
            null,
            null,
            GetUnitSkills(userId));
        var responseJson = responseFactory(outcome);
        if (string.IsNullOrWhiteSpace(responseJson))
        {
            throw new InvalidOperationException("Battle settlement responses must be stored as non-empty JSON.");
        }

        stamina[userId] = (after.MaxStamina, after.CurrentStamina, after.ReservedStamina);
        tickets[key] = ticket with
        {
            IsCompleted = true,
            CompletedRequestFingerprint = requestFingerprint,
            StoredResponseJson = responseJson,
            CompletedAtUtc = finishedAtUtc
        };
        return new PersistentBattleFinishResult(
            PersistentBattleFinishStatus.Completed,
            responseJson,
            outcome);
    }

    private (PlayerRecord? UpdatedPlayer, PersistentBattleFinishResult Result) FinishLocked(
        long userId,
        string sessionId,
        Guid ticketId,
        string requestFingerprint,
        int missionMask,
        DateTimeOffset finishedAtUtc,
        Func<BattleSettlementOutcome, string> responseFactory,
        PlayerRecord? player,
        IReadOnlyCollection<int>? skippedStageIds)
    {
        ExpireTickets(finishedAtUtc);
        var key = (userId, Fingerprint(sessionId));
        if (!tickets.TryGetValue(key, out var ticket))
        {
            return (player, new PersistentBattleFinishResult(
                PersistentBattleFinishStatus.Missing,
                null,
                null));
        }

        if (ticket.TicketId != ticketId)
        {
            return (player, new PersistentBattleFinishResult(
                PersistentBattleFinishStatus.Superseded,
                null,
                null));
        }

        if (ticket.IsCompleted)
        {
            var status = string.Equals(
                ticket.CompletedRequestFingerprint,
                requestFingerprint,
                StringComparison.Ordinal)
                ? PersistentBattleFinishStatus.Replayed
                : PersistentBattleFinishStatus.AlreadyCompleted;
            return (player, new PersistentBattleFinishResult(
                status,
                status == PersistentBattleFinishStatus.Replayed ? ticket.StoredResponseJson : null,
                null));
        }

        var linkedStageIds = MainlineChapterBatchClearPolicy.ResolveStageIds(
            ticket.StageId, skippedStageIds, mainlineStageLedger, missionMask);

        var current = GetStamina(userId);
        var before = ToState(current, userId);
        var beforeAssets = GetAssets(userId);
        var progressKey = (userId, ticket.StageId);
        var isFirstClear = !stageProgress.ContainsKey(progressKey);
        var now = finishedAtUtc;
        var previous = stageProgress.TryGetValue(progressKey, out var existingProgress)
            ? existingProgress
            : default;
        var persistedMissionMask = BattleSettlementStagePolicy.GetPersistedMissionMask(
            ticket.StageId,
            missionMask,
            ticket.CombatSnapshot);
        var previousMissionMask = previous.MissionMask;
        var cumulativeMissionMask = previous.MissionMask | persistedMissionMask;
        var newlyCompletedMask = persistedMissionMask & ~previousMissionMask;
        var allMissionsNewlyCompleted =
            previousMissionMask != 7 && cumulativeMissionMask == 7;
        var linkedRewardEntries = linkedStageIds.SelectMany(stageId =>
            MainlineChapterBatchClearPolicy.BuildRewardEntries(
                ticket.TicketId, userId, stageId,
                stageProgress.TryGetValue((userId, stageId), out var linkedProgress)
                    ? linkedProgress.MissionMask : 0,
                persistedMissionMask, now, mainlineStageLedger)).ToArray();
        var linkedFirstClearExperience = linkedRewardEntries
            .Where(entry => entry.SourceKind == "first_clear").Sum(entry => entry.Amount);
        var growthReward = MainlineChapterBatchClearPolicy.IncludeFirstClearExperience(
            ticket.RewardSnapshot, isFirstClear, linkedFirstClearExperience);
        var growth = ticket.GrowthRevision is null
            ? null
            : BattleGrowthPolicy.Apply(
                player ?? throw new InvalidOperationException(
                    "A growth-enabled battle finish requires the authorized player snapshot."),
                BattleUnitStateSnapshotPolicy.GetOwnedGrowthRecipientIds(ticket.Deck),
                growthReward,
                isFirstClear || linkedFirstClearExperience > 0,
                ticket.GrowthRevision,
                battleGrowthCatalog ?? throw new InvalidOperationException(
                    "The approved battle growth catalog is unavailable."),
                ticket.Deck.Select(position => position.UnitId), ticket.Deck);
        var after = new BattleStaminaState(
            growth?.AfterPlayer.MaxStamina ?? current.Max,
            current.Current - ticket.ReservedStamina,
            current.Reserved - ticket.ReservedStamina);
        var ledgerEntries = ticket.RewardSnapshot is not null
            ? BuildRewardLedgerEntries(
                ticket,
                isFirstClear,
                newlyCompletedMask,
                allMissionsNewlyCompleted,
                now)
            : Array.Empty<BattleRewardLedgerEntry>();
        ledgerEntries = ledgerEntries.Concat(linkedRewardEntries).ToArray();
        var rewardAssets = ledgerEntries
            .Where(entry => PlayerAssetPolicy.IsAssetized(entry, mainlineStageLedger, ticket.EventCombatSnapshot))
            .Select(entry => PlayerAssetPolicy.ToAssetLedgerEntry(entry, mainlineStageLedger, ticket.EventCombatSnapshot))
            .ToArray();
        var dropAssets = PlayerAssetPolicy.ToOrdinaryBattleDropLedgerEntries(
            ticket.TicketId,
            userId,
            ticket.DropSnapshot,
            now);
        var grantedAssets = BattleStartMechanismPolicy.AddCoinBonus(rewardAssets.Concat(dropAssets).ToArray(), ticket.Deck);
        if (grantedAssets
                .Select(grant => grant.SourceKey)
                .Distinct(StringComparer.Ordinal)
                .Count() != grantedAssets.Length ||
            grantedAssets.Any(
                grant => assetLedgerSources.Contains((grant.UserId, grant.SourceKey))))
        {
            throw new InvalidOperationException("The battle settlement contains a duplicate asset source.");
        }

        var afterAssets = PlayerAssetPolicy.Apply(beforeAssets, grantedAssets);
        BattleEventPointSettlement? eventPointSettlement = null;
        if (ticket.EventGroupId is int eventGroupId && ticket.EventPointDelta > 0)
        {
            var eventKey = (userId, eventGroupId);
            var beforeEvent = eventProgress.TryGetValue(eventKey, out var persistedEvent)
                ? persistedEvent
                : new PlayerEventProgressState(eventGroupId, 0, 0);
            var afterEvent = beforeEvent with
            {
                EventPoint = checked(beforeEvent.EventPoint + ticket.EventPointDelta),
                TotalEventPoint = checked(beforeEvent.TotalEventPoint + ticket.EventPointDelta)
            };
            var pointBreakdown = EventPointBonusPolicy.ResolveBreakdown(
                recoveredEventPointCatalog?.TryGetStage(ticket.StageId, out var rule) == true
                    ? rule
                    : null,
                ticket.EventCombatSnapshot,
                ticket.EventPointDelta);
            eventPointSettlement = new BattleEventPointSettlement(
                eventGroupId,
                ticket.EventPointDelta,
                beforeEvent,
                afterEvent)
            {
                BaseReward = pointBreakdown.BaseReward,
                BonusReward = pointBreakdown.BonusReward
            };
        }

        var droppedExpeditionRequests = BuildDroppedExpeditionRequestsLocked(
            ticket,
            finishedAtUtc);

        var authoritativeUnitSkills = unitSkills
            .Where(entry => entry.Key.UserId == userId)
            .Select(entry => entry.Value)
            .OrderBy(entry => entry.UnitId)
            .ThenBy(entry => entry.LearningType)
            .ThenBy(entry => entry.SkillSlot)
            .ToArray();

        var outcome = new BattleSettlementOutcome(
            isFirstClear,
            before,
            after,
            cumulativeMissionMask,
            beforeAssets,
            afterAssets,
            grantedAssets,
            eventPointSettlement,
            growth,
            authoritativeUnitSkills)
        {
            SkippedStages = linkedStageIds.Select(stageId => new BattleSkippedStageSettlement(
                stageId, persistedMissionMask | (stageProgress.TryGetValue((userId, stageId),
                    out var linkedProgress) ? linkedProgress.MissionMask : 0))).ToArray()
        };
        var responseJson = responseFactory(outcome);
        if (string.IsNullOrWhiteSpace(responseJson))
        {
            throw new InvalidOperationException("Battle settlement responses must be stored as non-empty JSON.");
        }

        var updatedPlayer = ApplyGrowth(player, growth);
        stageProgress[progressKey] = (
            previous.ClearCount + 1,
            cumulativeMissionMask,
            previous.FirstClearedAt == default ? now : previous.FirstClearedAt,
            now);
        foreach (var skippedStageId in linkedStageIds)
        {
            var skippedKey = (userId, skippedStageId);
            var skipped = stageProgress.TryGetValue(skippedKey, out var existingSkipped)
                ? existingSkipped
                : default;
            stageProgress[skippedKey] = (
                Math.Max(skipped.ClearCount, 1),
                skipped.MissionMask | persistedMissionMask,
                skipped.FirstClearedAt == default ? now : skipped.FirstClearedAt,
                now);
        }
        stamina[userId] = (after.MaxStamina, after.CurrentStamina, after.ReservedStamina);
        rewardLedger.AddRange(ledgerEntries);
        assetLedger.AddRange(grantedAssets);
        foreach (var grant in grantedAssets)
        {
            assetLedgerSources.Add((grant.UserId, grant.SourceKey));
        }

        SetAssets(userId, afterAssets);
        foreach (var expeditionRequest in droppedExpeditionRequests)
        {
            expeditionRequests.Add(
                (expeditionRequest.UserId, expeditionRequest.AuthId),
                expeditionRequest);
        }

        if (droppedExpeditionRequests.Count > 0)
        {
            nextExpeditionAuthId = checked(
                droppedExpeditionRequests.Max(request => request.AuthId) + 1);
        }
        if (eventPointSettlement is not null)
        {
            eventProgress[(userId, eventPointSettlement.EventGroupId)] = eventPointSettlement.After;
        }

        tickets[key] = ticket with
        {
            IsCompleted = true,
            CompletedRequestFingerprint = requestFingerprint,
            StoredResponseJson = responseJson,
            CompletedAtUtc = now
        };
        return (updatedPlayer, new PersistentBattleFinishResult(
            PersistentBattleFinishStatus.Completed,
            responseJson,
            outcome));
    }

    private static PlayerRecord? ApplyGrowth(
        PlayerRecord? player,
        BattleGrowthSettlement? growth)
    {
        if (growth is null)
        {
            return player;
        }

        var current = player ?? throw new InvalidOperationException(
            "A growth settlement requires a player snapshot.");
        return current with
        {
            UserRank = growth.AfterPlayer.Rank,
            UserExp = growth.AfterPlayer.Exp,
            Units = growth.AfterUnits.ToArray()
        };
    }

    public Task<OrdinaryBattleSkipResult> SkipAsync(
        OrdinaryBattleSkipCommand command,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        OrdinaryBattleSkipPolicy.Validate(command);
        if (playerSessionGate is not IInMemoryPlayerMutationSessionGate mutationGate)
        {
            return Task.FromResult(new OrdinaryBattleSkipResult(
                OrdinaryBattleSkipStatus.Unauthorized,
                null,
                null));
        }

        return mutationGate.ExecuteAuthorizedPlayerMutationAsync(
            command.UserId,
            command.PlayerSnapshot.AccessToken,
            command.SessionId,
            command.PlayerSnapshot.DeviceUuid,
            player =>
            {
                lock (sync)
                {
                    var result = SkipLocked(command, player);
                    return new InMemoryAuthorizedPlayerMutation<OrdinaryBattleSkipResult>(
                        result.Player ?? player,
                        result);
                }
            },
            () => new OrdinaryBattleSkipResult(
                OrdinaryBattleSkipStatus.Unauthorized,
                null,
                null),
            cancellationToken);
    }

    public Task ExpireActiveBattleTicketsAsync(
        long userId,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (sync)
        {
            ExpireTickets(nowUtc, userId);
        }

        return Task.CompletedTask;
    }

    private OrdinaryBattleSkipResult SkipLocked(
        OrdinaryBattleSkipCommand command,
        PlayerRecord player)
    {
        var requestedAtUtc = command.RequestedAtUtc.ToUniversalTime();
        var replay = FindBattleSkipReplay(command);
        if (replay is not null)
        {
            if (!string.Equals(
                    replay.RequestFingerprint,
                    command.RequestFingerprint,
                    StringComparison.Ordinal))
            {
                return new OrdinaryBattleSkipResult(
                    OrdinaryBattleSkipStatus.Conflict,
                    null,
                    player);
            }

            return new OrdinaryBattleSkipResult(
                OrdinaryBattleSkipStatus.Replayed,
                replay.ResponseJson,
                player);
        }

        ExpireTickets(requestedAtUtc);
        ReleaseOtherSessionTickets(command.UserId, Fingerprint(command.SessionId));
        if (tickets.Values.Any(ticket => ticket.UserId == command.UserId && !ticket.IsCompleted))
        {
            return new OrdinaryBattleSkipResult(
                OrdinaryBattleSkipStatus.BattleAlreadyActive,
                null,
                player);
        }

        var eventSnapshot = command.EventSnapshot;
        var isAvailable = eventSnapshot is null
            ? mainlineStageLedger?.TryGetCompleteStage(command.StageId, out var stage) == true &&
              stage?.IsSkip == 1
            : recoveredEventCatalog?.TryGetStage(command.StageId, out var eventStage) == true &&
              eventStage?.IsSkip == 1 && eventStage.Cost == eventSnapshot.StaminaCost &&
              recoveredEventPointCatalog?.TryGetStage(command.StageId, out var eventRule) == true &&
              eventRule?.EventGroupId == eventSnapshot.EventGroupId;
        if (!isAvailable)
        {
            return new OrdinaryBattleSkipResult(
                OrdinaryBattleSkipStatus.StageUnavailable,
                null,
                player);
        }

        var progressKey = (command.UserId, command.StageId);
        if (!stageProgress.TryGetValue(progressKey, out var persistedProgress) ||
            persistedProgress.ClearCount <= 0 || persistedProgress.MissionMask != 7)
        {
            return new OrdinaryBattleSkipResult(
                OrdinaryBattleSkipStatus.StageNotCleared,
                null,
                player);
        }

        if (!IsCurrentDeckSnapshot(command.Deck, player))
        {
            return new OrdinaryBattleSkipResult(
                OrdinaryBattleSkipStatus.UnitStateUnavailable,
                null,
                player);
        }

        var reward = eventSnapshot?.RewardSnapshot ?? BattleSettlementStagePolicy.ResolveRewardSnapshot(
            command.StageId,
            recoveredEventPointCatalog,
            mainlineStageLedger);
        var combatSnapshot = eventSnapshot is null
            ? BattleStageCombatSnapshotPolicy.ResolveMainline(command.StageId, mainlineStageLedger)
            : null;
        if (reward is null ||
            (eventSnapshot is null &&
             (combatSnapshot is null || ordinaryMainlineDropCatalog is null ||
              !ordinaryMainlineDropCatalog.TryGetStage(command.StageId, out _))) ||
            (eventSnapshot is not null &&
             eventDropCatalog?.TryGetStage(command.StageId, out _) != true) ||
            battleGrowthCatalog is null ||
            !string.Equals(command.GrowthRevision, BattleGrowthCatalog.RevisionId, StringComparison.Ordinal))
        {
            return new OrdinaryBattleSkipResult(
                OrdinaryBattleSkipStatus.StageUnavailable,
                null,
                player);
        }

        var currentStamina = stamina.TryGetValue(command.UserId, out var storedStamina)
            ? SettleStamina(command.UserId, storedStamina)
            : ResolveInitialSkipStamina(player, battleGrowthCatalog);
        var staminaCostEach = eventSnapshot?.StaminaCost ?? NativeMainlineStaminaCampaignPolicy.Apply(
            BattleSettlementStagePolicy.GetNormalStaminaCost(
                command.StageId, isCleared: true, mainlineStageLedger),
            command.MainlineCompatibilityTime);
        staminaCostEach = BattleStartMechanismPolicy.StaminaCost(
            staminaCostEach, command.Deck.Select(position => position.UnitId));
        var totalStaminaCost = checked(staminaCostEach * command.SkipCount);
        if (currentStamina.Current - currentStamina.Reserved < totalStaminaCost)
        {
            return new OrdinaryBattleSkipResult(
                OrdinaryBattleSkipStatus.InsufficientStamina,
                null,
                player);
        }

        var beforeAssets = GetAssets(command.UserId);
        if (OrdinaryBattleSkipPolicy.GetSkipTicketBalance(beforeAssets) < command.SkipCount)
        {
            return new OrdinaryBattleSkipResult(
                OrdinaryBattleSkipStatus.InsufficientSkipTickets,
                null,
                player);
        }

        var operationId = Guid.NewGuid();
        var ticketDebit = OrdinaryBattleSkipPolicy.BuildSkipTicketDebit(
            operationId,
            command.UserId,
            command.StageId,
            command.SkipCount,
            requestedAtUtc);
        var afterAssets = PlayerAssetPolicy.ApplyMutations(
            beforeAssets,
            [new PlayerAssetMutation(
                ticketDebit.AssortmentType,
                ticketDebit.AssetId,
                ticketDebit.Delta)]);
        var authoritativeSkills = unitSkills
            .Where(entry => entry.Key.UserId == command.UserId)
            .Select(entry => entry.Value)
            .OrderBy(entry => entry.UnitId)
            .ThenBy(entry => entry.LearningType)
            .ThenBy(entry => entry.SkillSlot)
            .ToArray();
        var currentPlayer = player;
        var runs = new List<OrdinaryBattleSkipRunSettlement>(command.SkipCount);
        var allRewardEntries = new List<BattleRewardLedgerEntry>();
        var allAssetEntries = new List<PlayerAssetLedgerEntry> { ticketDebit };
        var beforeEvent = eventSnapshot is null ? null
            : eventProgress.GetValueOrDefault((command.UserId, LaunchEventMissionCatalog.ResolveMissionFamily(eventSnapshot.EventGroupId)))
              ?? new PlayerEventProgressState(LaunchEventMissionCatalog.ResolveMissionFamily(eventSnapshot.EventGroupId), 0, 0);
        var currentEvent = beforeEvent;
        for (var index = 0; index < command.SkipCount; index++)
        {
            var ticketId = Guid.NewGuid();
            var runAtUtc = requestedAtUtc;
            var runDeck = RefreshDeckUnitSnapshots(command.Deck, currentPlayer, authoritativeSkills);
            var drop = command.FrozenDeckDropSnapshotFactory?.Invoke(runDeck) ?? command.DropSnapshotFactory();
            if (drop is null || !IsCompleteDropSnapshot(drop, command.StageId))
            {
                throw new InvalidOperationException(
                    "The battle skip produced an invalid drop snapshot.");
            }

            var ticket = new BattleTicketSnapshot(
                ticketId,
                command.UserId,
                command.StageId,
                runDeck,
                runAtUtc,
                true,
                command.RequestFingerprint,
                null)
            {
                RequestFingerprint = command.RequestFingerprint,
                StaminaCost = staminaCostEach,
                EventGroupId = eventSnapshot is null ? null : LaunchEventMissionCatalog.ResolveMissionFamily(eventSnapshot.EventGroupId),
                EventPointDelta = eventSnapshot?.EventPointDelta ?? 0,
                RewardSnapshot = reward,
                ContentReleaseRevisionId = command.ContentReleaseRevisionId,
                GrowthRevision = command.GrowthRevision,
                CombatSnapshot = combatSnapshot,
                EventCombatSnapshot = eventSnapshot?.CombatSnapshot,
                DropSnapshot = drop
            };
            var growth = BattleGrowthPolicy.Apply(
                currentPlayer,
                BattleUnitStateSnapshotPolicy.GetOwnedGrowthRecipientIds(runDeck),
                reward,
                isFirstClear: false,
                command.GrowthRevision,
                battleGrowthCatalog,
                runDeck.Select(position => position.UnitId), runDeck)
                ?? throw new InvalidOperationException(
                    "The ordinary battle skip did not produce a growth settlement.");
            var rewardEntries = BuildRepeatRewardLedgerEntries(ticket, runAtUtc);
            var rewardAssets = rewardEntries
                .Where(entry => PlayerAssetPolicy.IsAssetized(entry, mainlineStageLedger, ticket.EventCombatSnapshot))
                .Select(entry => PlayerAssetPolicy.ToAssetLedgerEntry(entry, mainlineStageLedger, ticket.EventCombatSnapshot))
                .ToArray();
            var dropAssets = PlayerAssetPolicy.ToOrdinaryBattleDropLedgerEntries(
                ticketId,
                command.UserId,
                drop,
                runAtUtc);
            var grants = BattleStartMechanismPolicy.AddCoinBonus(rewardAssets.Concat(dropAssets).ToArray(), ticket.Deck);
            afterAssets = PlayerAssetPolicy.Apply(afterAssets, grants);
            currentPlayer = ApplyGrowth(currentPlayer, growth)
                ?? throw new InvalidOperationException(
                    "The ordinary battle skip lost its player growth state.");
            allRewardEntries.AddRange(rewardEntries);
            allAssetEntries.AddRange(grants);
            BattleEventPointSettlement? runPoints = null;
            if (currentEvent is not null && eventSnapshot is not null)
            {
                var afterEvent = currentEvent with
                {
                    EventPoint = checked(currentEvent.EventPoint + eventSnapshot.EventPointDelta),
                    TotalEventPoint = checked(currentEvent.TotalEventPoint + eventSnapshot.EventPointDelta)
                };
                runPoints = new BattleEventPointSettlement(
                    LaunchEventMissionCatalog.ResolveMissionFamily(eventSnapshot.EventGroupId), eventSnapshot.EventPointDelta, currentEvent, afterEvent)
                {
                    BaseReward = eventSnapshot.BaseEventPoint,
                    BonusReward = eventSnapshot.BonusEventPoint
                };
                currentEvent = afterEvent;
            }

            runs.Add(new OrdinaryBattleSkipRunSettlement(ticket, growth, grants)
            {
                EventPointSettlement = runPoints
            });
        }

        if (allAssetEntries
                .Select(entry => entry.SourceKey)
                .Distinct(StringComparer.Ordinal)
                .Count() != allAssetEntries.Count ||
            allAssetEntries.Any(entry =>
                assetLedgerSources.Contains((entry.UserId, entry.SourceKey))))
        {
            throw new InvalidOperationException(
                "The ordinary battle skip contains a duplicate asset source.");
        }

        var beforeProgress = new BattleStageProgressState(
            command.StageId,
            persistedProgress.ClearCount,
            persistedProgress.MissionMask);
        var afterProgress = beforeProgress with
        {
            ClearCount = checked(beforeProgress.ClearCount + command.SkipCount)
        };
        var beforeStamina = ToState(currentStamina, command.UserId);
        var afterStamina = new BattleStaminaState(
            runs[^1].Growth.AfterPlayer.MaxStamina,
            currentStamina.Current - totalStaminaCost,
            currentStamina.Reserved);
        var settlement = new OrdinaryBattleSkipSettlement(
            operationId,
            command.StageId,
            command.DeckId,
            command.SkipCount,
            beforeProgress,
            afterProgress,
            beforeStamina,
            afterStamina,
            beforeAssets,
            afterAssets,
            player,
            currentPlayer,
            authoritativeSkills,
            runs)
        {
            EventPointSettlement = beforeEvent is not null && currentEvent is not null
                ? new BattleEventPointSettlement(
                    beforeEvent.EventGroupId,
                    checked(eventSnapshot!.EventPointDelta * command.SkipCount),
                    beforeEvent,
                    currentEvent)
                {
                    BaseReward = checked(eventSnapshot.BaseEventPoint * command.SkipCount),
                    BonusReward = checked(eventSnapshot.BonusEventPoint * command.SkipCount)
                }
                : null
        };
        var responseJson = command.ResponseFactory(settlement);
        if (string.IsNullOrWhiteSpace(responseJson))
        {
            throw new InvalidOperationException(
                "Ordinary battle skip responses must be stored as non-empty JSON.");
        }

        var expeditions = BuildDroppedSkipExpeditionRequestsLocked(runs, requestedAtUtc);
        if (currentEvent is not null)
        {
            eventProgress[(command.UserId, currentEvent.EventGroupId)] = currentEvent;
        }
        stageProgress[progressKey] = (
            afterProgress.ClearCount,
            afterProgress.MissionMask,
            persistedProgress.FirstClearedAt,
            requestedAtUtc);
        stamina[command.UserId] = (
            afterStamina.MaxStamina,
            afterStamina.CurrentStamina,
            afterStamina.ReservedStamina);
        rewardLedger.AddRange(allRewardEntries);
        assetLedger.AddRange(allAssetEntries);
        foreach (var entry in allAssetEntries)
        {
            assetLedgerSources.Add((entry.UserId, entry.SourceKey));
        }

        SetAssets(command.UserId, afterAssets);
        foreach (var expedition in expeditions)
        {
            expeditionRequests.Add((expedition.UserId, expedition.AuthId), expedition);
        }

        if (expeditions.Count > 0)
        {
            nextExpeditionAuthId = checked(expeditions.Max(item => item.AuthId) + 1);
        }

        var lastRun = runs[^1].Ticket;
        var sessionFingerprint = Fingerprint(command.SessionId);
        tickets[(command.UserId, sessionFingerprint)] = new Ticket(
            lastRun.TicketId,
            command.UserId,
            sessionFingerprint,
            command.StageId,
            lastRun.Deck,
            command.RequestFingerprint,
            lastRun.StartedAtUtc,
            staminaCostEach,
            lastRun.EventGroupId,
            lastRun.EventPointDelta,
            reward,
            command.ContentReleaseRevisionId,
            command.GrowthRevision,
            combatSnapshot,
            lastRun.EventCombatSnapshot,
            lastRun.DropSnapshot,
            true,
            command.RequestFingerprint,
            responseJson,
            requestedAtUtc);
        battleSkipOperations.Add(
            operationId,
            new StoredBattleSkipOperation(
                operationId,
                command.UserId,
                command.OperationId,
                command.RequestFingerprint,
                responseJson,
                requestedAtUtc));
        return new OrdinaryBattleSkipResult(
            OrdinaryBattleSkipStatus.Completed,
            responseJson,
            currentPlayer);
    }

    private StoredBattleSkipOperation? FindBattleSkipReplay(
        OrdinaryBattleSkipCommand command)
    {
        if (command.OperationId is null)
        {
            return null;
        }

        return battleSkipOperations.Values.SingleOrDefault(operation =>
            operation.UserId == command.UserId &&
            string.Equals(
                operation.ClientOperationId,
                command.OperationId,
                StringComparison.Ordinal));
    }

    private static bool IsCurrentDeckSnapshot(
        IReadOnlyList<BattleDeckPositionSnapshot> deck,
        PlayerRecord player)
    {
        var owned = player.Units.ToDictionary(unit => unit.UnitId);
        return BattleUnitStateSnapshotPolicy.IsComplete(deck) &&
               deck.All(position =>
                   owned.TryGetValue(position.UnitId, out var unit) &&
                   position.UnitState is { } state &&
                   state.Level == unit.Level &&
                   state.Exp == unit.Exp &&
                   state.PromotionLevel == unit.PromotionLevel &&
                   state.UnitRank == unit.UnitRank &&
                   state.SkillMaxStep == unit.SkillMaxStep);
    }

    private static (int Max, int Current, int Reserved) ResolveInitialSkipStamina(
        PlayerRecord player,
        BattleGrowthCatalog catalog)
    {
        if (!catalog.TryGetPlayerRank(player.UserRank, out var rank) || rank is null)
        {
            throw new InvalidOperationException(
                "The ordinary battle skip player rank is outside the growth catalog.");
        }

        return (rank.MaxStamina, rank.MaxStamina, 0);
    }

    private static IReadOnlyList<BattleDeckPositionSnapshot> RefreshDeckUnitSnapshots(
        IReadOnlyList<BattleDeckPositionSnapshot> deck,
        PlayerRecord player,
        IReadOnlyList<PlayerUnitSkillRecord> skills)
    {
        var unitsById = player.Units.ToDictionary(unit => unit.UnitId);
        return deck.Select(position =>
        {
            var unit = unitsById[position.UnitId];
            return position with
            {
                UnitState = new BattleUnitStateSnapshot(
                    unit.UnitId,
                    unit.Level,
                    unit.Exp,
                    unit.PromotionLevel,
                    unit.UnitRank,
                    unit.SkillMaxStep)
                {
                    SkillOverrides = skills
                        .Where(skill => skill.UnitId == unit.UnitId)
                        .OrderBy(skill => skill.LearningType)
                        .ThenBy(skill => skill.SkillSlot)
                        .Select(skill => new BattleUnitSkillSnapshot(
                            skill.LearningType,
                            skill.SkillSlot,
                            skill.SkillId,
                            skill.SkillLevel))
                        .ToArray()
                }
            };
        }).ToArray();
    }

    private IReadOnlyList<ExpeditionRequestState> BuildDroppedSkipExpeditionRequestsLocked(
        IReadOnlyList<OrdinaryBattleSkipRunSettlement> runs,
        DateTimeOffset createdAtUtc)
    {
        var grants = runs
            .SelectMany(run => (run.Ticket.DropSnapshot?.Grants ?? [])
                .Where(grant => grant.AnyType == 2202 && !ExpeditionDrawingSelectionPolicy.IsDisabled(grant.AnyType, grant.AnyId))
                .Select(grant => (run.Ticket, Grant: grant)))
            .ToArray();
        if (grants.Length == 0)
        {
            return [];
        }

        if (grants.Any(entry =>
                entry.Grant.AnyNum != 1 ||
                entry.Grant.ExpeditionRequestId is not int requestId ||
                !ExpeditionRequestCompatibilityPolicy.IsSupported(requestId)))
        {
            throw new InvalidOperationException(
                "The ordinary battle skip contains an unsupported expedition request.");
        }

        var existingSources = expeditionRequests.Values
            .Where(state => state.SourceTicketId is not null)
            .Select(state => (state.SourceTicketId!.Value, state.SourceDropOrdinal!.Value))
            .ToHashSet();
        if (grants.Any(entry =>
                !existingSources.Add((entry.Ticket.TicketId, entry.Grant.Ordinal))))
        {
            throw new InvalidOperationException(
                "The ordinary battle skip expedition source is duplicated.");
        }

        var occupiedPositions = expeditionRequests.Values
            .Where(state => state.UserId == runs[0].Ticket.UserId && ExpeditionOfferExpiryPolicy.OccupiesPosition(state))
            .Select(state => state.Position).ToHashSet();
        var authId = nextExpeditionAuthId;
        var requests = new List<ExpeditionRequestState>(grants.Length);
        foreach (var entry in grants)
        {
            while (authId == PermanentExpeditionPolicy.ResolveAuthId(entry.Ticket.UserId) ||
                   expeditionRequests.ContainsKey((entry.Ticket.UserId, authId)) ||
                   requests.Any(request => request.AuthId == authId))
            {
                authId++;
            }

            if (authId > int.MaxValue)
            {
                throw new InvalidOperationException(
                    "The expedition auth_id sequence exceeds the Unity Int32 range.");
            }

            var requestId = entry.Grant.ExpeditionRequestId!.Value;
            var durationSeconds =
                ExpeditionRequestCompatibilityPolicy.ResolveDurationSeconds(requestId);
            requests.Add(new ExpeditionRequestState(
                entry.Ticket.UserId,
                authId++,
                Guid.NewGuid(),
                ExpeditionRequestCompatibilityPolicy.Revision,
                null,
                ExpeditionLifecycleStatus.Before,
                ExpeditionDiscardPolicy.TakeFreePosition(occupiedPositions),
                RedWhiteExpeditionRewards.Supports(requestId) ? 42 : PermanentExpeditionPolicy.EventId,
                requestId,
                0,
                0,
                RedWhiteExpeditionRewards.Supports(requestId) &&
                    entry.Ticket.EventCombatSnapshot?.ActivityEndsAtUtc is { } activityEnd &&
                    activityEnd < ExpeditionOfferExpiryPolicy.Deadline(createdAtUtc)
                        ? activityEnd : ExpeditionOfferExpiryPolicy.Deadline(createdAtUtc),
                createdAtUtc,
                createdAtUtc.AddSeconds(durationSeconds),
                durationSeconds,
                0,
                false,
                "[]",
                null,
                null,
                null,
                entry.Ticket.TicketId,
                entry.Grant.Ordinal,
                entry.Grant.AnyId)
            {
                ActivityDeploymentId = RedWhiteExpeditionRewards.Supports(requestId)
                    ? entry.Ticket.EventCombatSnapshot?.ActivityDeploymentId : null
            });
        }

        return requests;
    }

    private bool IsCompleteDropSnapshot(OrdinaryBattleDropSnapshot snapshot, int stageId) =>
        eventDropCatalog?.TryGetStage(stageId, out _) == true
            ? EventBattleDropSnapshotPolicy.IsComplete(snapshot, stageId, eventDropCatalog)
            : MainlineReleaseCatalog.IsManagedStage(stageId) &&
              ordinaryMainlineDropCatalog is not null &&
              OrdinaryBattleDropSnapshotPolicy.IsComplete(snapshot, stageId, ordinaryMainlineDropCatalog);

    private static IReadOnlyList<BattleRewardLedgerEntry> BuildRepeatRewardLedgerEntries(
        BattleTicketSnapshot ticket,
        DateTimeOffset createdAtUtc)
    {
        var reward = ticket.RewardSnapshot
            ?? throw new InvalidOperationException("The battle skip ticket has no reward snapshot.");
        return
        [
            new BattleRewardLedgerEntry(
                ticket.TicketId,
                ticket.UserId,
                ticket.StageId,
                "stage",
                ticket.StageId,
                FirstNormalStageSettlementPolicy.UserExperienceAssortmentType,
                0,
                reward.UserExperience,
                createdAtUtc),
            new BattleRewardLedgerEntry(
                ticket.TicketId,
                ticket.UserId,
                ticket.StageId,
                "stage",
                ticket.StageId,
                FirstNormalStageSettlementPolicy.UnitExperienceAssortmentType,
                0,
                reward.UnitExperience,
                createdAtUtc),
            new BattleRewardLedgerEntry(
                ticket.TicketId,
                ticket.UserId,
                ticket.StageId,
                "stage",
                ticket.StageId,
                FirstNormalStageSettlementPolicy.SkillPointAssortmentType,
                0,
                reward.SkillPoints,
                createdAtUtc)
        ];
    }

    public Task<IReadOnlySet<int>> ListClearedStageIdsAsync(
        long userId,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (sync)
        {
            return Task.FromResult<IReadOnlySet<int>>(
                stageProgress.Keys
                    .Where(key => key.UserId == userId)
                    .Select(key => key.StageId)
                    .ToHashSet());
        }
    }

    public Task<BattleStageProgressState?> GetStageProgressAsync(
        long userId,
        int stageId,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (sync)
        {
            if (!stageProgress.TryGetValue((userId, stageId), out var progress))
            {
                return Task.FromResult<BattleStageProgressState?>(null);
            }

            return Task.FromResult<BattleStageProgressState?>(
                new BattleStageProgressState(stageId, progress.ClearCount, progress.MissionMask));
        }
    }

    public Task<IReadOnlyDictionary<int, BattleStageProgressState>> GetStageProgressAsync(
        long userId,
        IReadOnlyCollection<int> stageIds,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var requestedStageIds = stageIds.ToHashSet();
        lock (sync)
        {
            var result = stageProgress
                .Where(entry =>
                    entry.Key.UserId == userId &&
                    requestedStageIds.Contains(entry.Key.StageId))
                .ToDictionary(
                    entry => entry.Key.StageId,
                    entry => new BattleStageProgressState(
                        entry.Key.StageId,
                        entry.Value.ClearCount,
                        entry.Value.MissionMask));
            return Task.FromResult<IReadOnlyDictionary<int, BattleStageProgressState>>(result);
        }
    }

    internal void ApplyTrainingMaxStamina(long userId, int maximum)
    {
        lock (sync)
        {
            var current = GetStamina(userId);
            stamina[userId] = (maximum, current.Current, current.Reserved);
        }
    }

    public Task<BattleStaminaState> GetStaminaAsync(
        long userId,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (sync)
        {
            return Task.FromResult(ToState(GetStamina(userId), userId));
        }
    }

    public Task<PlayerEventProgressState?> GetEventProgressAsync(
        long userId,
        int eventGroupId,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (sync)
        {
            return Task.FromResult<PlayerEventProgressState?>(
                eventProgress.TryGetValue((userId, eventGroupId), out var progress)
                    ? progress
                    : null);
        }
    }

    public Task<IReadOnlyList<PlayerEventProgressState>> ListEventProgressAsync(
        long userId,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (sync)
        {
            return Task.FromResult<IReadOnlyList<PlayerEventProgressState>>(
                eventProgress
                    .Where(entry => entry.Key.UserId == userId)
                    .OrderBy(entry => entry.Key.EventGroupId)
                    .Select(entry => entry.Value)
                    .ToArray());
        }
    }

    public Task<IReadOnlyList<BattleRewardLedgerEntry>> ListRewardLedgerAsync(
        long userId,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (sync)
        {
            return Task.FromResult<IReadOnlyList<BattleRewardLedgerEntry>>(
                rewardLedger.Where(entry => entry.UserId == userId).ToArray());
        }
    }

    public Task<PlayerAssetBalances> GetAssetsAsync(
        long userId,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (sync)
        {
            return Task.FromResult(GetAssets(userId));
        }
    }

    public Task<IReadOnlyList<PlayerGrowthEquipmentRecord>> GetGrowthEquipmentsAsync(
        long userId,
        CancellationToken cancellationToken)
    {
        if (userId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(userId));
        }

        cancellationToken.ThrowIfCancellationRequested();
        lock (sync)
        {
            return Task.FromResult<IReadOnlyList<PlayerGrowthEquipmentRecord>>(
                GetAssets(userId).GrowthEquipments
                    .OrderBy(item => item.EquipmentId)
                    .Select(item => new PlayerGrowthEquipmentRecord(
                        checked((int)item.EquipmentId),
                        item.Amount))
                    .ToArray());
        }
    }

    public Task<PlayerAssetTransactionResult> TransactAsync(
        PlayerAssetTransactionCommand command,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        PlayerAssetPolicy.ValidateTransaction(command);
        lock (sync)
        {
            var transactionKey = (command.UserId, command.OperationKey);
            if (assetTransactions.TryGetValue(transactionKey, out var stored))
            {
                var replayed = string.Equals(
                    stored.RequestFingerprint,
                    command.RequestFingerprint,
                    StringComparison.Ordinal);
                return Task.FromResult(new PlayerAssetTransactionResult(
                    replayed
                        ? PlayerAssetTransactionStatus.Replayed
                        : PlayerAssetTransactionStatus.Conflict,
                    stored.BeforeAssets,
                    stored.AfterAssets,
                    replayed ? stored.ResponseJson : null));
            }

            var before = GetAssets(command.UserId);
            var mutations = PlayerAssetPolicy.ResolveMutations(command, before);
            PlayerAssetBalances after;
            try
            {
                after = PlayerAssetPolicy.ApplyMutations(before, mutations);
            }
            catch (InvalidOperationException)
            {
                return Task.FromResult(new PlayerAssetTransactionResult(
                    PlayerAssetTransactionStatus.InsufficientBalance,
                    before,
                    before,
                    null));
            }

            var responseJson = PlayerAssetPolicy.CreateResponse(command, before, after);
            var entries = mutations
                .Select((mutation, index) => new PlayerAssetLedgerEntry(
                    null,
                    command.UserId,
                    $"asset_transaction:{command.OperationKey}:{index}",
                    command.SourceKind,
                    command.SourceId,
                    mutation.AssortmentType,
                    mutation.AssetId,
                    mutation.Delta,
                    command.CreatedAtUtc))
                .ToArray();
            if (entries.Any(entry =>
                    assetLedgerSources.Contains((entry.UserId, entry.SourceKey))))
            {
                throw new InvalidOperationException(
                    "The player asset transaction contains a duplicate ledger source.");
            }

            assetLedger.AddRange(entries);
            foreach (var entry in entries)
            {
                assetLedgerSources.Add((entry.UserId, entry.SourceKey));
            }

            SetAssets(command.UserId, after);
            assetTransactions[transactionKey] = new StoredAssetTransaction(
                command.RequestFingerprint,
                before,
                after,
                responseJson);
            return Task.FromResult(new PlayerAssetTransactionResult(
                PlayerAssetTransactionStatus.Completed,
                before,
                after,
                responseJson));
        }
    }

    public Task<StaminaRecoveryResult> RecoverAsync(
        StaminaRecoveryCommand command,
        Func<
            BattleStaminaState,
            BattleStaminaState,
            PlayerAssetBalances,
            PlayerAssetBalances,
            string> responseFactory,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(responseFactory);
        StaminaRecoveryPolicy.Validate(command);
        if (playerSessionGate is not IInMemoryPlayerMutationSessionGate mutationGate)
        {
            return Task.FromResult(UnauthorizedStaminaRecovery());
        }

        return mutationGate.ExecuteAuthorizedPlayerMutationAsync(
            command.UserId,
            command.AccessToken,
            command.SessionId,
            command.DeviceUuid,
            player => RecoverAuthorized(command, player, responseFactory),
            UnauthorizedStaminaRecovery,
            cancellationToken);
    }

    public Task<int> CountPreciousCoinRecoveriesAsync(
        long userId,
        DateOnly businessDate,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (sync)
        {
            // Charges, not requests: the mixed route can buy several in one call, and
            // the client renders the count of charges already spent today.
            var total = staminaRecoveryPreciousCoinCharges
                .Where(charge =>
                    charge.UserId == userId &&
                    charge.BusinessDate == businessDate)
                .Sum(charge => charge.Charges);
            return Task.FromResult(total);
        }
    }

    public Task<EventShopAssetGrantResult?> GrantEventShopAsync(
        long userId,
        int eventGroupId,
        Guid orderId,
        long eventPointCost,
        IReadOnlyList<EventShopAssetGrant> rewards,
        DateTimeOffset createdAtUtc,
        CancellationToken cancellationToken,
        Func<EventShopAssetGrantResult, string>? responseFactory = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(rewards);
        if (eventPointCost < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(eventPointCost));
        }

        lock (sync)
        {
            var progressKey = (userId, eventGroupId);
            var currentProgress = eventProgress.GetValueOrDefault(
                progressKey,
                new PlayerEventProgressState(eventGroupId, 0, 0));
            if (currentProgress.EventPoint < eventPointCost)
            {
                return Task.FromResult<EventShopAssetGrantResult?>(null);
            }

            var grants = rewards.Select((reward, index) => new PlayerAssetLedgerEntry(
                null,
                userId,
                $"event_shop:{orderId:D}:{index}",
                "event_shop",
                reward.SourceId,
                reward.AssortmentType,
                reward.AssetId,
                reward.Amount,
                createdAtUtc)).ToArray();
            if (grants.Any(grant => grant.Delta <= 0) ||
                grants.Any(grant => assetLedgerSources.Contains((grant.UserId, grant.SourceKey))))
            {
                throw new InvalidOperationException("The event shop reward source is invalid or duplicated.");
            }

            var after = PlayerAssetPolicy.Apply(GetAssets(userId), grants);
            var updatedProgress = currentProgress with
            {
                EventPoint = currentProgress.EventPoint - eventPointCost
            };
            var result = new EventShopAssetGrantResult(after, updatedProgress);
            result = result with { ResponseJson = responseFactory?.Invoke(result) };
            foreach (var grant in grants)
            {
                assetLedger.Add(grant);
                assetLedgerSources.Add((grant.UserId, grant.SourceKey));
            }

            SetAssets(userId, after);
            if (eventPointCost > 0)
            {
                eventProgress[progressKey] = updatedProgress;
            }

            return Task.FromResult<EventShopAssetGrantResult?>(result);
        }
    }

    public Task<ExpeditionRequestState?> GetAsync(
        long userId,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (sync)
        {
            return Task.FromResult(
                RefreshExpeditionsLocked(userId, nowUtc).FirstOrDefault());
        }
    }

    public Task<IReadOnlyList<ExpeditionRequestState>> ListAsync(
        long userId,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (sync)
        {
            return Task.FromResult(RefreshExpeditionsLocked(userId, nowUtc));
        }
    }

    public Task<ExpeditionAcceptResult> AcceptAsync(
        ExpeditionAcceptCommand command,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        PermanentExpeditionRewardPolicy.RequireAvailableRevision(command.RewardRevision);
        lock (sync)
        {
            _ = RefreshExpeditionsLocked(command.UserId, command.AcceptedAtUtc);
            var permanentAuthId = PermanentExpeditionPolicy.ResolveAuthId(command.UserId);
            var key = (command.UserId, command.AuthId);
            expeditionRequests.TryGetValue(key, out var existing);
            ExpeditionOfferExpiryPolicy.RequireAvailable(existing, command.AcceptedAtUtc);
            ExpeditionDiscardPolicy.RequireNotDiscarded(existing);
            if (existing is not null &&
                existing.Status is ExpeditionLifecycleStatus.Running or ExpeditionLifecycleStatus.Claimable)
            {
                if (existing.AcceptFingerprint == command.RequestFingerprint)
                {
                    return Task.FromResult(new ExpeditionAcceptResult(existing, true));
                }

                throw new ExpeditionStateException(
                    "expedition_already_active",
                    "The selected expedition request is already active.");
            }

            if (command.AuthId == permanentAuthId || existing?.DrawingItemId == 13_000_001)
                throw new ExpeditionStateException("expedition_not_found", "该远征已关闭，请刷新远征列表。");

            if (existing is { Status: ExpeditionLifecycleStatus.Claimed } &&
                (existing.SourceTicketId is not null || command.AuthId != permanentAuthId))
            {
                throw new ExpeditionStateException(
                    "expedition_request_claimed",
                    "The selected expedition request has already been claimed.");
            }

            if (existing is null && command.AuthId != permanentAuthId)
            {
                throw new ExpeditionStateException(
                    "expedition_not_found",
                    "The expedition request was not found for this player.");
            }

            ExpeditionDiscardPolicy.RequireDispatchCapacity(
                expeditionRequests.Values.Where(state => state.UserId == command.UserId));
            var requestId = existing?.RequestId ?? PermanentExpeditionPolicy.RequestId;
            var durationSeconds = existing?.DurationSeconds ??
                ExpeditionRequestCompatibilityPolicy.ResolveDurationSeconds(requestId);
            var acceptedAtUtc = command.AcceptedAtUtc.ToUniversalTime();
            var state = new ExpeditionRequestState(
                command.UserId,
                command.AuthId,
                existing is { Status: ExpeditionLifecycleStatus.Before }
                    ? existing.RunId
                    : Guid.NewGuid(),
                existing?.RequestRevision ?? PermanentExpeditionRewardPolicy.RewardComponentRevision,
                command.RewardRevision,
                ExpeditionLifecycleStatus.Running,
                existing?.Position ?? PermanentExpeditionPolicy.Position,
                existing?.EventId ?? PermanentExpeditionPolicy.EventId,
                requestId,
                command.DeckId,
                ExpeditionRequestCompatibilityPolicy.ResolveRecommendedStrength(requestId),
                existing?.OrderAvailableAtUtc ?? acceptedAtUtc,
                acceptedAtUtc,
                acceptedAtUtc.AddSeconds(durationSeconds),
                durationSeconds,
                0,
                false,
                command.DeckJson,
                command.RequestFingerprint,
                null,
                null,
                existing?.SourceTicketId,
                existing?.SourceDropOrdinal,
                existing?.DrawingItemId);
            expeditionRequests[key] = state;
            return Task.FromResult(new ExpeditionAcceptResult(state, false));
        }
    }

    public async Task<ExpeditionRequestState?> CheckExpiredAsync(
        long userId,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken) =>
        (await CheckExpiredListAsync(userId, nowUtc, cancellationToken)).FirstOrDefault();

    public Task<string> DiscardAsync(ExpeditionDiscardCommand command, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var key = (command.UserId, ExpeditionDiscardPolicy.OperationKey(command));
        lock (sync)
        {
            if (expeditionDiscards.TryGetValue(key, out var replay))
            {
                if (replay.AuthId != command.AuthId)
                    throw new ExpeditionStateException("expedition_discard_operation_conflict", "此操作已用于其他绘马，请重新选择。");
                return Task.FromResult(replay.Response);
            }
            _ = RefreshExpeditionsLocked(command.UserId, command.DiscardedAtUtc);
            var requestKey = (command.UserId, command.AuthId);
            expeditionRequests.TryGetValue(requestKey, out var existing);
            var discarded = existing?.Status == ExpeditionLifecycleStatus.Discarded
                ? existing : ExpeditionDiscardPolicy.Apply(existing, command);
            var response = existing?.Status == ExpeditionLifecycleStatus.Discarded
                ? expeditionDiscards.FirstOrDefault(p => p.Key.UserId == command.UserId && p.Value.RunId == discarded.RunId).Value.Response
                    ?? throw new ExpeditionStateException("expedition_offer_expired", "该绘马已因委托过期而废弃，请刷新远征列表。")
                : command.ResponseFactory(RefreshExpeditionsLocked(command.UserId, command.DiscardedAtUtc)
                    .Where(s => s.AuthId != command.AuthId).Append(discarded).ToArray());
            _ = System.Text.Json.Nodes.JsonNode.Parse(response)?.AsObject()
                ?? throw new InvalidOperationException("Discard response must be an object.");
            expeditionRequests[requestKey] = discarded;
            expeditionDiscards[key] = (command.AuthId, discarded.RunId, response);
            return Task.FromResult(response);
        }
    }

    public Task<IReadOnlyList<ExpeditionRequestState>> CheckExpiredListAsync(
        long userId,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken,
        bool includePermanentOffer = true)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (sync)
        {
            var previous = expeditionRequests.Values.Where(state => state.UserId == userId &&
                state.Status != ExpeditionLifecycleStatus.Claimed).ToArray();
            foreach (var state in previous)
                if (state is { Status: ExpeditionLifecycleStatus.Discarded, IsExpired: true })
                {
                    var key = (userId, state.AuthId);
                    expeditionRequests[key] = expeditionRequests[key] with { IsExpired = false };
                }
            return Task.FromResult(RefreshExpeditionsLocked(userId, nowUtc));
        }
    }

    public Task<ExpeditionFinishResult> FinishAsync(
        ExpeditionFinishCommand command,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (sync)
        {
            _ = RefreshExpeditionsLocked(command.UserId, command.FinishedAtUtc);
            var key = (command.UserId, command.AuthId);
            if (!expeditionRequests.TryGetValue(key, out var state))
            {
                throw new ExpeditionStateException(
                    "expedition_not_found",
                    "The expedition request was not found.");
            }

            if (state.Status == ExpeditionLifecycleStatus.Before)
            {
                throw new ExpeditionStateException(
                    "expedition_not_started",
                    "The expedition request has not been accepted.");
            }

            ExpeditionDiscardPolicy.RequireNotDiscarded(state);

            if (state.Status == ExpeditionLifecycleStatus.Claimed)
            {
                if (state.FinishFingerprint == command.RequestFingerprint &&
                    state.FinishResponseJson is not null)
                {
                    return Task.FromResult(new ExpeditionFinishResult(
                        state,
                        true,
                        state.FinishResponseJson));
                }

                throw new ExpeditionStateException(
                    "expedition_finish_replay_conflict",
                    "The expedition finish request does not match the stored result.");
            }

            PermanentExpeditionRewardPolicy.RequireMatchingRevision(
                state.RewardRevision,
                command.RewardRevision);
            if (state.Status == ExpeditionLifecycleStatus.Running &&
                command.FinishedAtUtc < state.EndAtUtc)
            {
                throw new ExpeditionStateException(
                    "expedition_not_ready",
                    "The expedition duration has not elapsed.");
            }

            var grants = PermanentExpeditionRewardPolicy
                .CreateGrants(
                    command.UserId,
                    state.RunId,
                    command.FinishedAtUtc,
                    state.RequestId)
                .ToArray();
            if (grants.Any(grant =>
                    assetLedgerSources.Contains((grant.UserId, grant.SourceKey))))
            {
                throw new InvalidOperationException(
                    "The expedition reward source has already been settled.");
            }

            var beforeAssets = GetAssets(command.UserId);
            var afterAssets = PlayerAssetPolicy.Apply(beforeAssets, grants);
            var completed = state with
            {
                Status = ExpeditionLifecycleStatus.Claimed,
                IsExpired = true
            };
            var remaining = expeditionRequests.Values
                .Where(request =>
                    request.UserId == command.UserId &&
                    request.AuthId != command.AuthId &&
                    request.Status != ExpeditionLifecycleStatus.Claimed)
                .OrderBy(request => request.Position)
                .ThenBy(request => request.AuthId)
                .ToArray();
            var responseJson = command.ResponseFactory(
                new ExpeditionSettlementOutcome(
                    completed,
                    beforeAssets,
                    afterAssets,
                    grants,
                    remaining));
            if (string.IsNullOrWhiteSpace(responseJson))
            {
                throw new InvalidOperationException(
                    "Expedition settlement responses must be stored as non-empty JSON.");
            }

            assetLedger.AddRange(grants);
            foreach (var grant in grants)
            {
                assetLedgerSources.Add((grant.UserId, grant.SourceKey));
            }

            SetAssets(command.UserId, afterAssets);
            completed = completed with
            {
                FinishFingerprint = command.RequestFingerprint,
                FinishResponseJson = responseJson
            };
            expeditionRequests[key] = completed;
            return Task.FromResult(new ExpeditionFinishResult(
                completed,
                false,
                responseJson));
        }
    }

    public Task<ExpeditionUseItemsResult> UseItemsAsync(
        ExpeditionUseItemsCommand command,
        CancellationToken cancellationToken)
    {
        var entered = System.Diagnostics.Stopwatch.GetTimestamp();
        cancellationToken.ThrowIfCancellationRequested();
        ExpeditionItemUsePolicy.Validate(command);
        var usedAtUtc = command.UsedAtUtc.ToUniversalTime();
        var operationId = ExpeditionItemUsePolicy.ResolveOperationId(
            command.ClientOperationId,
            command.RequestFingerprint);
        lock (sync)
        {
            var legacyNow = usedAtUtc + System.Diagnostics.Stopwatch.GetElapsedTime(entered);
            string? legacyPrefix = null;
            if (command.ClientOperationId is null)
            {
                var states = command.Items.Select(item => expeditionRequests
                    .GetValueOrDefault((command.UserId, item.AuthId))).ToArray();
                if (states.Any(state => state is null))
                    throw new ExpeditionStateException("expedition_item_use_request_not_found", "找不到该玩家的远征请求。");
                legacyPrefix = ExpeditionItemUsePolicy.LegacyRunPrefix(states.Select(state => state!));
                operationId = legacyPrefix + Guid.NewGuid().ToString("N");
                var legacy = expeditionItemUseOperations
                    .Where(entry => entry.Key.UserId == command.UserId && entry.Value.LegacyRunPrefix == legacyPrefix &&
                        entry.Value.RequestFingerprint == command.RequestFingerprint &&
                        entry.Value.CreatedAtUtc <= legacyNow &&
                        entry.Value.CreatedAtUtc >= legacyNow - ExpeditionItemUsePolicy.LegacyReplayWindow)
                    .OrderByDescending(entry => entry.Value.CreatedAtUtc).FirstOrDefault().Value;
                if (legacy is not null)
                    return Task.FromResult(new ExpeditionUseItemsResult(legacy.ResponseJson, true));
            }
            var assetOperationKey = ExpeditionItemUsePolicy.BuildAssetOperationKey(operationId);
            if (expeditionItemUseOperations.TryGetValue(
                    (command.UserId, operationId),
                    out var stored))
            {
                if (string.Equals(
                        stored.RequestFingerprint,
                        command.RequestFingerprint,
                        StringComparison.Ordinal))
                {
                    return Task.FromResult(new ExpeditionUseItemsResult(
                        stored.ResponseJson,
                        true));
                }

                throw new ExpeditionStateException(
                    "expedition_item_use_replay_conflict",
                    "同一操作编号的远征加速请求不一致。");
            }

            var updatedByAuthId = new Dictionary<long, ExpeditionRequestState>(command.Items.Count);
            foreach (var selection in command.Items)
            {
                if (!expeditionRequests.TryGetValue(
                        (command.UserId, selection.AuthId),
                        out var state))
                {
                    throw new ExpeditionStateException(
                        "expedition_item_use_request_not_found",
                        "找不到该玩家的远征请求。");
                }

                updatedByAuthId.Add(
                    selection.AuthId,
                    ExpeditionItemUsePolicy.Apply(
                        state,
                        selection.ItemId,
                        selection.Amount,
                        usedAtUtc));
            }

            var debits = ExpeditionItemUsePolicy.BuildDebits(command.Items);
            var beforeAssets = GetAssets(command.UserId);
            PlayerAssetBalances afterAssets;
            try
            {
                afterAssets = PlayerAssetPolicy.ApplyMutations(beforeAssets, debits);
            }
            catch (InvalidOperationException)
            {
                throw new ExpeditionStateException(
                    "expedition_item_use_insufficient_item",
                    "远征加速道具数量不足。");
            }

            var requests = expeditionRequests.Values
                .Where(state => state.UserId == command.UserId)
                .Select(state => updatedByAuthId.GetValueOrDefault(state.AuthId, state))
                .Where(state => state.Status != ExpeditionLifecycleStatus.Claimed)
                .OrderBy(state => state.Position)
                .ThenBy(state => state.AuthId)
                .ToArray();
            var responseJson = command.ResponseFactory(
                new ExpeditionItemUseOutcome(requests, beforeAssets, afterAssets));
            if (string.IsNullOrWhiteSpace(responseJson))
            {
                throw new InvalidOperationException(
                    "远征加速响应必须是非空 JSON。");
            }

            var assetResult = TransactAsync(
                    new PlayerAssetTransactionCommand(
                        command.UserId,
                        assetOperationKey,
                        command.RequestFingerprint,
                        "expedition_item_use",
                        command.Items[0].ItemId,
                        debits,
                        responseJson,
                        usedAtUtc),
                    cancellationToken)
                .GetAwaiter()
                .GetResult();
            switch (assetResult.Status)
            {
                case PlayerAssetTransactionStatus.Completed:
                    break;
                case PlayerAssetTransactionStatus.InsufficientBalance:
                    throw new ExpeditionStateException(
                        "expedition_item_use_insufficient_item",
                        "远征加速道具数量不足。");
                case PlayerAssetTransactionStatus.Replayed:
                case PlayerAssetTransactionStatus.Conflict:
                    throw new InvalidOperationException(
                        "The expedition item use asset transaction has an unexpected operation state.");
                default:
                    throw new InvalidOperationException(
                        "The expedition item use asset transaction has an unsupported state.");
            }

            foreach (var state in updatedByAuthId.Values)
            {
                expeditionRequests[(command.UserId, state.AuthId)] = state;
            }

            expeditionItemUseOperations[(command.UserId, operationId)] =
                new StoredExpeditionItemUseOperation(
                    command.RequestFingerprint,
                    responseJson, usedAtUtc + System.Diagnostics.Stopwatch.GetElapsedTime(entered), legacyPrefix);

            return Task.FromResult(new ExpeditionUseItemsResult(responseJson, false));
        }
    }

    private IReadOnlyList<ExpeditionRequestState> RefreshExpeditionsLocked(
        long userId,
        DateTimeOffset nowUtc)
    {
        foreach (var key in expeditionRequests.Keys
                     .Where(key => key.UserId == userId)
                     .ToArray())
        {
            var state = expeditionRequests[key];
            if (state.Status == ExpeditionLifecycleStatus.Before &&
                (state.DrawingItemId == 13_000_001 ||
                 state.AuthId == PermanentExpeditionPolicy.ResolveAuthId(userId) && state.RequestId == 1 && state.DrawingItemId is null))
                state = state with { Status = ExpeditionLifecycleStatus.Discarded, IsExpired = false };
            state = ExpeditionOfferExpiryPolicy.Refresh(state, nowUtc);
            expeditionRequests[key] = state;
            if (state.Status == ExpeditionLifecycleStatus.Running && nowUtc >= state.EndAtUtc)
            {
                expeditionRequests[key] = state with
                {
                    Status = ExpeditionLifecycleStatus.Claimable,
                    IsExpired = false
                };
            }
        }

        return expeditionRequests.Values
            .Where(state =>
                state.UserId == userId &&
                state.Status != ExpeditionLifecycleStatus.Claimed)
            .OrderBy(state => state.Position)
            .ThenBy(state => state.AuthId)
            .ToArray();
    }

    private IReadOnlyList<ExpeditionRequestState> BuildDroppedExpeditionRequestsLocked(
        Ticket ticket,
        DateTimeOffset createdAtUtc)
    {
        var grants = ticket.DropSnapshot?.Grants
            .Where(grant => grant.AnyType == 2202 && !ExpeditionDrawingSelectionPolicy.IsDisabled(grant.AnyType, grant.AnyId))
            .OrderBy(grant => grant.Ordinal)
            .ToArray() ?? [];
        if (grants.Length == 0)
        {
            return [];
        }

        if (grants.Any(grant =>
                grant.AnyNum != 1 ||
                grant.ExpeditionRequestId is not int requestId ||
                !ExpeditionRequestCompatibilityPolicy.IsSupported(requestId)))
        {
            throw new InvalidOperationException(
                "The ordinary battle drop contains an unsupported expedition request.");
        }

        var existingSources = expeditionRequests.Values
            .Where(state => state.SourceTicketId is not null)
            .Select(state => (state.SourceTicketId!.Value, state.SourceDropOrdinal!.Value))
            .ToHashSet();
        if (grants.Any(grant => existingSources.Contains((ticket.TicketId, grant.Ordinal))))
        {
            throw new InvalidOperationException(
                "The ordinary battle expedition request source has already been settled.");
        }

        var occupiedPositions = expeditionRequests.Values
                .Where(state =>
                    state.UserId == ticket.UserId &&
                    ExpeditionOfferExpiryPolicy.OccupiesPosition(state))
                .Select(state => state.Position)
                .ToHashSet();
        var requests = new List<ExpeditionRequestState>(grants.Length);
        var authId = nextExpeditionAuthId;
        foreach (var grant in grants)
        {
            while (authId == PermanentExpeditionPolicy.ResolveAuthId(ticket.UserId) ||
                   expeditionRequests.ContainsKey((ticket.UserId, authId)))
            {
                authId++;
            }

            if (authId > int.MaxValue)
            {
                throw new InvalidOperationException(
                    "The expedition auth_id sequence exceeds the Unity Int32 range.");
            }

            var requestId = grant.ExpeditionRequestId!.Value;
            var durationSeconds =
                ExpeditionRequestCompatibilityPolicy.ResolveDurationSeconds(requestId);
            requests.Add(new ExpeditionRequestState(
                ticket.UserId,
                authId++,
                Guid.NewGuid(),
                ExpeditionRequestCompatibilityPolicy.Revision,
                null,
                ExpeditionLifecycleStatus.Before,
                ExpeditionDiscardPolicy.TakeFreePosition(occupiedPositions),
                RedWhiteExpeditionRewards.Supports(requestId) ? 42 : PermanentExpeditionPolicy.EventId,
                requestId,
                0,
                0,
                RedWhiteExpeditionRewards.Supports(requestId) &&
                    ticket.EventCombatSnapshot?.ActivityEndsAtUtc is { } activityEnd &&
                    activityEnd < ExpeditionOfferExpiryPolicy.Deadline(createdAtUtc)
                        ? activityEnd : ExpeditionOfferExpiryPolicy.Deadline(createdAtUtc),
                createdAtUtc,
                createdAtUtc.AddSeconds(durationSeconds),
                durationSeconds,
                0,
                false,
                "[]",
                null,
                null,
                null,
                ticket.TicketId,
                grant.Ordinal,
                grant.AnyId)
            {
                ActivityDeploymentId = RedWhiteExpeditionRewards.Supports(requestId)
                    ? ticket.EventCombatSnapshot?.ActivityDeploymentId : null
            });
        }

        return requests;
    }

    internal Task<ExpeditionAssetSettlement> SettlePermanentExpeditionAsync(
        long userId,
        Guid runId,
        DateTimeOffset completedAtUtc,
        Func<
            PlayerAssetBalances,
            PlayerAssetBalances,
            IReadOnlyList<PlayerAssetLedgerEntry>,
            string> responseFactory,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(responseFactory);
        lock (sync)
        {
            var grants = PermanentExpeditionRewardPolicy
                .CreateGrants(userId, runId, completedAtUtc)
                .ToArray();
            if (grants.Any(grant => assetLedgerSources.Contains((grant.UserId, grant.SourceKey))))
            {
                throw new InvalidOperationException(
                    "The permanent expedition reward source has already been settled.");
            }

            var before = GetAssets(userId);
            var after = PlayerAssetPolicy.Apply(before, grants);
            var responseJson = responseFactory(before, after, grants);
            if (string.IsNullOrWhiteSpace(responseJson))
            {
                throw new InvalidOperationException(
                    "Permanent expedition settlement responses must be stored as non-empty JSON.");
            }

            assetLedger.AddRange(grants);
            foreach (var grant in grants)
            {
                assetLedgerSources.Add((grant.UserId, grant.SourceKey));
            }

            SetAssets(userId, after);
            return Task.FromResult(new ExpeditionAssetSettlement(
                before,
                after,
                grants,
                responseJson));
        }
    }

    public Task<IReadOnlyList<PlayerAssetLedgerEntry>> ListAssetLedgerAsync(
        long userId,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (sync)
        {
            return Task.FromResult<IReadOnlyList<PlayerAssetLedgerEntry>>(
                assetLedger.Where(entry => entry.UserId == userId).ToArray());
        }
    }

    public Task<IReadOnlyList<PlayerUnitSkillRecord>> GetUnitSkillsAsync(
        long userId,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (sync)
        {
            return Task.FromResult<IReadOnlyList<PlayerUnitSkillRecord>>(
                unitSkills
                    .Where(entry => entry.Key.UserId == userId)
                    .Select(entry => entry.Value)
                    .OrderBy(entry => entry.UnitId)
                    .ThenBy(entry => entry.LearningType)
                    .ThenBy(entry => entry.SkillSlot)
                    .ToArray());
        }
    }

    public Task<UnitSkillLevelUpResult> LevelUpAsync(
        UnitSkillLevelUpCommand command,
        Func<PlayerAssetBalances, IReadOnlyList<PlayerUnitSkillRecord>, string> responseFactory,
        CancellationToken cancellationToken) =>
        LevelUpBatchAsync(
            UnitSkillLevelUpBatchCommand.FromSingle(command),
            responseFactory,
            cancellationToken);

    public Task<UnitSkillLevelUpResult> LevelUpBatchAsync(
        UnitSkillLevelUpBatchCommand command,
        Func<PlayerAssetBalances, IReadOnlyList<PlayerUnitSkillRecord>, string> responseFactory,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(responseFactory);
        UnitSkillLevelUpBatchPolicy.Validate(command, SkillCatalog);
        if (playerSessionGate is null)
        {
            return Task.FromResult(UnauthorizedUnitSkillLevelUp());
        }

        return playerSessionGate.ExecuteAuthorizedAsync(
            command.UserId,
            command.AccessToken,
            command.SessionId,
            command.DeviceUuid,
            player => LevelUpBatchAuthorized(command, player, responseFactory),
            UnauthorizedUnitSkillLevelUp,
            cancellationToken);
    }

    public Task<UnitExpItemUseResult> UseExpItemsAsync(
        UnitExpItemUseCommand command,
        Func<PlayerUnitRecord, PlayerAssetBalances, string> responseFactory,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(responseFactory);
        UnitExpItemProgressionPolicy.Validate(command);
        if (playerSessionGate is not IInMemoryPlayerMutationSessionGate playerMutationSessionGate)
        {
            return Task.FromResult(UnauthorizedUnitExpItemUse());
        }

        return playerMutationSessionGate.ExecuteAuthorizedPlayerMutationAsync(
            command.UserId,
            command.AccessToken,
            command.SessionId,
            command.DeviceUuid,
            player => UseExpItemsAuthorized(command, player, responseFactory),
            UnauthorizedUnitExpItemUse,
            cancellationToken);
    }

    public Task<UnitRankUpResult> RankUpAsync(
        UnitRankUpCommand command,
        Func<UnitRankUpRule, IReadOnlyList<PlayerUnitSkillRecord>, PlayerUnitRecord, PlayerUnitRecord,
            PlayerAssetBalances, PlayerAssetBalances, string>
            responseFactory,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(responseFactory);
        UnitRankUpProgressionPolicy.Validate(command);
        if (playerSessionGate is not IInMemoryPlayerMutationSessionGate playerMutationSessionGate)
        {
            return Task.FromResult(UnauthorizedUnitRankUp());
        }

        return playerMutationSessionGate.ExecuteAuthorizedPlayerMutationAsync(
            command.UserId,
            command.AccessToken,
            command.SessionId,
            command.DeviceUuid,
            player => RankUpAuthorized(command, player, responseFactory),
            UnauthorizedUnitRankUp,
            cancellationToken);
    }

    public Task<UnitPromotionResult> PromoteAsync(
        UnitPromotionCommand command,
        Func<UnitPromotionRule, PlayerUnitRecord, PlayerUnitRecord, PlayerAssetBalances, PlayerAssetBalances, string>
            responseFactory,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(responseFactory);
        UnitPromotionProgressionPolicy.Validate(command);
        if (playerSessionGate is not IInMemoryPlayerMutationSessionGate playerMutationSessionGate)
        {
            return Task.FromResult(UnauthorizedUnitPromotion());
        }

        return playerMutationSessionGate.ExecuteAuthorizedPlayerMutationAsync(
            command.UserId,
            command.AccessToken,
            command.SessionId,
            command.DeviceUuid,
            player => PromoteAuthorized(command, player, responseFactory),
            UnauthorizedUnitPromotion,
            cancellationToken);
    }

    private UnitSkillLevelUpResult LevelUpBatchAuthorized(
        UnitSkillLevelUpBatchCommand command,
        PlayerRecord player,
        Func<PlayerAssetBalances, IReadOnlyList<PlayerUnitSkillRecord>, string> responseFactory)
    {
        lock (sync)
        {
            var evaluatedAtUtc = clock.GetUtcNow().ToUniversalTime();
            StoredUnitSkillLevelUpOperation? replay = null;
            if (command.IsLegacyOperation)
            {
                replay = skillLevelUpOperations
                    .Where(entry =>
                        entry.Key.UserId == command.UserId &&
                        entry.Value.IsLegacyOperation &&
                        string.Equals(
                            entry.Value.RequestFingerprint,
                            command.RequestFingerprint,
                            StringComparison.Ordinal) &&
                        entry.Value.ReplayUntilUtc >= evaluatedAtUtc)
                    .OrderByDescending(entry => entry.Value.CreatedAtUtc)
                    .Select(entry => entry.Value)
                    .FirstOrDefault();
            }
            else if (skillLevelUpOperations.TryGetValue(
                         (command.UserId, command.OperationId),
                         out var explicitOperation))
            {
                if (!string.Equals(
                        explicitOperation.RequestFingerprint,
                        command.RequestFingerprint,
                        StringComparison.Ordinal))
                {
                    return new UnitSkillLevelUpResult(
                        UnitSkillLevelUpStatus.Conflict,
                        null,
                        null,
                        null);
                }

                replay = explicitOperation;
            }

            if (replay is not null)
            {
                return new UnitSkillLevelUpResult(
                    UnitSkillLevelUpStatus.Replayed,
                    replay.ResponseJson,
                    GetAssets(command.UserId),
                    GetUnitSkills(command.UserId));
            }

            if (skillLevelUpOperations.ContainsKey((command.UserId, command.OperationId)))
            {
                throw new InvalidOperationException(
                    "The generated legacy unit skill operation ID is not unique.");
            }

            var beforeUnit = player.Units.SingleOrDefault(unit => unit.UnitId == command.UnitId);
            if (beforeUnit is null)
            {
                return new UnitSkillLevelUpResult(
                    UnitSkillLevelUpStatus.UnitNotOwned,
                    null,
                    null,
                    null);
            }

            var plannedSkills = new List<(
                (long UserId, int UnitId, int LearningType, int SkillSlot) Key,
                PlayerUnitSkillRecord Skill)>();
            foreach (var entry in command.Entries)
            {
                var skillKey = (
                    command.UserId,
                    command.UnitId,
                    entry.LearningType,
                    entry.SkillSlot);
                var applyStatus = UnitSkillLevelUpProgressionPolicy.TryApply(
                    command.ToSingle(entry),
                    beforeUnit,
                    unitSkills.GetValueOrDefault(skillKey),
                    out var nextSkill,
                    SkillCatalog);
                if (applyStatus != UnitSkillLevelUpStatus.Completed)
                {
                    return new UnitSkillLevelUpResult(
                        applyStatus,
                        null,
                        null,
                        null);
                }

                plannedSkills.Add((skillKey, nextSkill));
            }

            var beforeAssets = GetAssets(command.UserId);
            if (beforeAssets.SkillPoints < command.TotalSkillPoints)
            {
                return new UnitSkillLevelUpResult(
                    UnitSkillLevelUpStatus.InsufficientSkillPoints,
                    null,
                    null,
                    null);
            }

            var afterAssets = beforeAssets with
            {
                SkillPoints = beforeAssets.SkillPoints - command.TotalSkillPoints
            };
            var plannedKeys = plannedSkills.Select(plan => plan.Key).ToHashSet();
            var afterSkills = GetUnitSkills(command.UserId)
                .Where(skill => !plannedKeys.Contains((
                    command.UserId,
                    skill.UnitId,
                    skill.LearningType,
                    skill.SkillSlot)))
                .Concat(plannedSkills.Select(plan => plan.Skill))
                .OrderBy(skill => skill.UnitId)
                .ThenBy(skill => skill.LearningType)
                .ThenBy(skill => skill.SkillSlot)
                .ToArray();
            var responseJson = responseFactory(afterAssets, afterSkills);
            if (string.IsNullOrWhiteSpace(responseJson))
            {
                throw new InvalidOperationException(
                    "Unit skill level-up responses must be stored as non-empty JSON.");
            }

            var sourceKey = UnitSkillLevelUpProgressionPolicy.BuildAssetSourceKey(
                command.OperationId);
            if (assetLedgerSources.Contains((command.UserId, sourceKey)))
            {
                throw new InvalidOperationException(
                    "The unit skill transaction has a duplicate asset source.");
            }

            var ruleSnapshotJson = UnitSkillLevelUpBatchPolicy.SerializeRuleSnapshot(command);
            assetLedgerSources.Add((command.UserId, sourceKey));
            foreach (var plannedSkill in plannedSkills)
            {
                unitSkills[plannedSkill.Key] = plannedSkill.Skill;
            }
            assetLedger.Add(
                new PlayerAssetLedgerEntry(
                    null,
                    command.UserId,
                    sourceKey,
                    UnitSkillLevelUpProgressionPolicy.Operation,
                    command.AssetSourceId,
                    UnitSkillLevelUpProgressionPolicy.SkillPointAssortmentType,
                    0,
                    -command.TotalSkillPoints,
                    command.RequestedAtUtc));
            SetAssets(command.UserId, afterAssets);
            var completedAtUtc = clock.GetUtcNow().ToUniversalTime();
            skillLevelUpOperations[(command.UserId, command.OperationId)] =
                new StoredUnitSkillLevelUpOperation(
                    command.RequestFingerprint,
                    responseJson,
                    command.IsLegacyOperation,
                    completedAtUtc,
                    command.IsLegacyOperation
                        ? completedAtUtc + UnitSkillLevelUpProgressionPolicy.LegacyReplayWindow
                        : null,
                    ruleSnapshotJson);

            return new UnitSkillLevelUpResult(
                UnitSkillLevelUpStatus.Completed,
                responseJson,
                afterAssets,
                afterSkills);
        }
    }

    private static UnitSkillLevelUpResult UnauthorizedUnitSkillLevelUp() =>
        new(UnitSkillLevelUpStatus.Unauthorized, null, null, null);

    private InMemoryAuthorizedPlayerMutation<UnitExpItemUseResult> UseExpItemsAuthorized(
        UnitExpItemUseCommand command,
        PlayerRecord player,
        Func<PlayerUnitRecord, PlayerAssetBalances, string> responseFactory)
    {
        lock (sync)
        {
            var evaluatedAtUtc = clock.GetUtcNow().ToUniversalTime();
            StoredUnitExpItemUseOperation? replay = null;
            if (command.IsLegacyOperation)
            {
                replay = expItemOperations
                    .Where(entry =>
                        entry.Key.UserId == command.UserId &&
                        entry.Value.IsLegacyOperation &&
                        string.Equals(
                            entry.Value.RequestFingerprint,
                            command.RequestFingerprint,
                            StringComparison.Ordinal) &&
                        entry.Value.ReplayUntilUtc >= evaluatedAtUtc)
                    .OrderByDescending(entry => entry.Value.CreatedAtUtc)
                    .Select(entry => entry.Value)
                    .FirstOrDefault();
            }
            else if (expItemOperations.TryGetValue(
                         (command.UserId, command.OperationId),
                         out var explicitOperation))
            {
                if (!string.Equals(
                        explicitOperation.RequestFingerprint,
                        command.RequestFingerprint,
                        StringComparison.Ordinal))
                {
                    return UnchangedPlayerUnitExpItemUse(
                        player,
                        UnitExpItemUseStatus.Conflict);
                }

                replay = explicitOperation;
            }

            if (replay is not null)
            {
                var currentUnit = player.Units.SingleOrDefault(unit => unit.UnitId == command.UnitId);
                return new InMemoryAuthorizedPlayerMutation<UnitExpItemUseResult>(
                    player,
                    new UnitExpItemUseResult(
                        UnitExpItemUseStatus.Replayed,
                        replay.ResponseJson,
                        null,
                        currentUnit,
                        GetAssets(command.UserId)));
            }

            if (expItemOperations.ContainsKey((command.UserId, command.OperationId)))
            {
                throw new InvalidOperationException(
                    "The generated legacy unit EXP operation ID is not unique.");
            }

            var beforeUnit = player.Units.SingleOrDefault(unit => unit.UnitId == command.UnitId);
            if (beforeUnit is null)
            {
                return UnchangedPlayerUnitExpItemUse(player, UnitExpItemUseStatus.UnitNotOwned);
            }

            PlayerUnitRecord afterUnit;
            try
            {
                if (!UnitExpItemProgressionPolicy.TryApply(
                        command,
                        beforeUnit,
                        battleGrowthCatalog ?? throw new InvalidOperationException(
                            "The unit EXP growth catalog is unavailable."),
                        out afterUnit,
                        out _))
                {
                    return UnchangedPlayerUnitExpItemUse(
                        player,
                        UnitExpItemUseStatus.LevelCapReached);
                }
            }
            catch (InvalidOperationException)
            {
                return UnchangedPlayerUnitExpItemUse(
                    player,
                    UnitExpItemUseStatus.UnitStateConflict);
            }

            var beforeAssets = GetAssets(command.UserId);
            var availableItems = beforeAssets.Items.ToDictionary(item => item.ItemId, item => item.Amount);
            if (command.Items.Any(line =>
                    availableItems.GetValueOrDefault(line.ItemId) < line.ItemCount))
            {
                return UnchangedPlayerUnitExpItemUse(player, UnitExpItemUseStatus.InsufficientItem);
            }

            var afterAssets = PlayerAssetPolicy.ApplyMutations(
                beforeAssets,
                command.Items.Select(line =>
                    new PlayerAssetMutation(
                        UnitExpItemProgressionPolicy.ItemAssortmentType,
                        line.ItemId,
                        -line.ItemCount)));
            var responseJson = responseFactory(afterUnit, afterAssets);
            if (string.IsNullOrWhiteSpace(responseJson))
            {
                throw new InvalidOperationException(
                    "Unit EXP-item use responses must be stored as non-empty JSON.");
            }
            var completedAtUtc = clock.GetUtcNow().ToUniversalTime();

            var ledgerEntries = command.Items
                .Select(line =>
                {
                    var sourceKey = UnitExpItemProgressionPolicy.BuildAssetSourceKey(
                        command.OperationId,
                        line.ItemId);
                    return new PlayerAssetLedgerEntry(
                        null,
                        command.UserId,
                        sourceKey,
                        UnitExpItemProgressionPolicy.Operation,
                        command.UnitId,
                        UnitExpItemProgressionPolicy.ItemAssortmentType,
                        line.ItemId,
                        -line.ItemCount,
                        command.RequestedAtUtc);
                })
                .ToArray();
            if (ledgerEntries.Any(entry =>
                    assetLedgerSources.Contains((command.UserId, entry.SourceKey))))
            {
                throw new InvalidOperationException(
                    "The unit EXP-item transaction has a duplicate asset source.");
            }

            var updatedPlayer = player with
            {
                Units = player.Units
                    .Select(unit => unit.UnitId == command.UnitId ? afterUnit : unit)
                    .ToArray()
            };
            foreach (var ledgerEntry in ledgerEntries)
            {
                assetLedgerSources.Add((command.UserId, ledgerEntry.SourceKey));
                assetLedger.Add(ledgerEntry);
            }

            SetAssets(command.UserId, afterAssets);
            expItemOperations[(command.UserId, command.OperationId)] =
                new StoredUnitExpItemUseOperation(
                    command.RequestFingerprint,
                    responseJson,
                    command.IsLegacyOperation,
                    completedAtUtc,
                    command.IsLegacyOperation
                        ? completedAtUtc + UnitExpItemProgressionPolicy.LegacyReplayWindow
                        : null);

            return new InMemoryAuthorizedPlayerMutation<UnitExpItemUseResult>(
                updatedPlayer,
                new UnitExpItemUseResult(
                    UnitExpItemUseStatus.Completed,
                    responseJson,
                    beforeUnit,
                    afterUnit,
                    afterAssets));
        }
    }

    private static InMemoryAuthorizedPlayerMutation<UnitExpItemUseResult>
        UnchangedPlayerUnitExpItemUse(
            PlayerRecord player,
            UnitExpItemUseStatus status) =>
        new(player, new UnitExpItemUseResult(status, null, null, null, null));

    private static UnitExpItemUseResult UnauthorizedUnitExpItemUse() =>
        new(UnitExpItemUseStatus.Unauthorized, null, null, null, null);

    private InMemoryAuthorizedPlayerMutation<StaminaRecoveryResult> RecoverAuthorized(
        StaminaRecoveryCommand command,
        PlayerRecord player,
        Func<
            BattleStaminaState,
            BattleStaminaState,
            PlayerAssetBalances,
            PlayerAssetBalances,
            string> responseFactory)
    {
        lock (sync)
        {
            if (command.IsLegacyOperation)
            {
                var legacyKey = (command.UserId, command.RequestFingerprint);
                if (staminaRecoveryLegacyReplays.TryGetValue(legacyKey, out var legacyReplay))
                {
                    if (legacyReplay.ReplayUntilUtc is { } replayUntil &&
                        command.RequestedAtUtc <= replayUntil)
                    {
                        return new InMemoryAuthorizedPlayerMutation<StaminaRecoveryResult>(
                            player,
                            ReplayStaminaRecovery(legacyReplay));
                    }

                    staminaRecoveryLegacyReplays.Remove(legacyKey);
                }
            }
            else
            {
                var operationKey = (command.UserId, command.OperationId);
                if (staminaRecoveryOperations.TryGetValue(operationKey, out var stored))
                {
                    if (!string.Equals(
                            stored.RequestFingerprint,
                            command.RequestFingerprint,
                            StringComparison.Ordinal))
                    {
                        return new InMemoryAuthorizedPlayerMutation<StaminaRecoveryResult>(
                            player,
                            RecoveryResult(StaminaRecoveryStatus.Conflict));
                    }

                    return new InMemoryAuthorizedPlayerMutation<StaminaRecoveryResult>(
                        player,
                        ReplayStaminaRecovery(stored));
                }
            }

            var beforeStamina = ToState(GetStamina(command.UserId), command.UserId);
            var beforeAssets = GetAssets(command.UserId);
            var plan = StaminaRecoveryPolicy.AggregatePlan(command.ItemPlan);
            if (plan.Any(use =>
                    !StaminaRecoveryPolicy.TryGetRecoveryAmount(use.ItemId, out _)))
            {
                return new InMemoryAuthorizedPlayerMutation<StaminaRecoveryResult>(
                    player,
                    FailStaminaRecovery(
                        command,
                        beforeStamina,
                        beforeAssets,
                        StaminaRecoveryStatus.Unsupported,
                        StaminaRecoveryPolicy.UnsupportedErrorCode));
            }

            var recoveryAmount = checked((int)StaminaRecoveryPolicy.CalculateRecoveryAmount(command));
            var preciousCoinCost =
                (long)command.PreciousCoinCount * StaminaRecoveryPolicy.PreciousCoinPrice;

            if (beforeStamina.CurrentStamina >= StaminaRecoveryPolicy.ManualRecoveryStaminaLimit)
            {
                return new InMemoryAuthorizedPlayerMutation<StaminaRecoveryResult>(
                    player,
                    FailStaminaRecovery(
                        command,
                        beforeStamina,
                        beforeAssets,
                        StaminaRecoveryStatus.StaminaFull,
                        StaminaRecoveryPolicy.StaminaFullErrorCode));
            }

            if (plan.Any(use =>
                    (beforeAssets.Items
                        .SingleOrDefault(item => item.ItemId == use.ItemId)
                        ?.Amount ?? 0) < use.ItemCount))
            {
                return new InMemoryAuthorizedPlayerMutation<StaminaRecoveryResult>(
                    player,
                    FailStaminaRecovery(
                        command,
                        beforeStamina,
                        beforeAssets,
                        StaminaRecoveryStatus.InsufficientItem,
                        StaminaRecoveryPolicy.ItemNotOwnedErrorCode));
            }

            if (beforeAssets.FreeCoin < preciousCoinCost)
            {
                return new InMemoryAuthorizedPlayerMutation<StaminaRecoveryResult>(
                    player,
                    FailStaminaRecovery(
                        command,
                        beforeStamina,
                        beforeAssets,
                        StaminaRecoveryStatus.InsufficientPreciousCoin,
                        StaminaRecoveryPolicy.PreciousCoinShortageErrorCode));
            }

            var restored = Math.Min(
                (long)StaminaRecoveryPolicy.ManualRecoveryStaminaLimit -
                    beforeStamina.CurrentStamina,
                recoveryAmount);
            var afterStamina = beforeStamina with
            {
                CurrentStamina = checked(beforeStamina.CurrentStamina + (int)restored)
            };
            var mutations = plan
                .Select(use => new PlayerAssetMutation(
                    StaminaRecoveryPolicy.ItemAssortmentType,
                    use.ItemId,
                    -use.ItemCount))
                .ToList();
            if (preciousCoinCost > 0)
            {
                mutations.Add(new PlayerAssetMutation(
                    StaminaRecoveryPolicy.PreciousCoinAssortmentType,
                    0,
                    -preciousCoinCost));
            }

            var afterAssets = PlayerAssetPolicy.ApplyMutations(beforeAssets, mutations);
            var responseJson = responseFactory(
                beforeStamina,
                afterStamina,
                beforeAssets,
                afterAssets);
            if (string.IsNullOrWhiteSpace(responseJson))
            {
                throw new InvalidOperationException(
                    "Stamina recovery responses must be stored as non-empty JSON.");
            }

            // Mirrors the Postgres UNIQUE (user_id, source_key): the original
            // single-item route keeps its unsuffixed key, anything wider gets one
            // key per line.
            var singleItemRoute = plan.Count == 1 && command.PreciousCoinCount == 0;
            var ledgerEntries = plan
                .Select(use => new PlayerAssetLedgerEntry(
                    null,
                    command.UserId,
                    singleItemRoute
                        ? StaminaRecoveryPolicy.BuildAssetSourceKey(command.OperationId)
                        : StaminaRecoveryPolicy.BuildAssetSourceKey(
                            command.OperationId,
                            $"item-{use.ItemId}"),
                    StaminaRecoveryPolicy.Operation,
                    use.ItemId,
                    StaminaRecoveryPolicy.ItemAssortmentType,
                    use.ItemId,
                    -use.ItemCount,
                    command.RequestedAtUtc))
                .ToList();
            if (preciousCoinCost > 0)
            {
                ledgerEntries.Add(new PlayerAssetLedgerEntry(
                    null,
                    command.UserId,
                    StaminaRecoveryPolicy.BuildAssetSourceKey(
                        command.OperationId,
                        "precious-coin"),
                    StaminaRecoveryPolicy.Operation,
                    0,
                    StaminaRecoveryPolicy.PreciousCoinAssortmentType,
                    0,
                    -preciousCoinCost,
                    command.RequestedAtUtc));
            }

            foreach (var entry in ledgerEntries)
            {
                if (!assetLedgerSources.Add((command.UserId, entry.SourceKey)))
                {
                    throw new InvalidOperationException(
                        "The stamina recovery item source has already been applied.");
                }
            }

            stamina[command.UserId] = (
                afterStamina.MaxStamina,
                afterStamina.CurrentStamina,
                afterStamina.ReservedStamina);
            SetAssets(command.UserId, afterAssets);
            assetLedger.AddRange(ledgerEntries);
            if (command.PreciousCoinCount > 0)
            {
                staminaRecoveryPreciousCoinCharges.Add((
                    command.UserId,
                    GameBusinessCalendar.GetBusinessDate(command.RequestedAtUtc),
                    command.OperationId,
                    command.PreciousCoinCount));
            }
            var storedOperation = new StoredStaminaRecoveryOperation(
                command.RequestFingerprint,
                "completed",
                plan.Count > 0 ? plan[0].ItemId : 0,
                plan.Count > 0 ? plan[0].ItemCount : 0,
                beforeStamina,
                afterStamina,
                beforeAssets,
                afterAssets,
                responseJson,
                null,
                command.IsLegacyOperation,
                command.IsLegacyOperation
                    ? command.RequestedAtUtc + StaminaRecoveryPolicy.LegacyReplayWindow
                    : null,
                StaminaRecoveryPolicy.PolicyRevision,
                recoveryAmount,
                (int)restored);
            if (command.IsLegacyOperation)
            {
                staminaRecoveryLegacyReplays[(command.UserId, command.RequestFingerprint)] =
                    storedOperation;
            }
            else
            {
                staminaRecoveryOperations[(command.UserId, command.OperationId)] = storedOperation;
            }
            return new InMemoryAuthorizedPlayerMutation<StaminaRecoveryResult>(
                player,
                new StaminaRecoveryResult(
                    StaminaRecoveryStatus.Completed,
                    responseJson,
                    beforeStamina,
                    afterStamina,
                    beforeAssets,
                    afterAssets,
                    null));
        }
    }

    private StaminaRecoveryResult FailStaminaRecovery(
        StaminaRecoveryCommand command,
        BattleStaminaState beforeStamina,
        PlayerAssetBalances beforeAssets,
        StaminaRecoveryStatus status,
        string errorCode)
    {
        var responseJson = StaminaRecoveryPolicy.BuildFailureSnapshot(errorCode);
        if (!command.IsLegacyOperation)
        {
            staminaRecoveryOperations[(command.UserId, command.OperationId)] =
                new StoredStaminaRecoveryOperation(
                    command.RequestFingerprint,
                    "failed",
                    command.ItemId,
                    command.ItemCount,
                    beforeStamina,
                    beforeStamina,
                    beforeAssets,
                    beforeAssets,
                    responseJson,
                    errorCode,
                    IsLegacyOperation: false,
                    ReplayUntilUtc: null,
                    PolicyRevision: StaminaRecoveryPolicy.PolicyRevision,
                    RecoveryAmount: StaminaRecoveryPolicy.TryGetRecoveryAmount(
                        command.ItemId,
                        out var recoveryAmount)
                        ? recoveryAmount
                        : null,
                    RestoredStamina: 0);
        }

        return new StaminaRecoveryResult(
            status,
            responseJson,
            beforeStamina,
            beforeStamina,
            beforeAssets,
            beforeAssets,
            errorCode);
    }

    private static StaminaRecoveryResult ReplayStaminaRecovery(
        StoredStaminaRecoveryOperation stored) =>
        stored.State switch
        {
            "completed" => new StaminaRecoveryResult(
                StaminaRecoveryStatus.Replayed,
                stored.ResponseJson,
                stored.BeforeStamina,
                stored.AfterStamina,
                stored.BeforeAssets,
                stored.AfterAssets,
                null),
            "failed" => new StaminaRecoveryResult(
                ResolveFailureStatus(stored.ErrorCode),
                stored.ResponseJson,
                stored.BeforeStamina,
                stored.AfterStamina,
                stored.BeforeAssets,
                stored.AfterAssets,
                stored.ErrorCode),
            "pending" => RecoveryResult(StaminaRecoveryStatus.OperationInProgress),
            _ => throw new InvalidOperationException(
                "The in-memory stamina recovery operation has an invalid state.")
        };

    private static StaminaRecoveryResult RecoveryResult(StaminaRecoveryStatus status) =>
        new(status, null, null, null, null, null, null);

    private static StaminaRecoveryStatus ResolveFailureStatus(string? errorCode) =>
        errorCode switch
        {
            StaminaRecoveryPolicy.ItemNotOwnedErrorCode => StaminaRecoveryStatus.InsufficientItem,
            StaminaRecoveryPolicy.StaminaFullErrorCode => StaminaRecoveryStatus.StaminaFull,
            StaminaRecoveryPolicy.UnsupportedErrorCode => StaminaRecoveryStatus.Unsupported,
            _ => StaminaRecoveryStatus.Failed
        };

    private static StaminaRecoveryResult UnauthorizedStaminaRecovery() =>
        RecoveryResult(StaminaRecoveryStatus.Unauthorized);

    private InMemoryAuthorizedPlayerMutation<UnitRankUpResult> RankUpAuthorized(
        UnitRankUpCommand command,
        PlayerRecord player,
        Func<UnitRankUpRule, IReadOnlyList<PlayerUnitSkillRecord>, PlayerUnitRecord, PlayerUnitRecord,
            PlayerAssetBalances, PlayerAssetBalances, string>
            responseFactory)
    {
        lock (sync)
        {
            var evaluatedAtUtc = clock.GetUtcNow().ToUniversalTime();
            StoredUnitRankUpOperation? replay = null;
            if (command.IsLegacyOperation)
            {
                replay = rankUpOperations
                    .Where(entry =>
                        entry.Key.UserId == command.UserId &&
                        entry.Value.IsLegacyOperation &&
                        string.Equals(
                            entry.Value.RequestFingerprint,
                            command.RequestFingerprint,
                            StringComparison.Ordinal) &&
                        entry.Value.ReplayUntilUtc >= evaluatedAtUtc)
                    .OrderByDescending(entry => entry.Value.CreatedAtUtc)
                    .Select(entry => entry.Value)
                    .FirstOrDefault();
            }
            else if (rankUpOperations.TryGetValue(
                         (command.UserId, command.OperationId),
                         out var explicitOperation))
            {
                if (!string.Equals(
                        explicitOperation.RequestFingerprint,
                        command.RequestFingerprint,
                        StringComparison.Ordinal))
                {
                    return UnchangedPlayerRankUp(player, UnitRankUpStatus.Conflict);
                }

                replay = explicitOperation;
            }

            if (replay is not null)
            {
                var currentUnit = player.Units.SingleOrDefault(unit => unit.UnitId == command.UnitId);
                var currentAssets = GetAssets(command.UserId);
                return new InMemoryAuthorizedPlayerMutation<UnitRankUpResult>(
                    player,
                    new UnitRankUpResult(
                        UnitRankUpStatus.Replayed,
                        replay.ResponseJson,
                        null,
                        currentUnit,
                        null,
                        currentAssets,
                        replay.Rule,
                        replay.MaterialDebits));
            }

            if (rankUpOperations.ContainsKey((command.UserId, command.OperationId)))
            {
                throw new InvalidOperationException(
                    "The generated legacy unit Rank-up operation ID is not unique.");
            }

            var beforeUnit = player.Units.SingleOrDefault(unit => unit.UnitId == command.UnitId);
            if (beforeUnit is null)
            {
                return UnchangedPlayerRankUp(player, UnitRankUpStatus.UnitNotOwned);
            }

            var applyStatus = UnitRankUpProgressionPolicy.TryApply(
                command,
                beforeUnit,
                out var afterUnit);
            if (applyStatus != UnitRankUpStatus.Completed)
            {
                return UnchangedPlayerRankUp(player, applyStatus);
            }

            var rule = command.Rule ?? throw new InvalidOperationException(
                "A completed unit Rank-up has no rule snapshot.");
            var beforeAssets = GetAssets(command.UserId);
            var materialBalances = beforeAssets.Items.ToDictionary(
                item => checked((int)item.ItemId),
                item => item.Amount);
            if (!UnitRankUpProgressionPolicy.TryAllocateMaterials(
                    rule,
                    materialBalances,
                    out var debits))
            {
                return UnchangedPlayerRankUp(player, UnitRankUpStatus.InsufficientMaterials);
            }

            var afterAssets = debits.Aggregate(
                beforeAssets,
                (assets, debit) => DebitItem(assets, debit.ItemId, debit.Count));
            var (skills, rankPassiveToInsert) = PrepareRankPassiveSkills(
                afterUnit,
                unitSkills
                .Where(entry => entry.Key.UserId == command.UserId)
                .Select(entry => entry.Value)
                .OrderBy(entry => entry.UnitId)
                .ThenBy(entry => entry.LearningType)
                .ThenBy(entry => entry.SkillSlot)
                .ToArray());
            var responseJson = responseFactory(
                rule,
                skills,
                beforeUnit,
                afterUnit,
                beforeAssets,
                afterAssets);
            if (string.IsNullOrWhiteSpace(responseJson))
            {
                throw new InvalidOperationException(
                    "Unit Rank-up responses must be stored as non-empty JSON.");
            }

            var sourceKeys = debits
                .Select(debit => UnitRankUpProgressionPolicy.BuildMaterialAssetSourceKey(
                    command.OperationId,
                    debit.ItemId))
                .ToArray();
            if (sourceKeys.Any(sourceKey =>
                    assetLedgerSources.Contains((command.UserId, sourceKey))))
            {
                throw new InvalidOperationException(
                    "The unit Rank-up transaction has a duplicate asset source.");
            }

            var updatedPlayer = player with
            {
                Units = player.Units
                    .Select(unit => unit.UnitId == command.UnitId ? afterUnit : unit)
                    .ToArray()
            };
            if (rankPassiveToInsert is not null)
            {
                unitSkills[(
                    command.UserId,
                    rankPassiveToInsert.UnitId,
                    rankPassiveToInsert.LearningType,
                    rankPassiveToInsert.SkillSlot)] = rankPassiveToInsert;
            }
            foreach (var debit in debits)
            {
                var sourceKey = UnitRankUpProgressionPolicy.BuildMaterialAssetSourceKey(
                    command.OperationId,
                    debit.ItemId);
                assetLedgerSources.Add((command.UserId, sourceKey));
                assetLedger.Add(
                    new PlayerAssetLedgerEntry(
                        null,
                        command.UserId,
                        sourceKey,
                        UnitRankUpProgressionPolicy.Operation,
                        command.UnitId,
                        debit.AssortmentType,
                        debit.ItemId,
                        -debit.Count,
                        command.RequestedAtUtc));
            }

            SetAssets(command.UserId, afterAssets);
            var completedAtUtc = clock.GetUtcNow().ToUniversalTime();
            rankUpOperations[(command.UserId, command.OperationId)] =
                new StoredUnitRankUpOperation(
                    command.RequestFingerprint,
                    responseJson,
                    command.IsLegacyOperation,
                    completedAtUtc,
                    command.IsLegacyOperation
                        ? completedAtUtc + UnitRankUpProgressionPolicy.LegacyReplayWindow
                        : null,
                    rule,
                    debits);
            return new InMemoryAuthorizedPlayerMutation<UnitRankUpResult>(
                updatedPlayer,
                new UnitRankUpResult(
                    UnitRankUpStatus.Completed,
                    responseJson,
                    beforeUnit,
                    afterUnit,
                    beforeAssets,
                    afterAssets,
                    rule,
                    debits));
        }
    }

    private static InMemoryAuthorizedPlayerMutation<UnitRankUpResult>
        UnchangedPlayerRankUp(PlayerRecord player, UnitRankUpStatus status) =>
        new(player, new UnitRankUpResult(status, null, null, null, null, null, null, null));

    private (IReadOnlyList<PlayerUnitSkillRecord> Skills, PlayerUnitSkillRecord? RankPassiveToInsert)
        PrepareRankPassiveSkills(
            PlayerUnitRecord unit,
            IReadOnlyList<PlayerUnitSkillRecord> currentSkills)
    {
        if (!SkillCatalog.TryGetRankPassive(unit.UnitId, unit.UnitRank, out var definition) ||
            definition is null)
        {
            if (unit.UnitRank >= UnitSkillLevelUpCatalog.RankPassiveUnlockRank)
            {
                throw new InvalidOperationException("Owned unit has no supported Rank passive definition.");
            }

            return (currentSkills, null);
        }

        var matching = currentSkills
            .Where(skill =>
                skill.UnitId == unit.UnitId &&
                skill.LearningType == UnitSkillLevelUpCatalog.LearningType &&
                (skill.SkillSlot == UnitSkillLevelUpCatalog.RankPassiveSlot ||
                 skill.SkillId == definition.SkillId))
            .ToArray();
        if (matching.Length > 1 || matching.Any(skill =>
                skill.SkillSlot != definition.SkillSlot ||
                skill.SkillId != definition.SkillId ||
                skill.SkillLevel < 1))
        {
            throw new InvalidOperationException("Rank passive conflicts with persisted skill state.");
        }

        if (matching.Length == 1)
        {
            return (currentSkills, null);
        }

        var inserted = new PlayerUnitSkillRecord(
            unit.UnitId,
            UnitSkillLevelUpCatalog.LearningType,
            definition.SkillSlot,
            definition.SkillId,
            1);
        return (
            currentSkills
                .Append(inserted)
                .OrderBy(skill => skill.UnitId)
                .ThenBy(skill => skill.LearningType)
                .ThenBy(skill => skill.SkillSlot)
                .ToArray(),
            inserted);
    }

    private static UnitRankUpResult UnauthorizedUnitRankUp() =>
        new(UnitRankUpStatus.Unauthorized, null, null, null, null, null, null, null);

    private InMemoryAuthorizedPlayerMutation<UnitPromotionResult> PromoteAuthorized(
        UnitPromotionCommand command,
        PlayerRecord player,
        Func<UnitPromotionRule, PlayerUnitRecord, PlayerUnitRecord, PlayerAssetBalances, PlayerAssetBalances, string>
            responseFactory)
    {
        lock (sync)
        {
            var evaluatedAtUtc = clock.GetUtcNow().ToUniversalTime();
            StoredUnitPromotionOperation? replay = null;
            if (command.IsLegacyOperation)
            {
                replay = promotionOperations
                    .Where(entry =>
                        entry.Key.UserId == command.UserId &&
                        entry.Value.IsLegacyOperation &&
                        string.Equals(
                            entry.Value.RequestFingerprint,
                            command.RequestFingerprint,
                            StringComparison.Ordinal) &&
                        entry.Value.ReplayUntilUtc >= evaluatedAtUtc)
                    .OrderByDescending(entry => entry.Value.CreatedAtUtc)
                    .Select(entry => entry.Value)
                    .FirstOrDefault();
            }
            else if (promotionOperations.TryGetValue(
                         (command.UserId, command.OperationId),
                         out var explicitOperation))
            {
                if (!string.Equals(
                        explicitOperation.RequestFingerprint,
                        command.RequestFingerprint,
                        StringComparison.Ordinal))
                {
                    return UnchangedPlayerPromotion(player, UnitPromotionStatus.Conflict);
                }

                replay = explicitOperation;
            }

            if (replay is not null)
            {
                var currentUnit = player.Units.SingleOrDefault(unit => unit.UnitId == command.UnitId);
                var currentAssets = GetAssets(command.UserId);
                return new InMemoryAuthorizedPlayerMutation<UnitPromotionResult>(
                    player,
                    new UnitPromotionResult(
                        UnitPromotionStatus.Replayed,
                        replay.ResponseJson,
                        null,
                        currentUnit,
                        null,
                        currentAssets,
                        replay.Rule));
            }

            if (promotionOperations.ContainsKey((command.UserId, command.OperationId)))
            {
                throw new InvalidOperationException(
                    "The generated legacy unit Promotion operation ID is not unique.");
            }

            var beforeUnit = player.Units.SingleOrDefault(unit => unit.UnitId == command.UnitId);
            if (beforeUnit is null)
            {
                return UnchangedPlayerPromotion(player, UnitPromotionStatus.UnitNotOwned);
            }

            var applyStatus = UnitPromotionProgressionPolicy.TryApply(
                command,
                beforeUnit,
                out var afterUnit);
            if (applyStatus != UnitPromotionStatus.Completed)
            {
                return UnchangedPlayerPromotion(player, applyStatus);
            }

            var rule = command.Rule ?? throw new InvalidOperationException(
                "A completed unit Promotion has no rule snapshot.");
            var beforeAssets = GetAssets(command.UserId);
            if (rule.Materials.Any(
                    material => (beforeAssets.Items.SingleOrDefault(
                        item => item.ItemId == material.ItemId)?.Amount ?? 0) < material.Count))
            {
                return UnchangedPlayerPromotion(player, UnitPromotionStatus.InsufficientMaterials);
            }

            var afterAssets = rule.Materials.Aggregate(
                beforeAssets,
                (assets, material) => DebitItem(assets, material.ItemId, material.Count));
            var responseJson = responseFactory(rule, beforeUnit, afterUnit, beforeAssets, afterAssets);
            if (string.IsNullOrWhiteSpace(responseJson))
            {
                throw new InvalidOperationException(
                    "Unit promotion responses must be stored as non-empty JSON.");
            }

            var sourceKeys = rule.Materials
                .Select(material => UnitPromotionProgressionPolicy.BuildMaterialAssetSourceKey(
                    command.OperationId,
                    material.ItemId))
                .ToArray();
            if (sourceKeys.Any(sourceKey =>
                    assetLedgerSources.Contains((command.UserId, sourceKey))))
            {
                throw new InvalidOperationException(
                    "The unit promotion transaction has a duplicate asset source.");
            }

            var updatedPlayer = player with
            {
                Units = player.Units
                    .Select(unit => unit.UnitId == command.UnitId ? afterUnit : unit)
                    .ToArray()
            };
            foreach (var material in rule.Materials)
            {
                var sourceKey = UnitPromotionProgressionPolicy.BuildMaterialAssetSourceKey(
                    command.OperationId,
                    material.ItemId);
                assetLedgerSources.Add((command.UserId, sourceKey));
                assetLedger.Add(
                    new PlayerAssetLedgerEntry(
                        null,
                        command.UserId,
                        sourceKey,
                        UnitPromotionProgressionPolicy.Operation,
                        command.UnitId,
                        material.AssortmentType,
                        material.ItemId,
                        -material.Count,
                        command.RequestedAtUtc));
            }

            SetAssets(command.UserId, afterAssets);
            var completedAtUtc = clock.GetUtcNow().ToUniversalTime();
            promotionOperations[(command.UserId, command.OperationId)] =
                new StoredUnitPromotionOperation(
                    command.RequestFingerprint,
                    responseJson,
                    command.IsLegacyOperation,
                    completedAtUtc,
                    command.IsLegacyOperation
                        ? completedAtUtc + UnitPromotionProgressionPolicy.LegacyReplayWindow
                        : null,
                    rule);
            return new InMemoryAuthorizedPlayerMutation<UnitPromotionResult>(
                updatedPlayer,
                new UnitPromotionResult(
                    UnitPromotionStatus.Completed,
                    responseJson,
                    beforeUnit,
                    afterUnit,
                    beforeAssets,
                    afterAssets,
                    rule));
        }
    }

    private static InMemoryAuthorizedPlayerMutation<UnitPromotionResult>
        UnchangedPlayerPromotion(PlayerRecord player, UnitPromotionStatus status) =>
        new(player, new UnitPromotionResult(status, null, null, null, null, null, null));

    private static UnitPromotionResult UnauthorizedUnitPromotion() =>
        new(UnitPromotionStatus.Unauthorized, null, null, null, null, null, null);

    /// <summary>
    /// Reads the stamina row, settling natural recovery onto it first. This is
    /// the shared read entry point for every stamina path, which mirrors where
    /// the Postgres store settles (inside its row lock) so both stores refill
    /// identically.
    /// </summary>
    private (int Max, int Current, int Reserved) GetStamina(long userId) =>
        SettleStamina(
            userId,
            stamina.TryGetValue(userId, out var stored)
                ? stored
                : (
                    Max: FirstNormalStageSettlementPolicy.MaxStamina,
                    Current: FirstNormalStageSettlementPolicy.MaxStamina,
                    Reserved: 0));

    private (int Max, int Current, int Reserved) SettleStamina(
        long userId,
        (int Max, int Current, int Reserved) value)
    {
        var nowUtc = clock.GetUtcNow();
        var anchor = staminaRecovery.TryGetValue(userId, out var recovery)
            ? recovery.Anchor
            : nowUtc;
        var settlement = StaminaNaturalRecoveryPolicy.Settle(
            value.Current,
            value.Max,
            anchor,
            nowUtc);
        staminaRecovery[userId] = (settlement.AnchorUtc, settlement.RecoveryElapsedSeconds);
        if (settlement.Stamina == value.Current)
        {
            return value;
        }

        var settled = (value.Max, settlement.Stamina, value.Reserved);
        stamina[userId] = settled;
        return settled;
    }

    private (int Max, int Current, int Reserved) ResolveStartStamina(
        long userId,
        string? growthRevision,
        PlayerRecord? playerSnapshot,
        BattleGrowthCatalog? growthCatalog)
    {
        if (growthRevision is null)
        {
            return GetStamina(userId);
        }

        if (growthCatalog is null ||
            !string.Equals(
                growthRevision,
                BattleGrowthCatalog.RevisionId,
                StringComparison.Ordinal) ||
            playerSnapshot is null ||
            playerSnapshot.UserId != userId ||
            !growthCatalog.TryGetPlayerRank(playerSnapshot.UserRank, out var rank) ||
            rank is null)
        {
            throw new InvalidOperationException(
                "A growth-enabled battle start requires the approved player growth snapshot.");
        }

        if (stamina.TryGetValue(userId, out var current))
        {
            return current;
        }

        var initial = (rank.MaxStamina, rank.MaxStamina, 0);
        stamina[userId] = initial;
        return initial;
    }

    private PlayerAssetBalances GetAssets(long userId)
    {
        if (!materializedAssetUsers.Contains(userId) && initialAssetsFactory is not null)
        {
            return initialAssetsFactory(userId) ??
                throw new InvalidOperationException(
                    "The in-memory initial asset factory must return a balance snapshot.");
        }

        var skillPoints = assetBalances.GetValueOrDefault((
            userId,
            FirstNormalStageSettlementPolicy.SkillPointAssortmentType,
            0));
        var ordinaryCoin = assetBalances.GetValueOrDefault((
            userId,
            FirstNormalStageSettlementPolicy.OrdinaryCoinAssortmentType,
            0));
        var freeCoin = assetBalances.GetValueOrDefault((
            userId,
            FirstNormalStageSettlementPolicy.FreePreciousCoinAssortmentType,
            0));
        // Every expedition settlement credits conquest points. Without reading them back
        // the ledger would hold the grant while the projected balance stayed at zero,
        // which is exactly the "+300 on the result screen, 0 in the header" defect.
        var conquestPoint = assetBalances.GetValueOrDefault((
            userId,
            PlayerAssetPolicy.ConquestPointAssortmentType,
            0));
        var items = assetBalances
            .Where(entry =>
                entry.Key.UserId == userId &&
                entry.Key.AssortmentType == FirstNormalStageSettlementPolicy.ItemAssortmentType &&
                entry.Value > 0)
            .OrderBy(entry => entry.Key.AssetId)
            .Select(entry => new PlayerAssetItemBalance(entry.Key.AssetId, entry.Value))
            .ToArray();
        var growthEquipments = assetBalances
            .Where(entry =>
                entry.Key.UserId == userId &&
                entry.Key.AssortmentType == PlayerAssetPolicy.GrowthEquipmentAssortmentType)
            .OrderBy(entry => entry.Key.AssetId)
            .Select(entry => new PlayerAssetGrowthEquipmentBalance(
                entry.Key.AssetId,
                checked((int)entry.Value)))
            .ToArray();
        return new PlayerAssetBalances(skillPoints, ordinaryCoin, freeCoin, items)
        {
            PaidCoin = assetBalances.GetValueOrDefault((userId, PlayerAssetPolicy.PaidPreciousCoinAssortmentType, 0)),
            GrowthEquipments = growthEquipments,
            ConquestPoint = conquestPoint,
            RescuePoint = assetBalances.GetValueOrDefault((userId, PlayerAssetPolicy.RescuePointAssortmentType, 0)),
            Dust = assetBalances.GetValueOrDefault((userId, PlayerAssetPolicy.DustAssortmentType, 0))
        };
    }

    private static PlayerAssetBalances DebitItem(
        PlayerAssetBalances assets,
        long itemId,
        long amount)
    {
        var items = assets.Items
            .GroupBy(item => item.ItemId)
            .ToDictionary(group => group.Key, group => group.Sum(item => item.Amount));
        if (!items.TryGetValue(itemId, out var available) || available < amount)
        {
            throw new InvalidOperationException("The item balance cannot be debited.");
        }

        items[itemId] = available - amount;
        return assets with
        {
            Items = items
                .Where(item => item.Value > 0)
                .OrderBy(item => item.Key)
                .Select(item => new PlayerAssetItemBalance(item.Key, item.Value))
                .ToArray()
        };
    }

    private IReadOnlyList<PlayerUnitSkillRecord> GetUnitSkills(long userId) =>
        unitSkills
            .Where(entry => entry.Key.UserId == userId)
            .Select(entry => entry.Value)
            .OrderBy(entry => entry.UnitId)
            .ThenBy(entry => entry.LearningType)
            .ThenBy(entry => entry.SkillSlot)
            .ToArray();

    private void SetAssets(long userId, PlayerAssetBalances assets)
    {
        var keys = assetBalances.Keys
            .Where(key => key.UserId == userId)
            .ToArray();
        foreach (var key in keys)
        {
            assetBalances.Remove(key);
        }

        AddBalance(
            userId,
            FirstNormalStageSettlementPolicy.SkillPointAssortmentType,
            0,
            assets.SkillPoints);
        AddBalance(
            userId,
            FirstNormalStageSettlementPolicy.OrdinaryCoinAssortmentType,
            0,
            assets.OrdinaryCoin);
        AddBalance(
            userId,
            FirstNormalStageSettlementPolicy.FreePreciousCoinAssortmentType,
            0,
            assets.FreeCoin);
        AddBalance(userId, PlayerAssetPolicy.PaidPreciousCoinAssortmentType, 0, assets.PaidCoin);
        // SetAssets clears every key for the user first, so omitting a currency here
        // silently erases it on the next write rather than merely failing to store it.
        AddBalance(
            userId,
            PlayerAssetPolicy.ConquestPointAssortmentType,
            0,
            assets.ConquestPoint);
        AddBalance(userId, PlayerAssetPolicy.RescuePointAssortmentType, 0, assets.RescuePoint);
        AddBalance(userId, PlayerAssetPolicy.DustAssortmentType, 0, assets.Dust);
        foreach (var item in assets.Items)
        {
            AddBalance(
                userId,
                FirstNormalStageSettlementPolicy.ItemAssortmentType,
                item.ItemId,
                item.Amount);
        }

        foreach (var equipment in assets.GrowthEquipments)
        {
            assetBalances[(
                userId,
                PlayerAssetPolicy.GrowthEquipmentAssortmentType,
                equipment.EquipmentId)] = equipment.Amount;
        }

        materializedAssetUsers.Add(userId);
    }

    private void AddBalance(
        long userId,
        int assortmentType,
        long assetId,
        long amount)
    {
        if (amount > 0)
        {
            assetBalances[(userId, assortmentType, assetId)] = amount;
        }
    }

    private void ExpireTickets(DateTimeOffset now, long? userId = null)
    {
        var expired = tickets
            .Where(entry =>
                !entry.Value.IsCompleted &&
                (userId is null || entry.Value.UserId == userId) &&
                now - entry.Value.StartedAtUtc >= ActiveBattleTicketStore.TicketLifetime)
            .Select(entry => entry.Key)
            .ToArray();
        foreach (var key in expired)
        {
            ReleaseTicket(key);
        }
    }

    private void ReleaseOtherSessionTickets(long userId, string currentSessionFingerprint)
    {
        var superseded = tickets
            .Where(entry =>
                entry.Key.UserId == userId &&
                !string.Equals(
                    entry.Key.SessionFingerprint,
                    currentSessionFingerprint,
                    StringComparison.Ordinal) &&
                !entry.Value.IsCompleted)
            .Select(entry => entry.Key)
            .ToArray();
        foreach (var key in superseded)
        {
            ReleaseTicket(key);
        }
    }

    private void ReleaseTicket((long UserId, string SessionFingerprint) key)
    {
        var ticket = tickets[key];
        tickets.Remove(key);
        var current = GetStamina(ticket.UserId);
        stamina[ticket.UserId] = (
            current.Max,
            current.Current,
            Math.Max(0, current.Reserved - ticket.ReservedStamina));
    }

    private static IReadOnlyList<BattleRewardLedgerEntry> BuildRewardLedgerEntries(
        Ticket ticket,
        bool isFirstClear,
        int newlyCompletedMask,
        bool allMissionsNewlyCompleted,
        DateTimeOffset createdAtUtc)
    {
        var reward = ticket.RewardSnapshot
            ?? throw new InvalidOperationException("The battle ticket has no reward snapshot.");
        var entries = new List<BattleRewardLedgerEntry>
        {
            new(
                ticket.TicketId,
                ticket.UserId,
                ticket.StageId,
                "stage",
                ticket.StageId,
                FirstNormalStageSettlementPolicy.UserExperienceAssortmentType,
                0,
                reward.UserExperience,
                createdAtUtc),
            new(
                ticket.TicketId,
                ticket.UserId,
                ticket.StageId,
                "stage",
                ticket.StageId,
                FirstNormalStageSettlementPolicy.UnitExperienceAssortmentType,
                0,
                reward.UnitExperience,
                createdAtUtc),
            new(
                ticket.TicketId,
                ticket.UserId,
                ticket.StageId,
                "stage",
                ticket.StageId,
                FirstNormalStageSettlementPolicy.SkillPointAssortmentType,
                0,
                reward.SkillPoints,
                createdAtUtc)
        };
        if (isFirstClear)
        {
            entries.Add(new BattleRewardLedgerEntry(
                ticket.TicketId,
                ticket.UserId,
                ticket.StageId,
                "first_clear",
                ticket.StageId,
                FirstNormalStageSettlementPolicy.UserExperienceAssortmentType,
                0,
                reward.FirstClearUserExperience,
                createdAtUtc));
        }

        AddMissionRewardEntries(
            entries,
            ticket,
            newlyCompletedMask,
            allMissionsNewlyCompleted,
            createdAtUtc);
        // The training stage has genuinely zero experience and skill rewards;
        // reward intents and asset ledgers contain only positive grants.
        return entries.Where(entry => entry.Amount > 0).ToArray();
    }

    private static void AddMissionRewardEntries(
        ICollection<BattleRewardLedgerEntry> entries,
        Ticket ticket,
        int newlyCompletedMask,
        bool allMissionsNewlyCompleted,
        DateTimeOffset createdAtUtc)
    {
        if (ticket.EventCombatSnapshot is { MissionRewards: not null } frozenMissions)
        {
            foreach (var entry in EventBattleCombatSnapshotPolicy.BuildMissionRewardEntries(
                frozenMissions, ticket.TicketId, ticket.UserId, newlyCompletedMask,
                allMissionsNewlyCompleted, createdAtUtc)) entries.Add(entry);
            return;
        }

        if ((newlyCompletedMask & 1) != 0)
        {
            entries.Add(new BattleRewardLedgerEntry(
                ticket.TicketId,
                ticket.UserId,
                ticket.StageId,
                "mission",
                FirstNormalStageSettlementPolicy.VictoryMissionId,
                FirstNormalStageSettlementPolicy.FreePreciousCoinAssortmentType,
                0,
                FirstNormalStageSettlementPolicy.VictoryMissionRewardAmount,
                createdAtUtc));
        }

        if ((newlyCompletedMask & (1 << 1)) != 0)
        {
            entries.Add(new BattleRewardLedgerEntry(
                ticket.TicketId,
                ticket.UserId,
                ticket.StageId,
                "mission",
                FirstNormalStageSettlementPolicy.ThreeSurvivorsMissionId,
                FirstNormalStageSettlementPolicy.OrdinaryCoinAssortmentType,
                0,
                FirstNormalStageSettlementPolicy.ThreeSurvivorsMissionRewardAmount,
                createdAtUtc));
        }

        if ((newlyCompletedMask & (1 << 2)) != 0)
        {
            entries.Add(new BattleRewardLedgerEntry(
                ticket.TicketId,
                ticket.UserId,
                ticket.StageId,
                "mission",
                FirstNormalStageSettlementPolicy.FourSurvivorsMissionId,
                FirstNormalStageSettlementPolicy.ItemAssortmentType,
                FirstNormalStageSettlementPolicy.FourSurvivorsMissionRewardItemId,
                FirstNormalStageSettlementPolicy.FourSurvivorsMissionRewardAmount,
                createdAtUtc));
        }

        if (allMissionsNewlyCompleted)
        {
            entries.Add(new BattleRewardLedgerEntry(
                ticket.TicketId,
                ticket.UserId,
                ticket.StageId,
                "mission_all",
                ticket.StageId,
                FirstNormalStageSettlementPolicy.FreePreciousCoinAssortmentType,
                0,
                FirstNormalStageSettlementPolicy.AllMissionsRewardAmount,
                createdAtUtc));
        }
    }

    private static BattleTicketSnapshot Snapshot(Ticket ticket) =>
        new(
            ticket.TicketId,
            ticket.UserId,
            ticket.StageId,
            ActiveBattleTicketStore.CloneDeck(ticket.Deck),
            ticket.StartedAtUtc,
            ticket.IsCompleted,
            ticket.CompletedRequestFingerprint,
            ticket.StoredResponseJson)
        {
            RequestFingerprint = ticket.RequestFingerprint,
            StaminaCost = ticket.ReservedStamina,
            EventGroupId = ticket.EventGroupId,
            EventPointDelta = ticket.EventPointDelta,
            RewardSnapshot = ticket.RewardSnapshot,
            ContentReleaseRevisionId = ticket.ContentReleaseRevisionId,
            GrowthRevision = ticket.GrowthRevision,
            CombatSnapshot = ticket.CombatSnapshot is null
                ? null
                : BattleStageCombatSnapshotPolicy.Clone(ticket.CombatSnapshot),
            EventCombatSnapshot = ticket.EventCombatSnapshot is null
                ? null
                : EventBattleCombatSnapshotPolicy.Clone(ticket.EventCombatSnapshot),
            DropSnapshot = ticket.DropSnapshot is null
                ? null
                : OrdinaryBattleDropSnapshotPolicy.Clone(ticket.DropSnapshot)
        };

    private BattleStaminaState ToState(
        (int Max, int Current, int Reserved) value,
        long userId) =>
        new(
            value.Max,
            value.Current,
            value.Reserved,
            staminaRecovery.TryGetValue(userId, out var recovery)
                ? recovery.ElapsedSeconds
                : 0);

    private static string Fingerprint(string value) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
    internal string ReceivePresentboxUnitSkills(long userId, IReadOnlyList<AlphaPlayableUnit> definitions, Func<string> commit)
    {
        lock (sync)
        {
            var planned = new List<PlayerUnitSkillRecord>();
            foreach (var unit in definitions)
            {
                for (var slot = 1; slot <= 2; slot++)
                    planned.Add(new(unit.UnitId, 0, slot, unit.SkillIds[slot - 1], 1));
                var record = new PlayerUnitRecord(unit.UnitId, default, 1, 0, 0, unit.BasicRank,
                    CompatibilityPlayerDefaults.StarterSkillMaxStep, false, 0, 0);
                var (_, passive) = PrepareRankPassiveSkills(record, planned);
                if (passive is not null) planned.Add(passive);
            }
            // Projection and asset validation run before skills/player/inbox are committed.
            var keys = planned.Select(skill => (userId, skill.UnitId, skill.LearningType, skill.SkillSlot)).ToArray();
            if (keys.Any(unitSkills.ContainsKey))
                throw new InvalidOperationException("Character gift skills already exist without ownership.");
            for (var i = 0; i < planned.Count; i++) unitSkills.Add(keys[i], planned[i]);
            try { return commit(); }
            catch
            {
                foreach (var key in keys) unitSkills.Remove(key);
                throw;
            }
        }
    }

}
