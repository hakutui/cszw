using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;

namespace LostFlag.Server.Endpoints;

/// <summary>
/// Converts known-but-unrecovered client mutations from a transport-level 404
/// into an explicit, encrypted compatibility response. These boundaries keep
/// the client on a deliberate fail-closed path without inventing ownership,
/// economy, or progression semantics.
/// </summary>
public static class CompatibilityBoundaryEndpoints
{
    private static readonly Boundary[] Boundaries =
    [
        // /treasure/open and the four /unit/*_synonym_* routes left this list when
        // RuinInventoryMutationEndpoints took them over: the recovered Master snapshots carry the
        // costs and contents those flows need, so they no longer have to fail closed.
        new("/warehouse/lock", "warehouse_lock_not_captured"),
        new("/equipment/lock_growth_type", "equipment_lock_growth_type_not_captured"),
        new("/ornament/create", "ornament_create_not_captured"),
        new("/ornament/recycle", "ornament_recycle_not_captured"),
        new("/ornament/remove", "ornament_remove_not_captured"),
        new("/ornament/set", "ornament_set_not_captured"),

        // Billing is unavailable. The following routes are registered so a hand-made or replayed body meets a refusal
        // instead of a transport 404. Every one of them is declared on the client as
        // Action<...ResponseData>, so an empty 200 would dereference null — and a
        // fabricated success would tell the player money changed hands.
        new("/purchase/start", "purchase_start_not_captured"),
        new("/purchase/cancel", "purchase_cancel_not_captured"),
        new("/purchase/check", "purchase_check_not_captured"),
        new("/purchase/android_finish", "purchase_android_finish_not_captured"),

        // PlayerProtocolProjection already reports a birthday for every player, so the
        // age-confirmation window never opens and this route is unreachable in
        // practice. Registered as a backstop only.
        new("/user/set_birthday", "user_set_birthday_not_captured"),

        // Service-closure refund lookup. TitleController only calls it once a refund
        // notice is live, which this deployment never publishes.
        new("/repayment/user_info", "repayment_user_info_not_captured")
    ];

    public static IEndpointRouteBuilder MapLostFlagCompatibilityBoundaryEndpoints(
        this IEndpointRouteBuilder endpoints,
        string prefix)
    {
        var group = endpoints.MapGroup(prefix);
        foreach (var boundary in Boundaries)
        {
            group.MapPost(
                boundary.Path,
                (
                    HttpContext context,
                    ProtocolCodec codec,
                    IPlayerStore store,
                    ILoggerFactory loggerFactory) =>
                    ProtocolEndpointExecutor.ExecuteAsync(
                        context,
                        ProtocolKeyMode.Session,
                        codec,
                        store,
                        (request, cancellationToken) => RejectAsync(
                            request,
                            store,
                            boundary.Code,
                            cancellationToken),
                        loggerFactory));
        }

        return endpoints;
    }

    private static async Task<FlowResponse> RejectAsync(
        ProtocolRequest request,
        IPlayerStore store,
        string code,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (request.Player is null || string.IsNullOrWhiteSpace(request.Header.SessionId))
        {
            throw new ProtocolException(
                "unauthorized",
                "A valid login session is required.");
        }

        var player = await store.GetAuthorizedAsync(
            request.Player.UserId,
            request.Header.AccessToken,
            request.Header.SessionId,
            requireSessionId: true,
            cancellationToken);
        if (player is null)
        {
            throw new ProtocolException(
                "unauthorized",
                "The compatibility request session is not valid.");
        }

        // The player reads this string in the client's error dialog, so it is
        // written in the same language as every other refusal we ship. The code
        // beside it stays machine-readable and unchanged.
        throw new ProtocolException(
            code,
            "该功能在本地版本中尚未开放。");
    }

    private sealed record Boundary(string Path, string Code);
}
