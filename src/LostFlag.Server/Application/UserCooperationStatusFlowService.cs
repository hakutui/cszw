using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;

namespace LostFlag.Server.Application;

/// <summary>
/// Refuses the unsupported legacy account-cooperation status read.
/// </summary>
public sealed class UserCooperationStatusFlowService(IPlayerStore playerStore)
{
    public async Task<FlowResponse> GetAsync(
        ProtocolRequest request,
        CancellationToken cancellationToken)
    {
        await RequireAuthorizedSessionAsync(request, cancellationToken);
        throw new ProtocolException(
            "user_cooperation_status_unavailable",
            "功能无法使用");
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
                "The cooperation status request session is not valid.");
        }

        return player;
    }
}
