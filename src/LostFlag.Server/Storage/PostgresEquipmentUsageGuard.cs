using LostFlag.Server.Application;
using Npgsql;

namespace LostFlag.Server.Storage;

/// <summary>
/// Normal parties and published support keep their equipment. Other modes
/// reserve equipment through live snapshots, never through saved presets.
/// </summary>
internal static class PostgresEquipmentUsageGuard
{
    public static string ExistsForAny(string authIdsParameter = "auth_ids") =>
        Build($"= ANY(@{authIdsParameter}::bigint[])");

    public static string ExistsFor(string authExpression) =>
        Build($"= {authExpression}");

    public static string ExistsForAnyActiveUse(string authIdsParameter = "auth_ids", bool includeRuinExplorations = true,
        bool includeExpeditions = true) =>
        Build($"= ANY(@{authIdsParameter}::bigint[])", includeAssignments: false,
            includeRuinExplorations: includeRuinExplorations, includeExpeditions: includeExpeditions);

    private static string Build(string comparison, bool includeAssignments = true, bool includeRuinExplorations = true,
        bool includeExpeditions = true) => $"""
        EXISTS (SELECT 1 FROM (
            {Rows(includeAssignments, includeRuinExplorations, includeExpeditions)}
        ) equipment_usage WHERE equipment_usage.auth_id {comparison})
        """;

