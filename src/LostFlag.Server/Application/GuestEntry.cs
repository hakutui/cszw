using System.Text.Json.Nodes;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;

namespace LostFlag.Server.Application;

internal static class GuestEntry
{
    // The random guest ID is a save credential. Never derive it from hardware or log it.
    internal static async Task<(PlayerRecord Player, bool Issued)> ResolveAsync(
        IPlayerStore store, JsonObject body, CancellationToken ct)
    {
        var issued = !body.TryGetPropertyValue("uuid", out var value);
        string id;
        if (issued)
        {
            id = Guid.NewGuid().ToString("N");
        }
        else if (value is JsonValue text && text.TryGetValue<string>(out var supplied)
            && supplied is { Length: 32 or 36 } && Guid.TryParse(supplied, out var parsed) && parsed != Guid.Empty)
        {
            id = supplied;
        }
        else
        {
            throw new ProtocolException("invalid_uuid", "A valid guest UUID is required.");
        }
        return (await store.GetOrCreatePendingAsync(id, ct), issued);
    }
}
