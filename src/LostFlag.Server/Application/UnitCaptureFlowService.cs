using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using LostFlag.Server.Configuration;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Microsoft.Extensions.Options;

namespace LostFlag.Server.Application;

/// <summary>
/// Evidence-only boundary for unit-progression slices. The client request is
/// authenticated and decrypted, but no skill point, item, or unit state is
/// mutated until the real request and response semantics are proven.
/// </summary>
public sealed class UnitCaptureFlowService(
    IPlayerStore playerStore,
    UnitCaptureArtifactWriter artifactWriter,
    IOptions<UnitOptions> optionsAccessor,
    ILogger<UnitCaptureFlowService> logger)
{
    private readonly UnitOptions options = optionsAccessor.Value;

    public Task<FlowResponse> CaptureSkillLevelUpAsync(
        ProtocolRequest request,
        CancellationToken cancellationToken) =>
        CaptureAsync("skill_level_up", request, cancellationToken);

    public Task<FlowResponse> CaptureUseExpItemsAsync(
        ProtocolRequest request,
        CancellationToken cancellationToken) =>
        CaptureAsync("use_exp_items", request, cancellationToken);

    public Task<FlowResponse> CaptureRankUpAsync(
        ProtocolRequest request,
        CancellationToken cancellationToken) =>
        CaptureAsync("rank_up", request, cancellationToken);

    public Task<FlowResponse> CapturePromotionAsync(
        ProtocolRequest request,
        CancellationToken cancellationToken) =>
        CaptureAsync("promotion", request, cancellationToken);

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
                "A valid login session is required for unit request capture.");
        }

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
                "The unit request session is not valid.");
        }

        if (!options.IsCaptureEnabled(operation))
        {
            throw new ProtocolException(
                "unit_capture_disabled",
                "The local service has not enabled unit request capture.");
        }

        if (!request.IsEncrypted || request.DecryptedBody is null)
        {
            throw new ProtocolException(
                "unit_capture_requires_encryption",
                "Unit request capture requires an encrypted protocol body.");
        }

        await artifactWriter.WriteAsync(
            operation,
            request.RequestPath,
            request.DecryptedBody,
            authorizedPlayer.UserId,
            cancellationToken);

        var summary = BuildSummary(request.Body);
        logger.LogWarning(
            "Unit capture pending path={Path} operation={Operation} user_id={UserId} " +
            "unit_id={UnitId} rank={Rank} skill_slot={SkillSlot} use_skill_pt={UseSkillPt} " +
            "canonical_body_sha256={CanonicalBodySha256} keys={Keys} shape={Shape}",
            Limit(SanitizeLogValue(request.RequestPath), 128),
            operation,
            authorizedPlayer.UserId,
            summary.UnitId?.ToString(CultureInfo.InvariantCulture) ?? "(missing)",
            summary.Rank?.ToString(CultureInfo.InvariantCulture) ?? "(missing)",
            summary.SkillSlot?.ToString(CultureInfo.InvariantCulture) ?? "(missing)",
            summary.UseSkillPoint?.ToString(CultureInfo.InvariantCulture) ?? "(missing)",
            summary.CanonicalBodySha256,
            summary.Keys,
            summary.Shape);

        throw new ProtocolException(
            "unit_capture_pending",
            "The local service captured this unit request, but unit progression is not enabled yet.");
    }

    private static UnitCaptureSummary BuildSummary(JsonObject body)
    {
        var canonicalBody = body.ToJsonString();
        var bodySha256 = Convert.ToHexString(
                SHA256.HashData(Encoding.UTF8.GetBytes(canonicalBody)))
            .ToLowerInvariant();

        return new UnitCaptureSummary(
            FindIntScalar(body, "unit_id"),
            FindIntScalar(body, "rank"),
            FindIntScalar(body, "skill_slot"),
            FindIntScalar(body, "use_skill_pt"),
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

    private static int? FindIntScalar(JsonNode node, string propertyName, int depth = 0)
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
                    int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out integer))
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

    private static string DescribeNode(JsonNode? node, int depth) =>
        node switch
        {
            null => "null",
            JsonObject value when depth > 0 => DescribeObject(value, depth),
            JsonObject => "object",
            JsonArray value when depth > 0 => DescribeArray(value, depth),
            JsonArray value => $"array[{value.Count}]",
            JsonValue value => value.GetValueKind().ToString(),
            _ => "unknown"
        };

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
                .Select(character => char.IsControl(character) ? '?' : character)
                .ToArray());

    private static string Limit(string value, int maxLength) =>
        value.Length <= maxLength
            ? value
            : string.Concat(value.AsSpan(0, maxLength - 3), "...");

    private sealed record UnitCaptureSummary(
        int? UnitId,
        int? Rank,
        int? SkillSlot,
        int? UseSkillPoint,
        string CanonicalBodySha256,
        string Keys,
        string Shape);
}
