SET LOCAL lock_timeout = '5s';

ALTER TABLE battle_tickets
    ADD COLUMN IF NOT EXISTS event_combat_snapshot_json JSONB NULL;

DO $lf$
BEGIN
    IF NOT EXISTS (
        SELECT 1
        FROM pg_constraint
        WHERE conname = 'ck_battle_tickets_event_combat_snapshot'
          AND conrelid = 'battle_tickets'::regclass) THEN
        ALTER TABLE battle_tickets
            ADD CONSTRAINT ck_battle_tickets_event_combat_snapshot
            CHECK ((
                event_combat_snapshot_json IS NULL OR
                (
                    event_group_id IS NOT NULL AND
                    (
                        stage_id BETWEEN 5001101 AND 5001115 OR
                        stage_id BETWEEN 5002101 AND 5002109 OR
                        stage_id BETWEEN 5003101 AND 5003115 OR
                        stage_id BETWEEN 5004101 AND 5004109 OR
                        stage_id BETWEEN 5005101 AND 5005115
                    ) AND
                    jsonb_typeof(event_combat_snapshot_json) = 'object' AND
                    event_combat_snapshot_json ->> 'schema_version' =
                        'lostflag-event-battle-combat-snapshot/v1' AND
                    length(btrim(event_combat_snapshot_json ->> 'revision_id'))
                        BETWEEN 1 AND 160 AND
                    jsonb_typeof(event_combat_snapshot_json -> 'stage_id') = 'number' AND
                    (event_combat_snapshot_json ->> 'stage_id') ~ '^[0-9]+$' AND
                    (event_combat_snapshot_json ->> 'stage_id')::INTEGER = stage_id AND
                    jsonb_typeof(event_combat_snapshot_json -> 'enemy_deck_id') = 'number' AND
                    (event_combat_snapshot_json ->> 'enemy_deck_id') ~ '^[0-9]+$' AND
                    (event_combat_snapshot_json ->> 'enemy_deck_id')::INTEGER > 0 AND
                    jsonb_typeof(event_combat_snapshot_json -> 'enemy_slots') = 'array' AND
                    jsonb_array_length(event_combat_snapshot_json -> 'enemy_slots') = 9
                )
            ) IS TRUE);
    END IF;
END;
$lf$;

CREATE OR REPLACE FUNCTION enforce_battle_ticket_snapshot_immutable()
RETURNS TRIGGER
LANGUAGE plpgsql
AS $lf$
BEGIN
    IF ROW(
        NEW.ticket_id,
        NEW.user_id,
        NEW.session_fingerprint,
        NEW.stage_id,
        NEW.deck_json,
        NEW.request_fingerprint,
        NEW.started_at,
        NEW.stamina_cost,
        NEW.event_group_id,
        NEW.event_point_delta,
        NEW.reward_user_exp,
        NEW.first_clear_reward_user_exp,
        NEW.reward_unit_exp,
        NEW.reward_skill_point,
        NEW.content_release_revision_id,
        NEW.growth_revision,
        NEW.combat_snapshot_json,
        NEW.drop_revision,
        NEW.drop_snapshot_json,
        NEW.event_combat_snapshot_json)
       IS DISTINCT FROM ROW(
        OLD.ticket_id,
        OLD.user_id,
        OLD.session_fingerprint,
        OLD.stage_id,
        OLD.deck_json,
        OLD.request_fingerprint,
        OLD.started_at,
        OLD.stamina_cost,
        OLD.event_group_id,
        OLD.event_point_delta,
        OLD.reward_user_exp,
        OLD.first_clear_reward_user_exp,
        OLD.reward_unit_exp,
        OLD.reward_skill_point,
        OLD.content_release_revision_id,
        OLD.growth_revision,
        OLD.combat_snapshot_json,
        OLD.drop_revision,
        OLD.drop_snapshot_json,
        OLD.event_combat_snapshot_json) THEN
        RAISE EXCEPTION 'battle ticket snapshot columns are immutable';
    END IF;

    RETURN NEW;
END;
$lf$;
