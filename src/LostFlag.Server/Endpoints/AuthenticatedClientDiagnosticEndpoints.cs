using LostFlag.Server.Diagnostics;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;

namespace LostFlag.Server.Endpoints;

public static class AuthenticatedClientDiagnosticEndpoints
{
    public static IEndpointRouteBuilder MapAuthenticatedClientDiagnostics(this IEndpointRouteBuilder endpoints, string prefix)
    {
        endpoints.MapPost(prefix + "/diagnostics/report",
            (HttpContext context, ProtocolCodec codec, IPlayerStore players,
                AuthenticatedClientDiagnosticFlow flow, ClientErrorReportReceiver limiter, ILoggerFactory logs) =>
                ExecuteAsync(context, codec, players, flow, limiter, logs));
        return endpoints;
    }

    private static async Task<IResult> ExecuteAsync(HttpContext context, ProtocolCodec codec, IPlayerStore players,
        AuthenticatedClientDiagnosticFlow flow, ClientErrorReportReceiver limiter, ILoggerFactory logs)
    {
        if (!limiter.AuthenticatedEnabled)
            return Results.StatusCode(StatusCodes.Status404NotFound);
        // This request uses the native game transport: HTTP failures open the
        // fatal game window before the diagnostic failure callback can run.
        // Refuse storage within the authenticated response instead; retain the
        // storage concurrency bound and validate the request either way. Old
        // diagnostic backlog must not impose a frequency quota on the game.
        var admitted = limiter.AuthenticatedAvailable && limiter.TryAcquireInFlight();
        try
        {
            return await ProtocolEndpointExecutor.ExecuteAsync(context, ProtocolKeyMode.Session, codec, players,
                (request, cancellationToken) => flow.ReceiveAsync(request, cancellationToken, admitted),
                logs, maxRequestBodyBytes: AuthenticatedClientDiagnosticFlow.MaximumRequestBodyBytes);
        }
        finally
        {
            if (admitted) limiter.ReleaseInFlight();
        }
    }
}
