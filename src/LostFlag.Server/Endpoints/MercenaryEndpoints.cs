using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Configuration;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Microsoft.Extensions.Options;

namespace LostFlag.Server.Endpoints;

public static class MercenaryEndpoints
{
    public static IEndpointRouteBuilder MapLostFlagMercenaryEndpoints(
        this IEndpointRouteBuilder endpoints,
        string prefix)
    {
        var group = endpoints.MapGroup(prefix);

        group.MapPost(
            "/mercenary/list",
            (
                HttpContext context,
                ProtocolCodec codec,
                IPlayerStore store,
                IOptions<MercenaryOptions> options,
                EventReleaseProjectionService eventReleaseProjection,
                ILoggerFactory loggerFactory) =>
                ProtocolEndpointExecutor.ExecuteAsync(
                    context,
                    ProtocolKeyMode.Session,
                    codec,
                    store,
                    (request, cancellationToken) =>
                        context.RequestServices.GetService<MercenarySupportFlowService>() is { } flow
                            ? flow.ListAsync(request, cancellationToken)
                            : ListAsync(
                            request,
                            store,
                            options.Value,
                            eventReleaseProjection,
                            cancellationToken),
                    loggerFactory));

        group.MapPost(
            "/mercenary/start",
            (HttpContext context, ProtocolCodec codec, IPlayerStore store, ILoggerFactory loggerFactory) =>
                ProtocolEndpointExecutor.ExecuteAsync(context, ProtocolKeyMode.Session, codec, store,
                    (request, cancellationToken) =>
                    {
                        var flow = context.RequestServices.GetService<MercenarySupportFlowService>()
                            ?? throw new ProtocolException("mercenary_unavailable", "当前服务未启用持久化支援配置。");
                        return flow.SaveAsync(request, cancellationToken, rejection =>
                            loggerFactory.CreateLogger("Mercenary")
                                .LogWarning(
                                    "Rejected mercenary/start: mercenary_equipment_slot_locked trace={TraceId} " +
                                    "user_id={UserId} mercenary_id={MercenaryId} unit_id={UnitId} " +
                                    "unit_rank={UnitRank} allowed_count={AllowedCount} " +
                                    "equipment_slot={EquipmentSlot} equipment_auth_id={EquipmentAuthId}",
                                    context.TraceIdentifier, rejection.UserId, rejection.MercenaryId, rejection.UnitId,
                                    rejection.UnitRank, rejection.AllowedSlotCount,
                                    rejection.EquipmentSlot, rejection.EquipmentAuthId));
                    }, loggerFactory));

        group.MapPost(
            "/mercenary/receive",
            (HttpContext context, ProtocolCodec codec, IPlayerStore store, ILoggerFactory loggerFactory) =>
                ProtocolEndpointExecutor.ExecuteAsync(context, ProtocolKeyMode.Session, codec, store,
                    (request, cancellationToken) =>
                    {
                        var flow = context.RequestServices.GetService<MercenarySupportFlowService>()
                            ?? throw new ProtocolException("mercenary_unavailable", "当前服务未启用持久化支援报酬。");
                        return flow.ReceiveAsync(request, cancellationToken);
                    }, loggerFactory));

        return endpoints;
    }

    private static async Task<FlowResponse> ListAsync(
        ProtocolRequest request,
        IPlayerStore store,
        MercenaryOptions options,
        EventReleaseProjectionService eventReleaseProjection,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (request.Player is null || string.IsNullOrWhiteSpace(request.Header.SessionId))
        {
            throw new ProtocolException(
                "unauthorized",
                "A valid login session is required.");
        }

        // The shared codec may intentionally allow account-only requests in
        // development/compatibility modes. Mercenary list is a login-after
        // boundary, so re-check the exact access token and session here
        // regardless of that global option.
        var authorizedPlayer = await store.GetAuthorizedAsync(
            request.Player.UserId,
            request.Header.AccessToken,
            request.Header.SessionId,
            requireSessionId: true,
            cancellationToken);
        if (authorizedPlayer is null)
        {
            throw new ProtocolException(
                "unauthorized",
                "The mercenary request session is not valid.");
        }

        var activeEvent = options.RequireActivePublishedEvent
            ? await eventReleaseProjection.GetActiveAsync(cancellationToken)
            : null;
        var mercenaries = new JsonArray();
        if (options.IsFixedNpcAvailableFor(activeEvent))
        {
            mercenaries.Add(options.BuildResponse());
        }

        // The fixed-NPC entry is a local compatibility fallback. It is not
        // persisted as a player, and mutating mercenary routes remain closed
        // until their real lifecycle has been recovered.
        return new FlowResponse(
            new JsonObject
            {
                ["user_mercenaries"] = mercenaries
            },
            authorizedPlayer);
    }
}
