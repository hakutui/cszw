using System.Text.Json.Nodes;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;

namespace LostFlag.Server.Application;

// Native compatibility only: this never replaces session or purchase validation.
internal static class Client195PatchCompatibility
{
    internal const string Marker = "7.4.0+lf195p1";
    internal const string NpcMarker = "npcr1";
    // The shipped 1.9.7 APK uses protocol versionCode 221. Future codes retain it.
    internal static bool SupportsRuinRescue(ProtocolRequest request) => request.IsEncrypted &&
        request.ClientVersion >= 221;
    internal static bool SupportsNpc(ProtocolRequest request) => request.IsEncrypted &&
        request.ClientVersion >= 219 && request.Header.NpcRescueVersion == NpcMarker;
    internal static bool SupportsPatch(ProtocolRequest request) => request.IsEncrypted &&
        request.ClientVersion >= 218 && request.Header.AppVersion == Marker;

    internal static void RequirePatch(ProtocolRequest request)
    {
        if (!SupportsPatch(request))
            throw new ProtocolException("client195_patch_required", "请下载195更新补丁，完全退出游戏后重新打开。");
    }

    internal static void Project(ProtocolRequest request, JsonObject body)
    {
        if (!SupportsRuinRescue(request))
        {
            if (body["game_settings"] is JsonArray settings)
                for (var i = settings.Count - 1; i >= 0; i--)
                    if (settings[i]?["key_category"]?.ToString() == "rescue_category_start_date" &&
                        settings[i]?["key_id"]?.ToString() == "3") settings.RemoveAt(i);
            // Discovery lists must not offer Exploration orders to older clients.
            // Accepted-order detail and settlement stay available for safe cleanup.
            var settlementDetail = request.RequestPath.EndsWith("/rescue/request_result_list", StringComparison.Ordinal) ||
                request.RequestPath.EndsWith("/rescue/requested_request_detail", StringComparison.Ordinal);
            foreach (var key in new[] { "rescue_requests", "user_rescue_requests" })
            {
                if (settlementDetail && key == "rescue_requests") continue;
                if (body[key] is JsonArray rows)
                    for (var i = rows.Count - 1; i >= 0; i--)
                        if (rows[i]?["target_battle_category"]?.ToString() == "3") rows.RemoveAt(i);
            }
            if (body["user_rescue_request_records"] is JsonArray records)
                for (var i = records.Count - 1; i >= 0; i--)
                    if (int.TryParse(records[i]?["rescue_request_setting_id"]?.ToString(), out var id) &&
                        NativeRescueRequestSettingCatalog.Instance.TryGetPublished(true, id, out var setting, true) &&
                        setting!.BattleCategory == 3) records.RemoveAt(i);
        }
        if (SupportsPatch(request)) return;
        if (body["user_trainings"] is JsonArray stages)
            for (var i = stages.Count - 1; i >= 0; i--)
                if (stages[i]?["stage_id"]?.ToString() == "404") stages.RemoveAt(i);
        if (body["released_training_ids"] is JsonArray ids)
            for (var i = ids.Count - 1; i >= 0; i--)
                if (ids[i]?.ToString() == "404") ids.RemoveAt(i);
    }
}
