using System.Text.Json.Nodes;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;

namespace LostFlag.Server.Application;

internal sealed class ExpeditionDeckFlowService(PostgresExpeditionDeckStore store)
{
    public async Task<FlowResponse> SaveAsync(ProtocolRequest request, CancellationToken ct)
    {
        if (!request.IsEncrypted || request.Player is not { IsCreated: true } player)
            throw new ProtocolException("unauthorized", "请先登录后保存远征编队。");
        if (request.Body.Any(p => p.Key is not ("decks" or "user_id" or "uuid")))
            throw new ProtocolException("invalid_expedition_deck", "远征编队请求格式不正确。");
        var decks = ExpeditionDeckPolicy.Parse(request.Body["decks"]);
        var response = await store.SaveAsync(
            new(player.UserId, request.Header.AccessToken, request.Header.SessionId, player.DeviceUuid),
            decks, request.OperationId,
            rows => new JsonObject { ["user_expedition_decks"] = DeckFlowService.BuildUserDecks(rows) }.ToJsonString(), ct);
        return new FlowResponse(JsonNode.Parse(response)!.AsObject(), player);
    }
}
