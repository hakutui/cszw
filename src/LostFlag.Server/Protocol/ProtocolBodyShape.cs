using System.Text.Json.Nodes;

namespace LostFlag.Server.Protocol;

/// <summary>
/// Describes a request body by its structure alone — property names, JSON value
/// kinds, array lengths — and never by its values.
///
/// Every invalid_*_body rejection is a disagreement between what the native
/// client sends and what a flow service expects, and the logs so far recorded
/// only the error code: enough to know a request was refused, not enough to know
/// which key or which value kind caused it. Reconstructing the body from
/// decompiled WebApiHelper signatures has been wrong more than once, so the
/// shape the device actually sent has to be observable.
///
/// Values are deliberately excluded. A shape is diagnostic; the payload is
/// player data and must never reach a log line.
/// </summary>
internal static class ProtocolBodyShape
{
    private const int MaxDescriptionLength = 512;

    private const int MaxProperties = 12;

    private const int MaxPropertyNameLength = 48;

    private const int MaxDepth = 4;

    public static string Describe(JsonObject? body)
    {
        if (body is null)
        {
            return "null";
        }

        var description = DescribeObject(body, MaxDepth);
        return description.Length <= MaxDescriptionLength
            ? description
            : string.Concat(description.AsSpan(0, MaxDescriptionLength - 3), "...");
    }

    private static string DescribeObject(JsonObject body, int depth)
    {
        var properties = body
            .Take(MaxProperties)
            .Select(property =>
                $"{SanitizePropertyName(property.Key)}:{DescribeNode(property.Value, depth - 1)}")
            .ToList();
        if (body.Count > MaxProperties)
        {
            properties.Add("...");
        }

        return string.Concat("object{", string.Join('|', properties), "}");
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

    private static string DescribeArray(JsonArray values, int depth)
    {
        var first = values.FirstOrDefault();
        return first is null
            ? $"array[{values.Count}]"
            : $"array[{values.Count}]<{DescribeNode(first, depth - 1)}>";
    }

    /// <summary>
    /// Keeps a hostile key name from forging log structure. Anything outside the
    /// character set a real property uses becomes '?'.
    /// </summary>
    private static string SanitizePropertyName(string name) =>
        new(
            name.Take(MaxPropertyNameLength)
                .Select(character =>
                    char.IsLetterOrDigit(character) || character is '_' or '-'
                        ? character
                        : '?')
                .ToArray());
}
