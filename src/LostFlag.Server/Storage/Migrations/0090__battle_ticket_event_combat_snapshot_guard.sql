SET LOCAL lock_timeout = '5s';

CREATE OR REPLACE FUNCTION is_valid_event_battle_combat_snapshot(
    snapshot JSONB,
    expected_stage_id INTEGER)
RETURNS BOOLEAN
LANGUAGE plpgsql
IMMUTABLE
STRICT
AS $lf$
DECLARE
    slot JSONB;
    slot_position INTEGER;
    slot_enemy_id INTEGER;
    positions INTEGER[] := ARRAY[]::INTEGER[];
    has_enemy BOOLEAN := FALSE;
BEGIN
    IF jsonb_typeof(snapshot) IS DISTINCT FROM 'object' THEN
        RETURN FALSE;
    END IF;

    IF jsonb_typeof(snapshot -> 'schema_version') IS DISTINCT FROM 'string' OR
       snapshot ->> 'schema_version' IS DISTINCT FROM
           'lostflag-event-battle-combat-snapshot/v1' OR
       jsonb_typeof(snapshot -> 'revision_id') IS DISTINCT FROM 'string' OR
       snapshot ->> 'revision_id' IS DISTINCT FROM 'recovered-events-740/v1' OR
       jsonb_typeof(snapshot -> 'stage_id') IS DISTINCT FROM 'number' OR
       (snapshot ->> 'stage_id') IS NULL OR
       (snapshot ->> 'stage_id') !~ '^[0-9]+$' OR
       (snapshot ->> 'stage_id')::INTEGER <> expected_stage_id OR
       jsonb_typeof(snapshot -> 'enemy_deck_id') IS DISTINCT FROM 'number' OR
       (snapshot ->> 'enemy_deck_id') IS NULL OR
       (snapshot ->> 'enemy_deck_id') !~ '^[0-9]+$' OR
       (snapshot ->> 'enemy_deck_id')::INTEGER <= 0 OR
       jsonb_typeof(snapshot -> 'enemy_slots') IS DISTINCT FROM 'array' OR
       jsonb_array_length(snapshot -> 'enemy_slots') <> 9 THEN
        RETURN FALSE;
    END IF;

    FOR slot IN SELECT value FROM jsonb_array_elements(snapshot -> 'enemy_slots') LOOP
        IF jsonb_typeof(slot) IS DISTINCT FROM 'object' OR
           jsonb_typeof(slot -> 'position') IS DISTINCT FROM 'number' OR
           (slot ->> 'position') IS NULL OR
           (slot ->> 'position') !~ '^[0-9]+$' OR
           jsonb_typeof(slot -> 'enemy_id') IS DISTINCT FROM 'number' OR
           (slot ->> 'enemy_id') IS NULL OR
           (slot ->> 'enemy_id') !~ '^[0-9]+$' THEN
            RETURN FALSE;
        END IF;

        slot_position := (slot ->> 'position')::INTEGER;
        slot_enemy_id := (slot ->> 'enemy_id')::INTEGER;
        IF slot_position NOT BETWEEN 1 AND 9 OR
           slot_enemy_id < 0 OR
           slot_position = ANY(positions) THEN
            RETURN FALSE;
        END IF;

        positions := array_append(positions, slot_position);
        has_enemy := has_enemy OR slot_enemy_id <> 0;
    END LOOP;

    RETURN has_enemy;
EXCEPTION
    WHEN OTHERS THEN
        RETURN FALSE;
END;
$lf$;

DROP TRIGGER IF EXISTS trg_battle_ticket_snapshot_immutable ON battle_tickets;

WITH invalid_tickets AS MATERIALIZED (
    SELECT ticket_id, user_id, state
    FROM battle_tickets
    WHERE (
            stage_id BETWEEN 5001101 AND 5001115 OR
            stage_id BETWEEN 5002101 AND 5002109 OR
            stage_id BETWEEN 5003101 AND 5003115 OR
            stage_id BETWEEN 5004101 AND 5004109 OR
            stage_id BETWEEN 5005101 AND 5005115)
      AND (
          event_combat_snapshot_json IS NULL OR
          NOT is_valid_event_battle_combat_snapshot(
              event_combat_snapshot_json,
              stage_id))
), normalized_tickets AS (
    UPDATE battle_tickets AS ticket
    SET state = CASE
            WHEN invalid.state = 'active' THEN 'expired'
            ELSE invalid.state
        END,
        expired_at = CASE
            WHEN invalid.state = 'active' THEN COALESCE(ticket.expired_at, NOW())
            ELSE ticket.expired_at
        END,
        event_combat_snapshot_json = NULL
    FROM invalid_tickets AS invalid
    WHERE ticket.ticket_id = invalid.ticket_id
    RETURNING invalid.user_id, invalid.state AS previous_state
)
UPDATE player_battle_stamina AS stamina
SET reserved_stamina = COALESCE((
        SELECT SUM(ticket.stamina_cost)::INTEGER
        FROM battle_tickets AS ticket
        WHERE ticket.user_id = stamina.user_id
          AND ticket.state = 'active'
          AND NOT EXISTS (
              SELECT 1
              FROM invalid_tickets AS invalid
              WHERE invalid.ticket_id = ticket.ticket_id
                AND invalid.state = 'active')), 0),
    updated_at = NOW()
WHERE stamina.user_id IN (
    SELECT DISTINCT user_id
    FROM normalized_tickets
    WHERE previous_state = 'active');

CREATE TRIGGER trg_battle_ticket_snapshot_immutable
BEFORE UPDATE ON battle_tickets
FOR EACH ROW
EXECUTE FUNCTION enforce_battle_ticket_snapshot_immutable();

ALTER TABLE battle_tickets
    DROP CONSTRAINT IF EXISTS ck_battle_tickets_event_combat_snapshot;

ALTER TABLE battle_tickets
    ADD CONSTRAINT ck_battle_tickets_event_combat_snapshot
    CHECK ((CASE
        WHEN
            stage_id BETWEEN 5001101 AND 5001115 OR
            stage_id BETWEEN 5002101 AND 5002109 OR
            stage_id BETWEEN 5003101 AND 5003115 OR
            stage_id BETWEEN 5004101 AND 5004109 OR
            stage_id BETWEEN 5005101 AND 5005115
        THEN
            (
                event_combat_snapshot_json IS NOT NULL AND
                event_group_id IS NOT NULL AND
                is_valid_event_battle_combat_snapshot(
                    event_combat_snapshot_json,
                    stage_id)
            ) OR (
                event_combat_snapshot_json IS NULL AND
                state IN ('completed', 'expired')
            )
        ELSE event_combat_snapshot_json IS NULL
    END) IS TRUE);
