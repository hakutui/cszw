using System.Globalization;
using System.Text.Json.Nodes;
using LostFlag.Server.Configuration;

namespace LostFlag.Server.Application;

/// <summary>Installation is local; published selection IDs remain server owned.</summary>
internal static class MusicPackProtocolProjection
{
    public static JsonObject Catalog() => new()
    {
        ["schema_version"] = "lostflag-music-catalog/v1",
        ["tracks"] = new JsonArray(MusicPackCatalog.Tracks.Select(track => (JsonNode?)new JsonObject
        {
            ["item_id"] = track.ItemId, ["effect_id"] = track.EffectId,
            ["pack_id"] = track.PackId, ["name"] = track.Name
        }).ToArray())
    };

    public static JsonObject Apply(JsonObject source, int clientVersion)
    {
        var body = (JsonObject)source.DeepClone();
        ApplyOwned(body, clientVersion);
        return body;
    }

    internal static void ApplyOwned(JsonObject body, int clientVersion)
    {
        if (clientVersion >= MusicPackCatalog.MinimumClientVersion)
        {
            // Preload/home feed the native media picker through user_items.
            // These public optional rows are response-only, not persisted grants.
            if (body["user_items"] is JsonArray items)
            {
                var existing = items.OfType<JsonObject>().Select(item => Id(item["item_id"])).ToHashSet();
                foreach (var id in MusicPackCatalog.ItemIds.Where(id => !existing.Contains(id)))
                    items.Add(new JsonObject
                    {
                        ["item_id"] = id.ToString(CultureInfo.InvariantCulture), ["item_num"] = "1"
                    });
            }
            if (body["user_item_list"] is JsonObject list && list["bgm"] is JsonArray bgms)
            {
                var existing = bgms.Select(Id).ToHashSet();
                foreach (var id in MusicPackCatalog.ItemIds.Where(id => !existing.Contains(id)))
                    bgms.Add(id.ToString(CultureInfo.InvariantCulture));
            }
            return;
        }

        // Compatibility Master rows preserve the real title/effect for viewing
        // existing selections. Missing optional audio is silent in native home/profile;
        // only selectable DLC inventory must remain hidden on older clients.
        Visit(body);
    }

    private static int Id(JsonNode? node) => int.TryParse(node?.ToString(), out var value) ? value : 0;
    private static void Visit(JsonNode node)
    {
        if (node is JsonObject value)
        {
            foreach (var pair in value.ToArray())
            {
                if (pair.Key == "bgm" && pair.Value is JsonArray bgms)
                {
                    for (var i = bgms.Count - 1; i >= 0; i--)
                        if (MusicPackCatalog.Contains(Id(bgms[i]))) bgms.RemoveAt(i);
                }
                else if (pair.Key == "user_items" && pair.Value is JsonArray items)
                {
                    for (var i = items.Count - 1; i >= 0; i--)
                        if (items[i] is JsonObject item && MusicPackCatalog.Contains(Id(item["item_id"]))) items.RemoveAt(i);
                }
                else if (pair.Value is JsonObject or JsonArray) Visit(pair.Value);
            }
        }
        else if (node is JsonArray values)
            foreach (var child in values.Where(child => child is not null)) Visit(child!);
    }
}
