using System.Globalization;
using System.Text.Json.Nodes;
using LostFlag.Server.Configuration;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Microsoft.Extensions.Options;

namespace LostFlag.Server.Application;

/// <summary>
/// Versioned skill progression for every playable unit's active and base
/// passive skill, including published Rank-passive slots.
/// </summary>
internal sealed class UnitSkillLevelUpFlowService(
    IPlayerStore playerStore,
    IPlayerStaminaReader staminaReader,
    IUnitSkillLevelUpStore skillStore,
    UnitSkillLevelUpCatalog skillCatalog,
    UnitCaptureFlowService captureFlow,
    IOptions<UnitOptions> unitOptionsAccessor,
    IOptions<QuestOptions> questOptionsAccessor,
    IOptions<LostFlagOptions> lostFlagOptionsAccessor,
    TimeProvider timeProvider,
    CompatibilityClock? compatibilityClock = null)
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
            "unit_id",
            "unit_skills"
        };
    private static readonly IReadOnlySet<string> AllowedTopLevelKeys =
        new HashSet<string>(RequiredTopLevelKeys, StringComparer.Ordinal)
        {
            "user_id",
            "uuid"
        };
    private static readonly IReadOnlySet<string> RequiredUnitSkillKeys =
        new HashSet<string>(StringComparer.Ordinal)
        {
            "learning_type",
            "skill_slot",
            "use_skill_pt",
            "before_level",
            "after_level"
        };

    private readonly UnitOptions unitOptions = unitOptionsAccessor.Value;
    private readonly QuestOptions questOptions = questOptionsAccessor.Value;
    private readonly LostFlagOptions lostFlagOptions = lostFlagOptionsAccessor.Value;

    public async Task<FlowResponse> LevelUpAsync(
        ProtocolRequest request,
        CancellationToken cancellationToken)
    {
        if (!unitOptions.EnableSkillLevelUp)
        {
            return await captureFlow.CaptureSkillLevelUpAsync(request, cancellationToken);
        }

        if (!request.IsEncrypted)
        {
            throw new ProtocolException(
                "unit_skill_level_up_requires_encryption",
                "Unit skill level-up requires an encrypted protocol body.");
        }

        var player = await RequireCurrentSessionAsync(request, cancellationToken);
        var command = ParseCommand(request.Body, request, player);
        var stamina = await staminaReader.GetStaminaAsync(player.UserId, cancellationToken);
        var result = await skillStore.LevelUpBatchAsync(
            command,
            (assets, skills) => BuildResponse(
                player,
                stamina,
                assets,
                skills,
                command.UnitId).ToJsonString(),
            cancellationToken);

        switch (result.Status)
        {
            case UnitSkillLevelUpStatus.Completed:
            case UnitSkillLevelUpStatus.Replayed:
                var response = JsonNode.Parse(result.StoredResponseJson ?? string.Empty) as JsonObject
                    ?? throw new InvalidOperationException(
                        "A completed unit skill transaction has no stored response object.");
                return new FlowResponse(response, player);
            case UnitSkillLevelUpStatus.Conflict:
                throw new ProtocolException(
                    "unit_skill_level_up_operation_conflict",
                    "同一个操作编号不能用于不同的技能升级请求。");
            case UnitSkillLevelUpStatus.Unauthorized:
                throw new ProtocolException(
                    "unauthorized",
                    "The unit skill session rotated before the transaction could commit.");
            case UnitSkillLevelUpStatus.UnitNotOwned:
                throw new ProtocolException(
                    "unit_not_owned",
                    "The current player does not own the requested unit.");
            case UnitSkillLevelUpStatus.InsufficientSkillPoints:
                throw new ProtocolException(
                    "insufficient_skill_points",
                    "技能点不足。");
            case UnitSkillLevelUpStatus.SkillCapReached:
                throw new ProtocolException(
                    "unit_skill_level_cap_reached",
                    "该技能已达到当前角色状态允许的最高等级。");
            case UnitSkillLevelUpStatus.SkillLocked:
                throw new ProtocolException(
                    "unit_skill_locked",
                    "该技能尚未解锁。");
            case UnitSkillLevelUpStatus.UnitStateConflict:
                throw new ProtocolException(
                    "unit_skill_unit_state_conflict",
                    "角色养成状态已变化，请重新进入技能页面。");
            case UnitSkillLevelUpStatus.SkillStateConflict:
                throw new ProtocolException(
                    "unit_skill_level_conflict",
                    "技能状态已变化，请重新进入技能页面。");
            case UnitSkillLevelUpStatus.Unsupported:
                throw new ProtocolException(
                    "unsupported_unit_skill_level_up",
                    "该角色技能升级暂未发布。");
            default:
                throw new InvalidOperationException(
                    $"Unsupported unit skill result status {result.Status}.");
        }
    }

    private async Task<PlayerRecord> RequireCurrentSessionAsync(
        ProtocolRequest request,
        CancellationToken cancellationToken)
    {
        if (request.Player is null ||
            string.IsNullOrWhiteSpace(request.Header.SessionId) ||
            !long.TryParse(request.Header.UserId, NumberStyles.Integer, CultureInfo.InvariantCulture, out var userId))
        {
            throw new ProtocolException(
                "unauthorized",
                "A valid login session is required for unit skill level-up.");
        }

        return await playerStore.GetAuthorizedAsync(
            userId,
            request.Header.AccessToken,
            request.Header.SessionId,
            requireSessionId: true,
            cancellationToken)
            ?? throw new ProtocolException(
                "unauthorized",
                "The unit skill session is not valid.");
    }

    private UnitSkillLevelUpBatchCommand ParseCommand(
        JsonObject body,
        ProtocolRequest request,
        PlayerRecord player)
    {
        RequireTopLevelShape(body);
        var hasBodyUserId = body.ContainsKey("user_id");
        var hasBodyUuid = body.ContainsKey("uuid");
        if (hasBodyUserId != hasBodyUuid)
        {
            throw new ProtocolException(
                "invalid_unit_skill_level_up_body",
                "The unit skill body identity must include both user_id and uuid when present.");
        }

        if (hasBodyUserId)
        {
            var bodyUserId = RequireLong(body, "user_id", "invalid_unit_skill_level_up_body");
            var bodyUuid = RequireString(body, "uuid", "invalid_unit_skill_level_up_body");
            if (bodyUserId != player.UserId ||
                !string.Equals(bodyUuid, player.DeviceUuid, StringComparison.Ordinal))
            {
                throw new ProtocolException(
                    "invalid_unit_skill_level_up_identity",
                    "The unit skill body identity must match the authorized player.");
            }
        }

        if (body["unit_skills"] is not JsonArray skills || skills.Count is < 1 or > 3 ||
            skills.Any(skill => skill is not JsonObject))
        {
            throw new ProtocolException(
                "invalid_unit_skill_level_up_body",
                "技能升级请求必须包含一到三个技能条目。");
        }

        var unitId = RequireInt(body, "unit_id", "invalid_unit_skill_level_up_body");
        var requestedSkills = new List<(
            int LearningType,
            int SkillSlot,
            int BeforeLevel,
            int AfterLevel,
            int UseSkillPoints)>(skills.Count);
        foreach (var node in skills)
        {
            var skill = node!.AsObject();
            RequireExactKeys(skill, RequiredUnitSkillKeys, "invalid_unit_skill_level_up_body");
            requestedSkills.Add((
                RequireInt(skill, "learning_type", "invalid_unit_skill_level_up_body"),
                RequireInt(skill, "skill_slot", "invalid_unit_skill_level_up_body"),
                RequireInt(skill, "before_level", "invalid_unit_skill_level_up_body"),
                RequireInt(skill, "after_level", "invalid_unit_skill_level_up_body"),
                RequireInt(skill, "use_skill_pt", "invalid_unit_skill_level_up_body")));
        }

        if (!skillCatalog.TryGetUnit(unitId, out var catalogUnit) || catalogUnit is null)
        {
            throw new ProtocolException(
                "unsupported_unit_skill_level_up",
                "该角色技能升级暂未发布。");
        }

        var currentUnit = player.Units.SingleOrDefault(unit => unit.UnitId == unitId);
        var unitRank = currentUnit?.UnitRank ?? catalogUnit.BasicRank;
        var promotionLevel = currentUnit?.PromotionLevel ?? 0;
        var entries = new List<UnitSkillLevelUpEntry>(requestedSkills.Count);
        var slots = new HashSet<(int LearningType, int SkillSlot)>();
        var skillIds = new HashSet<int>();
        foreach (var requestedSkill in requestedSkills)
        {
            if (!skillCatalog.TryGetSkill(
                    unitId,
                    requestedSkill.LearningType,
                    requestedSkill.SkillSlot,
                    out var skillDefinition) || skillDefinition is null)
            {
                throw new ProtocolException(
                    "unsupported_unit_skill_level_up",
                    "该角色技能升级暂未发布。");
            }

            if (!slots.Add((requestedSkill.LearningType, requestedSkill.SkillSlot)) ||
                !skillIds.Add(skillDefinition.SkillId))
            {
                throw new ProtocolException(
                    "invalid_unit_skill_level_up_body",
                    "技能升级请求不能包含重复技能。");
            }

            if (currentUnit is not null && skillDefinition.Role == UnitSkillRole.RankPassive &&
                currentUnit.UnitRank < UnitSkillLevelUpCatalog.RankPassiveUnlockRank)
            {
                throw new ProtocolException("unit_skill_locked", "该技能尚未解锁。");
            }

            if (!skillCatalog.TryGetMaximumLevel(
                    unitId,
                    requestedSkill.LearningType,
                    requestedSkill.SkillSlot,
                    unitRank,
                    promotionLevel,
                    out var maximumLevel))
            {
                throw new ProtocolException(
                    "unsupported_unit_skill_level_up",
                    "该角色当前养成状态没有可用的技能等级规则。");
            }

            if (requestedSkill.BeforeLevel >= maximumLevel || requestedSkill.AfterLevel > maximumLevel)
            {
                throw new ProtocolException(
                    "unit_skill_level_cap_reached",
                    "该技能已达到当前角色状态允许的最高等级。");
            }

            if (!skillCatalog.TryResolve(
                    unitId,
                    requestedSkill.LearningType,
                    requestedSkill.SkillSlot,
                    requestedSkill.BeforeLevel,
                    requestedSkill.AfterLevel,
                    unitRank,
                    promotionLevel,
                    out var rule) || rule is null ||
                rule.SkillPointCost != requestedSkill.UseSkillPoints)
            {
                throw new ProtocolException(
                    "unsupported_unit_skill_level_up",
                    "技能等级或技能点消耗与当前内容版本不一致。");
            }

            entries.Add(new UnitSkillLevelUpEntry(
                requestedSkill.LearningType,
                requestedSkill.SkillSlot,
                skillDefinition.SkillId,
                requestedSkill.BeforeLevel,
                requestedSkill.AfterLevel,
                requestedSkill.UseSkillPoints,
                rule));
        }

        var isLegacyOperation = request.OperationId is null;
        var command = new UnitSkillLevelUpBatchCommand(
            player.UserId,
            request.Header.AccessToken,
            request.Header.SessionId,
            player.DeviceUuid,
            unitId,
            entries,
            request.OperationId ?? UnitSkillLevelUpProgressionPolicy.BuildLegacyOperationId(),
            "pending",
            timeProvider.GetUtcNow(),
            isLegacyOperation);
        try
        {
            UnitSkillLevelUpBatchPolicy.Validate(command, skillCatalog);
        }
        catch (OverflowException)
        {
            throw new ProtocolException(
                "invalid_unit_skill_level_up_body",
                "技能点消耗合计超出范围。");
        }
        catch (ArgumentException exception) when (exception.InnerException is OverflowException)
        {
            throw new ProtocolException(
                "invalid_unit_skill_level_up_body",
                "技能点消耗合计超出范围。");
        }

        command = command with
        {
            RequestFingerprint = UnitSkillLevelUpBatchPolicy.BuildRequestFingerprint(unitId, entries)
        };

        return command;
    }

    private JsonObject BuildResponse(
        PlayerRecord player,
        BattleStaminaState stamina,
        PlayerAssetBalances assets,
        IReadOnlyList<PlayerUnitSkillRecord> skills,
        int unitId)
    {
        var unit = PlayerProtocolProjection.BuildUserUnits(
                player,
                questOptions.EnableStarterSkillCompatibilityProjection,
                skillOverrides: skills)
            .Single(node =>
                node?["unit_id"]?.GetValue<string>() ==
                unitId.ToString(CultureInfo.InvariantCulture));
        var response = new JsonObject
        {
            ["user_status"] = PlayerProtocolProjection.BuildUserStatus(
                player,
                CompatibilityNow,
                stamina,
                assets,
                lostFlagOptions.CompatibilityPlayerRank),
            ["user_units"] = new JsonArray(unit!.DeepClone())
        };

        return ApplyResponseProbe(response, player, skills);
    }

    private JsonObject ApplyResponseProbe(
        JsonObject response,
        PlayerRecord player,
        IReadOnlyList<PlayerUnitSkillRecord> skills)
    {
        return (unitOptions.SkillLevelUpResponseProbe ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "canonical" or "" or "common_plural_units" => response,
            "empty" => new JsonObject(),
            "status_only" => new JsonObject
            {
                ["user_status"] = response["user_status"]!.DeepClone()
            },
            "unit_only" => new JsonObject
            {
                ["user_unit"] = response["user_units"]!.DeepClone()
            },
            "unit_empty_array" => new JsonObject
            {
                ["user_status"] = response["user_status"]!.DeepClone(),
                ["user_unit"] = new JsonArray()
            },
            "unit_object" => new JsonObject
            {
                ["user_status"] = response["user_status"]!.DeepClone(),
                ["user_unit"] = response["user_units"]!.AsArray()[0]!.DeepClone()
            },
            "all_units" => new JsonObject
            {
                ["user_status"] = response["user_status"]!.DeepClone(),
                ["user_unit"] = PlayerProtocolProjection.BuildUserUnits(
                    player,
                    questOptions.EnableStarterSkillCompatibilityProjection,
                    skills)
            },
            "plural_alias" => new JsonObject
            {
                ["user_status"] = response["user_status"]!.DeepClone(),
                ["user_unit"] = response["user_units"]!.DeepClone(),
                ["user_units"] = response["user_units"]!.DeepClone()
            },
            _ => throw new InvalidOperationException(
                $"Unknown Unit:SkillLevelUpResponseProbe '{unitOptions.SkillLevelUpResponseProbe}'.")
        };
    }

    private static void RequireTopLevelShape(JsonObject body)
    {
        if (body.Any(property => !AllowedTopLevelKeys.Contains(property.Key)) ||
            RequiredTopLevelKeys.Any(key => !body.ContainsKey(key)))
        {
            throw new ProtocolException(
                "invalid_unit_skill_level_up_body",
                "The unit skill request has an unsupported shape.");
        }
    }

    private static void RequireExactKeys(
        JsonObject objectNode,
        IReadOnlySet<string> expectedKeys,
        string errorCode)
    {
        if (objectNode.Count != expectedKeys.Count ||
            objectNode.Any(property => !expectedKeys.Contains(property.Key)))
        {
            throw new ProtocolException(
                errorCode,
                "The unit skill request has an unsupported shape.");
        }
    }

    private static int RequireInt(JsonObject objectNode, string propertyName, string errorCode)
    {
        if (objectNode[propertyName] is not JsonValue value)
        {
            throw new ProtocolException(errorCode, $"Missing integer {propertyName}.");
        }

        if (value.TryGetValue<int>(out var integer))
        {
            return integer;
        }

        if (value.TryGetValue<string>(out var text) &&
            int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out integer))
        {
            return integer;
        }

        throw new ProtocolException(errorCode, $"Invalid integer {propertyName}.");
    }

    private static long RequireLong(JsonObject objectNode, string propertyName, string errorCode)
    {
        if (objectNode[propertyName] is not JsonValue value)
        {
            throw new ProtocolException(errorCode, $"Missing integer {propertyName}.");
        }

        if (value.TryGetValue<long>(out var integer))
        {
            return integer;
        }

        if (value.TryGetValue<string>(out var text) &&
            long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out integer))
        {
            return integer;
        }

        throw new ProtocolException(errorCode, $"Invalid integer {propertyName}.");
    }

    private static string RequireString(JsonObject objectNode, string propertyName, string errorCode)
    {
        if (objectNode[propertyName] is JsonValue value &&
            value.TryGetValue<string>(out var text) &&
            !string.IsNullOrWhiteSpace(text))
        {
            return text;
        }

        throw new ProtocolException(errorCode, $"Missing string {propertyName}.");
    }
}
