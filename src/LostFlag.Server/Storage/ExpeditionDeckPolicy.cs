using System.Text.Json.Nodes;
using LostFlag.Server.Protocol;

namespace LostFlag.Server.Storage;

internal static class ExpeditionDeckPolicy
{
    public const string Revision = "expedition-decks-local/v1";

    // Native SaveDeckRequestData emits only dirty, non-running decks. Missing IDs
    // must survive. Nine empty position/four empty equipment placeholders are legal.
    public static IReadOnlyList<PlayerDeckRecord> Parse(JsonNode? node, int ruinId = 0,
        bool allowAutomaticExpeditionIds = false)
    {
        if (node is not JsonArray decks || decks.Count > 7) throw Invalid("deck_list");
        var ids = new HashSet<int>();
        var result = new List<PlayerDeckRecord>();
        foreach (var value in decks)
        {
            if (value is not JsonObject deck || !Keys(deck, "deck_id", "positions", "auto_settings", "ruin_id")) throw Invalid("deck_fields");
            var id = Number(deck["deck_id"]);
            if (!(id is >= 1 and <= 7 || allowAutomaticExpeditionIds && id is >= 11 and <= 17) ||
                !ids.Add(id)) throw Invalid("deck_id");
            if (Number(deck["ruin_id"]) != ruinId) throw Invalid("ruin_id");
            if (deck["positions"] is not JsonArray positions || positions.Count > 9) throw Invalid("position_list");
            var occupied = new List<PlayerDeckPositionRecord>();
            var seenPositions = new HashSet<int>();
            var units = new HashSet<int>();
            var gearIds = new HashSet<int>();
            foreach (var row in positions)
            {
                if (row is not JsonObject p || !Keys(p, "pos", "unit_id", "equipments")) throw Invalid("position_fields");
                var pos = Number(p["pos"]);
                var unitId = Number(p["unit_id"]);
                if (pos is < 1 or > 9 || !seenPositions.Add(pos)) throw Invalid("position_id");
                if (unitId < 0) throw Invalid("unit_id");
                if (p["equipments"] is not JsonArray equipment || equipment.Count > 4) throw Invalid("equipment_list");
                var gear = new List<PlayerDeckEquipmentRecord>();
                var slots = new HashSet<int>();
                foreach (var item in equipment)
                {
                    if (item is not JsonObject g || !Keys(g, "slot", "auth_id")) throw Invalid("equipment_fields");
                    var slot = Number(g["slot"]);
                    var authId = Number(g["auth_id"]);
                    if (slot is < 1 or > 4 || !slots.Add(slot)) throw Invalid("equipment_slot");
                    if (authId < 0) throw Invalid("equipment_auth_id");
                    if (authId == 0) continue;
                    if (unitId == 0 || !gearIds.Add(authId)) throw Invalid("equipment_assignment");
                    gear.Add(new(slot, authId));
                }
                if (unitId == 0) continue;
                if (!units.Add(unitId)) throw Invalid("duplicate_unit");
                occupied.Add(new(pos, unitId, gear.OrderBy(g => g.Slot).ToArray()));
            }
            if (occupied.Count > PermanentExpeditionPolicy.MaxParticipants) throw Invalid("participant_limit");
            result.Add(new(id, occupied.OrderBy(p => p.Pos).ToArray()) { AutoSettings = ParseAuto(deck["auto_settings"]) });
        }
        return result.OrderBy(d => d.DeckId).ToArray();
    }

    private static PlayerDeckAutoSettings? ParseAuto(JsonNode? node)
    {
        if (node is null) return null;
        if (node is not JsonObject a || !Keys(a, "auto_timeline", "auto_loop_start", "auto_loop_end", "auto_timeline_skip_setting") ||
            a["auto_timeline"] is not JsonArray rows || rows.Count != 24) throw InvalidAuto();
        var start = Number(a["auto_loop_start"]);
        var end = Number(a["auto_loop_end"]);
        var skip = Number(a["auto_timeline_skip_setting"]);
        if (start is < 1 or > 24 || end < start || end > 24 || skip is < 0 or > 1) throw InvalidAuto();
        var ids = new HashSet<int>();
        var result = new List<PlayerDeckAutoEntry>();
        foreach (var row in rows)
        {
            if (row is not JsonObject entry || !Keys(entry, "id", "pos", "auto_setting")) throw InvalidAuto();
            var id = Number(entry["id"]);
            var pos = Number(entry["pos"]);
            var setting = Number(entry["auto_setting"]);
            if (id is < 1 or > 24 || !ids.Add(id) || pos is < 0 or > 9 || setting is < 10 or > 14) throw InvalidAuto();
            result.Add(new(id, pos, setting));
        }
        return new(result.OrderBy(e => e.Id).ToArray(), start, end, skip);
    }

    private static int Number(JsonNode? node) => node is JsonValue v && v.TryGetValue<int>(out var n) ? n : -1;
    private static bool Keys(JsonObject o, params string[] keys) => o.Count == keys.Length && keys.All(o.ContainsKey);
    private static ProtocolException Invalid(string rule) => new("invalid_expedition_deck", "远征编队格式不正确，请重新选择角色和装备。")
    {
        DiagnosticRule = "expedition_deck." + rule
    };
    private static ProtocolException InvalidAuto() => new("invalid_expedition_auto_settings", "远征自动连击设置不正确，请重新设置。");
}
