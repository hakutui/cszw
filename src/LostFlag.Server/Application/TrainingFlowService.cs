using System.Globalization;
using System.Text.Json.Nodes;
using LostFlag.Server.Configuration;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Microsoft.Extensions.Options;

namespace LostFlag.Server.Application;

internal sealed class TrainingFlowService(
    IPlayerStore playerStore,
    ITrainingStore trainingStore,
    IPlayerUnitSkillReader unitSkillReader,
    IPlayerEquipmentReader equipmentReader,
    IPlayerEquipmentWarehouseStore warehouseStore,
    EquipmentCatalogService equipmentCatalog,
    AlphaPlayableUnitCatalog unitCatalog,
    ContentReleaseRequestSnapshotAccessor contentReleaseSnapshots,
    IOptions<LostFlagOptions> lostFlagOptionsAccessor,
    IOptions<QuestOptions> questOptionsAccessor,
    TimeProvider timeProvider,
    CompatibilityClock? compatibilityClock = null,
    IConfiguration? configuration = null)
{
    /// <summary>
    /// The compatibility time this request's response header reports as
    /// server_time. The configured origin stays frozen while the header
    /// advances with real time, so user_status must not project the origin.
    /// </summary>
    private DateTimeOffset CompatibilityNow =>
        compatibilityClock?.Now ?? lostFlagOptions.CompatibilityServerTime;

    private static readonly IReadOnlySet<string> StartKeys = new HashSet<string>(StringComparer.Ordinal)
    {
        "user_id", "uuid", "stage_id", "prologue_unit_id", "deck", "decks",
        "rescue_info", "deck_id", "mercenary", "category_id"
    };

    private static readonly IReadOnlySet<string> FinishKeys = new HashSet<string>(StringComparer.Ordinal)
    {
        "battle_result_type", "elapsed_time", "total_bring_damage", "units", "enemies",
        "summoned_units", "rescue_info", "rescue_result_type", "rescue_raid_boss_info",
        "skip_stage_ids"
    };

    private readonly LostFlagOptions lostFlagOptions = lostFlagOptionsAccessor.Value;
    private readonly QuestOptions questOptions = questOptionsAccessor.Value;

    public async Task<FlowResponse> StartAsync(
        ProtocolRequest request,
        CancellationToken cancellationToken)
    {
        var player = await RequireAuthorizedSessionAsync(request, cancellationToken);
        RequireOnlyKnownKeys(request.Body, StartKeys, "invalid_training_start_body");
        var stageId = RequireInt(request.Body, "stage_id", "invalid_training_start_body");
        if (stageId == TrainingContentCatalog.DummyStageId) Client195PatchCompatibility.RequirePatch(request);
        var categoryId = RequireInt(request.Body, "category_id", "invalid_training_start_body");
        var prologueUnitId = RequireInt(
            request.Body,
            "prologue_unit_id",
            "invalid_training_start_body");
        if (request.Body.TryGetPropertyValue("user_id", out var bodyUserId) &&
            RequireLong(bodyUserId, "invalid_training_start_body") != player.UserId)
        {
            throw new ProtocolException(
                "invalid_training_start_body",
                "演习开战玩家与登录会话不一致。");
        }

        var dummy = stageId == TrainingContentCatalog.DummyStageId;
        var deck = ParseDeck(request.Body["deck"], player, dummy);
        if (dummy && request.Body["deck"] is JsonArray positions)
            await TrainingDummyMercenaryPolicy.ValidateAsync(
                positions, player.UserId, configuration, unitCatalog, cancellationToken);
        var skills = await unitSkillReader.GetUnitSkillsAsync(player.UserId, cancellationToken);
        var equipments = (await equipmentReader.GetEquipmentsAsync(player.UserId, cancellationToken))
            .ToDictionary(equipment => equipment.AuthId);
        var warehouse = (await warehouseStore.GetWarehouseEquipmentsAsync(player.UserId,
            PlayerEquipmentWarehousePolicy.DefaultWarehouseId, cancellationToken))
            .Select(equipment => equipment.AuthId).ToHashSet();
        var usedEquipment = new HashSet<int>();
        var participants = deck.Select(position => position.UnitId).ToArray();
        var bonusDeck = deck.Where(position => !position.IsMercenary).Select(position =>
        {
            var unit = player.Units.Single(unit => unit.UnitId == position.UnitId);
            var requested = request.Body["deck"]!.AsArray().OfType<JsonObject>()
                .Single(row => RequireInt(row, "pos", "invalid_training_start_body") == position.Position);
            return new BattleDeckPositionSnapshot(position.Position, position.UnitId)
            {
                Equipments = QuestBattleStartFlowService.ValidateEquipments(
                    requested["equipments"] ?? new JsonArray(), unit, equipments, warehouse, usedEquipment,
                    equipmentCatalog, unitCatalog, true, BattleStartMechanismPolicy.ReceivesPotential(unit.UnitId, participants, unitCatalog)),
                UnitState = new(unit.UnitId, unit.Level, unit.Exp, unit.PromotionLevel, unit.UnitRank, unit.SkillMaxStep)
                { SkillOverrides = skills.Where(skill => skill.UnitId == unit.UnitId).Select(skill =>
                    new BattleUnitSkillSnapshot(skill.LearningType, skill.SkillSlot, skill.SkillId, skill.SkillLevel)).ToArray() }
            };
        }).ToArray();
        var experienceBonus = BattleStartMechanismPolicy.ExperienceBasisPoints(bonusDeck, unitCatalog);
        deck = deck.Select(position => position with { ExperienceBasisPoints = experienceBonus }).ToArray();
        if (deck.All(position => position.UnitId != prologueUnitId))
        {
            throw new ProtocolException(
                "invalid_training_start_body",
                "演习开场角色不在当前编队中。");
        }

        var release = RequireCurrentRelease(stageId);
        try
        {
            var result = await trainingStore.StartAsync(
                new TrainingStartCommand(
                    player.UserId,
                    request.Header.SessionId,
                    categoryId,
                    stageId,
                    deck,
                    JsonSemanticFingerprint.Compute(request.Body),
                    timeProvider.GetUtcNow(),
                    release.TrainingRevision,
                    release.RewardRevision,
                    release.ContentReleaseRevisionId)
                { AdditionalRewardSlot = BattleStartMechanismPolicy.HasAdditionalRewardSlot(bonusDeck, unitCatalog) },
                cancellationToken);
            return new FlowResponse(
                new JsonObject
                {
                    ["prologues"] = BuildPrologues(prologueUnitId, deck),
                    ["user_training_status"] =
                        TrainingProtocolProjection.BuildStatus(result.Status)
                },
                player);
        }
        catch (TrainingStateException exception)
        {
            throw new ProtocolException(exception.Code, exception.Message);
        }
    }

    public async Task<FlowResponse> FinishAsync(
        ProtocolRequest request,
        CancellationToken cancellationToken)
    {
        var player = await RequireAuthorizedSessionAsync(request, cancellationToken);
        RequireOnlyKnownKeys(request.Body, FinishKeys, "invalid_training_finish_body");
        var resultType = RequireInt(
            request.Body,
            "battle_result_type",
            "invalid_training_finish_body");
        if (resultType is < 0 or > 10)
        {
            throw new ProtocolException(
                "invalid_training_finish_body",
                "演习战斗结果类型无效。");
        }

        var elapsedSeconds = RequireInt(
            request.Body,
            "elapsed_time",
            "invalid_training_finish_body");
        var enemies = ParseEnemies(request.Body["enemies"]);
        var survivorCount = ParseSurvivorCount(request.Body["units"]);
        var unitSkills = await unitSkillReader.GetUnitSkillsAsync(
            player.UserId,
            cancellationToken);
        try
        {
            var result = await trainingStore.FinishAsync(
                new TrainingFinishCommand(
                    player.UserId,
                    request.Header.SessionId,
                    JsonSemanticFingerprint.Compute(request.Body),
                    request.OperationId,
                    IsVictory: resultType == 1,
                    elapsedSeconds,
                    enemies,
                    survivorCount,
                    timeProvider.GetUtcNow(),
                    outcome => BuildFinishResponse(player, unitSkills, outcome).ToJsonString())
                { PlayerSnapshot = player },
                cancellationToken);
            return new FlowResponse(ParseStoredResponse(result.ResponseJson), player);
        }
        catch (TrainingStateException exception)
        {
            throw new ProtocolException(exception.Code, exception.Message);
        }
    }

    public async Task<FlowResponse> SkipAsync(
        ProtocolRequest request,
        CancellationToken cancellationToken)
    {
        var player = await RequireAuthorizedSessionAsync(request, cancellationToken);
        RequireExactKeys(
            request.Body,
            ["stage_id", "deck_id", "skip_num"],
            "invalid_training_skip_body");
        var stageId = RequireInt(request.Body, "stage_id", "invalid_training_skip_body");
        _ = RequireInt(request.Body, "deck_id", "invalid_training_skip_body");
        var skipCount = RequireInt(request.Body, "skip_num", "invalid_training_skip_body");
        var release = RequireCurrentRelease(stageId);
        var unitSkills = await unitSkillReader.GetUnitSkillsAsync(
            player.UserId,
            cancellationToken);
        var isLegacyOperation = request.OperationId is null;
        var operationId = request.OperationId ?? TrainingOperationPolicy.BuildLegacyOperationId(
            TrainingOperationPolicy.SkipRoute);
        try
        {
            var result = await trainingStore.SkipAsync(
                new TrainingSkipCommand(
                    player.UserId,
                    stageId,
                    skipCount,
                    JsonSemanticFingerprint.Compute(request.Body),
                    operationId,
                    timeProvider.GetUtcNow(),
                    release.TrainingRevision,
                    release.RewardRevision,
                    release.ContentReleaseRevisionId,
                    outcome => BuildFinishResponse(player, unitSkills, outcome).ToJsonString(),
                    isLegacyOperation)
                {
                    PlayerSnapshot = player,
                    AdditionalRewardSlot = TrainingAdditionalRewardPolicy.HasSkill(player, unitSkills,
                        await trainingStore.GetLastClearDeckAsync(player.UserId, stageId, cancellationToken))
                },
                cancellationToken);
            return new FlowResponse(ParseStoredResponse(result.ResponseJson), player);
        }
        catch (TrainingStateException exception)
        {
            throw new ProtocolException(exception.Code, exception.Message);
        }
    }

    public async Task<FlowResponse> RecoverLimitAsync(
        ProtocolRequest request,
        CancellationToken cancellationToken)
    {
        var player = await RequireAuthorizedSessionAsync(request, cancellationToken);
        RequireExactKeys(
            request.Body,
            ["category_id", "use_num"],
            "invalid_training_recovery_body");
        var categoryId = RequireInt(
            request.Body,
            "category_id",
            "invalid_training_recovery_body");
        var useCount = RequireInt(
            request.Body,
            "use_num",
            "invalid_training_recovery_body");
        _ = RequireCurrentRelease(stageId: null);
        var isLegacyOperation = request.OperationId is null;
        var operationId = request.OperationId ?? TrainingOperationPolicy.BuildLegacyOperationId(
            TrainingOperationPolicy.RecoveryRoute);
        try
        {
            var result = await trainingStore.RecoverAsync(
                new TrainingRecoveryCommand(
                    player.UserId,
                    categoryId,
                    useCount,
                    JsonSemanticFingerprint.Compute(request.Body),
                    operationId,
                    timeProvider.GetUtcNow(),
                    outcome => new JsonObject
                    {
                        ["user_training_status"] =
                            TrainingProtocolProjection.BuildStatus(outcome.Status)
                    }.ToJsonString(),
                    isLegacyOperation),
                cancellationToken);
            return new FlowResponse(ParseStoredResponse(result.ResponseJson), player);
        }
        catch (TrainingStateException exception)
        {
            throw new ProtocolException(exception.Code, exception.Message);
        }
    }

    private async Task<PlayerRecord> RequireAuthorizedSessionAsync(
        ProtocolRequest request,
        CancellationToken cancellationToken)
    {
        if (request.Player is null || string.IsNullOrWhiteSpace(request.Header.SessionId))
        {
            throw new ProtocolException("unauthorized", "需要有效的登录会话。");
        }

        var player = await playerStore.GetAuthorizedAsync(
            request.Player.UserId,
            request.Header.AccessToken,
            request.Header.SessionId,
            requireSessionId: true,
            cancellationToken);
        return player ?? throw new ProtocolException("unauthorized", "登录会话已失效。");
    }

    private ReleaseBinding RequireCurrentRelease(int? stageId)
    {
        var requestSnapshot = contentReleaseSnapshots.Current;
        var revision = requestSnapshot?.Revision;
        if (requestSnapshot?.RequiresPublishedRelease == true && revision is null)
        {
            throw new ProtocolException(
                "content_release_training_unavailable",
                "演习内容版本暂不可用，请稍后重试。");
        }

        var trainingRevision = revision?.Snapshot.TrainingRevision ?? TrainingReleaseCatalog.Revision;
        var rewardRevision = revision?.Snapshot.RewardRevision ?? RewardReleaseCatalog.Revision;
        if (!TrainingReleaseCatalog.IsCurrent(trainingRevision) ||
            !RewardReleaseCatalog.IsCurrent(rewardRevision) ||
            stageId is { } value && !TrainingReleaseCatalog.PublishesStage(trainingRevision, value))
        {
            throw new ProtocolException(
                "content_release_training_unavailable",
                "演习内容版本暂不可用，请稍后重试。");
        }

        return new ReleaseBinding(revision?.RevisionId, trainingRevision, rewardRevision);
    }

    private JsonObject BuildFinishResponse(
        PlayerRecord player,
        IReadOnlyList<PlayerUnitSkillRecord> unitSkills,
        TrainingSettlementOutcome outcome)
    {
        var beforePlayer = TrainingGrowthPolicy.Project(player, outcome.Growth, false);
        var afterPlayer = TrainingGrowthPolicy.Project(player, outcome.Growth, true);
        JsonObject status(PlayerRecord projected, PlayerAssetBalances assets, bool after) => PlayerProtocolProjection.BuildUserStatus(
            projected,
            CompatibilityNow,
            stamina: outcome.BeforeStamina is { } stamina && outcome.Growth is { } growth
                ? stamina with { MaxStamina = (after ? growth.AfterPlayer : growth.BeforePlayer).MaxStamina }
                : outcome.BeforeStamina,
            assets,
            lostFlagOptions.CompatibilityPlayerRank);
        JsonArray units(PlayerRecord projected) => PlayerProtocolProjection.BuildUserUnits(
            projected,
            questOptions.EnableStarterSkillCompatibilityProjection,
            unitSkills);
        var ordinaryCoin = outcome.GrantedAssets
            .Where(grant =>
                grant.AssortmentType == FirstNormalStageSettlementPolicy.OrdinaryCoinAssortmentType)
            .Sum(grant => grant.Delta);
        var skillPoints = outcome.GrantedAssets
            .Where(grant =>
                grant.AssortmentType == FirstNormalStageSettlementPolicy.SkillPointAssortmentType)
            .Sum(grant => grant.Delta);
        return new JsonObject
        {
            ["reward"] = new JsonObject
            {
                ["user_exp"] = ((outcome.Growth?.RewardUserExperience ?? 0) - (outcome.Growth?.BoostUserExperience ?? 0)).ToString(CultureInfo.InvariantCulture),
                ["unit_exp"] = ((outcome.Growth?.RewardUnitExperience ?? 0) - (outcome.Growth?.BoostUnitExperience ?? 0)).ToString(CultureInfo.InvariantCulture),
                ["ordinary_coin"] = ordinaryCoin.ToString(CultureInfo.InvariantCulture),
                ["skill_point"] = skillPoints.ToString(CultureInfo.InvariantCulture),
                ["boost_user_exp"] = (outcome.Growth?.BoostUserExperience ?? 0).ToString(CultureInfo.InvariantCulture),
                ["boost_unit_exp"] = (outcome.Growth?.BoostUnitExperience ?? 0).ToString(CultureInfo.InvariantCulture),
                ["boost_ordinary_coin"] = "0",
                ["boost_skill_point"] = "0"
            },
            ["rewards"] = BuildRewards(outcome),
            ["user_status"] = status(afterPlayer, outcome.AfterAssets, true),
            ["before_user_status"] = status(beforePlayer, outcome.BeforeAssets, false),
            ["before_user_units"] = units(beforePlayer),
            ["user_units"] = units(afterPlayer),
            ["user_items"] = PlayerProtocolProjection.BuildUserItems(player, outcome.AfterAssets),
            ["stage_mission_statuses"] = TrainingProtocolProjection.BuildMissionStatuses(
                outcome.AfterProgress.MissionMask),
            ["released_stage_ids"] = new JsonArray(),
            ["released_episode_ids"] = new JsonArray(),
            ["released_training_ids"] = new JsonArray(
                outcome.ReleasedTrainingIds
                    .Select(id => (JsonNode?)JsonValue.Create(id.ToString(CultureInfo.InvariantCulture)))
                    .ToArray()),
            ["user_training_status"] = TrainingProtocolProjection.BuildStatus(outcome.Status),
            ["is_first_clear"] = outcome.IsFirstClear ? "1" : "0"
        };
    }

    // The panel is rebuilt from the same catalog call the store granted from, so every line
    // that moved a balance shows up with its official RewardTypeID. The previous version
    // re-derived the type from the assortment alone and silently dropped coin/skill-point.
    private static JsonArray BuildRewards(TrainingSettlementOutcome outcome)
    {
        if (outcome.ClearCount <= 0)
        {
            return [];
        }

        var newlyCompleted = outcome.AfterProgress.MissionMask & ~outcome.BeforeProgress.MissionMask;
        var lines = TrainingContentCatalog.BuildRewardLines(
            outcome.Stage,
            outcome.ClearCount,
            newlyCompleted,
            allMissionsNewlyCompleted:
                outcome.AfterProgress.MissionMask == TrainingContentCatalog.CompleteMissionMask &&
                outcome.BeforeProgress.MissionMask != TrainingContentCatalog.CompleteMissionMask);
        return new JsonArray(lines
            .Select(line => (JsonNode?)new JsonObject
            {
                ["reward_type"] = line.RewardType.ToString(CultureInfo.InvariantCulture),
                ["any_type"] = line.AssortmentType.ToString(CultureInfo.InvariantCulture),
                ["any_id"] = line.AssetId.ToString(CultureInfo.InvariantCulture),
                ["any_num"] = line.Amount.ToString(CultureInfo.InvariantCulture),
                ["added_num"] = "0",
                ["is_boost_skill_base"] = "0",
                ["is_hidden"] = "0"
            })
            .ToArray());
    }

    private JsonObject BuildPrologues(
        int prologueUnitId,
        IReadOnlyList<TrainingDeckPosition> deck)
    {
        JsonNode? ally = null;
        if (unitCatalog.TryGetBattleOpeningPerformanceId(
                prologueUnitId,
                out var performanceId))
        {
            var position = deck.Single(entry => entry.UnitId == prologueUnitId);
            ally = new JsonObject
            {
                ["pos"] = position.Position.ToString(CultureInfo.InvariantCulture),
                ["unit_id"] = prologueUnitId.ToString(CultureInfo.InvariantCulture),
                ["prologue_performance_id"] = performanceId.ToString(CultureInfo.InvariantCulture)
            };
        }

        return new JsonObject { ["enemy"] = null, ["ally"] = ally };
    }

    private static IReadOnlyList<TrainingDeckPosition> ParseDeck(
        JsonNode? node,
        PlayerRecord player,
        bool allowMercenary = false)
    {
        if (node is not JsonArray array || array.Count is <= 0 or > 9)
        {
            throw new ProtocolException("invalid_training_start_body", "演习编队无效。");
        }

        var owned = player.Units.Select(unit => unit.UnitId).ToHashSet();
        var result = new List<TrainingDeckPosition>(array.Count);
        var guests = 0;
        foreach (var item in array)
        {
            if (item is not JsonObject position)
            {
                throw new ProtocolException("invalid_training_start_body", "演习编队无效。");
            }

            if (position["mercenary"] is not null)
            {
                if (!allowMercenary || ++guests > 1)
                    throw GameplayMercenarySelection.Invalid("training_guest_count");
                var guest = MercenaryBattleSelectionParser.Parse(position, player.UserId);
                result.Add(new TrainingDeckPosition(guest.Position, guest.UnitId) { IsMercenary = true });
                continue;
            }

            var pos = RequireInt(position, "pos", "invalid_training_start_body");
            var unitId = RequireInt(position, "unit_id", "invalid_training_start_body");
            if (pos is < 1 or > 9 || unitId <= 0 || !owned.Contains(unitId))
            {
                throw new ProtocolException("invalid_training_start_body", "演习编队包含无效角色。");
            }

            result.Add(new TrainingDeckPosition(pos, unitId));
        }

        if (result.Select(entry => entry.Position).Distinct().Count() != result.Count ||
            result.Select(entry => entry.UnitId).Distinct().Count() != result.Count)
        {
            throw new ProtocolException("invalid_training_start_body", "演习编队位置或角色重复。");
        }

        return result;
    }

    private static IReadOnlyList<TrainingEnemyResult> ParseEnemies(JsonNode? node)
    {
        if (node is not JsonArray array)
        {
            throw new ProtocolException("invalid_training_finish_body", "演习敌方结果无效。");
        }

        var enemies = new List<TrainingEnemyResult>(array.Count);
        foreach (var item in array)
        {
            if (item is not JsonObject enemy)
            {
                throw new ProtocolException("invalid_training_finish_body", "演习敌方结果无效。");
            }

            enemies.Add(new TrainingEnemyResult(
                RequireInt(enemy, "pos", "invalid_training_finish_body"),
                RequireLong(enemy["hp"], "invalid_training_finish_body")));
        }

        return enemies;
    }

    // Missions 1012/1013 are scored from how many deck members finished with hp > 0, matching
    // the quest settlement rule. The client always sends the full deck, downed members included.
    private static int ParseSurvivorCount(JsonNode? node)
    {
        if (node is not JsonArray array)
        {
            throw new ProtocolException("invalid_training_finish_body", "演习我方结果无效。");
        }

        var survivors = 0;
        foreach (var item in array)
        {
            if (item is not JsonObject unit)
            {
                throw new ProtocolException("invalid_training_finish_body", "演习我方结果无效。");
            }

            if (RequireLong(unit["hp"], "invalid_training_finish_body") > 0)
            {
                survivors++;
            }
        }

        return survivors;
    }

    private static JsonObject ParseStoredResponse(string responseJson) =>
        JsonNode.Parse(responseJson) as JsonObject
        ?? throw new InvalidOperationException("The stored training response is invalid.");

    private static int RequireInt(JsonObject body, string key, string code)
    {
        if (!body.TryGetPropertyValue(key, out var node))
        {
            throw new ProtocolException(code, $"缺少字段 {key}。");
        }

        var value = RequireLong(node, code);
        if (value is < int.MinValue or > int.MaxValue)
        {
            throw new ProtocolException(code, $"字段 {key} 超出范围。");
        }

        return (int)value;
    }

    private static long RequireLong(JsonNode? node, string code)
    {
        if (node is JsonValue value)
        {
            if (value.TryGetValue<long>(out var number))
            {
                return number;
            }

            if (value.TryGetValue<int>(out var integer))
            {
                return integer;
            }

            if (value.TryGetValue<string>(out var text) &&
                long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out number))
            {
                return number;
            }
        }

        throw new ProtocolException(code, "演习请求包含无效数字字段。");
    }

    private static void RequireOnlyKnownKeys(
        JsonObject body,
        IReadOnlySet<string> knownKeys,
        string code)
    {
        if (ProtocolBodyGuard.HasUnexpectedKey(body, knownKeys.Contains))
        {
            throw new ProtocolException(code, "演习请求包含未知字段。");
        }
    }

    private static void RequireExactKeys(
        JsonObject body,
        IReadOnlyCollection<string> expectedKeys,
        string code)
    {
        if (ProtocolBodyGuard.DomainKeyCount(body) != expectedKeys.Count ||
            ProtocolBodyGuard.HasUnexpectedKey(body, expectedKeys.Contains))
        {
            throw new ProtocolException(code, "演习请求字段不完整。");
        }
    }

    private sealed record ReleaseBinding(
        Guid? ContentReleaseRevisionId,
        string TrainingRevision,
        string RewardRevision);
}

