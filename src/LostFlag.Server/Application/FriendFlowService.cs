using System.Globalization;
using System.Text.Json.Nodes;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;

namespace LostFlag.Server.Application;

/// <summary>
/// Translates the native friend protocol into the durable social-store boundary.
/// </summary>
internal sealed class FriendFlowService(
    IPlayerStore playerStore,
    IFriendSocialStore socialStore,
    TimeProvider timeProvider,
    IServiceProvider? services = null)
{
    private const string ApplyRoute = "friend/friend_apply";
    private const string ApprovalRoute = "friend/friend_approval";
    private const string ReleaseRoute = "friend/friend_release";
    private const string BlacklistRoute = "friend/friend_blacklist";

    public async Task<FlowResponse> ListAsync(
        ProtocolRequest request,
        CancellationToken cancellationToken)
    {
        var player = await RequireAuthorizedSessionAsync(request, cancellationToken);
        ValidateBody(request.Body, player, [], "invalid_friend_list_body");
        var snapshot = await socialStore.ReadListAsync(CreateSession(request, player), cancellationToken);
        return await WithMercenariesAsync(BuildListResponse(snapshot ?? throw Unauthorized()), request, player, cancellationToken);
    }

    public async Task<FlowResponse> SearchAsync(
        ProtocolRequest request,
        CancellationToken cancellationToken)
    {
        var player = await RequireAuthorizedSessionAsync(request, cancellationToken);
        ValidateBody(request.Body, player, ["friend_code"], "invalid_friend_search_body");
        var friendCode = RequireNonEmptyString(request.Body, "friend_code", "invalid_friend_search_body");
        var result = await socialStore.FindAsync(CreateSession(request, player), friendCode, cancellationToken);
        EnsureAuthorized(result);
        return await WithMercenariesAsync(
            new JsonObject { ["friend_data"] = result.Users.FirstOrDefault() is { } user ? BuildUser(user) : null },
            request, player, cancellationToken);
    }

    public async Task<FlowResponse> RecommendedAsync(
        ProtocolRequest request,
        CancellationToken cancellationToken)
    {
        var player = await RequireAuthorizedSessionAsync(request, cancellationToken);
        ValidateBody(request.Body, player, [], "invalid_friend_recommended_list_body");
        var result = await socialStore.FindAsync(CreateSession(request, player), null, cancellationToken);
        EnsureAuthorized(result);
        return await WithMercenariesAsync(
            new JsonObject { ["friend_recommended_list"] = BuildUsers(result.Users) },
            request, player, cancellationToken);
    }

    public async Task<FlowResponse> ApplyAsync(
        ProtocolRequest request,
        CancellationToken cancellationToken)
    {
        var player = await RequireAuthorizedSessionAsync(request, cancellationToken);
        const string errorCode = "invalid_friend_apply_body";
        ValidateBody(request.Body, player, ["friend_user_id", "request_type"], errorCode);
        var targetUserId = RequireOtherUserId(request.Body, "friend_user_id", player, errorCode);
        var requestType = RequireBoundedInt(request.Body, "request_type", 0, 4, errorCode);
        var operation = requestType == 0
            ? FriendRelationshipOperation.Cancel
            : FriendRelationshipOperation.Apply;

        return await MutateAsync(
            request,
            player,
            targetUserId,
            operation,
            requestType,
            ApplyRoute,
            new JsonObject { ["friend_user_id"] = targetUserId, ["request_type"] = requestType },
            includesOverLimitStatus: true,
            cancellationToken);
    }

    public async Task<FlowResponse> ApprovalAsync(
        ProtocolRequest request,
        CancellationToken cancellationToken)
    {
        var player = await RequireAuthorizedSessionAsync(request, cancellationToken);
        const string errorCode = "invalid_friend_approval_body";
        ValidateBody(request.Body, player, ["friend_user_id", "is_approval"], errorCode);
        var targetUserId = RequireOtherUserId(request.Body, "friend_user_id", player, errorCode);
        var isApproval = RequireBoundedInt(request.Body, "is_approval", 0, 1, errorCode);

        return await MutateAsync(
            request,
            player,
            targetUserId,
            isApproval == 1 ? FriendRelationshipOperation.Approve : FriendRelationshipOperation.Reject,
            requestType: 0,
            ApprovalRoute,
            new JsonObject { ["friend_user_id"] = targetUserId, ["is_approval"] = isApproval },
            includesOverLimitStatus: false,
            cancellationToken);
    }

    public async Task<FlowResponse> ReleaseAsync(
        ProtocolRequest request,
        CancellationToken cancellationToken)
    {
        var player = await RequireAuthorizedSessionAsync(request, cancellationToken);
        const string errorCode = "invalid_friend_release_body";
        ValidateBody(request.Body, player, ["friend_user_id"], errorCode);
        var targetUserId = RequireOtherUserId(request.Body, "friend_user_id", player, errorCode);

        return await MutateAsync(
            request,
            player,
            targetUserId,
            FriendRelationshipOperation.Release,
            requestType: 0,
            ReleaseRoute,
            new JsonObject { ["friend_user_id"] = targetUserId },
            includesOverLimitStatus: false,
            cancellationToken);
    }

    public async Task<FlowResponse> BlacklistAsync(
        ProtocolRequest request,
        CancellationToken cancellationToken)
    {
        var player = await RequireAuthorizedSessionAsync(request, cancellationToken);
        const string errorCode = "invalid_friend_blacklist_body";
        ValidateBody(request.Body, player, ["friend_user_id"], errorCode);
        var targetUserId = RequireOtherUserId(request.Body, "friend_user_id", player, errorCode);

        return await MutateAsync(
            request,
            player,
            targetUserId,
            FriendRelationshipOperation.ToggleOwnBlock,
            requestType: 0,
            BlacklistRoute,
            new JsonObject { ["friend_user_id"] = targetUserId },
            includesOverLimitStatus: false,
            cancellationToken);
    }

    public async Task<FlowResponse> ConfigureAsync(
        ProtocolRequest request,
        CancellationToken cancellationToken)
    {
        var player = await RequireAuthorizedSessionAsync(request, cancellationToken);
        const string errorCode = "invalid_friend_config_body";
        ValidateBody(request.Body, player, ["profile_settings", "friend_request_settings"], errorCode);
        var profileSettings = RequireBoundedInt(request.Body, "profile_settings", 0, 1, errorCode);
        var requestSettings = RequireBoundedInt(request.Body, "friend_request_settings", 0, 2, errorCode);
        var fingerprint = JsonSemanticFingerprint.Compute(
            new JsonObject
            {
                ["profile_settings"] = profileSettings,
                ["friend_request_settings"] = requestSettings
            });
        var result = await socialStore.ConfigureAsync(
            new FriendSettingsCommand(
                CreateSession(request, player),
                profileSettings,
                requestSettings,
                ResolveOperationId(request.OperationId),
                fingerprint,
                timeProvider.GetUtcNow()),
            user => new JsonObject { ["user_public_information"] = BuildUser(user) }.ToJsonString(),
            cancellationToken);

        return result.Status switch
        {
            FriendSocialStatus.Completed or FriendSocialStatus.Replayed =>
                await WithMercenariesAsync(ParseStoredResponse(result.ResponseJson), request, player, cancellationToken),
            _ => throw Failure(result.Status)
        };
    }

    internal static void ValidateBody(
        JsonObject body,
        PlayerRecord authorizedPlayer,
        string[] domainKeys,
        string errorCode)
    {
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(authorizedPlayer);
        ArgumentNullException.ThrowIfNull(domainKeys);

        if (body.Any(property =>
                property.Key is not "uuid" and not "user_id" &&
                !domainKeys.Contains(property.Key, StringComparer.Ordinal)))
        {
            throw InvalidBody(errorCode);
        }

        var hasUuid = body.TryGetPropertyValue("uuid", out var uuidNode);
        var hasUserId = body.TryGetPropertyValue("user_id", out var userIdNode);
        if (hasUserId && !hasUuid)
        {
            throw InvalidBody(errorCode);
        }

        if (hasUuid &&
            (uuidNode is not JsonValue uuidValue ||
             !uuidValue.TryGetValue<string>(out var uuid) ||
             string.IsNullOrWhiteSpace(uuid) ||
             !string.Equals(uuid, authorizedPlayer.DeviceUuid, StringComparison.Ordinal)))
        {
            throw InvalidBody(errorCode);
        }

        if (hasUserId &&
            (userIdNode is not JsonValue userIdValue ||
             !TryReadPositiveInt32(userIdValue, out var userId) ||
             userId != authorizedPlayer.UserId))
        {
            throw InvalidBody(errorCode);
        }
    }

    private async Task<FlowResponse> MutateAsync(
        ProtocolRequest request,
        PlayerRecord player,
        long targetUserId,
        FriendRelationshipOperation operation,
        int requestType,
        string route,
        JsonObject fingerprintBody,
        bool includesOverLimitStatus,
        CancellationToken cancellationToken)
    {
        var result = await socialStore.MutateAsync(
            new FriendMutationCommand(
                CreateSession(request, player),
                targetUserId,
                operation,
                requestType,
                route,
                ResolveOperationId(request.OperationId),
                JsonSemanticFingerprint.Compute(fingerprintBody),
                timeProvider.GetUtcNow()),
            snapshot => BuildMutationResponse(snapshot, includesOverLimitStatus).ToJsonString(),
            cancellationToken);

        return result.Status switch
        {
            FriendSocialStatus.Completed or FriendSocialStatus.Replayed =>
                await WithMercenariesAsync(ParseStoredResponse(result.ResponseJson), request, player, cancellationToken),
            _ => throw Failure(result.Status)
        };
    }

    private async Task<PlayerRecord> RequireAuthorizedSessionAsync(
        ProtocolRequest request,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!request.IsEncrypted)
        {
            throw new ProtocolException("friend_requires_encryption", "好友操作需要加密的协议请求。");
        }

        if (request.Player is null || string.IsNullOrWhiteSpace(request.Header.SessionId))
        {
            throw Unauthorized();
        }

        var player = await playerStore.GetAuthorizedAsync(
            request.Player.UserId,
            request.Header.AccessToken,
            request.Header.SessionId,
            requireSessionId: true,
            cancellationToken);
        return player is { IsCreated: true } ? player : throw Unauthorized();
    }

    private static FriendSession CreateSession(ProtocolRequest request, PlayerRecord player) =>
        new(player.UserId, request.Header.AccessToken, request.Header.SessionId, player.DeviceUuid);

    private async Task<FlowResponse> WithMercenariesAsync(JsonObject body, ProtocolRequest request,
        PlayerRecord player, CancellationToken cancellationToken)
    {
        var users = new List<JsonObject>();
        foreach (var key in new[] { "friend", "request", "requested", "blacklist", "friend_recommended_list" })
            if (body[key] is JsonArray rows) users.AddRange(rows.OfType<JsonObject>());
        foreach (var key in new[] { "friend_data", "user_public_information" })
            if (body[key] is JsonObject user) users.Add(user);
        if (services?.GetService(typeof(CompatibilityClock)) is CompatibilityClock clock)
        {
            var realNow = timeProvider.GetUtcNow();
            foreach (var user in users) ProjectLoginTime(user, realNow, clock.Now);
        }
        if (services?.GetService(typeof(MercenaryDirectoryFlowService)) is MercenaryDirectoryFlowService directory)
        {
            if (users.Count > 0)
            {
                var ids = users.Select(user => long.Parse(user["user_id"]!.ToString(), CultureInfo.InvariantCulture)).Distinct().ToArray();
                var supports = await directory.ReadProfilesAsync(CreateSession(request, player), ids, cancellationToken, request.ClientVersion);
                foreach (var user in users)
                    user["mercenaries"] = supports.TryGetValue(long.Parse(user["user_id"]!.ToString(), CultureInfo.InvariantCulture), out var rows)
                        ? BuildDisplayMercenaries(rows) : new JsonArray();
            }
        }
        return new FlowResponse(body, player);
    }

    internal static void ProjectLoginTime(JsonObject user, DateTimeOffset realNow, DateTimeOffset serverNow)
    {
        // The native formatter subtracts the historical response-header clock,
        // not wall time. Preserve elapsed age while keeping its calendar format.
        var value = user["last_login_time"]?.ToString();
        if (string.IsNullOrEmpty(value) || value == "0")
        {
            user["last_login_time"] = "";
            user["last_login_desc_order_id"] = "0";
            return;
        }
        if (!ProtocolTime.TryParse(value, out var login))
        {
            // Also repair receipts written by the withdrawn Unix-display build.
            if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds) || seconds < 1) return;
            login = DateTimeOffset.FromUnixTimeSeconds(seconds);
        }
        user["last_login_time"] = ProtocolTime.Format(serverNow - (realNow - login));
        user["last_login_desc_order_id"] = login.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
    }

    internal static JsonArray BuildDisplayMercenaries(JsonArray supports)
    {
        var display = (JsonArray)supports.DeepClone();
        foreach (var support in display.OfType<JsonObject>())
        foreach (var key in new[] { "mercenary_info", "original_mercenary_info" })
        {
            if (support[key]?["equipments"] is not JsonArray equipments) continue;
            // FriendSoldierPanel finds mirrors by slot. Omit zero-ID placeholder
            // rows so missing mirrors take the native absent-slot path.
            // Guest battle initialization instead consumes array positions, so
            // remove placeholders only from this friend-page display copy.
            for (var index = equipments.Count - 1; index >= 0; index--)
                if (equipments[index]?["equipment_id"]?.ToString() == "0")
                    equipments.RemoveAt(index);
        }
        return display;
    }

    private static string ResolveOperationId(string? operationId) =>
        operationId ?? $"friend:{Guid.NewGuid():N}";

    private static JsonObject BuildMutationResponse(
        FriendListSnapshot snapshot,
        bool includesOverLimitStatus)
    {
        var response = BuildListResponse(snapshot);
        if (includesOverLimitStatus)
        {
            response["over_limit_status"] = "0";
        }

        response["is_deleted_friend"] = "0";
        return response;
    }

    private static JsonObject BuildListResponse(FriendListSnapshot snapshot) =>
        new()
        {
            ["friend"] = BuildUsers(snapshot.Friends),
            ["request"] = BuildUsers(snapshot.Outgoing),
            ["requested"] = BuildUsers(snapshot.Incoming),
            ["blacklist"] = BuildUsers(snapshot.Blacklist)
        };

    private static JsonArray BuildUsers(IReadOnlyList<FriendPublicUser> users) =>
        new(users.Select(BuildUser).ToArray());

    internal static JsonObject BuildUser(FriendPublicUser user)
    {
        var lastLoginProtocolTime = ProtocolTime.Format(user.LastLoginAt);
        return new JsonObject
        {
            ["user_id"] = user.UserId.ToString(CultureInfo.InvariantCulture),
            ["user_name"] = user.UserName,
            ["friend_code"] = FriendCodeProjection.FromAlias(user.FriendCode),
            ["user_rank"] = user.UserRank.ToString(CultureInfo.InvariantCulture),
            ["favorite_unit_id"] = user.FavoriteUnitId.ToString(CultureInfo.InvariantCulture),
            ["is_view_promotion"] = user.IsViewPromotion ? "1" : "0",
            ["last_login_time"] = lastLoginProtocolTime,
            ["last_login_desc_order_id"] = (user.LastLoginAt?.ToUnixTimeSeconds() ?? 0).ToString(CultureInfo.InvariantCulture),
            ["friend_num"] = user.FriendCount.ToString(CultureInfo.InvariantCulture),
            ["friend_requested_num"] = user.IncomingRequestCount.ToString(CultureInfo.InvariantCulture),
            ["profile_settings"] = user.ProfileSettings.ToString(CultureInfo.InvariantCulture),
            ["friend_request_settings"] = user.FriendRequestSettings.ToString(CultureInfo.InvariantCulture),
            ["friend_status"] = user.FriendStatus.ToString(CultureInfo.InvariantCulture),
            ["is_deleted"] = "0",
            ["mercenaries"] = new JsonArray()
        };
    }

    private static void EnsureAuthorized(FriendDirectoryResult result)
    {
        if (!result.Authorized)
        {
            throw Unauthorized();
        }
    }

    private static long RequireOtherUserId(
        JsonObject body,
        string key,
        PlayerRecord player,
        string errorCode)
    {
        if (!TryReadPositiveInt64(body[key], out var value) || value == player.UserId)
        {
            throw InvalidBody(errorCode);
        }

        return value;
    }

    private static int RequireBoundedInt(
        JsonObject body,
        string key,
        int minimum,
        int maximum,
        string errorCode)
    {
        if (!TryReadPositiveOrZeroInt32(body[key], out var value) || value < minimum || value > maximum)
        {
            throw InvalidBody(errorCode);
        }

        return value;
    }

    private static string RequireNonEmptyString(JsonObject body, string key, string errorCode)
    {
        if (body[key] is not JsonValue value ||
            !value.TryGetValue<string>(out var text) ||
            string.IsNullOrWhiteSpace(text))
        {
            throw InvalidBody(errorCode);
        }

        return text;
    }

    private static bool TryReadPositiveInt32(JsonValue value, out int result) =>
        TryReadPositiveOrZeroInt32(value, out result) && result > 0;

    private static bool TryReadPositiveOrZeroInt32(JsonNode? node, out int result)
    {
        if (node is JsonValue value && TryReadIntegral(value, out var longValue) &&
            longValue is >= 0 and <= int.MaxValue)
        {
            result = (int)longValue;
            return true;
        }

        result = default;
        return false;
    }

    private static bool TryReadPositiveInt64(JsonNode? node, out long result)
    {
        if (node is JsonValue value && TryReadIntegral(value, out result) && result > 0)
        {
            return true;
        }

        result = default;
        return false;
    }

    private static bool TryReadIntegral(JsonValue value, out long result)
    {
        if (value.TryGetValue<int>(out var intValue))
        {
            result = intValue;
            return true;
        }

        if (value.TryGetValue<long>(out result))
        {
            return true;
        }

        if (value.TryGetValue<string>(out var text) &&
            long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out result))
        {
            return true;
        }

        result = default;
        return false;
    }

    private static JsonObject ParseStoredResponse(string? responseJson)
    {
        if (string.IsNullOrWhiteSpace(responseJson) ||
            JsonNode.Parse(responseJson) is not JsonObject response)
        {
            throw new InvalidOperationException("好友操作保存的响应快照无效。");
        }

        return response;
    }

    private static ProtocolException Failure(FriendSocialStatus status) =>
        status switch
        {
            FriendSocialStatus.Unauthorized => Unauthorized(),
            FriendSocialStatus.TargetNotFound => new("friend_target_unavailable", "该好友不存在或当前不可用。"),
            FriendSocialStatus.Conflict => new("friend_operation_conflict", "操作编号已用于不同的好友操作。"),
            FriendSocialStatus.Blocked => new("friend_relationship_blocked", "当前好友关系已被拉黑。"),
            FriendSocialStatus.IncomingRequestPending => new("friend_request_pending", "对方的好友申请尚未处理。"),
            FriendSocialStatus.NoIncomingRequest => new("friend_request_not_found", "没有可处理的好友申请。"),
            FriendSocialStatus.LimitExceeded => new("friend_limit_exceeded", "好友数量已达到上限。"),
            FriendSocialStatus.RequestDisabled => new("friend_request_disabled", "对方暂不接受此来源的好友申请。"),
            _ => throw new InvalidOperationException("The friend social store returned an unsupported status.")
        };

    private static ProtocolException Unauthorized() =>
        new("unauthorized", "登录会话已失效，请重新登录。");

    private static ProtocolException InvalidBody(string errorCode) =>
        new(errorCode, "好友请求正文无效。");
}
