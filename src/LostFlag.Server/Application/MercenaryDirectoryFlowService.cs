using System.Globalization;
using System.Text.Json.Nodes;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using LostFlag.Server.Configuration;
using Microsoft.Extensions.Options;

namespace LostFlag.Server.Application;

internal sealed class MercenaryDirectoryFlowService(
    IPlayerStore players, IMercenaryDirectoryStore directory, NativeUnitParameterCalculator parameters,
    UnitSkillLevelUpCatalog skills, EventCompatibilitySnapshotAccessor? compatibility = null,
    IOptions<MercenaryOptions>? options = null, TimeProvider? timeProvider = null,
    IOptions<GameplayPublicationOptions>? publication = null)
{
    public async Task<FlowResponse> ListAsync(ProtocolRequest request, CancellationToken cancellationToken)
    {
        if (!request.IsEncrypted)
            throw new ProtocolException("friend_requires_encryption", "好友操作需要加密的协议请求。");
        if (request.Player is null || string.IsNullOrWhiteSpace(request.Header.SessionId)) throw Unauthorized();
        var player = await players.GetAuthorizedAsync(request.Player.UserId, request.Header.AccessToken,
            request.Header.SessionId, requireSessionId: true, cancellationToken);
        if (player is not { IsCreated: true }) throw Unauthorized();
        ValidateBody(request.Body, player);
        var snapshot = await directory.ReadAsync(new(player.UserId, request.Header.AccessToken,
            request.Header.SessionId, player.DeviceUuid), cancellationToken);
        if (!snapshot.Authorized) throw Unauthorized();

        var friends = new JsonArray();
        foreach (var entry in snapshot.Entries)
        {
            var supports = BuildSupports(entry.Supports, request.ClientVersion);
            if (supports.Count == 0) continue;
            var user = FriendFlowService.BuildUser(entry.Owner);
            if (compatibility?.Current is { } current)
                FriendFlowService.ProjectLoginTime(user, (timeProvider ?? TimeProvider.System).GetUtcNow(), current.ServerTime);
            user["mercenaries"] = supports;
            friends.Add(user);
        }

        var now = (timeProvider ?? TimeProvider.System).GetUtcNow();
        var clientNow = compatibility?.Current?.ServerTime ?? now;
        var raidNow = publication?.Value.EnableRaidMonthlyCalendar == true ? now : clientNow;
        var ruinNow = publication?.Value is { EnforceWindow: true, EnableRuin: true }
            ? now : RuinExplorationClock.FromProtocol(clientNow);
        return new FlowResponse(new JsonObject
        {
            ["friend_datas"] = friends,
            ["user_mercenary_use_infos"] = new JsonArray(snapshot.UseCounts
                .Select(use => MercenaryRewardPolicy.ProjectUse(player.UserId, use,
                    now, RuinExplorationClock.FromProtocol(clientNow),
                    options?.Value.EnableDailyBorrowLimit ?? true, raidNow, ruinNow)).ToArray()),
            ["expedition_use_mercenaries"] = new JsonArray(snapshot.ExpeditionUses.Select(use => new JsonObject
            {
                ["user_id"] = use.OwnerUserId.ToString(CultureInfo.InvariantCulture),
                ["mercenary_id"] = use.MercenaryId.ToString(CultureInfo.InvariantCulture),
                ["auth_id"] = use.AuthId.ToString(CultureInfo.InvariantCulture)
            }).ToArray())
        }, player);
    }

    internal async Task<IReadOnlyDictionary<long, JsonArray>> ReadProfilesAsync(FriendSession session,
        IReadOnlyList<long> ownerIds, CancellationToken cancellationToken, int clientVersion = 0)
    {
        var snapshot = await directory.ReadOwnersAsync(session, ownerIds, cancellationToken);
        if (!snapshot.Authorized) throw Unauthorized();
        return snapshot.Entries.ToDictionary(entry => entry.Owner.UserId, entry => BuildSupports(entry.Supports, clientVersion));
    }

    private JsonArray BuildSupports(IReadOnlyList<MercenaryUnitSnapshot> rows, int clientVersion) => new(rows
        .Select(support =>
    {
        var info = MercenaryDirectoryStrengthProjection.BuildInfo(support, parameters, skills);
        return (JsonNode?)new JsonObject
        {
            ["user_id"] = support.OwnerUserId.ToString(CultureInfo.InvariantCulture),
            ["mercenary_id"] = support.MercenaryId.ToString(CultureInfo.InvariantCulture),
            ["auth_id"] = support.AuthId.ToString(CultureInfo.InvariantCulture),
            ["pos"] = "0", ["end_time"] = "",
            ["mercenary_info"] = info, ["original_mercenary_info"] = info.DeepClone()
        };
    }).ToArray());

    internal static void ValidateBody(JsonObject body, PlayerRecord player)
    {
        if (body.Any(entry => entry.Key is not ("user_id" or "uuid"))) throw InvalidBody();
        if (body.TryGetPropertyValue("user_id", out var userId) &&
            (!TryUserId(userId, out var id) || id != player.UserId)) throw InvalidBody();
        if (body.TryGetPropertyValue("uuid", out var uuid) &&
            (uuid is not JsonValue value || !value.TryGetValue<string>(out var text) || text != player.DeviceUuid))
            throw InvalidBody();
    }

    private static bool TryUserId(JsonNode? node, out long id)
    {
        id = 0;
        return node is JsonValue value && (value.TryGetValue(out id) ||
            (value.TryGetValue<string>(out var text) &&
                long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out id)));
    }

    private static ProtocolException InvalidBody() =>
        new("invalid_friend_mercenary_list_body", "支援列表请求格式不正确。");
    private static ProtocolException Unauthorized() => new("unauthorized", "登录状态已失效，请重新登录。");
}
