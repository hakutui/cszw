using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;

namespace LostFlag.Server.Diagnostics;

public sealed class AuthenticatedClientDiagnosticFlow(
    IPlayerStore players, ClientErrorReportStore store, TimeProvider clock)
{
    public const int MaximumInnerBodyBytes = 96 * 1024;
    // AES-CBC adds one padding block, then base64 expands by 4/3. A legal JSON
    // envelope may spell each base64 character as a six-byte Unicode escape.
    // Reserve another 4 KiB for the session header and envelope syntax.
    public const int MaximumRequestBodyBytes = ((MaximumInnerBodyBytes / 16 + 1) * 16 + 2) / 3 * 4 * 6 + 4096;

    public async Task<FlowResponse> ReceiveAsync(ProtocolRequest request, CancellationToken cancellationToken,
        bool persist = true)
    {
        if (!request.IsEncrypted || request.Player is not { IsCreated: true } ||
            string.IsNullOrWhiteSpace(request.Header.SessionId))
            throw new ProtocolException("unauthorized", "登录状态已失效。");

        var player = await players.GetAuthorizedAsync(request.Player.UserId, request.Header.AccessToken,
            request.Header.SessionId, requireSessionId: true, cancellationToken);
        if (player is null)
            throw new ProtocolException("unauthorized", "登录状态已失效。");

        if (request.DecryptedBody is { } plaintext && Encoding.UTF8.GetByteCount(plaintext) > MaximumInnerBodyBytes)
            throw Invalid();

        FriendFlowService.ValidateBody(request.Body, player, ["report", "kind", "exception", "frames", "log"],
            "invalid_client_diagnostic");
        if (ProtocolBodyGuard.DomainKeyCount(request.Body) is < 4 or > 5 ||
            request.Body["report"] is not JsonObject reportObject ||
            request.Body["kind"] is not JsonValue kindValue || !kindValue.TryGetValue<string>(out var kind) ||
            request.Body["exception"] is not JsonValue exceptionValue || !exceptionValue.TryGetValue<string>(out var exception) ||
            request.Body["frames"] is not JsonArray frameArray || frameArray.Count > 16)
            throw Invalid();
        var log = "";
        if (request.Body.TryGetPropertyValue("log", out var logNode))
        {
            if (logNode is not JsonValue logValue || !logValue.TryGetValue<string>(out log) || log is null)
                throw Invalid();
        }
        var frames = new List<string>(frameArray.Count);
        foreach (var node in frameArray)
        {
            if (node is not JsonValue value || !value.TryGetValue<string>(out var frame) || frame is null)
                throw Invalid();
            frames.Add(frame);
        }
        var diagnostic = new AuthenticatedClientDiagnostic(player.UserId, kind!, exception!, frames.ToArray(), log);
        if (!diagnostic.IsValid() || !ClientErrorReport.TryParse(JsonSerializer.SerializeToUtf8Bytes(reportObject),
                clock.GetUtcNow(), out var report, allowAuthenticated: true))
            throw Invalid();
        if (!persist)
            return new FlowResponse(new JsonObject { ["accepted"] = false }, player);
        var result = store.TryWrite(report!, diagnostic);
        if (result == ClientErrorReportWriteResult.Invalid) throw Invalid();
        if (result == ClientErrorReportWriteResult.Unavailable)
            return new FlowResponse(new JsonObject { ["accepted"] = false }, player);
        return new FlowResponse(new JsonObject { ["accepted"] = true }, player);
    }

    private static ProtocolException Invalid() => new("invalid_client_diagnostic", "诊断格式无效。");
}
