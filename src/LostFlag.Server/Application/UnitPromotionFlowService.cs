using System.Globalization;
using System.Text.Json.Nodes;
using LostFlag.Server.Configuration;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Microsoft.Extensions.Options;

namespace LostFlag.Server.Application;

/// <summary>
/// Default-off Promotion flow backed by the immutable 7.4.0 playable-unit
/// Master catalog. Each committed operation freezes the exact transition.
/// </summary>
internal sealed class UnitPromotionFlowService(
    IPlayerStore playerStore,
    IPlayerUnitSkillReader unitSkillReader,
    IPlayerAssetReader assetReader,
    IUnitPromotionStore promotionStore,
    UnitPromotionCatalog promotionCatalog,
    UnitCaptureFlowService captureFlow,
    IOptions<UnitOptions> unitOptionsAccessor,
    IOptions<QuestOptions> questOptionsAccessor,
    TimeProvider timeProvider)
{
    private static readonly IReadOnlySet<string> RequiredTopLevelKeys =
        new HashSet<string>(StringComparer.Ordinal)
        {
            "unit_id"
        };
    private static readonly IReadOnlySet<string> AllowedTopLevelKeys =
        new HashSet<string>(RequiredTopLevelKeys, StringComparer.Ordinal)
        {
            "user_id",
            "uuid",
            "request_id"
        };

    private readonly UnitOptions unitOptions = unitOptionsAccessor.Value;
    private readonly QuestOptions questOptions = questOptionsAccessor.Value;

    public async Task<FlowResponse> PromoteAsync(
        ProtocolRequest request,
        CancellationToken cancellationToken)
    {
        if (!unitOptions.EnablePromotion)
        {
            return await captureFlow.CapturePromotionAsync(request, cancellationToken);
        }

        if (!request.IsEncrypted)
        {
            throw new ProtocolException(
                "unit_promotion_requires_encryption",
                "Unit promotion requires an encrypted protocol body.");
        }

        var player = await RequireCurrentSessionAsync(request, cancellationToken);
        var command = ParseCommand(request.Body, request, player);
        var skills = await unitSkillReader.GetUnitSkillsAsync(player.UserId, cancellationToken);
        var result = await promotionStore.PromoteAsync(
            command,
            (rule, beforeUnit, afterUnit, beforeAssets, afterAssets) => BuildResponse(
                rule,
                skills,
                beforeUnit,
                afterUnit,
                beforeAssets,
                afterAssets).ToJsonString(),
            cancellationToken);

        if (result.Status is UnitPromotionStatus.Completed or UnitPromotionStatus.Replayed)
        {
            var body = ParseStoredResponse(result.StoredResponseJson);
            // Both unit fields and user_items feed the native shared cache.
            // Keep the stored receipt and before_* frozen, while projecting
            // current state into every cache field on a replay.
            if (result.Status == UnitPromotionStatus.Replayed)
            {
                player = await RequireCurrentSessionAsync(request, cancellationToken);
                var current = player.Units.Single(unit => unit.UnitId == command.UnitId);
                var currentUnit = PlayerProtocolProjection.BuildUserUnit(
                    current, questOptions.EnableStarterSkillCompatibilityProjection, skills);
                body["user_unit"] = currentUnit;
                body["user_units"] = new JsonArray(currentUnit.DeepClone());
                var currentAssets = await assetReader.GetAssetsAsync(player.UserId, cancellationToken);
                body["user_items"] = BuildPromotionItems(
                    result.AppliedRule ?? throw new InvalidOperationException("Missing promotion replay rule."),
                    currentAssets);
            }
            return new FlowResponse(body, player);
        }

        return result.Status switch
        {
            UnitPromotionStatus.Conflict => throw new ProtocolException(
                "unit_promotion_operation_conflict",
                "同一个操作编号不能用于不同的契约请求。"),
            UnitPromotionStatus.Unauthorized => throw new ProtocolException(
                "unauthorized",
                "登录状态已变化，请重新登录后再进行契约。"),
            UnitPromotionStatus.UnitNotOwned => throw new ProtocolException(
                "unit_not_owned",
                "尚未拥有该角色。"),
            UnitPromotionStatus.InsufficientMaterials => throw new ProtocolException(
                "insufficient_promotion_materials",
                "契约所需道具不足。"),
            UnitPromotionStatus.PrerequisiteNotMet => throw new ProtocolException(
                "unit_promotion_prerequisite_not_met",
                "角色等级或阶级尚未满足契约条件。"),
            UnitPromotionStatus.PromotionCapReached => throw new ProtocolException(
                "unit_promotion_cap_reached",
                "该角色的契约等级已达到上限。"),
            UnitPromotionStatus.UnitStateConflict => throw new ProtocolException(
                "unit_promotion_state_conflict",
                "角色契约状态已变化，请重新进入角色页面。"),
            UnitPromotionStatus.Unsupported => throw new ProtocolException(
                "unsupported_unit_promotion",
                "该角色暂不支持契约。"),
            _ => throw new InvalidOperationException(
                $"Unsupported unit promotion result status {result.Status}.")
        };
    }

    private async Task<PlayerRecord> RequireCurrentSessionAsync(
        ProtocolRequest request,
        CancellationToken cancellationToken)
    {
        if (request.Player is null ||
            string.IsNullOrWhiteSpace(request.Header.SessionId) ||
            !long.TryParse(
                request.Header.UserId,
                NumberStyles.Integer,
                CultureInfo.InvariantCulture,
                out var userId))
        {
            throw new ProtocolException(
                "unauthorized",
                "A valid login session is required for unit promotion.");
        }

        return await playerStore.GetAuthorizedAsync(
            userId,
            request.Header.AccessToken,
            request.Header.SessionId,
            requireSessionId: true,
            cancellationToken)
            ?? throw new ProtocolException(
                "unauthorized",
                "The unit promotion session is not valid.");
    }

    private UnitPromotionCommand ParseCommand(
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
                "invalid_unit_promotion_body",
                "The unit promotion body identity must include both user_id and uuid when present.");
        }

        if (hasBodyUserId)
        {
            var bodyUserId = RequireLong(body, "user_id", "invalid_unit_promotion_body");
            var bodyUuid = RequireString(body, "uuid", "invalid_unit_promotion_body");
            if (bodyUserId != player.UserId ||
                !string.Equals(bodyUuid, player.DeviceUuid, StringComparison.Ordinal))
            {
                throw new ProtocolException(
                    "invalid_unit_promotion_identity",
                    "The unit promotion body identity must match the authorized player.");
            }
        }

        var unitId = RequireInt(body, "unit_id", "invalid_unit_promotion_body");

        // UnitPromotionProgressionPolicy.Validate refuses a non-positive unit id
        // with ArgumentException, which the protocol middleware does not
        // recognise — the route answered HTTP 500 with an empty body. Refuse it
        // here instead, the same way unit/rank_up does.
        if (unitId <= 0)
        {
            throw new ProtocolException(
                "invalid_unit_promotion_body",
                "角色编号无效。");
        }

        promotionCatalog.TryGetUnit(unitId, out var catalogUnit);
        var currentUnit = player.Units.SingleOrDefault(unit => unit.UnitId == unitId);
        UnitPromotionRule? rule = null;
        if (currentUnit is not null)
        {
            promotionCatalog.TryResolve(unitId, currentUnit.PromotionLevel, out rule);
        }

        var operationId = ReadOperationId(request);
        var isLegacyOperation = operationId is null;
        var command = new UnitPromotionCommand(
            player.UserId,
            request.Header.AccessToken,
            request.Header.SessionId,
            player.DeviceUuid,
            unitId,
            operationId ?? UnitPromotionProgressionPolicy.BuildLegacyOperationId(),
            UnitPromotionProgressionPolicy.BuildRequestFingerprint(unitId),
            timeProvider.GetUtcNow(),
            isLegacyOperation,
            catalogUnit?.MaximumPromotionLevel,
            rule);
        UnitPromotionProgressionPolicy.Validate(command);

        return command;
    }

    private static string? ReadOperationId(ProtocolRequest request)
    {
        // 1.8.4 retains this id on the native RequestJson when the same action
        // is retried. Old clients retain their existing legacy replay policy.
        if (!request.Body.TryGetPropertyValue("request_id", out var node))
            return request.OperationId;
        if (node is not JsonValue value || !value.TryGetValue<string>(out var bodyId) ||
            !PlayerOperationIdPolicy.IsValid(bodyId))
            throw new ProtocolException("operation_id_invalid", "操作编号格式无效。");
        if (request.OperationId is not null &&
            !string.Equals(request.OperationId, bodyId, StringComparison.Ordinal))
            throw new ProtocolException("unit_promotion_operation_conflict", "请求中的操作编号不一致。");
        return bodyId;
    }

    private JsonObject BuildResponse(
        UnitPromotionRule rule,
        IReadOnlyList<PlayerUnitSkillRecord> skills,
        PlayerUnitRecord beforeUnit,
        PlayerUnitRecord afterUnit,
        PlayerAssetBalances beforeAssets,
        PlayerAssetBalances afterAssets) =>
        new()
        {
            ["before_user_unit"] = PlayerProtocolProjection.BuildUserUnit(
                beforeUnit,
                questOptions.EnableStarterSkillCompatibilityProjection,
                skills),
            ["user_unit"] = PlayerProtocolProjection.BuildUserUnit(
                afterUnit,
                questOptions.EnableStarterSkillCompatibilityProjection,
                skills),
            // CommonResponseDataBase updates the shared character cache from
            // user_units before the promotion page reads its new portrait limit.
            ["user_units"] = new JsonArray(PlayerProtocolProjection.BuildUserUnit(
                afterUnit,
                questOptions.EnableStarterSkillCompatibilityProjection,
                skills)),
            ["before_user_items"] = BuildPromotionItems(rule, beforeAssets),
            ["user_items"] = BuildPromotionItems(rule, afterAssets)
        };

    private static JsonArray BuildPromotionItems(
        UnitPromotionRule rule,
        PlayerAssetBalances assets) =>
        new(
            rule.Materials
                .OrderBy(material => material.ItemId)
                .Select(
                    material => (JsonNode)new JsonObject
                    {
                        ["item_id"] = material.ItemId.ToString(CultureInfo.InvariantCulture),
                        ["item_num"] = assets.Items
                            .Where(item => item.ItemId == material.ItemId)
                            .Sum(item => item.Amount)
                            .ToString(CultureInfo.InvariantCulture)
                    })
                .ToArray());

    private static JsonObject ParseStoredResponse(string? storedResponseJson)
    {
        var body = JsonNode.Parse(storedResponseJson ?? string.Empty) as JsonObject
            ?? throw new InvalidOperationException(
                "A completed unit promotion transaction has no stored response object.");
        // Keep historical idempotent receipts compatible with the cache update.
        if (!body.ContainsKey("user_units") && body["user_unit"] is JsonObject unit)
            body["user_units"] = new JsonArray(unit.DeepClone());
        return body;
    }

    private static void RequireTopLevelShape(JsonObject body)
    {
        if (body.Any(property => !AllowedTopLevelKeys.Contains(property.Key)) ||
            RequiredTopLevelKeys.Any(key => !body.ContainsKey(key)))
        {
            throw new ProtocolException(
                "invalid_unit_promotion_body",
                "The unit promotion request has an unsupported shape.");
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
