using System.Text.Json.Nodes;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;

namespace LostFlag.Server.Application;

// 0182 returns stored instances in place. Old take-out retries receive current
// inventory, never a stale movement receipt or a second equipment grant.
public sealed class WarehouseFlowService(
    IPlayerStore playerStore,
    IPlayerEquipmentReader equipmentReader,
    EquipmentProtocolProjection equipmentProjection)
{
    public async Task<FlowResponse> StockNumAsync(ProtocolRequest request, CancellationToken cancellationToken)
    {
        var player = await RequireAuthorizedSessionAsync(request, cancellationToken);
        return new FlowResponse(new JsonObject { ["stock_info"] = EmptyStockInfo() }, player);
    }

    public async Task<FlowResponse> ListAsync(ProtocolRequest request, CancellationToken cancellationToken)
    {
        var player = await RequireAuthorizedSessionAsync(request, cancellationToken);
        RequireWarehouse(request.Body);
        return new FlowResponse(new JsonObject { ["user_equipment_warehouses"] = new JsonArray() }, player);
    }

    public async Task<FlowResponse> StockAsync(ProtocolRequest request, CancellationToken cancellationToken)
    {
        _ = await RequireAuthorizedSessionAsync(request, cancellationToken);
        throw new ProtocolException("warehouse_retired", "镜子仓库已取消，原仓库镜子已返回背包，不能再存入。");
    }

    public async Task<FlowResponse> TakeOutAsync(ProtocolRequest request, CancellationToken cancellationToken)
    {
        var player = await RequireAuthorizedSessionAsync(request, cancellationToken);
        RequireWarehouse(request.Body);
        var equipments = await equipmentReader.GetEquipmentsAsync(player.UserId, cancellationToken);
        return new FlowResponse(new JsonObject
        {
            ["stock_info"] = EmptyStockInfo(),
            ["user_equipment_warehouses"] = new JsonArray(),
            ["user_equipments"] = equipmentProjection.Build(equipments)
        }, player);
    }

    private static JsonArray EmptyStockInfo() => new(new JsonObject
    {
        ["warehouse_id"] = "1", ["count"] = "0"
    });

    private static void RequireWarehouse(JsonObject body)
    {
        if (body["warehouse_id"] is not JsonValue value || !value.TryGetValue<int>(out var id))
            throw new ProtocolException("invalid_warehouse_id", "warehouse_id 必须是整数。");
        if (id != PlayerEquipmentWarehousePolicy.DefaultWarehouseId)
            throw new ProtocolException("warehouse_not_available", "仓库不存在。");
    }

    private async Task<PlayerRecord> RequireAuthorizedSessionAsync(ProtocolRequest request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (request.Player is null || string.IsNullOrWhiteSpace(request.Header.SessionId))
            throw new ProtocolException("unauthorized", "需要有效的登录会话。");
        return await playerStore.GetAuthorizedAsync(request.Player.UserId, request.Header.AccessToken,
            request.Header.SessionId, requireSessionId: true, cancellationToken)
            ?? throw new ProtocolException("unauthorized", "仓库请求的登录会话无效。");
    }
}
