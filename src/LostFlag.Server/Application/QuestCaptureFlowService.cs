using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;

namespace LostFlag.Server.Application;

/// <summary>
/// Diagnostic boundary for the first normal PvE flow.
///
/// The client request is authenticated and decrypted, but no battle ticket,
/// reward, stamina, or stage state is created until a real response contract
/// has been captured. This keeps the restoration fail-closed instead of
/// inventing an official wire response.
/// </summary>
public sealed class QuestCaptureFlowService(
    IPlayerStore playerStore,
    QuestCaptureArtifactWriter artifactWriter,
    ILogger<QuestCaptureFlowService> logger)
{
    public Task<FlowResponse> CaptureBattleStartAsync(
        ProtocolRequest request,
        CancellationToken cancellationToken)
    {
        return CaptureAsync("battle_start", request, cancellationToken);
    }

    public Task<FlowResponse> CaptureBattleFinishAsync(
        ProtocolRequest request,
        CancellationToken cancellationToken)
    {
        return CaptureAsync("battle_finish", request, cancellationToken);
    }

    public Task<FlowResponse> CaptureBattleSkipAsync(
        ProtocolRequest request,
        CancellationToken cancellationToken)
    {
        return CaptureAsync("battle_skip", request, cancellationToken);
    }

    private async Task<FlowResponse> CaptureAsync(
        string operation,
        ProtocolRequest request,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (request.Player is null || string.IsNullOrWhiteSpace(request.Header.SessionId))
        {
            throw new ProtocolException(
                "unauthorized",
                "A valid login session is required for battle capture.");
        }

        // The shared codec may intentionally allow account-only requests in
        // development/compatibility modes. Quest capture is a login-after
        // boundary, so re-check the exact session here regardless of that
        // global option.
        var authorizedPlayer = await playerStore.GetAuthorizedAsync(
            request.Player.UserId,
            request.Header.AccessToken,
            request.Header.SessionId,
            requireSessionId: true,
            cancellationToken);
        if (authorizedPlayer is null)
        {
            throw new ProtocolException(
                "unauthorized",
                "The battle request session is not valid.");
        }

        await artifactWriter.WriteAsync(
            operation,
            request.RequestPath,
            request.DecryptedBody,
            authorizedPlayer.UserId,
            cancellationToken);

        var summary = BuildSummary(request.Body);
        logger.LogWarning(
            "Battle capture pending path={Path} operation={Operation} user_id={UserId} " +
            "stage_id={StageId} deck_id={DeckId} skip_num={SkipNum} " +
            "canonical_body_sha256={CanonicalBodySha256} keys={Keys} shape={Shape}",
            Limit(SanitizeLogValue(request.RequestPath), 128),
            operation,
            authorizedPlayer.UserId,
            summary.StageId?.ToString(CultureInfo.InvariantCulture) ?? "(missing)",
            summary.DeckId?.ToString(CultureInfo.InvariantCulture) ?? "(missing)",
            summary.SkipNum?.ToString(CultureInfo.InvariantCulture) ?? "(missing)",
            summary.CanonicalBodySha256,
            summary.Keys,
            summary.Shape);

        throw new ProtocolException(
            "battle_capture_pending",
            "The local service captured this battle request, but battle settlement is not enabled yet.");
    }

    private static BattleCaptureSummary BuildSummary(JsonObject body)
    {
        var canonicalBody = body.ToJsonString();
        var bodySha256 = Convert.ToHexString(
                SHA256.HashData(Encoding.UTF8.GetBytes(canonicalBody)))
            .ToLowerInvariant();

        return new BattleCaptureSummary(
            FindIntScalar(body, "stage_id"),
            FindIntScalar(body, "deck_id"),
            FindIntScalar(body, "skip_num"),
            bodySha256,
            Limit(
                string.Join(
                    ',',
                    body
                        .Select(property => SanitizePropertyName(property.Key))
                        .Order(StringComparer.Ordinal)),
                512),
            Limit(DescribeNode(body, depth: 3), 1024));
    }

    private static int? FindIntScalar(
        JsonNode node,
        string propertyName,
        int depth = 0)
    {
        if (depth > 8)
        {
            return null;
        }

        if (node is JsonObject objectNode)
        {
            if (objectNode[propertyName] is JsonValue value)
            {
                if (value.TryGetValue<int>(out var integer))
                {
                    return integer;
                }

                if (value.TryGetValue<string>(out var text) &&
                    text is not null &&
                    text.Length <= 12 &&
                    int.TryParse(
                        text,
                        NumberStyles.Integer,
                        CultureInfo.InvariantCulture,
                        out integer))
                {
                    return integer;
                }
            }

            foreach (var child in objectNode.Select(property => property.Value))
            {
                var result = child is null ? null : FindIntScalar(child, propertyName, depth + 1);
                if (result is not null)
                {
                    return result;
                }
            }
        }
        else if (node is JsonArray array)
        {
            foreach (var child in array)
            {
                var result = child is null ? null : FindIntScalar(child, propertyName, depth + 1);
                if (result is not null)
                {
                    return result;
                }
            }
        }

        return null;
    }

    private static string DescribeNode(JsonNode? node, int depth)
    {
        return node switch
        {
            null => "null",
            JsonObject value when depth > 0 => DescribeObject(value, depth),
            JsonObject => "object",
            JsonArray value when depth > 0 => DescribeArray(value, depth),
            JsonArray value => $"array[{value.Count}]",
            JsonValue value => value.GetValueKind().ToString(),
            _ => "unknown"
        };
    }

    private static string DescribeObject(JsonObject value, int depth)
    {
        const int maxProperties = 24;
        var properties = value
            .Take(maxProperties)
            .Select(property =>
                $"{SanitizePropertyName(property.Key)}:{DescribeNode(property.Value, depth - 1)}")
            .ToList();
        if (value.Count > maxProperties)
        {
            properties.Add("...");
        }

        return string.Concat("object{", string.Join('|', properties), "}");
    }

    private static string DescribeArray(JsonArray value, int depth)
    {
        var first = value.FirstOrDefault();
        return first is null
            ? $"array[{value.Count}]"
            : $"array[{value.Count}]<{DescribeNode(first, depth - 1)}>";
    }

    private static string SanitizePropertyName(string name) =>
        new(
            name.Take(48)
                .Select(character =>
                    char.IsLetterOrDigit(character) || character is '_' or '-'
                        ? character
                        : '?')
                .ToArray());

    private static string SanitizeLogValue(string value) =>
        new(
            value
                .Take(128)
                .Select(character =>
                    char.IsControl(character) ? '?' : character)
                .ToArray());

    private static string Limit(string value, int maxLength) =>
        value.Length <= maxLength
            ? value
            : string.Concat(value.AsSpan(0, maxLength - 3), "...");

    private sealed record BattleCaptureSummary(
        int? StageId,
        int? DeckId,
        int? SkipNum,
        string CanonicalBodySha256,
        string Keys,
        string Shape);
}
