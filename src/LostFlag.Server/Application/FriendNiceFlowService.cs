using System.Globalization;
using System.Text.Json.Nodes;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;

namespace LostFlag.Server.Application;

/// <summary>
/// Translates the native nice protocol into the durable friend-nice store boundary.
/// </summary>
internal sealed class FriendNiceFlowService(
    IPlayerStore playerStore,
    IFriendNiceStore niceStore,
    TimeProvider timeProvider)
{
    public async Task<FlowResponse> SendAsync(
        ProtocolRequest request,
        CancellationToken cancellationToken)
    {
        var player = await RequireAuthorizedSessionAsync(request, cancellationToken);
        const string errorCode = "invalid_friend_nice_body";
        FriendFlowService.ValidateBody(request.Body, player, ["nice_user_id"], errorCode);
        var targetUserId = RequireOtherUserId(request.Body, "nice_user_id", player, errorCode);
        var result = await niceStore.SendNiceAsync(
            new FriendNiceCommand(
                CreateSession(request, player),
                targetUserId,
                ResolveOperationId(request.OperationId),
                JsonSemanticFingerprint.Compute(new JsonObject { ["nice_user_id"] = targetUserId }),
                timeProvider.GetUtcNow()),
            sentUserIds => BuildSendResponse(sentUserIds).ToJsonString(),
            cancellationToken);

        return result.Status switch
        {
            FriendSocialStatus.Completed or FriendSocialStatus.Replayed =>
                new FlowResponse(ParseStoredResponse(result.ResponseJson), player),
            _ => throw Failure(result.Status)
        };
    }

    public async Task<FlowResponse> HistoryAsync(
        ProtocolRequest request,
        CancellationToken cancellationToken)
    {
        var player = await RequireAuthorizedSessionAsync(request, cancellationToken);
        FriendFlowService.ValidateBody(
            request.Body,
            player,
            [],
            "invalid_friend_nice_history_body");
        var snapshot = await niceStore.ReadNiceHistoryAsync(CreateSession(request, player), cancellationToken);
        return new FlowResponse(BuildHistoryResponse(snapshot ?? throw Unauthorized()), player);
    }

    internal static JsonArray BuildSentUserIds(IReadOnlyList<long> sentUserIds)
    {
        ArgumentNullException.ThrowIfNull(sentUserIds);
        return new JsonArray(
            sentUserIds.OrderBy(userId => userId)
                .Select(userId => (JsonNode?)userId.ToString(CultureInfo.InvariantCulture))
                .ToArray());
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

    private static long RequireOtherUserId(
        JsonObject body,
        string key,
        PlayerRecord player,
        string errorCode)
    {
        if (body[key] is not JsonValue value ||
            !TryReadPositiveInt32(value, out var targetUserId) ||
            targetUserId == player.UserId)
        {
            throw InvalidBody(errorCode);
        }

        return targetUserId;
    }

    private static bool TryReadPositiveInt32(JsonValue value, out int result)
    {
        if (value.TryGetValue<int>(out result))
        {
            return result > 0;
        }

        if (value.TryGetValue<string>(out var text) &&
            int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out result))
        {
            return result > 0;
        }

        result = default;
        return false;
    }

    private static JsonObject BuildSendResponse(IReadOnlyList<long> sentUserIds) =>
        new()
        {
            ["sent_user_ids"] = BuildSentUserIds(sentUserIds),
            ["is_deleted_friend"] = "0"
        };

    private static JsonObject BuildHistoryResponse(FriendNiceHistorySnapshot snapshot) =>
        new()
        {
            ["nice_num"] = snapshot.ReceivedCount.ToString(CultureInfo.InvariantCulture),
            ["user_nice_history_list"] = new JsonArray(snapshot.Entries.Select(BuildHistoryEntry).ToArray()),
            ["user_friend_info"] = new JsonObject
            {
                ["friend_num"] = snapshot.FriendCount.ToString(CultureInfo.InvariantCulture),
                ["friend_request_num"] = snapshot.IncomingRequestCount.ToString(CultureInfo.InvariantCulture)
            }
        };

    private static JsonObject BuildHistoryEntry(FriendNiceHistoryEntry entry)
    {
        var sender = entry.Sender;
        return new JsonObject
        {
            ["sent_user_id"] = sender.UserId.ToString(CultureInfo.InvariantCulture),
            ["received_date"] = ProtocolTime.Format(entry.ReceivedAtUtc),
            ["user_name"] = sender.UserName,
            ["user_rank"] = sender.UserRank.ToString(CultureInfo.InvariantCulture),
            ["favorite_unit_id"] = sender.FavoriteUnitId.ToString(CultureInfo.InvariantCulture),
            ["is_view_promotion"] = sender.IsViewPromotion ? "1" : "0",
            ["friend_status"] = sender.FriendStatus.ToString(CultureInfo.InvariantCulture),
            ["friend_num"] = sender.FriendCount.ToString(CultureInfo.InvariantCulture),
            ["friend_requested_num"] = sender.IncomingRequestCount.ToString(CultureInfo.InvariantCulture),
            ["profile_settings"] = sender.ProfileSettings.ToString(CultureInfo.InvariantCulture),
            ["friend_request_settings"] = sender.FriendRequestSettings.ToString(CultureInfo.InvariantCulture),
            ["is_deleted"] = "0"
        };
    }

    private static string ResolveOperationId(string? operationId) =>
        operationId ?? $"friend:{Guid.NewGuid():N}";

    private static JsonObject ParseStoredResponse(string? responseJson)
    {
        if (string.IsNullOrWhiteSpace(responseJson) ||
            JsonNode.Parse(responseJson) is not JsonObject response)
        {
            throw new InvalidOperationException("好友点赞操作保存的响应快照无效。");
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
            FriendSocialStatus.LimitExceeded => new("friend_limit_exceeded", "今日可点赞人数已达到上限。"),
            _ => throw new InvalidOperationException("The friend nice store returned an unsupported status.")
        };

    private static ProtocolException Unauthorized() =>
        new("unauthorized", "登录会话已失效，请重新登录。");

    private static ProtocolException InvalidBody(string errorCode) =>
        new(errorCode, "好友请求正文无效。");
}
