using System.Text.Json.Nodes;

namespace LostFlag.Server.Protocol;

/// <summary>Adapts the request IDs shipped by the 193 native request builder.
/// Existing routes with their own body-ID rules retain those rules.</summary>
internal static class NativeMutationOperationId
{
    private static readonly HashSet<string> Routes = new(StringComparer.Ordinal)
    {
        "/unit/use_exp_items", "/unit/skill_level_up", "/unit/rank_up",
        "/unit/exchange_rank_up_material", "/user/stamina_recover_item",
        "/user/stamina_recover", "/user/stamina_recover_precious_coin",
        "/training/battle_skip", "/training/limit_recovery", "/item/sale", "/item/exchange",
        "/expedition/use_items"
    };

    internal static ProtocolRequest Normalize(ProtocolRequest request, string? path)
    {
        var route = path?.StartsWith("/api0000/", StringComparison.Ordinal) == true ? path[8..] :
            path?.StartsWith("/api/", StringComparison.Ordinal) == true ? path[4..] : null;
        if (!request.IsEncrypted || route is null || !Routes.Contains(route) ||
            !request.Body.TryGetPropertyValue("request_id", out var node)) return request;
        if (node is not JsonValue value || !value.TryGetValue<string>(out var id) ||
            !PlayerOperationIdPolicy.IsValid(id))
            throw new ProtocolException("operation_id_invalid", "操作编号格式无效。");
        if (request.OperationId is not null && !string.Equals(request.OperationId, id, StringComparison.Ordinal))
            throw new ProtocolException("operation_id_conflict", "请求中的操作编号不一致。");
        var body = (JsonObject)request.Body.DeepClone();
        body.Remove("request_id");
        return request with { Body = body, OperationId = id };
    }
}
