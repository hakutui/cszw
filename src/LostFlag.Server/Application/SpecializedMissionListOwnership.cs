using System.Text.Json.Nodes;
using LostFlag.Server.Storage;

namespace LostFlag.Server.Application;

internal static class SpecializedMissionListOwnership
{
    // Claims route catalog-owned IDs here even outside their publication window.
    // Remove shadow rows before projecting the authoritative progress and status.
    internal static void RemoveOwnedRows(JsonObject body, SpecializedGameplayMissionCatalog catalog)
    {
        if (body["missions"] is not JsonObject categories) return;
        foreach (var category in categories)
        {
            if (category.Value is not JsonArray rows) continue;
            for (var i = rows.Count - 1; i >= 0; i--)
                if (int.TryParse(rows[i]?["mission_id"]?.ToString(), out var id) && catalog.TryGet(id, out _))
                    rows.RemoveAt(i);
        }
    }
}
