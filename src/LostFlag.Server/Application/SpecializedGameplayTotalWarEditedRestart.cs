using System.Text.Json;
using System.Text.Json.Nodes;
using LostFlag.Server.Storage;
using Npgsql;

namespace LostFlag.Server.Application;

internal sealed partial class SpecializedGameplayFlowService
{
    private async Task<bool> RecoverEditedTotalWarStartAsync(NpgsqlConnection c, NpgsqlTransaction t,
        long user, TotalWarBattleRow running, int eventId, int phase, int stage, JsonObject requestDeck,
        DateTimeOffset now, CancellationToken ct)
    {
        // A native mid-battle exit can reach the editor without battle_return.
        // Saving alone must not interrupt combat or alter its frozen snapshot.
        // Only an explicit start of this same stage with its latest saved edit
        // can replace the unfinished attempt. Unchanged/stale starts stay locked.
        if (running.TotalWarId != eventId || running.EventPhase != phase || running.StageId != stage)
            return false;
        var requested = SpecializedDeckPolicy.Parse(new JsonArray(CanonicalizeStoredDeck(requestDeck))).Single();
        var frozen = SpecializedDeckPolicy.Parse(new JsonArray(CanonicalizeStoredDeck(running.Deck.AsObject()))).Single();
        var requestedJson = JsonSerializer.Serialize(requested);
        if (requested.DeckId != frozen.DeckId || requestedJson == JsonSerializer.Serialize(frozen))
            return false;
        var saved = await ScalarAsync(c, t, """
            SELECT deck_json::text FROM player_specialized_decks
            WHERE user_id=@user AND mode=2 AND deck_group_id=0 AND deck_id=@deck;
            """, ct, ("user", user), ("deck", requested.DeckId));
        if (saved is not string savedJson ||
            JsonSerializer.Serialize(JsonSerializer.Deserialize<PlayerDeckRecord>(savedJson)) != requestedJson)
            return false;

        // The caller holds the player lock. Validation and the replacement start
        // share this transaction: any later rejection restores the old attempt.
        // Do not use battle_return here: it also discards unpaid finished results.
        await ExecuteAsync(c, t, """
            UPDATE player_totalwar_battles
            SET completed_at=GREATEST(started_at,@now),updated_at=GREATEST(started_at,@now),outcome='retired'
            WHERE battle_id=@battle AND user_id=@user AND completed_at IS NULL;
            """, ct, ("now", now), ("battle", running.BattleId), ("user", user));
        return true;
    }
}
