CREATE TABLE player_unit_battle_win_counts (
    user_id BIGINT NOT NULL REFERENCES players(user_id) ON DELETE CASCADE,
    unit_id INTEGER NOT NULL CHECK (unit_id > 0),
    win_count BIGINT NOT NULL CHECK (win_count > 0),
    PRIMARY KEY (user_id, unit_id)
);

-- Freeze battle-ticket writes while the historical count is built and the trigger is installed.
-- This keeps a concurrent finish from falling between the backfill and trigger creation.
LOCK TABLE battle_tickets IN SHARE ROW EXCLUSIVE MODE;

WITH completed_ticket_units AS (
    SELECT DISTINCT
        ticket.ticket_id,
        ticket.user_id,
        parsed.unit_id
    FROM battle_tickets AS ticket
    CROSS JOIN LATERAL jsonb_array_elements(
        CASE
            WHEN jsonb_typeof(ticket.deck_json) = 'array' THEN ticket.deck_json
            ELSE '[]'::jsonb
        END
    ) AS formation(position)
    CROSS JOIN LATERAL (
        SELECT CASE
            WHEN jsonb_typeof(formation.position -> 'UnitId') = 'number'
             AND formation.position ->> 'UnitId' ~ '^[1-9][0-9]{0,9}$'
            THEN (formation.position ->> 'UnitId')::BIGINT
        END AS unit_id
    ) AS parsed
    WHERE ticket.state = 'completed'
      AND ticket.completed_request_fingerprint IS NOT NULL
      AND formation.position ->> 'Mercenary' IS NULL
      AND parsed.unit_id BETWEEN 1 AND 2147483647
)
INSERT INTO player_unit_battle_win_counts (user_id, unit_id, win_count)
SELECT user_id, unit_id::INTEGER, COUNT(*)::BIGINT
FROM completed_ticket_units
GROUP BY user_id, unit_id;

CREATE OR REPLACE FUNCTION record_player_unit_battle_win_counts()
RETURNS TRIGGER
LANGUAGE plpgsql
AS $$
BEGIN
    IF OLD.state IS DISTINCT FROM 'active'
       OR NEW.state IS DISTINCT FROM 'completed'
       OR OLD.completed_request_fingerprint IS NOT NULL
       OR NEW.completed_request_fingerprint IS NULL THEN
        RETURN NEW;
    END IF;

    INSERT INTO player_unit_battle_win_counts (user_id, unit_id, win_count)
    SELECT NEW.user_id, roster.unit_id::INTEGER, 1
    FROM (
        SELECT DISTINCT parsed.unit_id
        FROM jsonb_array_elements(
            CASE
                WHEN jsonb_typeof(NEW.deck_json) = 'array' THEN NEW.deck_json
                ELSE '[]'::jsonb
            END
        ) AS formation(position)
        CROSS JOIN LATERAL (
            SELECT CASE
                WHEN jsonb_typeof(formation.position -> 'UnitId') = 'number'
                 AND formation.position ->> 'UnitId' ~ '^[1-9][0-9]{0,9}$'
                THEN (formation.position ->> 'UnitId')::BIGINT
            END AS unit_id
        ) AS parsed
        WHERE formation.position ->> 'Mercenary' IS NULL
          AND parsed.unit_id BETWEEN 1 AND 2147483647
    ) AS roster
    ON CONFLICT (user_id, unit_id)
    DO UPDATE SET win_count = player_unit_battle_win_counts.win_count + 1;

    RETURN NEW;
END;
$$;

CREATE TRIGGER battle_tickets_record_unit_battle_win_counts
AFTER UPDATE OF state ON battle_tickets
FOR EACH ROW
WHEN (OLD.state = 'active' AND NEW.state = 'completed')
EXECUTE FUNCTION record_player_unit_battle_win_counts();

CREATE OR REPLACE FUNCTION record_inserted_player_unit_battle_win_counts()
RETURNS TRIGGER
LANGUAGE plpgsql
AS
$$
BEGIN
    INSERT INTO player_unit_battle_win_counts (user_id, unit_id, win_count)
    SELECT NEW.user_id, roster.unit_id::INTEGER, 1
    FROM (
        SELECT DISTINCT parsed.unit_id
        FROM jsonb_array_elements(
            CASE
                WHEN jsonb_typeof(NEW.deck_json) = 'array' THEN NEW.deck_json
                ELSE '[]'::jsonb
            END
        ) AS formation(position)
        CROSS JOIN LATERAL (
            SELECT CASE
                WHEN jsonb_typeof(formation.position -> 'UnitId') = 'number'
                 AND formation.position ->> 'UnitId' ~ '^[1-9][0-9]{0,9}$'
                THEN (formation.position ->> 'UnitId')::BIGINT
            END AS unit_id
        ) AS parsed
        WHERE formation.position ->> 'Mercenary' IS NULL
          AND parsed.unit_id BETWEEN 1 AND 2147483647
    ) AS roster
    ON CONFLICT (user_id, unit_id)
    DO UPDATE SET win_count = player_unit_battle_win_counts.win_count + 1;

    RETURN NEW;
END;
$$;

CREATE TRIGGER battle_tickets_record_inserted_unit_battle_win_counts
AFTER INSERT ON battle_tickets
FOR EACH ROW
WHEN (NEW.state = 'completed' AND NEW.completed_request_fingerprint IS NOT NULL)
EXECUTE FUNCTION record_inserted_player_unit_battle_win_counts();
