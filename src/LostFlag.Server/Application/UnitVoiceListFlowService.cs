using System.Text.Json.Nodes;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;

namespace LostFlag.Server.Application;

/// <summary>
/// Serves the resource-closed voice library for owned playable characters.
/// </summary>
public sealed class UnitVoiceListFlowService(
    IPlayerStore playerStore,
    AlphaPlayableUnitCatalog playableUnitCatalog,
    UnitVoicePublicationCatalog voicePublicationCatalog,
    KoikoiMasterCatalog koikoiCatalog)
{
    public async Task<FlowResponse> ListAsync(
        ProtocolRequest request,
        CancellationToken cancellationToken)
    {
        var player = await RequireAuthorizedSessionAsync(request, cancellationToken);
        var characterId = RequireOwnedCharacterId(request.Body, player);

        var messageIds = voicePublicationCatalog.GetUnlockedMessageIds(
            player.Units.Single(unit => unit.UnitId == characterId));
        // Owned characters' published Koi-Koi lines are free to preview.
        var koikoiUnlocked = koikoiCatalog.TryGetVoiceItemId(characterId, out _);

        return new FlowResponse(
            new JsonObject
            {
                ["unlocked_unit_message_ids"] = new JsonArray(
                    messageIds
                        .Select(id => JsonValue.Create(id.ToString()))
                        .ToArray()),
                ["is_unlock_koikoi_voice"] = koikoiUnlocked ? "1" : "0"
            },
            player);
    }

    private async Task<PlayerRecord> RequireAuthorizedSessionAsync(
        ProtocolRequest request,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (request.Player is null || string.IsNullOrWhiteSpace(request.Header.SessionId))
        {
            throw new ProtocolException(
                "unauthorized",
                "A valid login session is required.");
        }

        var player = await playerStore.GetAuthorizedAsync(
            request.Player.UserId,
            request.Header.AccessToken,
            request.Header.SessionId,
            requireSessionId: true,
            cancellationToken);
        if (player is null)
        {
            throw new ProtocolException(
                "unauthorized",
                "The unit voice request session is not valid.");
        }

        return player;
    }

    private int RequireOwnedCharacterId(JsonObject body, PlayerRecord player)
    {
        // Native GetVoiceList sends unit_id; retain character_id for existing callers.
        var idValue = body["unit_id"] ?? body["character_id"];
        if (ProtocolBodyGuard.DomainKeyCount(body) != 1 ||
            idValue is not JsonValue characterIdValue ||
            !characterIdValue.TryGetValue<int>(out var characterId))
        {
            throw new ProtocolException(
                "invalid_unit_voice_list_body",
                "The unit voice request must contain one integer unit_id or character_id.");
        }

        if (!player.Units.Any(unit => unit.UnitId == characterId) ||
            !playableUnitCatalog.TryGetUnit(characterId, out _))
        {
            throw new ProtocolException(
                "unit_not_available",
                "The requested character voice library is not published locally.");
        }

        return characterId;
    }
}
