using System.Globalization;
using System.Text.Json.Nodes;
using LostFlag.Server.Configuration;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Microsoft.Extensions.Options;

namespace LostFlag.Server.Application;

/// <summary>
/// Serves the evidence-bounded player-profile read model.
/// </summary>
public sealed class ProfileFlowService(
    IPlayerStore playerStore,
    IOptions<LostFlagOptions> options,
    IServiceProvider? services = null,
    IHttpContextAccessor? httpContextAccessor = null)
{
    public async Task<FlowResponse> GetAsync(
        ProtocolRequest request,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (!request.IsEncrypted || request.Player is null ||
            string.IsNullOrWhiteSpace(request.Header.SessionId))
        {
            throw new ProtocolException(
                "unauthorized",
                "登录状态已失效，请重新登录。");
        }

        // ProtocolCodec can be relaxed for diagnostics. A profile is private
        // player data, so independently revalidate the exact current token and
        // session before validating or disclosing a requested target.
        var authorizedPlayer = await playerStore.GetAuthorizedAsync(
            request.Player.UserId,
            request.Header.AccessToken,
            request.Header.SessionId,
            requireSessionId: true,
            cancellationToken);
        if (authorizedPlayer is null)
        {
            throw new ProtocolException(
                "unauthorized",
                "登录状态已失效，请重新登录。");
        }

        FriendFlowService.ValidateBody(
            request.Body, authorizedPlayer, ["request_user_id"], "invalid_profile_body");
        var requestedUserId = RequireRequestedUserId(request.Body);

        var profilePlayer = authorizedPlayer;
        if (requestedUserId != authorizedPlayer.UserId)
        {
            var friendSocialStore = services?.GetService(typeof(IFriendSocialStore))
                as IFriendSocialStore;
            if (friendSocialStore is null)
            {
                throw ProfileUnavailable();
            }

            var target = await playerStore.GetByUserIdAsync(
                requestedUserId,
                cancellationToken);
            if (target is null || !target.IsCreated ||
                !await friendSocialStore.CanReadProfileAsync(
                    new FriendSession(
                        authorizedPlayer.UserId,
                        request.Header.AccessToken,
                        request.Header.SessionId,
                        authorizedPlayer.DeviceUuid),
                    requestedUserId,
                    cancellationToken))
            {
                throw ProfileUnavailable();
            }

            profilePlayer = target;
        }

        var body = BuildBody(profilePlayer);
        if (services?.GetService(typeof(MercenaryDirectoryFlowService)) is MercenaryDirectoryFlowService directory)
        {
            var supports = await directory.ReadProfilesAsync(new FriendSession(authorizedPlayer.UserId,
                request.Header.AccessToken, request.Header.SessionId, authorizedPlayer.DeviceUuid),
                [profilePlayer.UserId], cancellationToken, request.ClientVersion);
            if (supports.TryGetValue(profilePlayer.UserId, out var rows)) body["mercenaries"] = rows;
        }
        return new FlowResponse(body, authorizedPlayer);
    }

    private JsonObject BuildBody(PlayerRecord player) =>
        new()
        {
            ["profile_user_status"] = new JsonObject
            {
                ["user_id"] = player.UserId.ToString(CultureInfo.InvariantCulture),
                ["rank"] = ResolveProjectedRank(player).ToString(
                    CultureInfo.InvariantCulture),
                ["user_name"] = player.UserName,
                ["user_comment"] = player.UserComment,
                ["favorite_unit_id"] = player.FavoriteUnitId.ToString(
                    CultureInfo.InvariantCulture),
                ["is_favorite_unit_promotion"] =
                    player.IsFavoriteUnitPromotion ? "1" : "0",
                ["total_medal_num"] = "0",
                ["conquest_playable_condition_id"] = "0"
            },
            ["is_view_promotion"] =
                ResolveFavoriteUnitViewPromotion(player) ? "1" : "0",
            ["friend_code"] = FriendCodeProjection.FromAlias(player.AliasId),
            ["unit_num"] = player.Units.Count.ToString(CultureInfo.InvariantCulture),
            ["mercenaries"] = new JsonArray(),
            ["profile"] = ProfileSettingProtocolProjection.Build(player,
                ProfileLayerPolicy.ReadViewerVersion(httpContextAccessor)),
            ["is_deleted"] = "0"
        };

    private int ResolveProjectedRank(PlayerRecord player) =>
        options.Value.CompatibilityPlayerRank == CompatibilityPlayerRankPolicy.DefaultRank
            ? player.UserRank
            : options.Value.CompatibilityPlayerRank;

    internal static bool ResolveFavoriteUnitViewPromotion(PlayerRecord player) =>
        player.Units.FirstOrDefault(
            unit => unit.UnitId == player.FavoriteUnitId)?.IsViewPromotion ?? false;

    private static int RequireRequestedUserId(JsonObject body)
    {
        if (body["request_user_id"] is not JsonValue value ||
            !TryGetInt32(value, out var requestedUserId) || requestedUserId <= 0)
        {
            throw new ProtocolException(
                "invalid_profile_body",
                "个人资料请求格式无效。");
        }

        return requestedUserId;
    }

    private static bool TryGetInt32(JsonValue value, out int result)
    {
        if (value.TryGetValue<int>(out result))
        {
            return true;
        }

        if (value.TryGetValue<long>(out var longResult) &&
            longResult is >= int.MinValue and <= int.MaxValue)
        {
            result = (int)longResult;
            return true;
        }

        return value.TryGetValue<string>(out var text) &&
               text is not null &&
               int.TryParse(
                   text,
                   NumberStyles.None,
                   CultureInfo.InvariantCulture,
                   out result);
    }

    private static ProtocolException ProfileUnavailable() =>
        new(
            "profile_unavailable",
            "该玩家资料不存在或暂不可查看。");

}
