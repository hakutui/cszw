using System.Globalization;
using System.Text.Json.Nodes;
using LostFlag.Server.Protocol;

namespace LostFlag.Server.Endpoints;

internal static class MirrorBusinessError
{
    public static string Message(ProtocolException exception, JsonObject request, JsonObject response)
    {
        if (!exception.Code.EndsWith("_equipped", StringComparison.Ordinal) ||
            response["lostflag_equipment_usage"] is not JsonValue snapshot ||
            !snapshot.TryGetValue<string>(out var text)) return exception.Message;
        var ids = new HashSet<int>();
        foreach (var key in new[] { "material_auth_ids", "auth_ids", "equipment_auth_ids" })
            if (request[key] is JsonArray rows)
                foreach (var row in rows)
                    if (int.TryParse(row?.ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out var id)) ids.Add(id);
        var parts = text.Split('|');
        if (parts.Length != 4) return exception.Message;
        var mask = 0;
        foreach (var row in parts[3].Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var fields = row.Split(',');
            if (fields.Length == 3 && int.TryParse(fields[0], out var id) && ids.Contains(id) &&
                int.TryParse(fields[1], out var usage)) mask |= usage;
        }
        if (mask == 0) return exception.Message;
        string[] names = ["普通编队", "助战", "遗迹编队", "远征（运行中或待领取）", "出征", "遗迹战斗",
            "遗迹探索", "调伏战斗", "封灭战斗", "救援请求", "救援派遣"];
        var active = names.Where((_, index) => (mask & (1 << index)) != 0);
        return "所选镜子正在用于：" + string.Join("、", active) + "。可以作为养成目标，但不能作为素材、出售或入库；请先解除对应编队／助战，或结束并领取对应玩法。";
    }

    // Only expected player-state rejections may stay on the current screen.
    // Authentication, request shape, replay conflicts and persistence failures
    // retain their existing error path.
    public static bool IsRecoverable(string? path, string code)
    {
        var route = path?.StartsWith("/api0000/", StringComparison.Ordinal) == true
            ? path[9..] : path?.StartsWith("/api/", StringComparison.Ordinal) == true ? path[5..] : null;
        return route switch
        {
            "equipment/enhance" => code is "equipment_enhance_material_equipped" or
                "equipment_enhance_material_locked" or "equipment_enhance_material_state_unsupported" or
                "equipment_enhance_in_warehouse" or "equipment_enhance_not_owned" or
                "equipment_enhance_target_at_cap" or "equipment_enhance_growth_insufficient",
            "equipment/extend" => code is "equipment_extend_material_equipped" or
                "equipment_extend_material_locked" or "equipment_extend_material_state_unsupported" or
                "equipment_extend_in_warehouse" or "equipment_extend_not_owned" or
                "equipment_extend_target_at_cap" or "equipment_extend_growth_insufficient" or
                "equipment_extend_material_mismatch",
            "equipment/sale" => code is "equipment_sale_equipped" or "equipment_sale_locked" or
                "equipment_sale_in_warehouse" or "equipment_sale_not_owned" or
                "equipment_sale_state_unsupported" or "equipment_sale_growth_insufficient",
            "equipment/bulk_sale" => code is "equipment_bulk_sale_refresh" or "equipment_bulk_sale_empty",
            "warehouse/stock" => code is "warehouse_equipment_equipped" or "warehouse_equipment_not_owned" or
                "warehouse_equipment_already_stored",
            "warehouse/take_out" => code is "warehouse_equipment_not_owned" or "warehouse_equipment_not_stored",
            _ => false
        };
    }
}
