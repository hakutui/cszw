using System.Globalization;
using System.Text.Json.Nodes;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using LostFlag.Server.Configuration;
using LostFlag.Server.Endpoints;
using Microsoft.Extensions.Options;

namespace LostFlag.Server.Application;

/// <summary>
/// Serves the recovered 7.4.0 present-box list and receive contracts.
/// </summary>
public sealed class PresentboxFlowService(
    IPlayerStore playerStore,
    IPresentboxStore presentbox,
    TimeProvider timeProvider,
    IServiceProvider? services = null,
    CompatibilityClock? compatibilityClock = null)
{
    public async Task<FlowResponse> ListAsync(
        ProtocolRequest request,
        CancellationToken cancellationToken)
    {
        var player = await RequireAuthorizedSessionAsync(request, cancellationToken);
        var (offset, ascending) = RequireListBody(request.Body);
        var nowUtc = timeProvider.GetUtcNow();
        var page = await presentbox.ListAsync(
            player.UserId,
            offset,
            ascending,
            request.Header.SessionId,
            nowUtc,
            cancellationToken);
        var body = PresentboxProtocolProjection.BuildList(
            page, nowUtc, compatibilityClock?.Now ?? nowUtc.ToOffset(TimeSpan.FromHours(9)));
        body["notifications"] = NotificationProtocolProjection.BuildPresents(page.TotalCount);
        return new FlowResponse(body, player);
    }

    public async Task<FlowResponse> ReceiveAsync(
        ProtocolRequest request,
        CancellationToken cancellationToken)
    {
        var player = await RequireAuthorizedSessionAsync(request, cancellationToken);
        var (slotIds, postedTimeLatestUtc) = RequireReceiveBody(request.Body);
        var requestFingerprint = JsonSemanticFingerprint.Compute(request.Body);
        var operationId = request.OperationId ?? $"legacy-presentbox:{requestFingerprint}";
        var now = timeProvider.GetUtcNow();
        JsonArray ProjectExpeditions(IReadOnlyList<ExpeditionRequestState> states)
        {
            var provider = services ?? throw new InvalidOperationException("Drawing receipt requires expedition services.");
            var options = provider.GetRequiredService<IOptions<ExpeditionOptions>>().Value;
            var clock = provider.GetRequiredService<EventCompatibilitySnapshotAccessor>().Current
                ?? throw new InvalidOperationException("Drawing receipt requires the current protocol clock.");
            return ExpeditionEndpoints.BuildVisibleRequestsForStartup(
                player, states, options.EnablePermanentBeforeExpeditionProjection, now, clock.ServerTime);
        }
        var result = await presentbox.ReceiveAsync(
            new PresentboxReceiveCommand(
                player.UserId,
                slotIds,
                postedTimeLatestUtc,
                now,
                operationId,
                requestFingerprint) { ExpeditionResponseFactory = ProjectExpeditions },
            cancellationToken);
        var response = result.Status switch
        {
            PresentboxReceiveStatus.Completed or PresentboxReceiveStatus.Replayed =>
                new FlowResponse(ParseStoredResponse(result.ResponseJson), player),
            PresentboxReceiveStatus.Conflict => throw new ProtocolException(
                "presentbox_operation_conflict",
                "操作编号已用于另一笔礼物领取。"),
            PresentboxReceiveStatus.OperationInProgress => throw new ProtocolException(
                "presentbox_operation_in_progress",
                "礼物领取正在处理中，请稍后重试。"),
            _ => throw new InvalidOperationException("Unknown present-box receive status.")
        };
        response.Body["notifications"] = NotificationProtocolProjection.BuildPresents(result.PendingCount);
        var informationIds = response.Body["information_ids"] as JsonArray;
        if (informationIds is null) response.Body["information_ids"] = informationIds = new JsonArray();
        foreach (var noticeId in result.UnreadLossNoticeIds)
        {
            var id = noticeId.ToString(CultureInfo.InvariantCulture);
            if (!informationIds.Any(node => node?.ToString() == id)) informationIds.Add(id);
        }
        return response;
    }

    private static (int Offset, bool Ascending) RequireListBody(JsonObject body)
    {
        // The native 7.4.0 client wraps the paging parameters in its
        // authenticated envelope ({ user_id, uuid, offset, is_asc }) and may
        // nest them under requestData. Demanding exactly two properties made
        // every real request fail with invalid_presentbox_list_body, which is
        // what bounced the player back to the title screen. Authorization still
        // comes exclusively from the encrypted protocol header.
        var source = body["requestData"] as JsonObject ?? body;
        if (!TryReadInt(source["offset"], out var offset) ||
            !TryReadInt(source["is_asc"], out var ascending) ||
            offset < 0 ||
            ascending is not (0 or 1))
        {
            throw new ProtocolException(
                "invalid_presentbox_list_body",
                "礼物箱分页参数无效。");
        }

        return (offset, ascending == 1);
    }

    /// <summary>
    /// Reads a protocol integer that the client may send either as a JSON
    /// number or as a decimal string.
    /// </summary>
    private static bool TryReadInt(JsonNode? node, out int value)
    {
        value = 0;
        if (node is not JsonValue jsonValue)
        {
            return false;
        }

        if (jsonValue.TryGetValue<int>(out value))
        {
            return true;
        }

        return jsonValue.TryGetValue<string>(out var text) &&
               int.TryParse(
                   text,
                   NumberStyles.Integer,
                   CultureInfo.InvariantCulture,
                   out value);
    }

    private static (IReadOnlyList<int> SlotIds, DateTimeOffset PostedTimeLatestUtc)
        RequireReceiveBody(JsonObject body)
    {
        if (ProtocolBodyGuard.DomainKeyCount(body) != 2 ||
            body["slots"] is not JsonArray slotsNode ||
            slotsNode.Count is < 1 or > PresentboxPolicy.MaxReceiveSlots ||
            body["posted_time_latest"] is not JsonValue postedNode ||
            !postedNode.TryGetValue<string>(out var postedTimeLatest) ||
            !PresentboxPolicy.TryParseProtocolTime(postedTimeLatest, out var postedTimeLatestUtc))
        {
            throw InvalidReceiveBody();
        }

        var slots = new List<int>(slotsNode.Count);
        foreach (var node in slotsNode)
        {
            if (node is not JsonValue value ||
                !value.TryGetValue<int>(out var slotId) ||
                slotId <= 0)
            {
                throw InvalidReceiveBody();
            }

            slots.Add(slotId);
        }

        if (slots.Distinct().Count() != slots.Count)
        {
            throw InvalidReceiveBody();
        }

        return (slots, postedTimeLatestUtc);
    }

    private static ProtocolException InvalidReceiveBody() =>
        new(
            "invalid_presentbox_receive_body",
            "请选择有效礼物后重试。");

    private static JsonObject ParseStoredResponse(string? responseJson)
    {
        if (string.IsNullOrWhiteSpace(responseJson) ||
            JsonNode.Parse(responseJson) is not JsonObject response)
        {
            throw new InvalidOperationException(
                "The persisted present-box response snapshot is invalid.");
        }

        return response;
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
                "需要有效的登录会话。");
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
                "礼物箱登录会话已失效。");
        }

        return player;
    }
}
