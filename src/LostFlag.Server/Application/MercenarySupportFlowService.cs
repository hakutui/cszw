using System.Globalization;
using System.Text.Json.Nodes;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;

namespace LostFlag.Server.Application;

internal sealed class MercenarySupportFlowService(
    IPlayerStore playerStore, IMercenarySupportStore supportStore, TimeProvider timeProvider,
    IMercenaryRewardStore? rewardStore = null)
{
    public async Task<FlowResponse> ReceiveAsync(ProtocolRequest request, CancellationToken cancellationToken)
    {
        var player = await AuthorizeAsync(request, cancellationToken);
        ValidateBody(request.Body, player, saving: false, allowOperationId: true);
        var operationId = ReadOperationId(request);
        if (rewardStore is null)
            throw new ProtocolException("mercenary_unavailable", "当前服务未启用持久化支援报酬。");
        var result = await rewardStore.ReceiveAsync(Session(request, player), operationId, cancellationToken);
        if (result.Status is not (MercenarySupportStatus.Completed or MercenarySupportStatus.Replayed))
            throw Failure(result.Status);
        if (JsonNode.Parse(result.ResponseJson!) is not JsonObject response)
            throw new InvalidOperationException("支援报酬的响应快照无效。");
        return new FlowResponse(response, player);
    }

    public async Task<FlowResponse> ListAsync(ProtocolRequest request, CancellationToken cancellationToken)
    {
        var player = await AuthorizeAsync(request, cancellationToken);
        ValidateBody(request.Body, player, saving: false);
        var rows = await supportStore.ReadAsync(Session(request, player), cancellationToken);
        return new FlowResponse(BuildResponse(player.UserId, rows ?? throw Unauthorized(), saving: false), player);
    }

    public async Task<FlowResponse> SaveAsync(ProtocolRequest request, CancellationToken cancellationToken,
        Action<MercenarySupportSlotRejection>? onSlotRejection = null)
    {
        var player = await AuthorizeAsync(request, cancellationToken);
        ValidateBody(request.Body, player, saving: true, allowOperationId: true);
        var operationId = ReadOperationId(request);
        var selections = ParseSelections(request.Body["user_mercenaries"]);
        var result = await supportStore.SaveAsync(
            new MercenarySupportCommand(Session(request, player), selections,
                operationId ?? $"support:{Guid.NewGuid():N}",
                MercenarySupportPolicy.Fingerprint(selections), timeProvider.GetUtcNow()),
            rows => BuildResponse(player.UserId, rows, saving: true).ToJsonString(), cancellationToken);
        if (result.Status is not (MercenarySupportStatus.Completed or MercenarySupportStatus.Replayed))
        {
            if (result.Status == MercenarySupportStatus.EquipmentSlotLocked && result.SlotRejection is { } rejection)
                onSlotRejection?.Invoke(rejection);
            throw Failure(result.Status);
        }
        if (string.IsNullOrWhiteSpace(result.ResponseJson) || JsonNode.Parse(result.ResponseJson) is not JsonObject response)
            throw new InvalidOperationException("支援配置的响应快照无效。");
        return new FlowResponse(response, player);
    }

    private async Task<PlayerRecord> AuthorizeAsync(ProtocolRequest request, CancellationToken cancellationToken)
    {
        if (!request.IsEncrypted)
            throw new ProtocolException("mercenary_requires_encryption", "支援操作需要加密的协议请求。");
        if (request.Player is null || string.IsNullOrWhiteSpace(request.Header.SessionId)) throw Unauthorized();
        var player = await playerStore.GetAuthorizedAsync(request.Player.UserId, request.Header.AccessToken,
            request.Header.SessionId, requireSessionId: true, cancellationToken);
        return player is { IsCreated: true } ? player : throw Unauthorized();
    }

    private static FriendSession Session(ProtocolRequest request, PlayerRecord player) =>
        new(player.UserId, request.Header.AccessToken, request.Header.SessionId, player.DeviceUuid);

    private static string? ReadOperationId(ProtocolRequest request)
    {
        if (!request.Body.TryGetPropertyValue("request_id", out var node))
            return request.OperationId;
        if (node is not JsonValue value || !value.TryGetValue<string>(out var bodyId) ||
            !PlayerOperationIdPolicy.IsValid(bodyId))
            throw new ProtocolException("operation_id_invalid", "操作编号格式无效。");
        if (request.OperationId is not null &&
            !string.Equals(request.OperationId, bodyId, StringComparison.Ordinal))
            throw new ProtocolException("mercenary_operation_conflict", "请求中的操作编号不一致。");
        return bodyId;
    }

    private static void ValidateBody(JsonObject body, PlayerRecord player, bool saving, bool allowOperationId = false)
    {
        if (body.Any(property => property.Key is not ("user_id" or "uuid") &&
                                 !(saving && property.Key == "user_mercenaries") &&
                                 !(allowOperationId && property.Key == "request_id"))) throw InvalidBody();
        // Native callers may omit either common identity field independently.
        if (body.TryGetPropertyValue("user_id", out var userId) &&
            (!TryNumber(userId, out var id) || id != player.UserId)) throw InvalidBody();
        if (body.TryGetPropertyValue("uuid", out var uuid) &&
            (uuid is not JsonValue value || !value.TryGetValue<string>(out var text) ||
             !string.Equals(text, player.DeviceUuid, StringComparison.Ordinal))) throw InvalidBody();
    }

    internal static IReadOnlyList<MercenarySupportSelection> ParseSelections(JsonNode? node)
    {
        if (node is not JsonArray rows || rows.Count > MercenarySupportPolicy.SlotCount) throw InvalidBody();
        var selections = new List<MercenarySupportSelection>();
        foreach (var row in rows)
        {
            if (row is not JsonObject entry || !ExactKeys(entry, "mercenary_id", "unit_id", "equipments") ||
                !TryNumber(entry["mercenary_id"], out var slot) || slot is < 1 or > 3 ||
                entry["equipments"] is not JsonArray equipments || equipments.Count > 4) throw InvalidBody();
            var unitId = entry["unit_id"] is JsonValue unit && unit.TryGetValue<string>(out var raw) && raw == ""
                ? 0L : TryNumber(entry["unit_id"], out var parsed) ? parsed : -1;
            if (unitId is < 0 or > int.MaxValue) throw InvalidBody();
            var gear = new List<PlayerDeckEquipmentRecord>();
            foreach (var item in equipments)
            {
                if (item is not JsonObject equipment || !ExactKeys(equipment, "slot", "auth_id") ||
                    !TryNumber(equipment["slot"], out var gearSlot) || gearSlot is < 1 or > 4 ||
                    !TryNumber(equipment["auth_id"], out var authId) || authId is < 0 or > int.MaxValue)
                    throw InvalidBody();
                gear.Add(new PlayerDeckEquipmentRecord((int)gearSlot, (int)authId));
            }
            selections.Add(new MercenarySupportSelection((int)slot, (int)unitId, gear));
        }
        return MercenarySupportPolicy.TryNormalize(selections, out var normalized) ? normalized : throw InvalidBody();
    }

    private static bool ExactKeys(JsonObject value, params string[] keys) =>
        value.Count == keys.Length && keys.All(value.ContainsKey);

    private static bool TryNumber(JsonNode? node, out long number)
    {
        number = 0;
        if (node is not JsonValue value) return false;
        if (value.TryGetValue<int>(out var integer)) { number = integer; return true; }
        return value.TryGetValue<long>(out number) ||
               value.TryGetValue<string>(out var text) &&
               long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out number);
    }

    internal static JsonObject BuildResponse(long userId, IReadOnlyList<MercenarySupportRecord> rows, bool saving)
    {
        var response = new JsonObject
        {
            ["user_mercenaries"] = new JsonArray(rows.OrderBy(row => row.MercenaryId).Select(row =>
            {
                var value = new JsonObject
                {
                    ["user_id"] = userId.ToString(CultureInfo.InvariantCulture),
                    ["mercenary_id"] = row.MercenaryId.ToString(CultureInfo.InvariantCulture),
                    ["auth_id"] = row.AuthId.ToString(CultureInfo.InvariantCulture),
                    ["unit_id"] = row.UnitId.ToString(CultureInfo.InvariantCulture)
                };
                for (var slot = 1; slot <= 4; slot++)
                    value[$"equipment_auth_id_{slot}"] = (row.Equipments.SingleOrDefault(gear => gear.Slot == slot)?.AuthId ?? 0)
                        .ToString(CultureInfo.InvariantCulture);
                return value;
            }).ToArray())
        };
        // The PostgreSQL transaction replaces this with actual credited rewards when saving/receiving.
        if (saving) response["mercenary_rewards"] = new JsonArray();
        return response;
    }

    private static ProtocolException Failure(MercenarySupportStatus status) => status switch
    {
        MercenarySupportStatus.Unauthorized => Unauthorized(),
        MercenarySupportStatus.Conflict => new("mercenary_operation_conflict", "此操作编号已用于不同的支援配置。"),
        MercenarySupportStatus.UnitNotOwned => new("mercenary_unit_not_owned", "只能设置已拥有的角色作为支援。"),
        MercenarySupportStatus.EquipmentNotOwned => new("mercenary_equipment_not_owned", "所选支援装备不存在或已被消耗。"),
        MercenarySupportStatus.EquipmentInWarehouse => new("mercenary_equipment_in_warehouse", "请先从仓库取出支援装备。"),
        MercenarySupportStatus.EquipmentSlotLocked => new("mercenary_equipment_slot_locked", "角色尚未解锁所选装备槽位。"),
        MercenarySupportStatus.InvalidSelection => InvalidBody(),
        _ => throw new InvalidOperationException("Unexpected mercenary support status.")
    };

    private static ProtocolException InvalidBody() => new("invalid_mercenary_body", "支援配置无效，请检查角色、槽位和装备是否重复。");
    private static ProtocolException Unauthorized() => new("unauthorized", "登录会话已失效，请重新登录。");
}
