using System.Globalization;
using System.Text.Json.Nodes;
using LostFlag.Server.Configuration;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Microsoft.Extensions.Options;

namespace LostFlag.Server.Application;

/// <summary>
/// Default-off, versioned compatibility implementation for the four EXP books
/// exposed by the 7.4.0 client. It applies only to units the player owns and
/// leaves rank, promotion and skill mutations to their separate routes.
/// </summary>
internal sealed class UnitExpItemUseFlowService(
    IPlayerStore playerStore,
    IPlayerStaminaReader staminaReader,
    IPlayerUnitSkillReader unitSkillReader,
    IUnitExpItemUseStore expItemStore,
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
            "items"
        };
    private static readonly IReadOnlySet<string> AllowedTopLevelKeys =
        new HashSet<string>(RequiredTopLevelKeys, StringComparer.Ordinal)
        {
            "user_id",
            "uuid"
        };
    private static readonly IReadOnlySet<string> RequiredItemKeys =
        new HashSet<string>(StringComparer.Ordinal)
        {
            "item_id",
            "item_num"
        };

    private readonly UnitOptions unitOptions = unitOptionsAccessor.Value;
    private readonly QuestOptions questOptions = questOptionsAccessor.Value;
    private readonly LostFlagOptions lostFlagOptions = lostFlagOptionsAccessor.Value;

    public async Task<FlowResponse> UseExpItemsAsync(
        ProtocolRequest request,
        CancellationToken cancellationToken)
    {
        if (!unitOptions.EnableExpItemUse)
        {
            return await captureFlow.CaptureUseExpItemsAsync(request, cancellationToken);
        }

        if (!request.IsEncrypted)
        {
            throw new ProtocolException(
                "unit_use_exp_items_requires_encryption",
                "Unit EXP-item use requires an encrypted protocol body.");
        }

        var player = await RequireCurrentSessionAsync(request, cancellationToken);
        var command = ParseCommand(request.Body, request, player);
        var staminaTask = staminaReader.GetStaminaAsync(player.UserId, cancellationToken);
        var skillsTask = unitSkillReader.GetUnitSkillsAsync(player.UserId, cancellationToken);
        await Task.WhenAll(staminaTask, skillsTask);
        var result = await expItemStore.UseExpItemsAsync(
            command,
            (afterUnit, afterAssets) => BuildResponse(
                player,
                staminaTask.Result,
                skillsTask.Result,
                afterUnit,
                afterAssets,
                command.Items).ToJsonString(),
            cancellationToken);

        switch (result.Status)
        {
            case UnitExpItemUseStatus.Completed:
            case UnitExpItemUseStatus.Replayed:
                var response = JsonNode.Parse(result.StoredResponseJson ?? string.Empty) as JsonObject
                    ?? throw new InvalidOperationException(
                        "A completed unit EXP-item transaction has no stored response object.");
                return new FlowResponse(response, player);
            case UnitExpItemUseStatus.Conflict:
                throw new ProtocolException(
                    "unit_exp_item_operation_conflict",
                    "同一个操作编号不能用于不同的角色强化请求。");
            case UnitExpItemUseStatus.Unauthorized:
                throw new ProtocolException(
                    "unauthorized",
                    "The unit EXP-item session rotated before the transaction could commit.");
            case UnitExpItemUseStatus.UnitNotOwned:
                throw new ProtocolException(
                    "unit_not_owned",
                    "The current player does not own the requested unit.");
            case UnitExpItemUseStatus.InsufficientItem:
                throw new ProtocolException(
                    "insufficient_exp_items",
                    "经验道具不足。");
            case UnitExpItemUseStatus.LevelCapReached:
                throw new ProtocolException(
                    "unit_level_cap_reached",
                    "角色等级已达到当前玩家等级上限。");
            case UnitExpItemUseStatus.UnitStateConflict:
                throw new ProtocolException(
                    "unit_exp_item_state_conflict",
                    "角色成长状态异常，请重新登录后再试。");
            case UnitExpItemUseStatus.Unsupported:
                throw new ProtocolException(
                    "unsupported_unit_exp_item_use",
                    "当前选择中包含不支持的经验道具。");
            default:
                throw new InvalidOperationException(
                    $"Unsupported unit EXP-item result status {result.Status}.");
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
                "A valid login session is required for unit EXP-item use.");
        }

        return await playerStore.GetAuthorizedAsync(
            userId,
            request.Header.AccessToken,
            request.Header.SessionId,
            requireSessionId: true,
            cancellationToken)
            ?? throw new ProtocolException(
                "unauthorized",
                "The unit EXP-item session is not valid.");
    }

    private UnitExpItemUseCommand ParseCommand(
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
                "invalid_unit_exp_item_body",
                "The unit EXP-item body identity must include both user_id and uuid when present.");
        }

        if (hasBodyUserId)
        {
            var bodyUserId = RequireLong(body, "user_id", "invalid_unit_exp_item_body");
            var bodyUuid = RequireString(body, "uuid", "invalid_unit_exp_item_body");
            if (bodyUserId != player.UserId ||
                !string.Equals(bodyUuid, player.DeviceUuid, StringComparison.Ordinal))
            {
                throw new ProtocolException(
                    "invalid_unit_exp_item_identity",
                    "The unit EXP-item body identity must match the authorized player.");
            }
        }

        if (body["items"] is not JsonArray items ||
            items.Count is < 1 or > UnitExpItemProgressionPolicy.MaxItemKinds)
        {
            throw new ProtocolException(
                "invalid_unit_exp_item_body",
                "The unit EXP-item request must contain one to four item entries.");
        }

        var unitId = RequireInt(body, "unit_id", "invalid_unit_exp_item_body");
        var itemLines = items
            .Select(
                itemNode =>
                {
                    if (itemNode is not JsonObject item)
                    {
                        throw new ProtocolException(
                            "invalid_unit_exp_item_body",
                            "Every unit EXP-item entry must be an object.");
                    }

                    RequireExactKeys(item, RequiredItemKeys, "invalid_unit_exp_item_body");
                    return new UnitExpItemUseLine(
                        RequireInt(item, "item_id", "invalid_unit_exp_item_body"),
                        RequireInt(item, "item_num", "invalid_unit_exp_item_body"));
                })
            .OrderBy(line => line.ItemId)
            .ToArray();
        if (itemLines.Any(line =>
                line.ItemCount is < 1 or > UnitExpItemProgressionPolicy.MaxItemCountPerKind) ||
            itemLines.GroupBy(line => line.ItemId).Any(group => group.Count() != 1))
        {
            throw new ProtocolException(
                "invalid_unit_exp_item_body",
                "Unit EXP-item entries must use unique item IDs and positive bounded counts.");
        }

        if (itemLines.Any(line =>
                !UnitExpItemProgressionPolicy.ExperienceByItemId.ContainsKey(line.ItemId)))
        {
            throw new ProtocolException(
                "unsupported_unit_exp_item_use",
                "当前选择中包含不支持的经验道具。");
        }

        var requestFingerprint = ComputeCommandFingerprint(unitId, itemLines);
        var isLegacyOperation = request.OperationId is null;
        var command = new UnitExpItemUseCommand(
            player.UserId,
            request.Header.AccessToken,
            request.Header.SessionId,
            player.DeviceUuid,
            unitId,
            itemLines,
            Math.Max(player.UserRank, lostFlagOptions.CompatibilityPlayerRank),
            request.OperationId ?? UnitExpItemProgressionPolicy.BuildLegacyOperationId(),
            requestFingerprint,
            timeProvider.GetUtcNow(),
            isLegacyOperation);
        UnitExpItemProgressionPolicy.Validate(command);

        return command;
    }

    private JsonObject BuildResponse(
        PlayerRecord player,
        BattleStaminaState stamina,
        IReadOnlyList<PlayerUnitSkillRecord> skills,
        PlayerUnitRecord afterUnit,
        PlayerAssetBalances afterAssets,
        IReadOnlyList<UnitExpItemUseLine> usedItems)
    {
        var items = PlayerProtocolProjection.BuildUserItems(
            player, afterAssets, usedItems.Select(item => (long)item.ItemId));

        return new JsonObject
        {
            ["user_status"] = PlayerProtocolProjection.BuildUserStatus(
                player,
                CompatibilityNow,
                stamina,
                afterAssets,
                lostFlagOptions.CompatibilityPlayerRank),
            ["user_units"] = new JsonArray(
                PlayerProtocolProjection.BuildUserUnit(
                    afterUnit,
                    questOptions.EnableStarterSkillCompatibilityProjection,
                    skills)),
            ["user_items"] = items
        };
    }

    private static void RequireTopLevelShape(JsonObject body)
    {
        if (body.Any(property => !AllowedTopLevelKeys.Contains(property.Key)) ||
            RequiredTopLevelKeys.Any(key => !body.ContainsKey(key)))
        {
            throw new ProtocolException(
                "invalid_unit_exp_item_body",
                "The unit EXP-item request has an unsupported shape.");
        }
    }

    private static string ComputeCommandFingerprint(
        int unitId,
        IReadOnlyList<UnitExpItemUseLine> items)
    {
        var itemArray = new JsonArray();
        foreach (var item in items.OrderBy(item => item.ItemId))
        {
            itemArray.Add(
                new JsonObject
                {
                    ["item_id"] = item.ItemId,
                    ["item_num"] = item.ItemCount
                });
        }

        return JsonSemanticFingerprint.Compute(
            new JsonObject
            {
                ["unit_id"] = unitId,
                ["items"] = itemArray
            });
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
                "The unit EXP-item request has an unsupported shape.");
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
