using System.Text.Json.Nodes;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;

namespace LostFlag.Server.Application;

internal sealed class SpecializedDeckFlowService(PostgresSpecializedDeckStore store)
{
    public Task<FlowResponse> SaveRaidAsync(ProtocolRequest request, CancellationToken ct) =>
        SaveAsync(request, SpecializedDeckMode.Raid, ct);

    public Task<FlowResponse> SaveTotalWarAsync(ProtocolRequest request, CancellationToken ct) =>
        SaveAsync(request, SpecializedDeckMode.TotalWar, ct);

    private async Task<FlowResponse> SaveAsync(ProtocolRequest request, SpecializedDeckMode mode, CancellationToken ct)
    {
        if (!request.IsEncrypted || request.Player is not { IsCreated: true } player)
            throw new ProtocolException("unauthorized", "请先登录后保存编队。");
        if (request.Body.Any(p => p.Key is not ("decks" or "user_id" or "uuid") &&
            !(mode == SpecializedDeckMode.Raid && p.Key == "deck_group_id")))
            throw new ProtocolException("invalid_specialized_deck", "专用编队请求格式不正确。");
        var groupId = mode == SpecializedDeckMode.TotalWar ? 0
            : request.Body["deck_group_id"] is JsonValue v && v.TryGetValue<int>(out var id) ? id : -1;
        SpecializedDeckPolicy.ValidateIdentity(mode, groupId);
        var decks = SpecializedDeckPolicy.Parse(request.Body["decks"]);
        var response = await store.SaveAsync(
            new(player.UserId, request.Header.AccessToken, request.Header.SessionId, player.DeviceUuid),
            mode, groupId, decks, request.OperationId, rows => mode == SpecializedDeckMode.Raid
                ? new JsonObject { ["deck_group_id"] = groupId.ToString(), ["user_raid_decks"] = RaidCore(rows, groupId) }.ToJsonString()
                : new JsonObject
                {
                    ["user_totalwar_decks"] = DeckFlowService.BuildUserDecks(rows),
                    ["user_totalwar_deck_settings"] = TotalWarSettings(rows)
                }.ToJsonString(), ct);
        return new FlowResponse(JsonNode.Parse(response)!.AsObject(), player);
    }

    public static JsonArray BuildRaidGroups(SpecializedDeckSnapshot snapshot) =>
        new((snapshot.RaidGroups.Count > 0 ? snapshot.RaidGroups :
            new SpecializedDeckGroup[] { new(1, snapshot.RaidDecks), new(2, []) })
            .Select(group => (JsonNode)new JsonObject { ["deck_group_id"] = group.GroupId.ToString(),
                ["decks"] = RaidCore(group.Decks, group.GroupId) }).ToArray());

    public static JsonArray BuildTotalWarDecks(SpecializedDeckSnapshot snapshot) =>
        DeckFlowService.BuildUserDecks(snapshot.TotalWarDecks);

    public static JsonArray BuildTotalWarSettings(SpecializedDeckSnapshot snapshot) =>
        TotalWarSettings(snapshot.TotalWarDecks);

    private static JsonArray RaidCore(IReadOnlyList<PlayerDeckRecord> rows, int groupId)
    {
        var result = DeckFlowService.BuildUserDecks(rows);
        foreach (var row in result)
            if (row!["auto_settings"] is JsonObject settings) settings["deck_group_id"] = groupId.ToString();
        return result;
    }

    private static JsonArray TotalWarSettings(IReadOnlyList<PlayerDeckRecord> rows) =>
        new(DeckFlowService.BuildUserDecks(rows).Select(d => d!["auto_settings"])
            .Where(s => s is not null).Select(s => s!.DeepClone()).ToArray());
}
