using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Npgsql;

namespace LostFlag.Server.Endpoints;

public static partial class TreasureEndpoints
{
    private static void MapBulk(IEndpointRouteBuilder group)
    {
        foreach (var action in new[] { "preview", "confirm", "execute", "status" })
            group.MapPost("/treasure/open_all/" + action,
                (HttpContext context, ProtocolCodec codec, IPlayerStore store, ILoggerFactory loggerFactory) =>
                    ProtocolEndpointExecutor.ExecuteAsync(context, ProtocolKeyMode.Session, codec, store,
                        (request, ct) => Bulk(context.RequestServices, request, action, ct), loggerFactory,
                        usePublishedRuinClock: true));
    }
    private static async Task<FlowResponse> Bulk(IServiceProvider services, ProtocolRequest request, string action, CancellationToken ct)
    {
        if (!request.IsEncrypted || request.Player is not { IsCreated: true } player || string.IsNullOrWhiteSpace(request.Header.SessionId))
            throw new ProtocolException("unauthorized", "请先登录后操作。");
        if (request.ClientVersion < 216) throw new ProtocolException("warehouse193_update_required", "请升级至1.9.3后使用一键仓库操作。");
        var allowed = action switch
        {
            "preview" => new[] { "request_id" }, "confirm" => new[] { "request_id", "quote_id" },
            "execute" => new[] { "job_id", "sequence" }, _ => new[] { "job_id", "after_sequence" }
        };
        if (ProtocolBodyGuard.HasUnexpectedKey(request.Body, allowed.Contains) ||
            action != "status" && ProtocolBodyGuard.DomainKeyCount(request.Body) != allowed.Length)
            throw new ProtocolException("treasure_bulk_invalid", "合开请求无效。");
        var inventory = services.GetService<PostgresRuinInventoryMutationStore>()
            ?? throw new ProtocolException("ruin_unavailable", "遗迹玩法尚未开放。");
        var session = new FriendSession(player.UserId, request.Header.AccessToken, request.Header.SessionId, player.DeviceUuid);
        var now = services.GetRequiredService<EventCompatibilitySnapshotAccessor>().Current?.ServerTime
            ?? throw new InvalidOperationException("Treasure bulk requires authenticated clock.");
        try
        {
            var response = action switch
            {
                "preview" => await inventory.BulkPreviewAsync(session, BatchOperationRequest.RequireId(request.Body, "request_id"), ct),
                "confirm" => await inventory.BulkConfirmAsync(session, BatchOperationRequest.RequireId(request.Body, "quote_id"),
                    BatchOperationRequest.RequireId(request.Body, "request_id"), ct),
                "execute" => await inventory.BulkExecuteAsync(session, BatchOperationRequest.RequireId(request.Body, "job_id"),
                    Sequence(request.Body, "sequence", false), now, ct),
                _ => await inventory.BulkStatusAsync(session, request.Body.ContainsKey("job_id") ? BatchOperationRequest.RequireId(request.Body, "job_id") : null,
                    Sequence(request.Body, "after_sequence", true), now, ct)
            };
            if (response.ContainsKey("user_items"))
            {
                var assets = await services.GetRequiredService<IPlayerAssetReader>().GetAssetsAsync(player.UserId, ct);
                var stamina = await services.GetRequiredService<IPlayerStaminaReader>().GetStaminaAsync(player.UserId, ct);
                response["user_status"] = PlayerProtocolProjection.BuildUserStatus(player, now, stamina, assets);
            }
            return new(response, player);
        }
        catch (NpgsqlException)
        { throw new ProtocolException("treasure_bulk_retry", "合开结果暂未确认，请恢复本次进度后继续。"); }
    }
    private static int Sequence(JsonObject body, string key, bool optional)
    {
        if (optional && !body.ContainsKey(key)) return -1;
        if (body[key] is JsonValue v && int.TryParse(v.ToString(), System.Globalization.NumberStyles.AllowLeadingSign,
                System.Globalization.CultureInfo.InvariantCulture, out var value) && value >= (optional ? -1 : 0)) return value;
        throw new ProtocolException("treasure_bulk_invalid", "合开进度无效。");
    }
}
