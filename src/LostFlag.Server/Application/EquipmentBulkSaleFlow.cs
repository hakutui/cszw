using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using System.Text.Json.Nodes;

namespace LostFlag.Server.Application;

public sealed partial class EquipmentFlowService
{
    public Task<FlowResponse> BulkSalePreviewAsync(ProtocolRequest request, CancellationToken ct) =>
        BulkSaleAsync(request, true, ct);
    public Task<FlowResponse> BulkSellAsync(ProtocolRequest request, CancellationToken ct) =>
        BulkSaleAsync(request, false, ct);

    private async Task<FlowResponse> BulkSaleAsync(ProtocolRequest request, bool preview, CancellationToken ct)
    {
        var player = request.Player is not null && !string.IsNullOrWhiteSpace(request.Header.SessionId)
            ? request.Player : throw new ProtocolException("unauthorized", "需要有效的登录会话。");
        var key = preview ? "rarities" : "preview_token";
        if (ProtocolBodyGuard.DomainKeyCount(request.Body) != 1 ||
            ProtocolBodyGuard.HasUnexpectedKey(request.Body, field => field == key))
            throw new ProtocolException("equipment_bulk_sale_invalid", "一键出售请求无效。");
        if (RequireLong(request.Body, "user_id") != player.UserId)
            throw new ProtocolException("equipment_user_mismatch", "不能处理其他玩家的装备。");
        if (saleStore is not IPlayerEquipmentBulkSaleStore bulkStore)
            throw new ProtocolException("equipment_bulk_sale_unavailable", "一键出售暂不可用。");
        var stamina = staminaReader is null ? null : await staminaReader.GetStaminaAsync(player.UserId, ct);
        var command = new PlayerEquipmentBulkSaleCommand(player.UserId, request.Header.AccessToken,
            request.Header.SessionId, player.DeviceUuid, timeProvider.GetUtcNow(), catalog.FindEconomyItem,
            settlement => BuildSaleResponse(settlement, player, stamina).ToJsonString(), request.OperationId);
        string response;
        if (preview)
        {
            var rarities = RequireIntArray(request.Body, key).ToArray();
            if (!EquipmentBulkSalePolicy.ValidRarities(rarities))
                throw new ProtocolException("equipment_bulk_sale_invalid", "请选择铜、银、金镜稀有度。");
            response = await bulkStore.PreviewBulkSaleAsync(command, rarities.Order().ToArray(), ct);
        }
        else
        {
            if (request.Body[key] is not JsonValue value || !value.TryGetValue<string>(out var token) ||
                token.Length != 32 || !Guid.TryParseExact(token, "N", out _))
                throw new ProtocolException("equipment_bulk_sale_invalid", "出售预览凭据无效。");
            response = await bulkStore.SellBulkAsync(command, token, ct);
        }
        return new FlowResponse(JsonNode.Parse(response)!.AsObject(), player);
    }
}
