using System.Text.Json;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using Npgsql;
using NpgsqlTypes;

namespace LostFlag.Server.Storage;

internal static class PostgresEquipmentPresetStore
{
    // The caller holds the asset lock; preset cleanup, disposal, and the saved
    // native response must commit together. Activities keep their frozen decks.
    public static async Task<string> RemoveEquipmentAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, long userId,
        IReadOnlyList<int> authIds, string responseJson, CancellationToken ct)
    {
        if (authIds.Count == 0) return responseJson;
        const string sql = """
            SELECT 0 AS mode, 0 AS deck_group_id, deck.deck_id, deck.deck_json::text
            FROM player_expedition_decks deck
            WHERE deck.user_id = @user_id AND EXISTS (
                SELECT 1 FROM player_expedition_deck_equipments reference
                WHERE reference.user_id = deck.user_id AND reference.deck_id = deck.deck_id
                  AND reference.equipment_auth_id = ANY(@auth_ids))
            UNION ALL
            SELECT deck.mode, deck.deck_group_id, deck.deck_id, deck.deck_json::text
            FROM player_specialized_decks deck
            WHERE deck.user_id = @user_id AND EXISTS (
                SELECT 1 FROM player_specialized_deck_equipments reference
                WHERE reference.user_id = deck.user_id AND reference.mode = deck.mode
                  AND reference.deck_group_id = deck.deck_group_id AND reference.deck_id = deck.deck_id
                  AND reference.equipment_auth_id = ANY(@auth_ids));
            """;
        await using var query = new NpgsqlCommand(sql, connection, transaction);
        query.Parameters.AddWithValue("user_id", userId);
        query.Parameters.AddWithValue("auth_ids", authIds.ToArray());
        var rows = new List<(int Mode, int Group, PlayerDeckRecord Deck)>();
        await using (var reader = await query.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct))
                rows.Add((reader.GetInt32(0), reader.GetInt32(1),
                    JsonSerializer.Deserialize<PlayerDeckRecord>(reader.GetString(3))
                        ?? throw new InvalidOperationException("Stored equipment preset is invalid.")));
        if (rows.Count == 0) return responseJson;

        var removed = authIds.ToHashSet();
        foreach (var row in rows.OrderBy(row => row.Mode).ThenBy(row => row.Group).ThenBy(row => row.Deck.DeckId))
        {
            var deck = row.Deck with
            {
                Positions = row.Deck.Positions.Select(position => position with
                {
                    Equipments = position.Equipments.Where(gear => !removed.Contains(gear.AuthId)).ToArray()
                }).ToArray()
            };
            var updateSql = row.Mode == 0 ? """
                UPDATE player_expedition_decks SET deck_json = @deck
                WHERE user_id = @user_id AND deck_id = @deck_id;
                DELETE FROM player_expedition_deck_equipments
                WHERE user_id = @user_id AND deck_id = @deck_id AND equipment_auth_id = ANY(@auth_ids);
                """ : """
                UPDATE player_specialized_decks SET deck_json = @deck
                WHERE user_id = @user_id AND mode = @mode AND deck_group_id = @group AND deck_id = @deck_id;
                DELETE FROM player_specialized_deck_equipments
                WHERE user_id = @user_id AND mode = @mode AND deck_group_id = @group
                  AND deck_id = @deck_id AND equipment_auth_id = ANY(@auth_ids);
                """;
            await using var update = new NpgsqlCommand(updateSql, connection, transaction);
            update.Parameters.AddWithValue("user_id", userId);
            update.Parameters.AddWithValue("deck_id", deck.DeckId);
            update.Parameters.AddWithValue("deck", NpgsqlDbType.Jsonb, JsonSerializer.Serialize(deck));
            update.Parameters.AddWithValue("auth_ids", authIds.ToArray());
            if (row.Mode != 0)
            {
                update.Parameters.AddWithValue("mode", row.Mode);
                update.Parameters.AddWithValue("group", row.Group);
            }
            await update.ExecuteNonQueryAsync(ct);
        }

        var response = JsonNode.Parse(responseJson)?.AsObject()
            ?? throw new InvalidOperationException("Equipment response is invalid.");
        if (rows.Any(row => row.Mode == 0))
            response["user_expedition_decks"] = DeckFlowService.BuildUserDecks(
                await PostgresExpeditionDeckStore.ReadAsync(connection, userId, ct, transaction));
        if (rows.Any(row => row.Mode != 0))
        {
            var snapshot = await PostgresSpecializedDeckStore.ReadInTransactionAsync(connection, transaction, userId, ct);
            if (rows.Any(row => row.Mode == (int)SpecializedDeckMode.Raid))
                response["user_raid_decks"] = SpecializedDeckFlowService.BuildRaidGroups(snapshot);
            if (rows.Any(row => row.Mode == (int)SpecializedDeckMode.TotalWar))
            {
                response["user_totalwar_decks"] = SpecializedDeckFlowService.BuildTotalWarDecks(snapshot);
                response["user_totalwar_deck_settings"] = SpecializedDeckFlowService.BuildTotalWarSettings(snapshot);
            }
            if (rows.Any(row => row.Mode == (int)SpecializedDeckMode.Ruin))
                response["user_ruin_decks"] = RuinDeckFlowService.BuildGroups(snapshot.RuinDecks);
        }
        return response.ToJsonString();
    }
}