internal static class TrainingProtocolProjection
{
    public static JsonArray BuildStatuses(TrainingProjectionState projection) =>
        new(projection.Categories
            .Select(status => (JsonNode?)BuildStatus(status))
            .ToArray());

    public static JsonArray BuildStages(TrainingProjectionState projection) =>
        new(projection.Stages
            .Select(stage => (JsonNode?)new JsonObject
            {
                ["stage_id"] = stage.StageId.ToString(CultureInfo.InvariantCulture),
                ["is_opened"] = stage.IsOpened ? "1" : "0",
                ["is_cleared"] = stage.IsCleared ? "1" : "0",
                ["stage_mission_statuses"] = BuildMissionStatuses(stage.MissionMask)
            })
            .ToArray());

    public static JsonArray BuildReleasedStageIds(TrainingProjectionState projection) =>
        new(projection.Stages
            .Where(stage => stage.IsOpened)
            .Select(stage => (JsonNode?)JsonValue.Create(
                stage.StageId.ToString(CultureInfo.InvariantCulture)))
            .ToArray());

    public static JsonObject BuildStatus(TrainingCategoryStatusState status) =>
        new()
        {
            ["category_id"] = status.CategoryId.ToString(CultureInfo.InvariantCulture),
            ["limit_num"] = status.RemainingCount.ToString(CultureInfo.InvariantCulture)
        };

    // Training stages report achievement with the same StageMissionStatus encoding as
    // quest stages (0 / 50 / 90), so both projections share one source of truth.
    public static JsonArray BuildMissionStatuses(int missionMask) =>
        new(
            FirstNormalStageSettlementPolicy
                .ToMissionStatuses(missionMask)
                .Select(status => (JsonNode?)JsonValue.Create(status))
                .ToArray());
}
