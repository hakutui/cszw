using System.Text.Json.Nodes;
using LostFlag.Server.Storage;
using Npgsql;

namespace LostFlag.Server.Application;

internal sealed partial class SpecializedGameplayFlowService
{
    private static IReadOnlyList<MercenaryBattleSelection> RequestMercenaries(string route, JsonObject body, long user)
    {
        if (route is not ("totalwar_battle_start" or "raid_battle_start" or "raid_battle_skip")) return [];
        var result = new List<MercenaryBattleSelection>();
        if (route == "totalwar_battle_start")
        {
            if (body["deck"]?["positions"] is not JsonArray positions) throw GameplayMercenarySelection.Invalid("guest_positions_shape");
            return GameplayMercenarySelection.Reconcile(body, positions, user) is { } selection ? [selection] : [];
        }
        if (route == "raid_battle_skip" && GameplayMercenarySelection.Split(body, user) is { } split) result.Add(split);
        var decks = route == "totalwar_battle_start" ? new JsonArray(body["deck"]?.DeepClone()) : body["decks"] as JsonArray;
        foreach (var deck in decks?.OfType<JsonObject>() ?? [])
            if (deck["positions"] is JsonArray positions)
                result.AddRange(GameplayMercenarySelection.Nested(positions, user));
        if (result.Count > 1) throw GameplayMercenarySelection.Invalid("guest_request_count");
        return result;
    }

    private static void AttachSplitMercenary(JsonObject deck, JsonObject body, long user)
    {
        GameplayMercenarySelection.Attach(deck["positions"] as JsonArray ?? throw GameplayMercenarySelection.Invalid("guest_positions_shape"), body, user);
    }

    internal static void ValidateRaidGuestUse(JsonObject body, JsonArray decks, int deckId)
    {
        var guest = decks.OfType<JsonObject>().Single(d => Number(d, "deck_id") == deckId)["positions"]!.AsArray()
            .OfType<JsonObject>().SingleOrDefault(p => p["mercenary"] is not null)?["mercenary"] as JsonObject;
        if (body["mercenary_use_info"] is { } node)
        {
            string[] keys = ["user_id", "mercenary_id", "auth_id", "pos"];
            if (node is not JsonObject use) throw GameplayMercenarySelection.Invalid("raid_guest_use_shape");
            if (use.Count != keys.Length) throw GameplayMercenarySelection.Invalid("raid_guest_use_count");
            var empty = keys.All(k => use[k] is JsonValue value && value.TryGetValue<int>(out var number) && number == 0);
            // Some cumulative clients serialize an empty selection instead of
            // omitting it. It must not erase a real selected support.
            if (empty)
            {
                if (guest is not null) throw GameplayMercenarySelection.Invalid("raid_guest_zero_with_guest");
            }
            else
            {
                var selected = decks.OfType<JsonObject>()
                    .SelectMany(d => d["positions"]!.AsArray().OfType<JsonObject>())
                    .SingleOrDefault(p => p["mercenary"] is not null)?["mercenary"] as JsonObject;
                if (selected is null) throw GameplayMercenarySelection.Invalid("raid_guest_use_missing_guest");
                if (keys.Take(3).Any(k => Number(use, k) != Number(selected, k)))
                    throw GameplayMercenarySelection.Invalid("raid_guest_use_identity");
                if (Number(use, "pos") != Number(selected, "pos"))
                    throw GameplayMercenarySelection.Invalid("raid_guest_use_position");
            }
            // Native Raid collects the one support from all included decks,
            // even when another deck is selected. Usage is recorded only by
            // AddRaidAttemptAsync when that support's own deck starts.
        }
        if (body["decks"] is JsonArray incoming)
            foreach (var d in incoming.OfType<JsonObject>())
                foreach (var p in (d["positions"] as JsonArray ?? []).OfType<JsonObject>().Where(p => p["mercenary"] is not null))
                {
                    var frozen = decks.OfType<JsonObject>().SingleOrDefault(f => Number(f, "deck_id") == Number(d, "deck_id"))?["positions"]?
                        .AsArray().OfType<JsonObject>().SingleOrDefault(f => f["mercenary"] is not null);
                    if (frozen is null) throw GameplayMercenarySelection.Invalid("raid_guest_nested_snapshot");
                    if (Number(frozen, "pos") != Number(p, "pos"))
                        throw GameplayMercenarySelection.Invalid("raid_guest_nested_position");
                    if (new[] { "user_id", "mercenary_id", "auth_id" }.Any(k => Number(frozen["mercenary"]!.AsObject(), k) != Number(p["mercenary"]!.AsObject(), k)))
                        throw GameplayMercenarySelection.Invalid("raid_guest_nested_identity");
                    if (Number(frozen["mercenary"]!["mercenary_info"]!.AsObject(), "unit_id") != Number(p["mercenary"]!["mercenary_info"]!.AsObject(), "unit_id"))
                        throw GameplayMercenarySelection.Invalid("raid_guest_nested_unit");
                }
    }

    private async Task<JsonObject> FreezeMercenaryAsync(NpgsqlConnection c, NpgsqlTransaction t,
        long user, MercenaryBattleSelection selection, CancellationToken ct) =>
        await GameplayMercenarySelection.FreezeAsync(c, t, user, selection,
            services.GetRequiredService<AlphaPlayableUnitCatalog>(),
            services.GetRequiredService<NativeUnitParameterCalculator>(),
            services.GetRequiredService<UnitSkillLevelUpCatalog>(), ct);
}
