using System.Text.Json.Nodes;
using LostFlag.Server.Protocol;

namespace LostFlag.Server.Storage;

// Selection only. The owner loader, never these uploaded stats, supplies the frozen support.
internal sealed record ExpeditionMercenarySelection(int OwnerUserId, int MercenaryId, int AuthId, int UnitId, int Position);

internal static class ExpeditionMercenaryPolicy
{
    public const string Revision = "mercenary-expedition-local/v1";
    public const int CompletionCoin = 1000;

    public static ExpeditionMercenarySelection? Parse(JsonObject body)
    {
        foreach (var legacy in new[] { "mercenaryData", "originalMercenaryData", "mercenaryUseInfo" })
            if (!Empty(body[legacy])) throw Invalid();
        var info = body["mercenary_info"];
        var original = body["original_mercenary_info"];
        var use = body["mercenary_use_info"];
        if (Empty(info) && Empty(original) && Empty(use)) return null;
        if (info is not JsonObject current || use is not JsonObject identity || identity.Count != 4 ||
            !Int(identity["user_id"], out var owner) || owner <= 0 ||
            !Int(identity["mercenary_id"], out var slot) || slot is < 1 or > 3 ||
            !Int(identity["auth_id"], out var auth) || auth <= 0 ||
            !Int(identity["pos"], out var position) || position is < 1 or > 9 ||
            !Int(current["unit_id"], out var unit) || unit <= 0)
            throw Invalid();
        if (original is not null && (original is not JsonObject originalInfo ||
            !Int(originalInfo["unit_id"], out var originalUnit) || originalUnit != unit)) throw Invalid();
        return new(owner, slot, auth, unit, position);
    }

    public static void Validate(ExpeditionMercenarySelection selection, long borrower)
    {
        if (selection.OwnerUserId <= 0 || selection.OwnerUserId == borrower ||
            selection.MercenaryId is < 1 or > 3 || selection.AuthId <= 0 || selection.UnitId <= 0 ||
            selection.Position is < 1 or > 9) throw Invalid();
    }

    public static void ValidateParty(PlayerDeckRecord deck, ExpeditionMercenarySelection? guest)
    {
        // Native automatic dispatch counts up to five owned units separately
        // from its one guest slot. The guest is not an owned deck participant.
        var count = deck.Positions.Count + (guest is null ? 0 : 1);
        var rule = count < 1 || deck.Positions.Count > PermanentExpeditionPolicy.MaxParticipants
            ? "participant_limit"
            : guest is not null && deck.Positions.Any(p => p.Pos == guest.Position)
                ? "support_position"
                : guest is not null && deck.Positions.Any(p => p.UnitId == guest.UnitId)
                    ? "support_unit" : null;
        if (rule is not null)
            throw new ProtocolException("invalid_expedition_deck", "远征最多5名自有角色及1名支援，支援不能与已有位置或角色重复。")
            {
                DiagnosticRule = "expedition_deck." + rule
            };
    }

    private static bool Empty(JsonNode? value) => value is null or JsonObject { Count: 0 } or JsonArray { Count: 0 };
    private static bool Int(JsonNode? value, out int result)
    {
        result = 0;
        return value is JsonValue number && number.TryGetValue(out result);
    }
    private static ProtocolException Invalid() => new("invalid_expedition_mercenary", "远征支援选择已失效，请重新选择支援。");
}
