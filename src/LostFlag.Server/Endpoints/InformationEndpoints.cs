using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Configuration;
using Microsoft.Extensions.Options;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;

namespace LostFlag.Server.Endpoints;

public static class InformationEndpoints
{
    private const string LocalInformationId = "990000001";
    private const string LocalInformationHeadline = "【非官方本地恢复版】关于本地运行的公告";
    private const string LocalInformationMessage = "这是非官方本地恢复版的维护公告，并非原官方服务公告。请确认当前本地服务的运行状态。";
    private const string LocalInformationPeriodEndTime = "2099-12-31 23:59:59";

    public static IEndpointRouteBuilder MapLostFlagInformationEndpoints(
        this IEndpointRouteBuilder endpoints,
        string prefix)
    {
        var group = endpoints.MapGroup(prefix);

        group.MapPost(
            "/information/list",
            (
                HttpContext context,
                ProtocolCodec codec,
                IPlayerStore store,
                IPresentboxStore presentbox,
                PresentboxLossInformation lossInformation,
                TimeProvider clock,
                ILoggerFactory loggerFactory) =>
                ProtocolEndpointExecutor.ExecuteAsync(
                    context,
                    ProtocolKeyMode.Session,
                    codec,
                    store,
                    (request, token) => ListAsync(request, presentbox, lossInformation, clock, token),
                    loggerFactory));

        group.MapPost(
            "/information/details",
            (
                HttpContext context,
                ProtocolCodec codec,
                IPlayerStore store,
                IPresentboxStore presentbox,
                PresentboxLossInformation lossInformation,
                TimeProvider clock,
                ILoggerFactory loggerFactory) =>
                ProtocolEndpointExecutor.ExecuteAsync(
                    context,
                    ProtocolKeyMode.Session,
                    codec,
                    store,
                    (request, token) => DetailsAsync(request, presentbox, lossInformation, clock, token),
                    loggerFactory));

        return endpoints;
    }

    private static async Task<FlowResponse> ListAsync(
        ProtocolRequest request,
        IPresentboxStore presentbox,
        PresentboxLossInformation lossInformation,
        TimeProvider clock,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (request.Player is null || string.IsNullOrEmpty(request.Header.SessionId))
        {
            throw new ProtocolException(
                "unauthorized",
                "A valid login session is required.");
        }

        var summaries = BuildSummaries();
        foreach (var letter in await presentbox.ListHolidayLettersAsync(
                     request.Player.UserId, clock.GetUtcNow(), cancellationToken))
            summaries.Add((letter.PostedAtUtc, HolidayLetterInformation.Build(letter, includeBody: false)));
        foreach(var notice in await presentbox.ListLossNoticesAsync(request.Player.UserId,clock.GetUtcNow(),cancellationToken))
            summaries.Add((notice.UpdatedAtUtc,lossInformation.Build(notice,false)));
        var orderedSummaries = summaries
            .OrderByDescending(item => item.PublishedAtUtc)
            .ThenBy(item => item.Information["id"]!.GetValue<string>(), StringComparer.Ordinal)
            .Select(item => (JsonNode?)item.Information)
            .ToArray();
        return
            new FlowResponse(
                new JsonObject
                {
                    ["informations"] = new JsonArray(orderedSummaries),
                    ["information_bodies"] = new JsonArray(),
                    ["un_started_information_ids"] = new JsonArray()
                },
                request.Player);
    }

    private static async Task<FlowResponse> DetailsAsync(
        ProtocolRequest request,
        IPresentboxStore presentbox,
        PresentboxLossInformation lossInformation,
        TimeProvider clock,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (request.Player is null || string.IsNullOrEmpty(request.Header.SessionId))
        {
            throw new ProtocolException(
                "unauthorized",
                "A valid login session is required.");
        }

        if (!request.Body.TryGetPropertyValue("ids", out var idsNode) ||
            idsNode is not JsonArray ids)
        {
            throw new ProtocolException(
                "invalid_information_details_body",
                "The information details request must include an ids array.");
        }

        var includesLocalInformation = false;
        var requestedIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var idNode in ids)
        {
            if (idNode is not JsonValue value ||
                !value.TryGetValue<string>(out var id) ||
                string.IsNullOrWhiteSpace(id))
            {
                throw new ProtocolException(
                    "invalid_information_details_body",
                    "Each information detail id must be a non-empty string.");
            }

            requestedIds.Add(id);
            includesLocalInformation |= string.Equals(
                id,
                LocalInformationId,
                StringComparison.Ordinal);
        }

        var details = BuildDetails(includesLocalInformation);
        foreach (var letter in await presentbox.ListHolidayLettersAsync(
                     request.Player.UserId, clock.GetUtcNow(), cancellationToken))
            if (requestedIds.Contains(HolidayLetterInformation.Id(letter)))
                details.Add(HolidayLetterInformation.Build(letter, includeBody: true));
        foreach(var notice in await presentbox.ListLossNoticesAsync(request.Player.UserId,clock.GetUtcNow(),cancellationToken))
            if(requestedIds.Contains(notice.Id.ToString(System.Globalization.CultureInfo.InvariantCulture)))
            {
                details.Add(lossInformation.Build(notice,true));
                await presentbox.MarkLossNoticeReadAsync(request.Player.UserId,notice.Id,notice.UpdatedAtUtc,clock.GetUtcNow(),cancellationToken);
            }
        return
            new FlowResponse(
                new JsonObject
                {
                    ["informations"] = new JsonArray(),
                    ["information_bodies"] = details,
                    ["un_started_information_ids"] = new JsonArray()
                },
                request.Player);
    }

    private static List<(DateTimeOffset PublishedAtUtc, JsonObject Information)> BuildSummaries()
    {
        var items = new List<(DateTimeOffset PublishedAtUtc, JsonObject Information)>();
        // The evergreen legacy notice has no publication time, so keep it after dated entries.
        items.Add((DateTimeOffset.MinValue, CreateLocalInformation(string.Empty)));
        return items;
    }

    private static JsonArray BuildDetails(bool includeLocal)
    {
        var items = new JsonArray();
        if (includeLocal) items.Add(CreateLocalInformation(LocalInformationMessage));
        return items;
    }

    private static JsonObject CreateLocalInformation(string message) =>
        new()
        {
            ["id"] = LocalInformationId,
            ["information_category"] = "2",
            ["headline"] = LocalInformationHeadline,
            ["period_end_time"] = LocalInformationPeriodEndTime,
            ["image_path"] = string.Empty,
            ["transition"] = "0",
            ["transition_id"] = "0",
            ["message"] = message
        };
}
