using System.Text.Json.Nodes;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;

namespace LostFlag.Server.Application;

public sealed class UnitViewChangeFlowService(IPlayerStore playerStore)
{
    public async Task<FlowResponse> ChangeAsync(
        ProtocolRequest request,
        CancellationToken cancellationToken)
    {
        var player = await RequireAuthorizedSessionAsync(request, cancellationToken);
        var (unitId, isViewPromotion) = ValidateBody(request.Body, player);
        player = await playerStore.SetUnitViewPromotionAsync(
                player.UserId,
                request.Header.AccessToken,
                request.Header.SessionId,
                unitId,
                isViewPromotion,
                cancellationToken)
            ?? throw new ProtocolException(
                "unauthorized",
                "The unit view change request session is not valid.");

        return new FlowResponse(new JsonObject(), player);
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
                "The unit view change request session is not valid.");
        }

        return player;
    }

    private static (int UnitId, bool IsViewPromotion) ValidateBody(
        JsonObject body,
        PlayerRecord player)
    {
        if (ProtocolBodyGuard.DomainKeyCount(body) != 2 ||
            body["unit_id"] is not JsonValue unitIdValue ||
            !unitIdValue.TryGetValue<int>(out var unitId) ||
            body["is_view_promotion"] is not JsonValue viewPromotionValue ||
            !viewPromotionValue.TryGetValue<int>(out var viewPromotion) ||
            viewPromotion is not (0 or 1))
        {
            throw new ProtocolException(
                "invalid_unit_view_change_body",
                "The unit view change request must contain integer unit_id and is_view_promotion values (0 or 1).");
        }

        if (!player.Units.Any(unit => unit.UnitId == unitId))
        {
            throw new ProtocolException(
                "unit_not_available",
                "The requested unit is not owned by this player.");
        }

        return (unitId, viewPromotion == 1);
    }
}
