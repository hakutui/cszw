using LostFlag.Server.Application;

namespace LostFlag.Server.Storage;

internal sealed class InMemoryTrainingStore(
    IPlayerAssetTransactionStore playerAssets,
    IInMemoryPlayerMutationSessionGate? playerGate = null,
    BattleGrowthCatalog? growthCatalog = null) : ITrainingStore
{
    private sealed record DailyUsage(int UsedCount, int RecoveryCount);

    private sealed record Progress(
        int ClearCount,
        int MissionMask,
        IReadOnlyList<TrainingDeckPosition> LastDeck);

    private sealed record StoredOperation(
        string RequestFingerprint,
        string ResponseJson,
        DateTimeOffset CreatedAtUtc,
        bool IsLegacyOperation,
        DateTimeOffset? ReplayUntilUtc);

    private readonly object sync = new();
    private readonly Dictionary<(long UserId, DateOnly BusinessDate), DailyUsage> usages = [];
    private readonly Dictionary<(long UserId, int StageId), Progress> progresses = [];
    private readonly Dictionary<Guid, TrainingTicketState> tickets = [];
    private readonly Dictionary<long, Guid> activeTickets = [];
    private readonly Dictionary<(long UserId, string Route, string OperationId), StoredOperation>
        operations = [];

    public string ProviderName => "InMemory";

    public Task InitializeAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.CompletedTask;
    }

    public Task<TrainingProjectionState> GetProjectionAsync(
        long userId,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (sync)
        {
            return Task.FromResult(BuildProjectionLocked(userId, nowUtc));
        }
    }

    public Task<IReadOnlyList<TrainingDeckPosition>> GetLastClearDeckAsync(
        long userId,
        int stageId,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (sync)
        {
            var result = progresses.TryGetValue((userId, stageId), out var progress)
                ? progress.LastDeck.ToArray()
                : [];
            return Task.FromResult<IReadOnlyList<TrainingDeckPosition>>(result);
        }
    }

    public Task<TrainingStartResult> StartAsync(
        TrainingStartCommand command,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (sync)
        {
            ValidateStart(command);
            ExpireActiveLocked(command.UserId, command.StartedAtUtc);
            if (TryGetActiveLocked(command.UserId, out var active))
            {
                if (active.SessionId == command.SessionId &&
                    active.StageId == command.StageId &&
                    active.CategoryId == command.CategoryId &&
                    active.RequestFingerprint == command.RequestFingerprint)
                {
                    return Task.FromResult(new TrainingStartResult(
                        active,
                        GetStatusLocked(command.UserId, command.StartedAtUtc),
                        true));
                }

                throw new TrainingStateException(
                    "training_battle_already_active",
                    "已有演习战斗正在进行中。");
            }

            RequireStageOpenedLocked(command.UserId, command.StageId);
            var businessDate = GameBusinessCalendar.GetBusinessDate(command.StartedAtUtc);
            var usageKey = (command.UserId, businessDate);
            var usage = usages.GetValueOrDefault(usageKey) ?? new DailyUsage(0, 0);
            var stage = TrainingContentCatalog.RequireStage(command.StageId);
            if (!stage.IsPractice && TrainingContentCatalog.GetRemainingCount(
                    usage.UsedCount,
                    usage.RecoveryCount) <= 0)
            {
                throw new TrainingStateException(
                    "training_limit_exhausted",
                    "今日演习次数已用完。");
            }

            if (!stage.IsPractice)
                usages[usageKey] = usage with { UsedCount = checked(usage.UsedCount + 1) };
            var ticket = new TrainingTicketState(
                Guid.NewGuid(),
                command.UserId,
                command.SessionId,
                command.CategoryId,
                command.StageId,
                command.Deck.ToArray(),
                command.RequestFingerprint,
                command.StartedAtUtc,
                businessDate,
                command.TrainingRevision,
                command.RewardRevision,
                command.ContentReleaseRevisionId,
                IsCompleted: false,
                IsExpired: false,
                CompletedRequestFingerprint: null,
                CompletedResponseJson: null)
            { FrozenStage = TrainingAdditionalRewardPolicy.Freeze(TrainingContentCatalog.RequireStage(command.StageId),
                command.AdditionalRewardSlot, 1) };
            tickets[ticket.TicketId] = ticket;
            activeTickets[command.UserId] = ticket.TicketId;
            return Task.FromResult(new TrainingStartResult(
                ticket,
                GetStatusLocked(command.UserId, command.StartedAtUtc),
                false));
        }
    }

    public Task<TrainingOperationResult> FinishAsync(
        TrainingFinishCommand command,
        CancellationToken cancellationToken)
        => ExecutePlayerMutation(command.PlayerSnapshot, command.ResponseFactory,
            (player, factory) => FinishCoreAsync(command with
                { PlayerSnapshot = player, ResponseFactory = factory }, cancellationToken), cancellationToken);

    private Task<TrainingOperationResult> FinishCoreAsync(
        TrainingFinishCommand command, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (sync)
        {
            if (TryGetActiveLocked(command.UserId, out var expiringTicket) &&
                command.FinishedAtUtc >=
                expiringTicket.StartedAtUtc + TrainingContentCatalog.TicketLifetime)
            {
                tickets[expiringTicket.TicketId] = expiringTicket with { IsExpired = true };
                activeTickets.Remove(command.UserId);
                throw new TrainingStateException(
                    "training_battle_expired",
                    "演习战斗已过期，请重新开始。");
            }

            if (!TryGetActiveLocked(command.UserId, out var ticket) ||
                ticket.SessionId != command.SessionId)
            {
                var explicitOperationId = TrainingOperationPolicy.NormalizeExplicitOperationId(
                    command.OperationId);
                if (explicitOperationId is not null &&
                    TryReplayOperationLocked(
                        (command.UserId, TrainingOperationPolicy.FinishRoute, explicitOperationId),
                        command.RequestFingerprint,
                        out var operationResponse))
                {
                    return Task.FromResult(new TrainingOperationResult(operationResponse!, true));
                }

                var replay = tickets.Values
                    .Where(candidate =>
                        candidate.UserId == command.UserId &&
                        candidate.SessionId == command.SessionId &&
                        candidate.IsCompleted &&
                        candidate.CompletedRequestFingerprint == command.RequestFingerprint &&
                        candidate.CompletedResponseJson is not null)
                    .OrderByDescending(candidate => candidate.StartedAtUtc)
                    .FirstOrDefault();
                if (replay?.CompletedResponseJson is not null)
                {
                    return Task.FromResult(new TrainingOperationResult(
                        replay.CompletedResponseJson,
                        true));
                }

                throw new TrainingStateException(
                    "training_battle_not_found",
                    "没有可结算的演习战斗。");
            }

            var operationId = TrainingOperationPolicy.RequireOperationId(
                command.OperationId,
                TrainingOperationPolicy.BuildLegacyFinishId(ticket.TicketId));
            var operationKey = (command.UserId, TrainingOperationPolicy.FinishRoute, operationId);
            if (TryReplayOperationLocked(operationKey, command.RequestFingerprint, out var stored))
            {
                return Task.FromResult(new TrainingOperationResult(stored!, true));
            }

            var stage = ticket.FrozenStage ?? TrainingContentCatalog.RequireStage(ticket.StageId);
            TrainingOperationPolicy.ValidateVictoryEvidence(stage, command);
            var beforeProgress = GetProgressLocked(command.UserId, stage.StageId);
            var afterProgress = beforeProgress;
            IReadOnlyList<int> released = [];
            var isFirstClear = false;
            IReadOnlyList<PlayerAssetMutation> grants = [];
            var beforeAssets = playerAssets.GetAssetsAsync(command.UserId, cancellationToken)
                .GetAwaiter()
                .GetResult();
            var afterAssets = beforeAssets;
            if (command.IsVictory)
            {
                isFirstClear = !beforeProgress.IsCleared;
                var missionMask = beforeProgress.MissionMask |
                    (stage.IsPractice ? 0 : TrainingContentCatalog.EvaluateMissionMask(command.SurvivorCount));
                var newlyCompleted = missionMask & ~beforeProgress.MissionMask;
                grants = TrainingContentCatalog.BuildRewardMutations(
                    stage,
                    clearCount: 1,
                    newlyCompleted,
                    allMissionsNewlyCompleted:
                        missionMask == TrainingContentCatalog.CompleteMissionMask &&
                        beforeProgress.MissionMask != TrainingContentCatalog.CompleteMissionMask);
                afterAssets = PlayerAssetPolicy.ApplyMutations(beforeAssets, grants);
                afterProgress = beforeProgress with
                {
                    IsCleared = true,
                    ClearCount = checked(beforeProgress.ClearCount + 1),
                    MissionMask = missionMask
                };
                released = isFirstClear ? GetReleasedStageIds(stage.StageId) : [];
            }

            var status = GetStatusLocked(command.UserId, command.FinishedAtUtc);
            var outcome = new TrainingSettlementOutcome(
                stage,
                ClearCount: command.IsVictory ? 1 : 0,
                command.IsVictory,
                isFirstClear,
                status,
                beforeProgress,
                afterProgress,
                beforeAssets,
                afterAssets,
                grants,
                released)
            {
                BeforeStamina = (playerAssets as IPlayerStaminaReader)?.GetStaminaAsync(command.UserId, cancellationToken).GetAwaiter().GetResult(),
                Growth = TrainingGrowthPolicy.Apply(command.PlayerSnapshot, stage, command.IsVictory ? 1 : 0,
                    ticket.Deck, growthCatalog)
            };
            var responseJson = command.ResponseFactory(outcome);
            if (grants.Count > 0)
            {
                var assetResult = playerAssets.TransactAsync(
                        new PlayerAssetTransactionCommand(
                            command.UserId,
                            $"training-finish:{ticket.TicketId:D}",
                            command.RequestFingerprint,
                            "training",
                            stage.StageId,
                            grants,
                            responseJson,
                            command.FinishedAtUtc),
                        cancellationToken)
                    .GetAwaiter()
                    .GetResult();
                if (assetResult.Status is not PlayerAssetTransactionStatus.Completed and
                    not PlayerAssetTransactionStatus.Replayed)
                {
                    throw new TrainingStateException(
                        "training_reward_settlement_failed",
                        "演习奖励结算失败，请稍后重试。");
                }
            }

            if (command.IsVictory)
            {
                progresses[(command.UserId, stage.StageId)] = new Progress(
                    afterProgress.ClearCount,
                    afterProgress.MissionMask,
                    ticket.Deck.ToArray());
            }

            var completed = ticket with
            {
                IsCompleted = true,
                CompletedRequestFingerprint = command.RequestFingerprint,
                CompletedResponseJson = responseJson
            };
            tickets[ticket.TicketId] = completed;
            activeTickets.Remove(command.UserId);
            operations[operationKey] = new StoredOperation(
                command.RequestFingerprint,
                responseJson,
                command.FinishedAtUtc,
                IsLegacyOperation: false,
                ReplayUntilUtc: null);
            return Task.FromResult(new TrainingOperationResult(responseJson, false));
        }
    }

    public Task<TrainingOperationResult> SkipAsync(
        TrainingSkipCommand command,
        CancellationToken cancellationToken)
        => ExecutePlayerMutation(command.PlayerSnapshot, command.ResponseFactory,
            (player, factory) => SkipCoreAsync(command with
                { PlayerSnapshot = player, ResponseFactory = factory }, cancellationToken), cancellationToken);

    private Task<TrainingOperationResult> SkipCoreAsync(
        TrainingSkipCommand command, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (sync)
        {
            if (command.SkipCount is <= 0 or > TrainingContentCatalog.MaximumSkipCount)
            {
                throw new TrainingStateException(
                    "invalid_training_skip_count",
                    "演习跳过次数无效。");
            }

            var stage = TrainingContentCatalog.RequireStage(command.StageId);
            if (stage.IsPractice)
                throw new TrainingStateException("training_skip_not_supported", "木桩演习不支持跳过。");
            if (command.IsLegacyOperation &&
                TryReplayLegacyOperationLocked(
                    command.UserId,
                    TrainingOperationPolicy.SkipRoute,
                    command.RequestFingerprint,
                    command.SkippedAtUtc,
                    out var legacyReplay))
            {
                return Task.FromResult(new TrainingOperationResult(legacyReplay!, true));
            }

            if (!command.IsLegacyOperation &&
                TryReplayOperationLocked(
                    (command.UserId, TrainingOperationPolicy.SkipRoute,
                        TrainingOperationPolicy.RequireOperationId(command.OperationId)),
                    command.RequestFingerprint,
                    out var explicitReplay))
            {
                return Task.FromResult(new TrainingOperationResult(explicitReplay!, true));
            }

            if (!TrainingReleaseCatalog.PublishesStage(
                    command.TrainingRevision,
                    command.StageId) ||
                !RewardReleaseCatalog.IsCurrent(command.RewardRevision))
            {
                throw new TrainingStateException(
                    "training_content_unavailable",
                    "演习内容版本暂不可用，请稍后重试。");
            }

            ExpireActiveLocked(command.UserId, command.SkippedAtUtc);
            if (activeTickets.ContainsKey(command.UserId))
            {
                throw new TrainingStateException(
                    "training_battle_already_active",
                    "已有演习战斗正在进行中。");
            }

            var beforeProgress = GetProgressLocked(command.UserId, command.StageId);
            if (!beforeProgress.IsCleared)
            {
                throw new TrainingStateException(
                    "training_skip_locked",
                    "首次通关后才能跳过该演习。");
            }

            var businessDate = GameBusinessCalendar.GetBusinessDate(command.SkippedAtUtc);
            var usageKey = (command.UserId, businessDate);
            var usage = usages.GetValueOrDefault(usageKey) ?? new DailyUsage(0, 0);
            var operationId = TrainingOperationPolicy.RequireOperationId(command.OperationId);
            var operationKey = (command.UserId, TrainingOperationPolicy.SkipRoute, operationId);
            if (TryReplayOperationLocked(operationKey, command.RequestFingerprint, out var stored))
            {
                return Task.FromResult(new TrainingOperationResult(stored!, true));
            }

            if (TrainingContentCatalog.GetRemainingCount(
                    usage.UsedCount,
                    usage.RecoveryCount) < command.SkipCount)
            {
                throw new TrainingStateException(
                    "training_limit_exhausted",
                    "剩余演习次数不足。");
            }

            var nextUsage = usage with
            {
                UsedCount = checked(usage.UsedCount + command.SkipCount)
            };
            var afterProgress = beforeProgress with
            {
                ClearCount = checked(beforeProgress.ClearCount + command.SkipCount)
            };
            stage = TrainingAdditionalRewardPolicy.Freeze(stage, command.AdditionalRewardSlot, command.SkipCount);
            var grants = TrainingContentCatalog.BuildRewardMutations(
                stage,
                command.SkipCount,
                newlyCompletedMissionMask: 0,
                allMissionsNewlyCompleted: false);
            var beforeAssets = playerAssets.GetAssetsAsync(command.UserId, cancellationToken)
                .GetAwaiter()
                .GetResult();
            var afterAssets = PlayerAssetPolicy.ApplyMutations(beforeAssets, grants);
            var status = new TrainingCategoryStatusState(
                TrainingContentCatalog.CategoryId,
                TrainingContentCatalog.GetRemainingCount(
                    nextUsage.UsedCount,
                    nextUsage.RecoveryCount),
                businessDate);
            var outcome = new TrainingSettlementOutcome(
                stage,
                command.SkipCount,
                IsVictory: true,
                IsFirstClear: false,
                status,
                beforeProgress,
                afterProgress,
                beforeAssets,
                afterAssets,
                grants,
                [])
            {
                BeforeStamina = (playerAssets as IPlayerStaminaReader)?.GetStaminaAsync(command.UserId, cancellationToken).GetAwaiter().GetResult(),
                Growth = TrainingGrowthPolicy.Apply(command.PlayerSnapshot, stage, command.SkipCount,
                    progresses[(command.UserId, stage.StageId)].LastDeck, growthCatalog)
            };
            var responseJson = command.ResponseFactory(outcome);
            var assetResult = playerAssets.TransactAsync(
                    new PlayerAssetTransactionCommand(
                        command.UserId,
                        $"training-skip:{operationId}",
                        command.RequestFingerprint,
                        "training_skip",
                        stage.StageId,
                        grants,
                        responseJson,
                        command.SkippedAtUtc),
                    cancellationToken)
                .GetAwaiter()
                .GetResult();
            if (assetResult.Status is not PlayerAssetTransactionStatus.Completed and
                not PlayerAssetTransactionStatus.Replayed)
            {
                usages[usageKey] = usage;
                throw new TrainingStateException(
                    "training_reward_settlement_failed",
                    "演习奖励结算失败，请稍后重试。");
            }

            usages[usageKey] = nextUsage;
            progresses[(command.UserId, stage.StageId)] = new Progress(
                afterProgress.ClearCount,
                afterProgress.MissionMask,
                progresses[(command.UserId, stage.StageId)].LastDeck);
            operations[operationKey] = new StoredOperation(
                command.RequestFingerprint,
                responseJson,
                command.SkippedAtUtc,
                command.IsLegacyOperation,
                command.IsLegacyOperation
                    ? command.SkippedAtUtc + TrainingOperationPolicy.LegacyReplayWindow
                    : null);
            return Task.FromResult(new TrainingOperationResult(responseJson, false));
        }
    }

    private Task<TrainingOperationResult> ExecutePlayerMutation(PlayerRecord? snapshot,
        Func<TrainingSettlementOutcome, string> factory,
        Func<PlayerRecord?, Func<TrainingSettlementOutcome, string>, Task<TrainingOperationResult>> action,
        CancellationToken ct)
    {
        if (snapshot is null) return action(null, factory);
        var gate = playerGate ?? throw new InvalidOperationException(
            "Player-aware training settlement requires the player mutation gate.");
        return gate.ExecuteAuthorizedPlayerMutationAsync(snapshot.UserId, snapshot.AccessToken,
            snapshot.SessionId, snapshot.DeviceUuid, player =>
            {
                BattleGrowthSettlement? growth = null;
                var result = action(player, outcome =>
                {
                    growth = outcome.Growth;
                    return factory(outcome);
                }).GetAwaiter().GetResult();
                if (growth is not null && playerAssets is InMemoryBattleSettlementStore staminaStore)
                    staminaStore.ApplyTrainingMaxStamina(player.UserId, growth.AfterPlayer.MaxStamina);
                return new InMemoryAuthorizedPlayerMutation<TrainingOperationResult>(
                    TrainingGrowthPolicy.Project(player, growth, true), result);
            }, () => throw new TrainingStateException("unauthorized", "登录会话已失效。"), ct);
    }

    public Task<TrainingOperationResult> RecoverAsync(
        TrainingRecoveryCommand command,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (sync)
        {
            if (command.CategoryId != TrainingContentCatalog.CategoryId ||
                command.UseCount is <= 0 or > 99)
            {
                throw new TrainingStateException(
                    "invalid_training_recovery_body",
                    "演习次数恢复请求无效。");
            }

            if (command.IsLegacyOperation &&
                TryReplayLegacyOperationLocked(
                    command.UserId,
                    TrainingOperationPolicy.RecoveryRoute,
                    command.RequestFingerprint,
                    command.RecoveredAtUtc,
                    out var legacyReplay))
            {
                return Task.FromResult(new TrainingOperationResult(legacyReplay!, true));
            }

            if (!command.IsLegacyOperation &&
                TryReplayOperationLocked(
                    (command.UserId, TrainingOperationPolicy.RecoveryRoute,
                        TrainingOperationPolicy.RequireOperationId(command.OperationId)),
                    command.RequestFingerprint,
                    out var explicitReplay))
            {
                return Task.FromResult(new TrainingOperationResult(explicitReplay!, true));
            }

            var businessDate = GameBusinessCalendar.GetBusinessDate(command.RecoveredAtUtc);
            var usageKey = (command.UserId, businessDate);
            var usage = usages.GetValueOrDefault(usageKey) ?? new DailyUsage(0, 0);
            var operationId = TrainingOperationPolicy.RequireOperationId(command.OperationId);
            var operationKey = (command.UserId, TrainingOperationPolicy.RecoveryRoute, operationId);
            if (TryReplayOperationLocked(operationKey, command.RequestFingerprint, out var stored))
            {
                return Task.FromResult(new TrainingOperationResult(stored!, true));
            }

            var nextUsage = usage with
            {
                RecoveryCount = checked(usage.RecoveryCount + command.UseCount)
            };
            var beforeAssets = playerAssets.GetAssetsAsync(command.UserId, cancellationToken)
                .GetAwaiter()
                .GetResult();
            PlayerAssetBalances afterAssets;
            try
            {
                afterAssets = PlayerAssetPolicy.ApplyMutations(
                    beforeAssets,
                    [new PlayerAssetMutation(
                        FirstNormalStageSettlementPolicy.ItemAssortmentType,
                        TrainingContentCatalog.RecoveryItemId,
                        -command.UseCount)]);
            }
            catch (InvalidOperationException)
            {
                throw new TrainingStateException(
                    "training_recovery_item_insufficient",
                    "演习次数恢复道具不足。");
            }

            var status = new TrainingCategoryStatusState(
                TrainingContentCatalog.CategoryId,
                TrainingContentCatalog.GetRemainingCount(
                    nextUsage.UsedCount,
                    nextUsage.RecoveryCount),
                businessDate);
            var responseJson = command.ResponseFactory(new TrainingRecoveryOutcome(
                status,
                beforeAssets,
                afterAssets));
            var assetResult = playerAssets.TransactAsync(
                    new PlayerAssetTransactionCommand(
                        command.UserId,
                        $"training-recovery:{operationId}",
                        command.RequestFingerprint,
                        "training_recovery",
                        TrainingContentCatalog.CategoryId,
                        [new PlayerAssetMutation(
                            FirstNormalStageSettlementPolicy.ItemAssortmentType,
                            TrainingContentCatalog.RecoveryItemId,
                            -command.UseCount)],
                        responseJson,
                        command.RecoveredAtUtc),
                    cancellationToken)
                .GetAwaiter()
                .GetResult();
            if (assetResult.Status == PlayerAssetTransactionStatus.InsufficientBalance)
            {
                throw new TrainingStateException(
                    "training_recovery_item_insufficient",
                    "演习次数恢复道具不足。");
            }

            if (assetResult.Status is not PlayerAssetTransactionStatus.Completed and
                not PlayerAssetTransactionStatus.Replayed)
            {
                throw new TrainingStateException(
                    "training_recovery_conflict",
                    "演习次数恢复请求与已保存操作不一致。");
            }

            usages[usageKey] = nextUsage;
            operations[operationKey] = new StoredOperation(
                command.RequestFingerprint,
                responseJson,
                command.RecoveredAtUtc,
                command.IsLegacyOperation,
                command.IsLegacyOperation
                    ? command.RecoveredAtUtc + TrainingOperationPolicy.LegacyReplayWindow
                    : null);
            return Task.FromResult(new TrainingOperationResult(responseJson, false));
        }
    }

    private TrainingProjectionState BuildProjectionLocked(long userId, DateTimeOffset nowUtc)
    {
        var status = GetStatusLocked(userId, nowUtc);
        var stages = TrainingContentCatalog.Stages
            .Select(stage => GetProgressLocked(userId, stage.StageId))
            .ToArray();
        return new TrainingProjectionState([status], stages);
    }

    private TrainingCategoryStatusState GetStatusLocked(long userId, DateTimeOffset nowUtc)
    {
        var businessDate = GameBusinessCalendar.GetBusinessDate(nowUtc);
        var usage = usages.GetValueOrDefault((userId, businessDate)) ?? new DailyUsage(0, 0);
        return new TrainingCategoryStatusState(
            TrainingContentCatalog.CategoryId,
            TrainingContentCatalog.GetRemainingCount(usage.UsedCount, usage.RecoveryCount),
            businessDate);
    }

    private TrainingStageProgressState GetProgressLocked(long userId, int stageId)
    {
        var stage = TrainingContentCatalog.RequireStage(stageId);
        var progress = progresses.GetValueOrDefault((userId, stageId));
        var opened = stage.PrerequisiteStageId is null ||
            progresses.GetValueOrDefault((userId, stage.PrerequisiteStageId.Value))?.ClearCount > 0;
        return new TrainingStageProgressState(
            stageId,
            opened,
            progress?.ClearCount > 0,
            progress?.ClearCount ?? 0,
            progress?.MissionMask ?? 0);
    }

    private void RequireStageOpenedLocked(long userId, int stageId)
    {
        if (!GetProgressLocked(userId, stageId).IsOpened)
        {
            throw new TrainingStateException(
                "training_stage_locked",
                "请先通关前置演习关卡。");
        }
    }

    private bool TryGetActiveLocked(long userId, out TrainingTicketState ticket)
    {
        if (activeTickets.TryGetValue(userId, out var ticketId) &&
            tickets.TryGetValue(ticketId, out var active) &&
            !active.IsCompleted &&
            !active.IsExpired)
        {
            ticket = active;
            return true;
        }

        ticket = null!;
        return false;
    }

    private void ExpireActiveLocked(long userId, DateTimeOffset nowUtc)
    {
        if (!TryGetActiveLocked(userId, out var active) ||
            nowUtc < active.StartedAtUtc + TrainingContentCatalog.TicketLifetime)
        {
            return;
        }

        tickets[active.TicketId] = active with { IsExpired = true };
        activeTickets.Remove(userId);
    }

    private bool TryReplayOperationLocked(
        (long UserId, string Route, string OperationId) key,
        string requestFingerprint,
        out string? responseJson)
    {
        if (!operations.TryGetValue(key, out var operation))
        {
            responseJson = null;
            return false;
        }

        if (!string.Equals(
                operation.RequestFingerprint,
                requestFingerprint,
                StringComparison.Ordinal))
        {
            throw new TrainingStateException(
                "training_operation_replay_conflict",
                "该演习操作标识已用于其他请求。");
        }

        responseJson = operation.ResponseJson;
        return true;
    }

    private bool TryReplayLegacyOperationLocked(
        long userId,
        string route,
        string requestFingerprint,
        DateTimeOffset requestedAtUtc,
        out string? responseJson)
    {
        var operation = operations
            .Where(entry =>
                entry.Key.UserId == userId &&
                string.Equals(entry.Key.Route, route, StringComparison.Ordinal) &&
                entry.Value.IsLegacyOperation &&
                string.Equals(
                    entry.Value.RequestFingerprint,
                    requestFingerprint,
                    StringComparison.Ordinal) &&
                entry.Value.ReplayUntilUtc >= requestedAtUtc)
            .OrderByDescending(entry => entry.Value.CreatedAtUtc)
            .Select(entry => entry.Value)
            .FirstOrDefault();
        responseJson = operation?.ResponseJson;
        return operation is not null;
    }

    private static IReadOnlyList<int> GetReleasedStageIds(int clearedStageId) =>
        TrainingContentCatalog.Stages
            .Where(stage => stage.PrerequisiteStageId == clearedStageId)
            .Select(stage => stage.StageId)
            .ToArray();

    private static void ValidateStart(TrainingStartCommand command)
    {
        if (command.UserId <= 0 ||
            string.IsNullOrWhiteSpace(command.SessionId) ||
            command.CategoryId != TrainingContentCatalog.CategoryId ||
            !TrainingReleaseCatalog.PublishesStage(command.TrainingRevision, command.StageId) ||
            !RewardReleaseCatalog.IsCurrent(command.RewardRevision) ||
            command.Deck.Count is <= 0 or > 9 ||
            command.Deck.Any(position => position.Position is < 1 or > 9 || position.UnitId <= 0) ||
            command.Deck.Select(position => position.Position).Distinct().Count() != command.Deck.Count ||
            command.Deck.Select(position => position.UnitId).Distinct().Count() != command.Deck.Count ||
            string.IsNullOrWhiteSpace(command.RequestFingerprint))
        {
            throw new TrainingStateException(
                "invalid_training_start",
                "演习开战请求无效。");
        }
    }
}
