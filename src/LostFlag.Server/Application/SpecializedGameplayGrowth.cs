using System.Text.Json.Nodes;
using LostFlag.Server.Storage;
using Npgsql;

namespace LostFlag.Server.Application;

internal sealed partial class SpecializedGameplayFlowService
{
    private static async Task<BattleStaminaState> SpendStaminaAsync(NpgsqlConnection c, NpgsqlTransaction t,
        long user, int cost, DateTimeOffset now, CancellationToken ct)
    {
        if (cost < 0) throw new InvalidOperationException("Negative specialized stamina cost.");
        await ExecuteAsync(c, t, """
            INSERT INTO player_battle_stamina(user_id,max_stamina,current_stamina,reserved_stamina,updated_at)
            VALUES(@user,@max,@max,0,@now) ON CONFLICT(user_id) DO NOTHING;
            """, ct, ("user", user), ("max", FirstNormalStageSettlementPolicy.MaxStamina), ("now", now));
        BattleStaminaState state; DateTimeOffset anchor;
        await using (var command = new NpgsqlCommand("SELECT max_stamina,current_stamina,reserved_stamina,updated_at FROM player_battle_stamina WHERE user_id=@user FOR UPDATE;", c, t))
        {
            command.Parameters.AddWithValue("user", user);
            await using var reader = await command.ExecuteReaderAsync(ct);
            await reader.ReadAsync(ct);
            state = new(reader.GetInt32(0), reader.GetInt32(1), reader.GetInt32(2));
            anchor = reader.GetFieldValue<DateTimeOffset>(3);
        }
        var settled = StaminaNaturalRecoveryPolicy.Settle(state.CurrentStamina, state.MaxStamina, anchor, now);
        state = state with { CurrentStamina = settled.Stamina, RecoveryElapsedSeconds = settled.RecoveryElapsedSeconds };
        if (state.AvailableStamina < cost)
            throw Error("stamina_not_enough", "活力不足，无法确定战果。");
        state = state with { CurrentStamina = state.CurrentStamina - cost };
        await ExecuteAsync(c, t, "UPDATE player_battle_stamina SET current_stamina=@value,updated_at=@anchor WHERE user_id=@user;",
            ct, ("user", user), ("value", state.CurrentStamina), ("anchor", settled.AnchorUtc));
        return state;
    }

    private async Task<(BattleStaminaState Stamina, BattleGrowthSettlement? Growth)> ApplySpecializedGrowthAsync(NpgsqlConnection c, NpgsqlTransaction t,
        long user, JsonObject deck, int userExperience, int unitExperience, BattleStaminaState stamina,
        DateTimeOffset now, CancellationToken ct)
    {
        if (userExperience == 0 && unitExperience == 0) return (stamina, null);
        var player = await PostgresPlayerStore.ReadInTransactionAsync(c, t, user, ct);
        var participants = deck["positions"]!.AsArray().OfType<JsonObject>()
            .Select(position => ParseDeckInt(position["mercenary"]?["mercenary_info"]?["unit_id"]
                ?? position["unit_id"])).ToArray();
        // A borrowed variant can also be owned. Its frozen mercenary identity,
        // rather than possession of the unit ID, determines EXP recipients.
        var ownedDeck = deck.DeepClone().AsObject();
        ownedDeck["positions"] = new JsonArray(deck["positions"]!.AsArray().OfType<JsonObject>()
            .Where(position => position["mercenary"] is null or JsonObject { Count: 0 })
            .Select(position => position.DeepClone()).ToArray());
        var canonical = CanonicalizeStoredDeck(ownedDeck);
        var recipients = SpecializedDeckPolicy.Parse(new JsonArray(canonical))
            .SelectMany(row => row.Positions).Select(position => position.UnitId).Distinct().ToArray();
        var growth = BattleGrowthPolicy.Apply(player, recipients, new(userExperience, 0, unitExperience, 0),
            false, BattleGrowthCatalog.RevisionId, services.GetRequiredService<BattleGrowthCatalog>(), participants,
            frozenMechanisms: BattleMechanismSnapshot.Read(deck))!;
        await ExecuteAsync(c, t, "UPDATE players SET user_rank=@rank,user_exp=@exp WHERE user_id=@user;",
            ct, ("user", user), ("rank", growth.AfterPlayer.Rank), ("exp", growth.AfterPlayer.Exp));
        foreach (var change in growth.Units)
            await ExecuteAsync(c, t, "UPDATE player_units SET level=@level,exp=@exp WHERE user_id=@user AND unit_id=@unit;",
                ct, ("user", user), ("unit", change.After.UnitId), ("level", change.After.Level), ("exp", change.After.Exp));
        await ExecuteAsync(c, t, "UPDATE player_battle_stamina SET max_stamina=@max WHERE user_id=@user;",
            ct, ("user", user), ("max", growth.AfterPlayer.MaxStamina));
        return (stamina with { MaxStamina = growth.AfterPlayer.MaxStamina }, growth);
    }

    private static JsonObject CanonicalizeStoredDeck(JsonObject source)
    {
        var deck = source.DeepClone().AsObject();
        BattleMechanismSnapshot.RemovePrivateState(deck);
        deck["ruin_id"] = 0;
        foreach (var position in deck["positions"]?.AsArray().OfType<JsonObject>() ?? [])
        {
            position.Remove("mercenary");
            foreach (var equipment in position["equipments"]?.AsArray().OfType<JsonObject>() ?? [])
            {
                equipment["slot"] = ParseDeckInt(equipment["slot"]);
                equipment["auth_id"] = ParseDeckInt(equipment["auth_id"]);
            }
            position["pos"] = ParseDeckInt(position["pos"]);
            position["unit_id"] = ParseDeckInt(position["unit_id"]);
        }
        deck["deck_id"] = ParseDeckInt(deck["deck_id"]);
        if (deck["auto_settings"] is JsonObject settings)
        {
            settings.Remove("deck_id");
            settings.Remove("ruin_id");
            settings.Remove("deck_group_id");
            settings["auto_loop_start"] = ParseDeckInt(settings["auto_loop_start"]);
            settings["auto_loop_end"] = ParseDeckInt(settings["auto_loop_end"]);
            settings["auto_timeline_skip_setting"] = ParseDeckInt(settings["auto_timeline_skip_setting"]);
            foreach (var entry in settings["auto_timeline"]?.AsArray().OfType<JsonObject>() ?? [])
            {
                entry["id"] = ParseDeckInt(entry["id"]);
                entry["pos"] = ParseDeckInt(entry["pos"]);
                entry["auto_setting"] = ParseDeckInt(entry["auto_setting"]);
            }
        }
        return deck;
    }

    private static int ParseDeckInt(JsonNode? node) => node switch
    {
        JsonValue value when value.TryGetValue<int>(out var number) => number,
        JsonValue value when value.TryGetValue<long>(out var longNumber) => checked((int)longNumber),
        JsonValue value when value.TryGetValue<string>(out var text) &&
            int.TryParse(text, System.Globalization.NumberStyles.Integer,
                System.Globalization.CultureInfo.InvariantCulture, out var parsed) => parsed,
        _ => throw Error("invalid_specialized_body", "玩法编队格式不正确。")
    };
}
