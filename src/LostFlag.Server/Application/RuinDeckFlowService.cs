using System.Globalization;
using System.Text.Json.Nodes;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;

namespace LostFlag.Server.Application;

internal sealed class RuinDeckFlowService(PostgresSpecializedDeckStore store)
{
    public async Task<FlowResponse> SaveAsync(ProtocolRequest request, CancellationToken ct)
    {
        if (!request.IsEncrypted || request.Player is not { IsCreated: true } player)
            throw new ProtocolException("unauthorized", "请先登录后保存遗迹编队。");
        var command = RuinDeckPolicy.Parse(request.Body);
        var response = await store.SaveRuinsAsync(
            new(player.UserId, request.Header.AccessToken, request.Header.SessionId, player.DeviceUuid),
            command, request.OperationId, groups => command.DirectRuinId is { } id
                ? new JsonObject { ["ruin_id"] = Text(id), ["decks"] = BuildGroups(groups) }.ToJsonString()
                : new JsonObject { ["user_ruin_decks"] = BuildGroups(groups, saveResponse: true) }.ToJsonString(), ct);
        return new FlowResponse(JsonNode.Parse(response)!.AsObject(), player);
    }

    public static JsonArray BuildGroups(IReadOnlyList<SpecializedDeckGroup> groups, bool saveResponse = false)
    {
        var result = new JsonArray();
        foreach (var group in groups)
        {
            var rows = DeckFlowService.BuildUserDecks(group.Decks);
            foreach (var row in rows)
                if (row!["auto_settings"] is JsonObject settings) settings["ruin_id"] = Text(group.GroupId);
            result.Add(new JsonObject
            {
                ["ruin_id"] = Text(group.GroupId),
                [saveResponse ? "user_decks" : "decks"] = rows
            });
        }
        return result;
    }

    private static string Text(int value) => value.ToString(CultureInfo.InvariantCulture);
}
