SET LOCAL lock_timeout = '5s';

ALTER TABLE battle_tickets
    ADD COLUMN IF NOT EXISTS combat_snapshot_json JSONB NULL;

DO $$
BEGIN
    IF NOT EXISTS (
        SELECT 1
        FROM pg_constraint
        WHERE conname = 'ck_battle_tickets_combat_snapshot'
          AND conrelid = 'battle_tickets'::regclass) THEN
        ALTER TABLE battle_tickets
            ADD CONSTRAINT ck_battle_tickets_combat_snapshot
            CHECK (
                combat_snapshot_json IS NULL OR
                (
                    jsonb_typeof(combat_snapshot_json) = 'object' AND
                    combat_snapshot_json ? 'schema_version' AND
                    combat_snapshot_json ->> 'schema_version' =
                        'lostflag-battle-stage-combat-snapshot/v1' AND
                    combat_snapshot_json ? 'revision_id' AND
                    length(btrim(combat_snapshot_json ->> 'revision_id')) BETWEEN 1 AND 160 AND
                    combat_snapshot_json ? 'stage_id' AND
                    (combat_snapshot_json ->> 'stage_id') ~ '^[0-9]+$' AND
                    (combat_snapshot_json ->> 'stage_id')::INTEGER = stage_id AND
                    combat_snapshot_json ? 'time_limit_seconds' AND
                    (combat_snapshot_json ->> 'time_limit_seconds') ~ '^[0-9]+$' AND
                    (combat_snapshot_json ->> 'time_limit_seconds')::INTEGER > 0 AND
                    combat_snapshot_json ? 'allowed_skip_stage_ids' AND
                    jsonb_typeof(combat_snapshot_json -> 'allowed_skip_stage_ids') = 'array' AND
                    combat_snapshot_json ? 'skip_stage_ids_mode' AND
                    combat_snapshot_json ->> 'skip_stage_ids_mode' IN
                        ('forbidden', 'required_exact', 'optional_subset') AND
                    combat_snapshot_json ? 'required_skip_stage_ids' AND
                    jsonb_typeof(combat_snapshot_json -> 'required_skip_stage_ids') = 'array' AND
                    combat_snapshot_json ? 'enemies' AND
                    jsonb_typeof(combat_snapshot_json -> 'enemies') = 'array' AND
                    jsonb_array_length(combat_snapshot_json -> 'enemies') > 0 AND
                    combat_snapshot_json ? 'missions' AND
                    jsonb_typeof(combat_snapshot_json -> 'missions') = 'array' AND
                    jsonb_array_length(combat_snapshot_json -> 'missions') = 3 AND
                    combat_snapshot_json ? 'all_missions_reward' AND
                    jsonb_typeof(combat_snapshot_json -> 'all_missions_reward') = 'object'
                ));
    END IF;
END;
$$;

CREATE OR REPLACE FUNCTION enforce_battle_ticket_snapshot_immutable()
RETURNS TRIGGER
LANGUAGE plpgsql
AS $$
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
        NEW.combat_snapshot_json)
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
        OLD.combat_snapshot_json) THEN
        RAISE EXCEPTION 'battle ticket snapshot columns are immutable';
    END IF;

    RETURN NEW;
END;
$$;
