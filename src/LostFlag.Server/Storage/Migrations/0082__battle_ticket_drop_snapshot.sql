SET LOCAL lock_timeout = '5s';

ALTER TABLE battle_tickets
    ADD COLUMN IF NOT EXISTS drop_revision TEXT NULL,
    ADD COLUMN IF NOT EXISTS drop_snapshot_json JSONB NULL;

DO $$
BEGIN
    IF NOT EXISTS (
        SELECT 1
        FROM pg_constraint
        WHERE conname = 'ck_battle_tickets_drop_snapshot'
          AND conrelid = 'battle_tickets'::regclass) THEN
        ALTER TABLE battle_tickets
            ADD CONSTRAINT ck_battle_tickets_drop_snapshot
            CHECK (
                (
                    (drop_revision IS NULL AND drop_snapshot_json IS NULL) OR
                    (
                        drop_revision IS NOT NULL AND
                        drop_snapshot_json IS NOT NULL AND
                        drop_revision = 'lostflag-ordinary-drop-local/v1' AND
                        jsonb_typeof(drop_snapshot_json) = 'object' AND
                        jsonb_typeof(drop_snapshot_json -> 'schema_version') = 'string' AND
                        drop_snapshot_json ->> 'schema_version' =
                            'lostflag-ordinary-battle-drop-snapshot/v1' AND
                        jsonb_typeof(drop_snapshot_json -> 'rule_revision') = 'string' AND
                        drop_snapshot_json ->> 'rule_revision' = drop_revision AND
                        jsonb_typeof(drop_snapshot_json -> 'master_revision') = 'string' AND
                        drop_snapshot_json ->> 'master_revision' =
                            'ordinary-mainline-drop-master-57601/v1' AND
                        CASE
                            WHEN jsonb_typeof(drop_snapshot_json -> 'stage_id') = 'number' AND
                                 (drop_snapshot_json ->> 'stage_id') ~ '^[0-9]+$'
                            THEN (drop_snapshot_json ->> 'stage_id')::NUMERIC = stage_id
                            ELSE FALSE
                        END AND
                        jsonb_typeof(drop_snapshot_json -> 'grants') = 'array'
                    )
                ) IS TRUE);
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
        NEW.combat_snapshot_json,
        NEW.drop_revision,
        NEW.drop_snapshot_json)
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
        OLD.drop_snapshot_json) THEN
        RAISE EXCEPTION 'battle ticket snapshot columns are immutable';
    END IF;

    RETURN NEW;
END;
$$;
