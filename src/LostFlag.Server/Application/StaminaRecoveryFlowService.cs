using System.Globalization;
using System.Text.Json.Nodes;
using LostFlag.Server.Configuration;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Microsoft.Extensions.Options;

namespace LostFlag.Server.Application;

internal sealed class StaminaRecoveryFlowService(
    IPlayerStore playerStore,
    IPlayerStaminaRecoveryStore staminaRecoveryStore,
    IOptions<LostFlagOptions> lostFlagOptionsAccessor,
    TimeProvider timeProvider,
    CompatibilityClock? compatibilityClock = null)
{
    private readonly LostFlagOptions lostFlagOptions = lostFlagOptionsAccessor.Value;

    /// <summary>
    /// The compatibility time of the current request, which is what the
    /// response header reports as server_time. Falls back to the configured
    /// origin when no clock was injected, matching the behaviour these
    /// projections had before the stamina countdown was put on the header's
    /// clock.
    /// </summary>
    private DateTimeOffset CompatibilityNow =>
        compatibilityClock?.Now ?? lostFlagOptions.CompatibilityServerTime;

    /// <summary>user/stamina_recover_item — one item, the original route.</summary>
    public async Task<FlowResponse> RecoverAsync(
        ProtocolRequest request,
        CancellationToken cancellationToken)
    {
        RequireEncryption(request);
        var player = await RequireAuthorizedSessionAsync(request, cancellationToken);
        var (itemId, itemCount) = RequireRecoveryRequest(request.Body);

        // This route keeps its original fingerprint shape so replay rows written
        // before the other two routes existed still match.
        var requestFingerprint = JsonSemanticFingerprint.Compute(
            new JsonObject
            {
                ["itemId"] = itemId,
                ["itemNum"] = itemCount
            });
        return await ExecuteAsync(
            request,
            player,
            [new StaminaRecoveryItemUse(itemId, itemCount)],
            preciousCoinCount: 0,
            StaminaRecoveryPolicy.ItemRoute,
            requestFingerprint,
            cancellationToken);
    }

    /// <summary>
    /// user/stamina_recover — the combined window. Carries a list of items and a
    /// count of precious-coin charges; either side may be empty, but not both.
    /// </summary>
    public async Task<FlowResponse> RecoverMixedAsync(
        ProtocolRequest request,
        CancellationToken cancellationToken)
    {
        RequireEncryption(request);
        var player = await RequireAuthorizedSessionAsync(request, cancellationToken);
        var (plan, preciousCoinCount) = RequireMixedRecoveryRequest(request.Body);
        var itemInfo = new JsonArray();
        foreach (var use in plan)
        {
            itemInfo.Add(new JsonObject
            {
                ["item_id"] = use.ItemId,
                ["item_num"] = use.ItemCount
            });
        }

        var requestFingerprint = JsonSemanticFingerprint.Compute(
            new JsonObject
            {
                ["itemInfo"] = itemInfo,
                ["recoverCountByPreciousCoin"] = preciousCoinCount
            });
        return await ExecuteAsync(
            request,
            player,
            plan,
            preciousCoinCount,
            StaminaRecoveryPolicy.MixedRoute,
            requestFingerprint,
            cancellationToken);
    }

    /// <summary>
    /// user/stamina_recover_precious_coin — buys exactly one charge. The client's
    /// window has no quantity control, so the count is not in the request body.
    /// </summary>
    public async Task<FlowResponse> RecoverPreciousCoinAsync(
        ProtocolRequest request,
        CancellationToken cancellationToken)
    {
        RequireEncryption(request);
        var player = await RequireAuthorizedSessionAsync(request, cancellationToken);

        // StaminaRecoveryPreciousCoin takes no arguments, so there is nothing to
        // read out of the body and nothing an unexpected key could invalidate.
        //
        // The body carries nothing to fingerprint, so the route name stands in for
        // it. Replay is still keyed by operation id; this only has to tell the
        // three routes apart when they share one.
        var requestFingerprint = JsonSemanticFingerprint.Compute(
            new JsonObject
            {
                ["route"] = StaminaRecoveryPolicy.PreciousCoinRoute
            });
        return await ExecuteAsync(
            request,
            player,
            [],
            preciousCoinCount: 1,
            StaminaRecoveryPolicy.PreciousCoinRoute,
            requestFingerprint,
            cancellationToken);
    }

    private async Task<FlowResponse> ExecuteAsync(
        ProtocolRequest request,
        PlayerRecord player,
        IReadOnlyList<StaminaRecoveryItemUse> plan,
        int preciousCoinCount,
        string route,
        string requestFingerprint,
        CancellationToken cancellationToken)
    {
        var isLegacyOperation = request.OperationId is null;
        var operationId = request.OperationId ??
            StaminaRecoveryPolicy.BuildLegacyOperationId(requestFingerprint);
        var result = await staminaRecoveryStore.RecoverAsync(
            new StaminaRecoveryCommand(
                player.UserId,
                request.Header.AccessToken,
                request.Header.SessionId,
                player.DeviceUuid,
                plan.Count > 0 ? plan[0].ItemId : 0,
                plan.Count > 0 ? plan[0].ItemCount : 0,
                operationId,
                requestFingerprint,
                timeProvider.GetUtcNow(),
                isLegacyOperation,
                plan,
                preciousCoinCount,
                route),
            (beforeStamina, afterStamina, beforeAssets, afterAssets) =>
                BuildResponse(
                    player,
                    beforeStamina,
                    afterStamina,
                    beforeAssets,
                    afterAssets).ToJsonString(),
            cancellationToken);

        return result.Status switch
        {
            StaminaRecoveryStatus.Completed or StaminaRecoveryStatus.Replayed =>
                new FlowResponse(ParseStoredResponse(result.ResponseJson), player),
            StaminaRecoveryStatus.Unauthorized => throw new ProtocolException(
                "unauthorized",
                "登录会话已失效，请重新登录。"),
            StaminaRecoveryStatus.InsufficientItem => throw Failure(
                StaminaRecoveryPolicy.ItemNotOwnedErrorCode),
            StaminaRecoveryStatus.InsufficientPreciousCoin => throw Failure(
                StaminaRecoveryPolicy.PreciousCoinShortageErrorCode),
            StaminaRecoveryStatus.StaminaFull => throw Failure(
                StaminaRecoveryPolicy.StaminaFullErrorCode),
            StaminaRecoveryStatus.Unsupported => throw Failure(
                StaminaRecoveryPolicy.UnsupportedErrorCode),
            StaminaRecoveryStatus.Conflict => throw new ProtocolException(
                "operation_conflict",
                "操作编号已用于不同的体力恢复请求。"),
            StaminaRecoveryStatus.OperationInProgress => throw new ProtocolException(
                "operation_in_progress",
                "体力恢复正在处理中，请稍后重试。"),
            StaminaRecoveryStatus.Failed => throw Failure(result.ErrorCode),
            _ => throw new InvalidOperationException(
                "The stamina recovery store returned an unsupported status.")
        };
    }

    private static void RequireEncryption(ProtocolRequest request)
    {
        if (!request.IsEncrypted)
        {
            throw new ProtocolException(
                "stamina_recovery_requires_encryption",
                "体力恢复需要加密的协议请求。");
        }
    }

    private JsonObject BuildResponse(
        PlayerRecord player,
        BattleStaminaState beforeStamina,
        BattleStaminaState afterStamina,
        PlayerAssetBalances beforeAssets,
        PlayerAssetBalances afterAssets) =>
        new()
        {
            ["before_stamina"] = beforeStamina.CurrentStamina.ToString(
                System.Globalization.CultureInfo.InvariantCulture),
            ["stamina"] = afterStamina.CurrentStamina.ToString(
                System.Globalization.CultureInfo.InvariantCulture),
            ["updated_user_data"] = new JsonObject
            {
                ["user_status"] = PlayerProtocolProjection.BuildUserStatus(
                    player,
                    CompatibilityNow,
                    afterStamina,
                    afterAssets,
                    lostFlagOptions.CompatibilityPlayerRank),
                ["user_deposit_amount"] = PlayerProtocolProjection.BuildUserDepositAmount(
                    afterAssets),
                ["user_items"] = PlayerProtocolProjection.BuildUserItems(
                    player, afterAssets, beforeAssets.Items.Select(item => item.ItemId))
            }
        };

    /// <summary>
    /// WebApiHelper.StaminaRecoveryItem(int itemId, int itemNum).
    ///
    /// Reads the two properties it knows by name and ignores every other key
    /// rather than asserting an exact body shape — see the note on
    /// <see cref="RequireMixedRecoveryRequest"/> for why.
    /// </summary>
    private static (int ItemId, int ItemCount) RequireRecoveryRequest(JsonObject body)
    {
        var itemId = RequirePositiveInt(body, "itemId", InvalidRequest);
        var itemCount = RequirePositiveInt(body, "itemNum", InvalidRequest);
        if (itemCount > StaminaRecoveryPolicy.MaxItemCount)
        {
            throw InvalidRequest();
        }

        return (itemId, itemCount);
    }

    /// <summary>
    /// Native 7.4.0 serialises the mixed recovery arguments as
    /// items/recover_count_by_precious_coin, with each item using
    /// item_id/item_num. The earlier itemInfo/recoverCountByPreciousCoin
    /// reconstruction remains accepted as a compatibility alias.
    ///
    /// Reads the properties it knows by name and ignores every other key rather
    /// than asserting an exact body shape. The strict version rejected the live
    /// 7.4.0 client: a real call from the device was refused with
    /// invalid_stamina_recovery_body, which the client renders as the opaque
    /// "400-000" dialog. A server-side shape assertion is only ever as accurate
    /// as our reconstruction of WebApiHelper, and being wrong about it breaks the
    /// feature outright, while ignoring an unknown key costs nothing — the item
    /// allow-list, the balance checks and the caps are what protect the player's
    /// assets.
    ///
    /// Everything StaminaRecoveryPolicy.Validate would refuse has to be caught
    /// here: that guard throws ArgumentException, which the protocol middleware
    /// does not recognise, so it surfaces as an HTTP 500 with an empty body — a
    /// blank error dialog on the device.
    /// </summary>
    private static (IReadOnlyList<StaminaRecoveryItemUse> Plan, int PreciousCoinCount)
        RequireMixedRecoveryRequest(JsonObject body)
    {
        // 7.4.0 sends items/recover_count_by_precious_coin. Keep the older
        // camelCase reconstruction for compatibility with existing callers, but
        // never let a conflicting pair choose one value silently.
        var itemInfoNode = ReadAliasedProperty(
            body,
            "items",
            "itemInfo",
            InvalidMixedRequest,
            out _);
        // A missing or null list is how a precious-coin-only recovery arrives when
        // the client never initialises the picker's backing List. Any other type is
        // malformed rather than an empty selection.
        var itemInfo = itemInfoNode switch
        {
            null => null,
            JsonArray array => array,
            _ => throw InvalidMixedRequest()
        };
        if (itemInfo is not null && itemInfo.Count > StaminaRecoveryPolicy.MaxPlanItemCount)
        {
            throw InvalidMixedRequest();
        }

        var plan = new List<StaminaRecoveryItemUse>(itemInfo?.Count ?? 0);
        foreach (var element in itemInfo ?? [])
        {
            if (element is not JsonObject entry)
            {
                throw InvalidMixedRequest();
            }

            // The picker emits one row per owned recovery item and zeroes the ones
            // the player did not spend, so a zero count is a placeholder rather
            // than a malformed request. Dropping the row keeps it out of the plan
            // Validate would reject.
            var itemCount = RequireNonNegativeInt(
                entry,
                "item_num",
                InvalidMixedRequest);
            if (itemCount == 0)
            {
                continue;
            }

            if (itemCount > StaminaRecoveryPolicy.MaxItemCount)
            {
                throw InvalidMixedRequest();
            }

            plan.Add(new StaminaRecoveryItemUse(
                RequirePositiveInt(entry, "item_id", InvalidMixedRequest),
                itemCount));
        }

        // Zero is legitimate here — it is how the client sends an items-only
        // recovery through this route — and so is omitting the property outright.
        var preciousCoinNode = ReadAliasedProperty(
            body,
            "recover_count_by_precious_coin",
            "recoverCountByPreciousCoin",
            InvalidMixedRequest,
            out var hasPreciousCoinCount);
        var preciousCoinCount = !hasPreciousCoinCount || preciousCoinNode is null
            ? 0
            : TryReadInt(preciousCoinNode, out var parsedPreciousCoinCount) &&
                parsedPreciousCoinCount >= 0
                ? parsedPreciousCoinCount
                : throw InvalidMixedRequest();
        if (preciousCoinCount > StaminaRecoveryPolicy.MaxPreciousCoinCount)
        {
            throw InvalidMixedRequest();
        }

        // A request that spends nothing at all cannot be executed, but it is not
        // malformed either, so it gets a message of its own instead of the generic
        // shape error.
        if (plan.Count == 0 && preciousCoinCount == 0)
        {
            throw NothingSelected();
        }

        return (plan, preciousCoinCount);
    }

    private static int RequirePositiveInt(
        JsonObject body,
        string propertyName,
        Func<ProtocolException> onInvalid) =>
        TryReadInt(body[propertyName], out var integer) && integer > 0
            ? integer
            : throw onInvalid();

    /// <summary>
    /// Reads a required protocol integer that may be zero but not negative.
    /// </summary>
    private static int RequireNonNegativeInt(
        JsonObject body,
        string propertyName,
        Func<ProtocolException> onInvalid)
    {
        var node = body[propertyName];
        return TryReadInt(node, out var integer) && integer >= 0
            ? integer
            : throw onInvalid();
    }

    private static JsonNode? ReadAliasedProperty(
        JsonObject body,
        string nativeName,
        string legacyName,
        Func<ProtocolException> onInvalid,
        out bool isPresent)
    {
        var hasNative = body.TryGetPropertyValue(nativeName, out var nativeValue);
        var hasLegacy = body.TryGetPropertyValue(legacyName, out var legacyValue);
        if (hasNative && hasLegacy && !JsonNode.DeepEquals(nativeValue, legacyValue))
        {
            throw onInvalid();
        }

        isPresent = hasNative || hasLegacy;
        return hasNative ? nativeValue : legacyValue;
    }

    /// <summary>
    /// Reads a protocol integer the client may send either as a JSON number or as
    /// a decimal string. WebApiHelper is not consistent about which form it uses
    /// across windows, so both are accepted the same way PresentboxFlowService
    /// accepts them.
    /// </summary>
    private static bool TryReadInt(JsonNode? node, out int value)
    {
        value = 0;
        if (node is not JsonValue jsonValue)
        {
            return false;
        }

        if (jsonValue.TryGetValue<int>(out value))
        {
            return true;
        }

        return jsonValue.TryGetValue<string>(out var text) &&
            int.TryParse(
                text,
                NumberStyles.Integer,
                CultureInfo.InvariantCulture,
                out value);
    }

    private static JsonObject ParseStoredResponse(string? responseJson)
    {
        if (string.IsNullOrWhiteSpace(responseJson) ||
            JsonNode.Parse(responseJson) is not JsonObject response)
        {
            throw new InvalidOperationException(
                "The stamina recovery response snapshot is invalid.");
        }

        // Recovery changes stamina and inventory, never the roster. Older receipts
        // included units without their persisted skills and cleared the native cache.
        (response["updated_user_data"] as JsonObject)?.Remove("user_units");
        return response;
    }

    private async Task<PlayerRecord> RequireAuthorizedSessionAsync(
        ProtocolRequest request,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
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
        return player ?? throw new ProtocolException(
            "unauthorized",
            "体力恢复登录会话已失效。");
    }

    private static ProtocolException Failure(string? errorCode) =>
        errorCode switch
        {
            StaminaRecoveryPolicy.ItemNotOwnedErrorCode => new ProtocolException(
                StaminaRecoveryPolicy.ItemNotOwnedErrorCode,
                "没有足够的体力恢复道具。"),
            StaminaRecoveryPolicy.StaminaFullErrorCode => new ProtocolException(
                StaminaRecoveryPolicy.StaminaFullErrorCode,
                "体力已满。"),
            StaminaRecoveryPolicy.UnsupportedErrorCode => new ProtocolException(
                StaminaRecoveryPolicy.UnsupportedErrorCode,
                "该体力恢复道具尚不支持。"),
            StaminaRecoveryPolicy.PreciousCoinShortageErrorCode => new ProtocolException(
                StaminaRecoveryPolicy.PreciousCoinShortageErrorCode,
                "宝珠不足。"),
            _ => throw new InvalidOperationException(
                "The stamina recovery store returned an invalid failure code.")
        };

    private static ProtocolException InvalidRequest() =>
        new(
            "invalid_stamina_recovery_item_body",
            "体力恢复请求必须包含正整数 itemId 和 itemNum。");

    private static ProtocolException InvalidMixedRequest() =>
        new(
            "invalid_stamina_recovery_body",
            "体力恢复请求的 itemInfo 列表或 recoverCountByPreciousCoin 数值无效。");

    private static ProtocolException NothingSelected() =>
        new(
            StaminaRecoveryPolicy.NothingSelectedErrorCode,
            "请先选择要使用的体力恢复道具或宝珠数量。");
}
