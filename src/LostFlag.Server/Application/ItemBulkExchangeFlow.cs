using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Npgsql;

namespace LostFlag.Server.Application;

public sealed partial class ItemFlowService
{
    public Task<FlowResponse> ExchangeAllPreviewAsync(ProtocolRequest r, CancellationToken ct) => ExchangeAllAsync(r, 0, ct);
    public Task<FlowResponse> ExchangeAllConfirmAsync(ProtocolRequest r, CancellationToken ct) => ExchangeAllAsync(r, 1, ct);
    public Task<FlowResponse> ExchangeAllStatusAsync(ProtocolRequest r, CancellationToken ct) => ExchangeAllAsync(r, 2, ct);

    private async Task<FlowResponse> ExchangeAllAsync(ProtocolRequest request, int mode, CancellationToken ct)
    {
        var player = RequireSession(request);
        RequireBodyIdentity(request, player);
        if (ProtocolBodyGuard.DomainKeyCount(request.Body) != (mode == 0 ? 1 : 2) ||
            ProtocolBodyGuard.HasUnexpectedKey(request.Body, k => k == "request_id" || mode != 0 && k == "quote_id"))
            throw new ProtocolException("item_exchange_all_invalid", "一键兑换请求无效。");
        if (assets is not IItemBulkExchangeStore store)
            throw new ProtocolException("item_exchange_all_unavailable", "一键兑换暂不可用。");
        var requestId = BatchOperationRequest.RequireId(request.Body, "request_id");
        if (request.Body["uuid"] is not System.Text.Json.Nodes.JsonValue uuid ||
            !uuid.TryGetValue<string>(out var device) || string.IsNullOrWhiteSpace(device))
            throw new ProtocolException("item_exchange_all_invalid", "一键兑换请求无效。");
        var identity = new ItemBulkExchangeIdentity(player, request.Header.AccessToken, request.Header.SessionId,
            device, request.ClientVersion);
        var quoteId = mode == 0 ? "" : BatchOperationRequest.RequireId(request.Body, "quote_id");
        try
        {
            var body = mode switch
            {
                0 => await store.PreviewExchangeAllAsync(identity, requestId, rankUpCatalog, ct),
                1 => await store.ConfirmExchangeAllAsync(identity, quoteId, requestId, rankUpCatalog, ct),
                _ => await store.ExchangeAllStatusAsync(identity, quoteId, requestId, ct)
            };
            return new(body, player);
        }
        catch (NpgsqlException)
        {
            // A lost commit acknowledgement is not proof that nothing was spent.
            // The client must query/retry the same operation, never invent a new one.
            throw new ProtocolException("item_exchange_all_retry", "兑换结果暂未确认，请查询本次结果后继续。");
        }
    }
}
