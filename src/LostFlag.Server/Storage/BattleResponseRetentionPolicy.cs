using System.Text.Json;

namespace LostFlag.Server.Storage;

// Storage-only tombstone: preserve settlement identity without retaining the payload.
// Deploy readers before enabling cleanup; rollback binaries must understand it too.
internal static class BattleResponseRetentionPolicy
{
    internal const string ExpiredResponse = "{\"$lostflag_battle_response_expired\":1}";

    internal static bool IsExpiredResponse(string? response)
    {
        if (string.IsNullOrEmpty(response) || response.Length > 256)
            return false;
        try
        {
            using var document = JsonDocument.Parse(response);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                return false;
            var properties = document.RootElement.EnumerateObject();
            if (!properties.MoveNext()) return false;
            var property = properties.Current;
            return property.NameEquals("$lostflag_battle_response_expired") &&
                property.Value.ValueKind == JsonValueKind.Number &&
                property.Value.TryGetInt32(out var version) && version == 1 &&
                !properties.MoveNext();
        }
        catch (JsonException)
        {
            return false;
        }
    }
}
