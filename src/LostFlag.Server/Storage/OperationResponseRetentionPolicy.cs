using System.Text.Json;

using LostFlag.Server.Protocol;

namespace LostFlag.Server.Storage;

// Storage-only tombstone: preserve settlement identity without retaining the payload.
// Deploy readers before enabling cleanup; rollback binaries must understand it too.
internal static class OperationResponseRetentionPolicy
{
    internal const string ExpiredResponse = "{\"$lostflag_operation_response_expired\":1}";

    internal static string? RequireAvailable(string? response)
    {
        if (IsExpiredResponse(response))
            throw new ProtocolException("operation_conflict", "该操作已完成，历史结果已过期，请刷新页面。");
        return response;
    }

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
            return property.NameEquals("$lostflag_operation_response_expired") &&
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
