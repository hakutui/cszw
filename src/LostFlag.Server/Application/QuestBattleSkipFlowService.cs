using System.Globalization;
using System.Text.Json.Nodes;
using LostFlag.Server.Configuration;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Microsoft.Extensions.Options;

namespace LostFlag.Server.Application;

internal sealed class QuestBattleSkipFlowService(
    IPlayerStore playerStore,
    IStoryStore storyStore,
    IPlayerUnitSkillReader unitSkillReader,
    IPlayerEquipmentReader equipmentReader,
    IPlayerEquipmentWarehouseStore warehouseStore,
    EquipmentCatalogService equipmentCatalog,
    AlphaPlayableUnitCatalog unitCatalog,
    QuestCaptureFlowService captureFlow,
    ActiveBattleTicketStore diagnosticTickets,
    IStoryExhibitionBattleStore storyExhibitionBattles,
    IOrdinaryBattleSkipStore skipStore,
    BattleSessionOperationLock battleSessionOperationLock,
    ContentReleaseRequestSnapshotAccessor contentReleaseSnapshots,
    MainlineStageLedgerCatalog mainlineStageLedger,
    EventStageBattlePolicy eventStageBattlePolicy,
    RecoveredEventPointCatalog eventPointCatalog,
    OrdinaryBattleDropRollService dropRollService,
    EventBattleDropRollService eventDropRollService,
    IOptions<QuestOptions> questOptionsAccessor,
    IOptions<LostFlagOptions> lostFlagOptionsAccessor,
    TimeProvider timeProvider,
    CompatibilityClock? compatibilityClock = null,
    EventActivityProfileCatalog? activityProfiles = null)
{
    /// <summary>
    /// The compatibility time this request's response header reports as
    /// server_time. The configured origin stays frozen while the header
    /// advances with real time, so user_status must not project the origin.
    /// </summary>
    private DateTimeOffset CompatibilityNow =>
        compatibilityClock?.Now ?? lostFlagOptions.CompatibilityServerTime;

    private static readonly IReadOnlySet<string> RequiredKeys =
        new HashSet<string>(StringComparer.Ordinal)
        {
            "stage_id",
            "deck_id",
            "skip_num"
        };

    private readonly QuestOptions questOptions = questOptionsAccessor.Value;
    private readonly LostFlagOptions lostFlagOptions = lostFlagOptionsAccessor.Value;
    private readonly EventActivityProfileCatalog activityProfiles =
        activityProfiles ?? EventActivityProfileCatalog.Default;

    public async Task<FlowResponse> SkipAsync(
        ProtocolRequest request,
        CancellationToken cancellationToken)
    {
        if (!questOptions.EnableBattleSkip)
        {
            return await captureFlow.CaptureBattleSkipAsync(request, cancellationToken);
        }

        var player = await RequireAuthorizedSessionAsync(request, cancellationToken);
        RequireExactKeys(request.Body);
        var stageId = RequireInt(request.Body, "stage_id");
        var deckId = RequireInt(request.Body, "deck_id");
        var skipCount = RequireInt(request.Body, "skip_num");
        if (skipCount is < 1 or > OrdinaryBattleSkipPolicy.MaximumSkipCount)
        {
            throw new ProtocolException(
                "invalid_battle_skip_count",
                $"一次最多可跳过 {OrdinaryBattleSkipPolicy.MaximumSkipCount} 次。");
        }

        return await battleSessionOperationLock.RunAsync(
            player.UserId,
            request.Header.SessionId,
            async lockedCancellationToken =>
            {
                await skipStore.ExpireActiveBattleTicketsAsync(
                    player.UserId,
                    timeProvider.GetUtcNow(),
                    lockedCancellationToken);
                var activeEventStage = mainlineStageLedger.TryGetCompleteStage(stageId, out _)
                    ? null
                    : await eventStageBattlePolicy.ResolveActivePublishedStageAsync(
                        stageId, lockedCancellationToken);
                var release = RequirePublishedStage(stageId, activeEventStage);
                if (activeEventStage is not null &&
                    (player.IntroductionCheckpoint < TutorialProgression.CompatibilityInitialCheckpoint ||
                     !await eventStageBattlePolicy.IsUnlockedAsync(
                         player.UserId, activeEventStage, lockedCancellationToken)))
                {
                    throw new ProtocolException(
                        "battle_skip_locked",
                        "该活动关卡的前置关卡或新手引导尚未完成。");
                }
                await RequireNoDiagnosticBattleAsync(
                    player,
                    request.Header.SessionId,
                    lockedCancellationToken);
                var deck = await BuildPersistedDeckAsync(
                    player,
                    deckId,
                    lockedCancellationToken);
                var storyReleaseState = await LoadStoryReleaseStateAsync(
                    player.UserId,
                    lockedCancellationToken);
                var requestedAtUtc = timeProvider.GetUtcNow();
                var result = await skipStore.SkipAsync(
                    new OrdinaryBattleSkipCommand(
                        player.UserId,
                        request.Header.SessionId,
                        stageId,
                        deckId,
                        skipCount,
                        deck,
                        JsonSemanticFingerprint.Compute(request.Body),
                        request.OperationId,
                        requestedAtUtc,
                        release.ContentReleaseRevisionId,
                        release.GrowthRevision,
                        player,
                        activeEventStage is null
                            ? () => dropRollService.Roll(stageId, deck)
                            : () => eventDropRollService.Roll(stageId, deck,
                                activeEventStage.Definition.StartsAt, activeEventStage.Definition.EndsAt, requestedAtUtc),
                        settlement => BuildResponse(settlement, storyReleaseState).ToJsonString())
                    {
                        MainlineCompatibilityTime = CompatibilityNow,
                        FrozenDeckDropSnapshotFactory = frozenDeck => activeEventStage is null
                            ? dropRollService.Roll(stageId, frozenDeck)
                            : eventDropRollService.Roll(stageId, frozenDeck,
                                activeEventStage.Definition.StartsAt, activeEventStage.Definition.EndsAt, requestedAtUtc),
                        EventSnapshot = activeEventStage is null
                            ? null
                            : BuildEventSnapshot(activeEventStage, deck, requestedAtUtc)
                    },
                    lockedCancellationToken);
                return ToFlowResponse(result, player);
            },
            cancellationToken);
    }

    private ReleaseBinding RequirePublishedStage(int stageId, ActiveEventStage? activeEventStage)
    {
        var stage = mainlineStageLedger.TryGetCompleteStage(stageId, out var value)
            ? value
            : null;
        if (activeEventStage is not null &&
            !activityProfiles.GetRequired(activeEventStage.Group.EventGroupId).SupportsSweep)
        {
            throw new ProtocolException(
                "battle_skip_stage_unavailable",
                "该活动关卡暂不支持跳过。请先正常完成战斗。");
        }

        if ((stage?.IsSkip ?? activeEventStage?.Stage.IsSkip) != 1 ||
            (activeEventStage is not null && !eventDropRollService.CanRoll(stageId)))
        {
            throw new ProtocolException(
                "battle_skip_stage_unavailable",
                "该关卡暂不支持跳过。请先正常完成战斗。");
        }

        var snapshot = contentReleaseSnapshots.Current;
        var revision = snapshot?.Revision;
        if (snapshot?.RequiresPublishedRelease == true && revision is null)
        {
            throw ContentUnavailable();
        }

        var mainlineRevision = revision?.Snapshot.MainlineRevision;
        var rewardRevision = revision?.Snapshot.RewardRevision;
        var growthRevision = revision?.Snapshot.PlayerGrowthRevision;
        if ((activeEventStage is null &&
             !MainlineReleaseCatalog.PublishesStage(mainlineRevision, stageId)) ||
            !RewardReleaseCatalog.IsCurrent(rewardRevision) ||
            !string.Equals(
                growthRevision,
                BattleGrowthCatalog.RevisionId,
                StringComparison.Ordinal))
        {
            throw ContentUnavailable();
        }

        return new ReleaseBinding(revision?.RevisionId, growthRevision!);
    }

    private EventBattleSkipSnapshot BuildEventSnapshot(
        ActiveEventStage activeStage,
        IReadOnlyList<BattleDeckPositionSnapshot> deck,
        DateTimeOffset requestedAtUtc)
    {
        if (!eventPointCatalog.TryGetStage(activeStage.Stage.StageId, out var rule) ||
            rule is null || rule.EventGroupId != activeStage.Group.EventGroupId)
        {
            throw new ProtocolException(
                "battle_skip_stage_unavailable",
                "该活动关卡的奖励暂不可用。");
        }

        var pointBreakdown = EventPointBonusPolicy.CalculateBreakdown(
            rule,
            deck,
            activityProfiles,
            activeStage.Definition.StartsAt, activeStage.Definition.EndsAt, requestedAtUtc);
        return new EventBattleSkipSnapshot(
            rule.EventGroupId,
            activeStage.Stage.Cost,
            pointBreakdown.TotalReward,
            new BattleStageRewardSnapshot(
                rule.RewardUserExperience,
                rule.FirstClearRewardUserExperience,
                rule.RewardUnitExperience,
                rule.RewardSkillPoint),
            EventBattleCombatSnapshotPolicy.Resolve(activeStage))
        {
            BaseEventPoint = pointBreakdown.BaseReward,
            BonusEventPoint = pointBreakdown.BonusReward
        };
    }

    private async Task RequireNoDiagnosticBattleAsync(
        PlayerRecord player,
        string sessionId,
        CancellationToken cancellationToken)
    {
        if (diagnosticTickets.TryGet(
                player.UserId,
                sessionId,
                timeProvider.GetUtcNow(),
                out var diagnostic) &&
            diagnostic?.IsCompleted == false)
        {
            throw BattleAlreadyActive();
        }

        var exhibition = await storyExhibitionBattles.GetCurrentAsync(
            player.UserId,
            sessionId,
            timeProvider.GetUtcNow(),
            cancellationToken);
        if (exhibition?.CurrentAttempt.State == StoryExhibitionBattleState.Pending)
        {
            throw BattleAlreadyActive();
        }
    }

    private async Task<IReadOnlyList<BattleDeckPositionSnapshot>> BuildPersistedDeckAsync(
        PlayerRecord player,
        int deckId,
        CancellationToken cancellationToken)
    {
        var deck = player.Decks.SingleOrDefault(candidate => candidate.DeckId == deckId);
        if (deck is null || deck.Positions is not { Count: > 0 and <= 9 })
        {
            throw DeckUnavailable();
        }

        var skillTask = unitSkillReader.GetUnitSkillsAsync(player.UserId, cancellationToken);
        var equipmentTask = equipmentReader.GetEquipmentsAsync(player.UserId, cancellationToken);
        var warehouseTask = warehouseStore.GetWarehouseEquipmentsAsync(
            player.UserId,
            PlayerEquipmentWarehousePolicy.DefaultWarehouseId,
            cancellationToken);
        await Task.WhenAll(skillTask, equipmentTask, warehouseTask);

        var skills = await skillTask;
        var equipments = (await equipmentTask).ToDictionary(item => item.AuthId);
        var warehouseIds = (await warehouseTask).Select(item => item.AuthId).ToHashSet();
        var ownedUnits = player.Units.ToDictionary(unit => unit.UnitId);
        var positions = new HashSet<int>();
        var unitIds = new HashSet<int>();
        var equipmentIds = new HashSet<int>();
        var snapshots = new List<BattleDeckPositionSnapshot>(deck.Positions.Count);
        foreach (var position in deck.Positions.OrderBy(position => position.Pos))
        {
            if (position.Pos is < 1 or > 9 ||
                !positions.Add(position.Pos) ||
                position.UnitId <= 0 ||
                !unitIds.Add(position.UnitId) ||
                !ownedUnits.TryGetValue(position.UnitId, out var unit))
            {
                throw DeckUnavailable();
            }

            if (!UnitRankEquipmentSlotPolicy.TryGetAllowedSlotCount(
                    unitCatalog,
                    unit.UnitId,
                    unit.UnitRank,
                    out var allowedSlotCount, BattleStartMechanismPolicy.ReceivesPotential(unit.UnitId,
                        deck.Positions.Where(p => ownedUnits.ContainsKey(p.UnitId)).Select(p => p.UnitId), unitCatalog)))
            {
                throw DeckUnavailable();
            }

            var slots = new HashSet<int>();
            var equipmentSnapshots = new List<BattleDeckEquipmentSnapshot>();
            foreach (var selected in position.Equipments.OrderBy(item => item.Slot))
            {
                if (selected.Slot is < 1 or > 4 ||
                    selected.Slot > allowedSlotCount ||
                    selected.AuthId <= 0 ||
                    !slots.Add(selected.Slot) ||
                    !equipmentIds.Add(selected.AuthId))
                {
                    throw DeckUnavailable();
                }

                if (warehouseIds.Contains(selected.AuthId))
                {
                    throw new ProtocolException(
                        "battle_skip_equipment_in_warehouse",
                        "仓库中的装备不能用于跳过战斗，请先取出后重新编队。");
                }

                if (!equipments.TryGetValue(selected.AuthId, out var equipment))
                {
                    throw new ProtocolException(
                        "battle_skip_equipment_unavailable",
                        "编队中的装备已不存在，请重新编队后再试。");
                }

                var master = equipmentCatalog.FindBattleMasterItem(equipment.EquipmentId);
                if (master is null)
                {
                    throw new ProtocolException(
                        "battle_skip_equipment_unavailable",
                        "编队中的装备资料暂不可用，请重新编队后再试。");
                }

                equipmentSnapshots.Add(
                    new BattleDeckEquipmentSnapshot(selected.Slot, selected.AuthId)
                    {
                        EquipmentId = equipment.EquipmentId,
                        Status = equipment.Status,
                        Level = equipment.Level,
                        Exp = equipment.Exp,
                        ExtendedCount = equipment.ExtendedCount,
                        MasterRevision = master.MasterRevision,
                        BasicMaxHp = master.BasicMaxHp,
                        BasicAttack = master.BasicAttack,
                        GrowthMaxHp = master.GrowthMaxHp,
                        GrowthAttack = master.GrowthAttack,
                        SkillIds = master.SkillIds.ToArray()
                    });
            }

            snapshots.Add(
                new BattleDeckPositionSnapshot(position.Pos, position.UnitId)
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
                    },
                    Equipments = equipmentSnapshots
                });
        }

        return snapshots;
    }

    private JsonObject BuildResponse(
        OrdinaryBattleSkipSettlement settlement,
        StoryReleaseState? storyReleaseState = null)
    {
        JsonObject status(
            PlayerRecord player,
            BattleStaminaState stamina,
            PlayerAssetBalances assets) => PlayerProtocolProjection.BuildUserStatus(
            player,
            CompatibilityNow,
            stamina,
            assets,
            lostFlagOptions.CompatibilityPlayerRank);
        // The native result page takes its next-sweep discount from user_units.
        // Keep this result list scoped to the frozen owned participants, even
        // when the account owns another unit with a stronger cost reduction.
        var participatingUnitIds = settlement.Runs[0].Ticket.Deck
            .Where(position => position.Mercenary is null)
            .Select(position => position.UnitId).ToHashSet();
        JsonArray units(PlayerRecord player) => PlayerProtocolProjection.BuildUserUnits(
            player with
            {
                Units = player.Units.Where(unit => participatingUnitIds.Contains(unit.UnitId)).ToArray()
            },
            questOptions.EnableStarterSkillCompatibilityProjection,
            settlement.UnitSkills);
        var userExperience = settlement.Runs.Sum(run => run.Growth.RewardUserExperience - run.Growth.BoostUserExperience);
        var unitExperience = settlement.Runs.Sum(run => run.Growth.RewardUnitExperience - run.Growth.BoostUnitExperience);
        var ordinaryCoin = settlement.Runs
            .SelectMany(run => run.GrantedAssets)
            .Where(grant =>
                grant.AssortmentType ==
                    FirstNormalStageSettlementPolicy.OrdinaryCoinAssortmentType &&
                grant.AssetId == 0)
            .Sum(grant => grant.Delta);
        var boostCoin = settlement.Runs.SelectMany(run => run.GrantedAssets)
            .Where(grant => grant.SourceKind == BattleStartMechanismPolicy.CoinBonusSource).Sum(grant => grant.Delta);
        ordinaryCoin -= boostCoin;
        var skillPoints = settlement.Runs
            .SelectMany(run => run.GrantedAssets)
            .Where(grant =>
                grant.AssortmentType ==
                    FirstNormalStageSettlementPolicy.SkillPointAssortmentType &&
                grant.AssetId == 0)
            .Sum(grant => grant.Delta);

        var response = new JsonObject
        {
            ["reward"] = new JsonObject
            {
                ["user_exp"] = userExperience.ToString(CultureInfo.InvariantCulture),
                ["unit_exp"] = unitExperience.ToString(CultureInfo.InvariantCulture),
                ["ordinary_coin"] = ordinaryCoin.ToString(CultureInfo.InvariantCulture),
                ["skill_point"] = skillPoints.ToString(CultureInfo.InvariantCulture),
                ["boost_user_exp"] = settlement.Runs.Sum(run => run.Growth.BoostUserExperience).ToString(CultureInfo.InvariantCulture),
                ["boost_unit_exp"] = settlement.Runs.Sum(run => run.Growth.BoostUnitExperience).ToString(CultureInfo.InvariantCulture),
                ["boost_ordinary_coin"] = boostCoin.ToString(CultureInfo.InvariantCulture),
                ["boost_skill_point"] = "0"
            },
            ["rewards"] = BuildDropRewards(settlement.Runs),
            ["user_status"] = status(
                settlement.AfterPlayer,
                settlement.AfterStamina,
                settlement.AfterAssets),
            ["before_user_status"] = status(
                settlement.BeforePlayer,
                settlement.BeforeStamina,
                settlement.BeforeAssets),
            ["before_user_units"] = units(settlement.BeforePlayer),
            ["user_units"] = units(settlement.AfterPlayer),
            ["user_items"] = PlayerProtocolProjection.BuildUserItems(
                settlement.AfterPlayer,
                settlement.AfterAssets,
                settlement.BeforeAssets.Items.Select(item => item.ItemId)),
            ["stage_mission_statuses"] = new JsonArray(
                settlement.AfterProgress.MissionStatuses
                    .Select(value => (JsonNode?)JsonValue.Create(value))
                    .ToArray()),
            ["released_stage_ids"] = StageClearUnlockProjection.BuildReleasedStageIds(
                settlement.StageId,
                questOptions.GetPublishedStageIds()),
            ["released_episode_ids"] =
                StageClearUnlockProjection.BuildReleasedEpisodeIds(
                    settlement.StageId,
                    storyReleaseState?.CompletedEpisodeIds,
                    storyReleaseState?.ReleasedEpisodeIds),
            ["is_first_clear"] = "0",
            ["skipped_stage_info"] = new JsonArray(),
            ["extends_rewards"] = settlement.EventPointSettlement is { } points
                ? EventProgressProtocolProjection.BuildExtendedRewards(points)
                : null
        };
        if (settlement.EventPointSettlement is { } eventPoints)
        {
            response["user_events"] = EventProgressProtocolProjection.BuildUserEvents([eventPoints.After]);
        }
        if (settlement.Runs.Any(run => run.Ticket.DropSnapshot?.Grants.Any(grant => grant.AnyType == 10201) == true))
            response["user_treasures"] = RuinInventoryProtocolProjection.BuildUserTreasures(settlement.AfterAssets);

        return response;
    }

    private static JsonArray BuildDropRewards(
        IReadOnlyList<OrdinaryBattleSkipRunSettlement> runs)
    {
        var rewards = new JsonArray();
        foreach (var run in runs)
        {
            foreach (var reward in QuestBattleFinishFlowService.BuildGrantedBattleRewards(run.GrantedAssets, run.Ticket.DropSnapshot))
                rewards.Add(reward?.DeepClone());
        }

        return rewards;
    }

    private async Task<PlayerRecord> RequireAuthorizedSessionAsync(
        ProtocolRequest request,
        CancellationToken cancellationToken)
    {
        if (request.Player is null || string.IsNullOrWhiteSpace(request.Header.SessionId))
        {
            throw new ProtocolException("unauthorized", "需要有效的登录会话。");
        }

        return await playerStore.GetAuthorizedAsync(
                request.Player.UserId,
                request.Header.AccessToken,
                request.Header.SessionId,
                requireSessionId: true,
                cancellationToken)
            ?? throw new ProtocolException("unauthorized", "登录会话已失效。");
    }

    private static FlowResponse ToFlowResponse(
        OrdinaryBattleSkipResult result,
        PlayerRecord fallbackPlayer)
    {
        if (result.Status is OrdinaryBattleSkipStatus.Completed or
            OrdinaryBattleSkipStatus.Replayed)
        {
            var body = JsonNode.Parse(result.ResponseJson ?? string.Empty) as JsonObject
                ?? throw new InvalidOperationException("The stored battle skip response is invalid.");
            return new FlowResponse(body, result.Player ?? fallbackPlayer);
        }

        throw result.Status switch
        {
            OrdinaryBattleSkipStatus.ReplayExpired => new ProtocolException(
                "battle_already_finished",
                "本次扫荡已结算，结果明细已过期，请刷新关卡。"),
            OrdinaryBattleSkipStatus.Conflict => new ProtocolException(
                "battle_skip_replay_conflict",
                "该跳过请求与已保存结果不一致，请返回关卡后重试。"),
            OrdinaryBattleSkipStatus.Unauthorized => new ProtocolException(
                "unauthorized",
                "登录会话已失效。"),
            OrdinaryBattleSkipStatus.StageUnavailable => new ProtocolException(
                "battle_skip_stage_unavailable",
                "该关卡暂不支持跳过。"),
            OrdinaryBattleSkipStatus.StageNotCleared => new ProtocolException(
                "battle_skip_locked",
                "通关并达成全部战果后才能跳过该关卡。"),
            OrdinaryBattleSkipStatus.DeckUnavailable => DeckUnavailable(),
            OrdinaryBattleSkipStatus.BattleAlreadyActive => BattleAlreadyActive(),
            OrdinaryBattleSkipStatus.InsufficientStamina => new ProtocolException(
                "battle_insufficient_stamina",
                "体力不足，无法完成本次扫荡。请恢复体力或减少扫荡次数。"),
            OrdinaryBattleSkipStatus.InsufficientSkipTickets => new ProtocolException(
                "battle_skip_ticket_insufficient",
                "扫荡券不足，请补充扫荡券或减少扫荡次数。"),
            OrdinaryBattleSkipStatus.UnitStateUnavailable => new ProtocolException(
                "battle_skip_unit_state_unavailable",
                "编队角色状态已变化，请重新编队后再试。"),
            OrdinaryBattleSkipStatus.EquipmentUnavailable => new ProtocolException(
                "battle_skip_equipment_unavailable",
                "编队装备状态已变化，请重新编队后再试。"),
            OrdinaryBattleSkipStatus.EquipmentInWarehouse => new ProtocolException(
                "battle_skip_equipment_in_warehouse",
                "仓库中的装备不能用于跳过战斗。"),
            _ => new InvalidOperationException(
                $"Unsupported ordinary battle skip status {result.Status}.")
        };
    }

    private static void RequireExactKeys(JsonObject body)
    {
        if (ProtocolBodyGuard.DomainKeyCount(body) != RequiredKeys.Count ||
            ProtocolBodyGuard.HasUnexpectedKey(body, RequiredKeys.Contains))
        {
            throw new ProtocolException(
                "invalid_battle_skip_body",
                "跳过请求字段不完整。请返回关卡后重试。");
        }
    }

    private static int RequireInt(JsonObject body, string key)
    {
        if (body[key] is JsonValue value)
        {
            if (value.TryGetValue<int>(out var integer))
            {
                return integer;
            }

            if (value.TryGetValue<string>(out var text) &&
                int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out integer))
            {
                return integer;
            }
        }

        throw new ProtocolException("invalid_battle_skip_body", $"字段 {key} 无效。");
    }

    private static ProtocolException ContentUnavailable() =>
        new(
            "content_release_mainline_unavailable",
            "主线关卡版本暂不可用，请稍后重试。");

    private static ProtocolException DeckUnavailable() =>
        new(
            "battle_skip_deck_unavailable",
            "所选编队不存在或状态已变化，请重新编队后再试。");

    private static ProtocolException BattleAlreadyActive() =>
        new(
            "battle_already_active",
            "已有战斗正在进行中，请先完成或退出当前战斗。");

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

    private sealed record ReleaseBinding(
        Guid? ContentReleaseRevisionId,
        string GrowthRevision);
}
