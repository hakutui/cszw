using System.Globalization;
using System.Text.Json.Nodes;

namespace LostFlag.Server.Protocol;

// Diagnostic hints supplied by the client, never identity or access-control evidence.
public sealed record ClientDeviceDiagnostic(int? Sdk, string Os, string Manufacturer,
    string Model, string Abi, string Environment, string Evidence)
{
    internal static readonly object ContextKey = new();
    public static ClientDeviceDiagnostic Unknown { get; } = new(null, "unknown", "unknown",
        "unknown", "unknown", "unknown", "legacy_or_invalid");

    internal static ClientDeviceDiagnostic Read(JsonNode? node)
    {
        if (node is not JsonValue value || !value.TryGetValue<string>(out var text) ||
            text is null || text.Length > 512 || text.Any(c => c < 32 || c > 126)) return Unknown;
        var parts = text.Split('|');
        if (parts.Length != 8 || parts[0] != "v1") return Unknown;
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var part in parts.Skip(1))
        {
            var separator = part.IndexOf('=');
            if (separator < 1 || !fields.TryAdd(part[..separator], part[(separator + 1)..])) return Unknown;
        }
        var keys = new[] { "sdk", "os", "manufacturer", "model", "abi", "environment", "evidence" };
        if (keys.Any(k => !fields.ContainsKey(k)) || fields.Count != keys.Length ||
            !int.TryParse(fields["sdk"], NumberStyles.None, CultureInfo.InvariantCulture, out var sdk) ||
            sdk is < 1 or > 100 || !Safe(fields["os"], 32) || !Safe(fields["manufacturer"], 48) ||
            !Safe(fields["model"], 64) || !Safe(fields["abi"], 64) || !Safe(fields["evidence"], 80) ||
            fields["environment"] is not ("emulator_likely" or "physical_likely" or "unknown")) return Unknown;
        return new(sdk, fields["os"], fields["manufacturer"], fields["model"], fields["abi"],
            fields["environment"], fields["evidence"]);
    }

    private static bool Safe(string value, int limit) => value.Length is > 0 && value.Length <= limit &&
        value.All(c => char.IsAsciiLetterOrDigit(c) || "_. ,:/+()-".Contains(c));

    internal static ClientDeviceDiagnostic Get(HttpContext context) =>
        context.Items.TryGetValue(ContextKey, out var value) && value is ClientDeviceDiagnostic device ? device : Unknown;
}
