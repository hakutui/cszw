namespace LostFlag.Server.Endpoints;

internal static class RescueBusinessError
{
    // Expected commission invalidation, publication eligibility and pending-commission ruin-start failures
    // can close the native error dialog. Authentication, malformed requests, missing catalog
    // data, operation conflicts and persistence failures retain their error path.
    public static bool IsRecoverable(string? path, string code) =>
        ((path is "/api/ruin/battle_start" or "/api0000/ruin/battle_start") &&
            code == "rescue_request_in_progress") ||
        ((path is "/api/rescue/battle_start" or "/api0000/rescue/battle_start" or
            "/api/rescue/save_decks" or "/api0000/rescue/save_decks") &&
            (code is "rescue_mercenary_unavailable" or "rescue_request_missing" or "rescue_request_unavailable")) ||
        ((path is "/api/rescue/battle_start" or "/api0000/rescue/battle_start") &&
            code == "rescue_mercenary_cooldown") ||
        ((path is "/api/rescue/post_request" or "/api0000/rescue/post_request") &&
        (code is "rescue_target_already_cleared" or "rescue_target_not_veryhard" or
            "rescue_target_locked" or "rescue_target_unavailable" or
            "rescue_request_already_succeeded" or "rescue_request_in_progress"));
}
