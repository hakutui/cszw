using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Nodes;
using LostFlag.Server.Protocol;

namespace LostFlag.Server.Diagnostics;

// Only this finite vocabulary crosses the anonymous diagnostics boundary. Never add
// exception text, request addresses, credentials, player identifiers, or raw logs.
public sealed record ClientErrorReport(
    [property: JsonPropertyName("schema_version")] int SchemaVersion,
    [property: JsonPropertyName("report_id")] Guid ReportId,
    [property: JsonPropertyName("installation_id")] Guid InstallationId,
    [property: JsonPropertyName("occurred_at_unix_ms")] long OccurredAtUnixMs,
    [property: JsonPropertyName("client_version")] string ClientVersion,
    [property: JsonPropertyName("module_revision")] string ModuleRevision,
    [property: JsonPropertyName("source")] string Source,
    [property: JsonPropertyName("error_code")] string ErrorCode,
    [property: JsonPropertyName("protocol_code")] string ProtocolCode,
    [property: JsonPropertyName("text_length")] int TextLength,
    [property: JsonPropertyName("http408")] bool Http408,
    [property: JsonPropertyName("client_device")] string ClientDevice = "unknown")
{
    public const int MaximumBodyBytes = 4096;
    public static readonly TimeSpan Retention = TimeSpan.FromHours(72);
    public static readonly TimeSpan MaximumFutureSkew = TimeSpan.FromMinutes(5);

    private static readonly string[] FieldNames =
    [
        "schema_version", "report_id", "installation_id", "occurred_at_unix_ms",
        "client_version", "module_revision", "source", "error_code",
        "protocol_code", "text_length", "http408", "client_device"
    ];

    public bool HasValidTime(DateTimeOffset now) =>
        OccurredAtUnixMs > now.Subtract(Retention).ToUnixTimeMilliseconds() &&
        OccurredAtUnixMs <= now.Add(MaximumFutureSkew).ToUnixTimeMilliseconds();

    public static bool TryParse(ReadOnlyMemory<byte> body, DateTimeOffset now, out ClientErrorReport? report,
        bool allowAuthenticated = false)
    {
        report = null;
        if (body.Length is 0 or > MaximumBodyBytes)
            return false;

        try
        {
            using var document = JsonDocument.Parse(body, new JsonDocumentOptions { MaxDepth = 3 });
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return false;

            var seen = 0;
            foreach (var property in root.EnumerateObject())
            {
                var index = Array.IndexOf(FieldNames, property.Name);
                if (index < 0 || (seen & (1 << index)) != 0)
                    return false;
                seen |= 1 << index;
            }
            const int requiredFields = (1 << 11) - 1;
            if ((seen & requiredFields) != requiredFields)
                return false;

            if (!root.GetProperty("schema_version").TryGetInt32(out var schema) || schema != 1 ||
                !TryGuid(root.GetProperty("report_id"), out var reportId) ||
                !TryGuid(root.GetProperty("installation_id"), out var installationId) ||
                !root.GetProperty("occurred_at_unix_ms").TryGetInt64(out var occurredAt) ||
                !root.GetProperty("text_length").TryGetInt32(out var textLength) ||
                textLength is < 0 or > 1_048_576)
                return false;

            var clientVersion = root.GetProperty("client_version").GetString();
            var moduleRevision = root.GetProperty("module_revision").GetString();
            var source = root.GetProperty("source").GetString();
            var errorCode = root.GetProperty("error_code").GetString();
            var protocolCode = root.GetProperty("protocol_code").GetString();
            var http408 = root.GetProperty("http408");
            var normalSource = source is "ui" or "protocol";
            var authenticatedSource = allowAuthenticated && (source is "device" or "unity");
            var normalCode = errorCode is "E101" or "E102" or "E103" or "E104" or "E105" or "E106" or "E107" or "E199";
            if (clientVersion is not ("1.9.6" or "1.9.7") ||
                (moduleRevision != "error-reports-v1" && !(allowAuthenticated && moduleRevision == "error-reports-v2")) ||
                (!normalSource && !authenticatedSource) ||
                !(normalCode && source != "device" || allowAuthenticated && source == "device" && errorCode == "none") ||
                !IsProtocolCode(protocolCode) ||
                http408.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                return false;

            var device = "unknown";
            if (root.TryGetProperty("client_device", out var deviceElement))
            {
                if (deviceElement.ValueKind != JsonValueKind.String || deviceElement.GetString() is not { Length: <= 512 } text)
                    return false;
                if (ClientDeviceDiagnostic.Read(JsonValue.Create(text)) != ClientDeviceDiagnostic.Unknown)
                    device = text;
            }
            var candidate = new ClientErrorReport(schema, reportId, installationId, occurredAt,
                clientVersion, moduleRevision, source!, errorCode!, protocolCode!, textLength, http408.GetBoolean(), device);
            if (!candidate.HasValidTime(now))
                return false;
            report = candidate;
            return true;
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException or FormatException)
        {
            return false;
        }
    }

    private static bool TryGuid(JsonElement value, out Guid guid)
    {
        guid = Guid.Empty;
        return value.ValueKind == JsonValueKind.String &&
            Guid.TryParseExact(value.GetString(), "D", out guid) && guid != Guid.Empty;
    }

    private static bool IsProtocolCode(string? value) =>
        value is "none" or "business" ||
        value is { Length: >= 1 and <= 8 } && value.All(character => character is >= '0' and <= '9');
}
