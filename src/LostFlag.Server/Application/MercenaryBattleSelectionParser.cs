using System.Text.Json.Nodes;
using LostFlag.Server.Protocol;

namespace LostFlag.Server.Application;

// An untrusted selection, not a frozen character, ownership grant or authorization decision.
internal sealed record MercenaryBattleSelection(
    int Position, int UnitId, int OwnerUserId, int MercenaryId, int AuthId);

internal static class MercenaryBattleSelectionParser
{
    // Native guest entries deliberately carry unit_id=0 and equipments=[] outside mercenary.
    // Call before the ordinary owned-unit validator; the database loader supplies actual stats/gear.
    public static MercenaryBattleSelection Parse(JsonObject entry, long borrowerUserId)
    {
        if (borrowerUserId <= 0) throw InvalidSelection("guest_borrower");
        if (!ExactKeys(entry, "pos", "unit_id", "equipments", "mercenary"))
            throw InvalidSelection("guest_native_shape");
        if (!TryInt(entry["pos"], out var position) || position is < 1 or > 9)
            throw InvalidSelection("guest_position");
        if (!TryInt(entry["unit_id"], out var outerUnitId) || outerUnitId != 0 ||
            entry["equipments"] is not JsonArray { Count: 0 } ||
            entry["mercenary"] is not JsonObject guest ||
            guest.Count is not (4 or 5) ||
            guest.Any(field => field.Key is not ("user_id" or "mercenary_id" or "auth_id" or
                "mercenary_info" or "original_mercenary_info")))
            throw InvalidSelection("guest_native_shape");
        if (!TryInt(guest["user_id"], out var owner) || owner <= 0 || owner == borrowerUserId)
            throw InvalidSelection("guest_owner");
        if (!TryInt(guest["mercenary_id"], out var slot) || slot is < 1 or > 3)
            throw InvalidSelection("guest_slot");
        if (!TryInt(guest["auth_id"], out var authId) || authId <= 0)
            throw InvalidSelection("guest_auth");
        if (guest["mercenary_info"] is not JsonObject info ||
            !TryInt(info["unit_id"], out var unitId) || unitId <= 0)
        {
            throw InvalidSelection("guest_unit");
        }

        if (guest.TryGetPropertyValue("original_mercenary_info", out var original) &&
            (original is not JsonObject originalInfo ||
             !TryInt(originalInfo["unit_id"], out var originalUnitId) || originalUnitId != unitId))
        {
            throw InvalidSelection("guest_original");
        }

        // Deliberately do not deserialize incoming level/skills/equipment/power into authoritative
        // snapshots. Native request total_power is normally0; directory response power is not.
        // Current and original battle effects can differ, but both must select the same unit.
        return new MercenaryBattleSelection(position, unitId, owner, slot, authId);
    }

    private static bool TryInt(JsonNode? node, out int number)
    {
        number = 0;
        return node is JsonValue value && value.TryGetValue(out number);
    }

    private static bool ExactKeys(JsonObject value, params string[] names) =>
        value.Count == names.Length && names.All(value.ContainsKey);

    private static ProtocolException InvalidSelection(string rule) =>
        new("invalid_battle_start_mercenary", "支援角色选择已失效，请重新选择支援。") { DiagnosticRule = rule };
}