    // Both disposal validation and the client selector read these same sources.
    public static string Rows(bool includeAssignments = true, bool includeRuinExplorations = true,
        bool includeExpeditions = true) =>
        (includeAssignments ? $"""
        SELECT normal_deck.equipment_auth_id::bigint AS auth_id, 1 AS usage, NULL::timestamptz AS expires_at
        FROM player_deck_position_equipments normal_deck
        WHERE normal_deck.user_id = @user_id
        UNION ALL
        SELECT mercenary.equipment_auth_id::bigint AS auth_id, 2 AS usage, NULL::timestamptz AS expires_at
        FROM player_mercenary_support_equipments mercenary
        WHERE mercenary.user_id = @user_id
        UNION ALL
        SELECT ruin_reference.equipment_auth_id::bigint AS auth_id, 4 AS usage, NULL::timestamptz AS expires_at
        FROM player_specialized_deck_equipments ruin_reference
        WHERE ruin_reference.user_id = @user_id
          AND ruin_reference.mode = 3
        UNION ALL
        """ : string.Empty) + "\n" + $"""
        SELECT COALESCE(gear.value->>'auth_id', gear.value->>'AuthId')::bigint AS auth_id, 8 AS usage, NULL::timestamptz AS expires_at
        FROM player_expeditions expedition
        CROSS JOIN LATERAL jsonb_array_elements(expedition.deck_json::jsonb) AS deck(value)
        CROSS JOIN LATERAL jsonb_array_elements(COALESCE(deck.value->'positions', '[]'::jsonb)) AS position(value)
        CROSS JOIN LATERAL jsonb_array_elements(COALESCE(position.value->'equipments', '[]'::jsonb)) AS gear(value)
        WHERE expedition.user_id = @user_id
          AND {(includeExpeditions ? "TRUE" : "FALSE")}
          AND expedition.status IN (30, 50)
        UNION ALL
        SELECT COALESCE(gear.value->>'auth_id', gear.value->>'AuthId')::bigint AS auth_id, 16 AS usage, battle.started_at + @battle_lifetime AS expires_at
        FROM battle_tickets battle
        CROSS JOIN LATERAL jsonb_array_elements(battle.deck_json::jsonb) AS position(value)
        CROSS JOIN LATERAL jsonb_array_elements(COALESCE(position.value->'equipments', position.value->'Equipments', '[]'::jsonb)) AS gear(value)
        WHERE battle.user_id = @user_id
          AND battle.state = 'active'
          AND battle.started_at > @usage_now - @battle_lifetime
          AND position.value->>'Mercenary' IS NULL
        UNION ALL
        SELECT COALESCE(gear.value->>'auth_id', gear.value->>'AuthId')::bigint AS auth_id, 32 AS usage, battle.started_at + @battle_lifetime AS expires_at
        FROM player_ruin_battles battle
        CROSS JOIN LATERAL jsonb_array_elements(COALESCE(battle.snapshot->'units', '[]'::jsonb)) AS unit(value)
        CROSS JOIN LATERAL jsonb_array_elements(COALESCE(unit.value->'equipments', unit.value->'Equipments', '[]'::jsonb)) AS gear(value)
        WHERE battle.user_id = @user_id
          AND battle.completed_at IS NULL
          AND battle.started_at > @usage_now - @battle_lifetime
        UNION ALL
        SELECT COALESCE(gear.value->>'auth_id', gear.value->>'AuthId')::bigint AS auth_id, 64 AS usage, NULL::timestamptz AS expires_at
        FROM player_ruin_explorations exploration
        CROSS JOIN LATERAL jsonb_array_elements(COALESCE(exploration.deck_json->'units', '[]'::jsonb)) AS unit(value)
        CROSS JOIN LATERAL jsonb_array_elements(COALESCE(unit.value->'equipments', unit.value->'Equipments', '[]'::jsonb)) AS gear(value)
        WHERE exploration.user_id = @user_id
          AND {(includeRuinExplorations ? "TRUE" : "FALSE")}
          AND exploration.stopped_at IS NULL
        UNION ALL
        SELECT COALESCE(gear.value->>'auth_id', gear.value->>'AuthId')::bigint AS auth_id, 128 AS usage, battle.started_at + @battle_lifetime AS expires_at
        FROM player_raid_boss_battles battle
        CROSS JOIN LATERAL jsonb_array_elements(
            COALESCE(battle.temporary_decks_json, '[]'::jsonb)) AS deck(value)
        CROSS JOIN LATERAL jsonb_array_elements(
            COALESCE(deck.value->'positions', deck.value->'Positions', '[]'::jsonb)) AS position(value)
        CROSS JOIN LATERAL jsonb_array_elements(
            COALESCE(position.value->'equipments', position.value->'Equipments', '[]'::jsonb)) AS gear(value)
        WHERE battle.user_id = @user_id
          AND battle.completed_at IS NULL
          AND battle.started_at > @usage_now - @battle_lifetime
        UNION ALL
        SELECT COALESCE(gear.value->>'auth_id', gear.value->>'AuthId')::bigint AS auth_id, 256 AS usage, battle.started_at + @battle_lifetime AS expires_at
        FROM player_totalwar_battles battle
        CROSS JOIN LATERAL jsonb_array_elements(
            CASE jsonb_typeof(battle.deck_json)
                WHEN 'object' THEN jsonb_build_array(battle.deck_json)
                WHEN 'array' THEN battle.deck_json
                ELSE '[]'::jsonb END) AS deck(value)
        CROSS JOIN LATERAL jsonb_array_elements(
            COALESCE(deck.value->'positions', deck.value->'Positions', '[]'::jsonb)) AS position(value)
        CROSS JOIN LATERAL jsonb_array_elements(
            COALESCE(position.value->'equipments', position.value->'Equipments', '[]'::jsonb)) AS gear(value)
        WHERE battle.user_id = @user_id
          AND battle.completed_at IS NULL
          AND battle.started_at > @usage_now - @battle_lifetime
        UNION ALL
        SELECT COALESCE(gear.value->>'auth_id', gear.value->>'AuthId')::bigint AS auth_id, 512 AS usage, rescue.updated_at + @battle_lifetime AS expires_at
        FROM player_rescue_requests rescue
        CROSS JOIN LATERAL jsonb_array_elements(
            COALESCE(rescue.requester_snapshot->'decks', rescue.requester_snapshot->'Decks', '[]'::jsonb)) AS deck(value)
        CROSS JOIN LATERAL jsonb_array_elements(
            COALESCE(deck.value->'positions', deck.value->'Positions', '[]'::jsonb)) AS position(value)
        CROSS JOIN LATERAL jsonb_array_elements(
            COALESCE(position.value->'equipments', position.value->'Equipments', '[]'::jsonb)) AS gear(value)
        WHERE rescue.requester_user_id = @user_id
          AND rescue.status IN (1, 2)
          AND rescue.updated_at > @usage_now - @battle_lifetime
        UNION ALL
        SELECT COALESCE(gear.value->>'auth_id', gear.value->>'AuthId')::bigint AS auth_id, 1024 AS usage, rescue.updated_at + @battle_lifetime AS expires_at
        FROM player_rescue_requests rescue
        CROSS JOIN LATERAL jsonb_array_elements(
            COALESCE(rescue.acceptor_snapshot->'decks', rescue.acceptor_snapshot->'Decks', '[]'::jsonb)) AS deck(value)
        CROSS JOIN LATERAL jsonb_array_elements(
            COALESCE(deck.value->'positions', deck.value->'Positions', '[]'::jsonb)) AS position(value)
        CROSS JOIN LATERAL jsonb_array_elements(
            COALESCE(position.value->'equipments', position.value->'Equipments', '[]'::jsonb)) AS gear(value)
        WHERE rescue.accepted_user_id = @user_id
          AND rescue.npc_user_id IS NULL
          AND rescue.status IN (1, 2)
          AND rescue.updated_at > @usage_now - @battle_lifetime
        """;

    public static void BindTime(NpgsqlCommand command, DateTimeOffset now)
    {
        command.Parameters.AddWithValue("usage_now", now.ToUniversalTime());
        command.Parameters.AddWithValue("battle_lifetime", ActiveBattleTicketStore.TicketLifetime);
    }
}
