SET LOCAL lock_timeout = '5s';

DO $$
DECLARE target TEXT;
BEGIN
    FOREACH target IN ARRAY ARRAY[
        'event_release_revisions', 'event_release_deployments',
        'event_shop_revisions', 'event_shop_balances',
        'event_shop_purchase_limits', 'event_shop_orders', 'event_shop_ledger',
        'local_release_preparation_recovery_journal', 'launch_event_mission_claims',
        'event_point_ledger'
    ] LOOP
        IF EXISTS (
            SELECT 1 FROM pg_constraint
            WHERE conrelid = target::regclass
              AND conname = target || '_event_group_id_check') THEN
            EXECUTE format('ALTER TABLE %I DROP CONSTRAINT %I', target, target || '_event_group_id_check');
        END IF;
        EXECUTE format(
            'ALTER TABLE %I ADD CONSTRAINT %I CHECK (event_group_id BETWEEN 1 AND 5 OR event_group_id BETWEEN 7 AND 93)',
            target, target || '_event_group_id_check');
    END LOOP;
END;
$$;

ALTER TABLE event_shop_revisions DROP CONSTRAINT IF EXISTS ck_event_shop_revisions_config_version;
ALTER TABLE event_shop_revisions ADD CONSTRAINT ck_event_shop_revisions_config_version CHECK (
    config_version IN ('public-beta-v1', 'event1-points-v2') OR
    config_version = 'launch-event-' || event_group_id || '-wiki-v1' OR
    config_version = 'launch-event-' || event_group_id || '-shared-v2' OR
    config_version = 'followup-event-' || event_group_id || '-shared-v1');

ALTER TABLE player_event_progress DROP CONSTRAINT player_event_progress_event_group_id_check;
ALTER TABLE player_event_progress ADD CONSTRAINT player_event_progress_event_group_id_check CHECK (
    event_group_id BETWEEN 1 AND 5 OR
    event_group_id BETWEEN 7 AND 93);

-- Require the supplied stage to belong to the selected event.
ALTER TABLE battle_tickets ADD CONSTRAINT fk_ticket_event_catalog
    FOREIGN KEY (stage_id, event_group_id) REFERENCES catalog_stages(stage_id, event_group_id);
CREATE FUNCTION check_catalog_stage_group() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    IF NOT EXISTS (
        SELECT 1 FROM catalog_stages c WHERE c.stage_id = NEW.stage_id
        AND c.event_group_id IS NOT DISTINCT FROM NEW.event_group_id
    ) THEN
        RAISE EXCEPTION 'Invalid stage or event group';
    END IF;
    RETURN NEW;
END $$;
CREATE TRIGGER check_stage_group BEFORE INSERT OR UPDATE OF stage_id, event_group_id
    ON battle_tickets FOR EACH ROW EXECUTE FUNCTION check_catalog_stage_group();

DO $$
BEGIN
    IF EXISTS (SELECT 1 FROM pg_constraint WHERE conname = 'ck_battle_tickets_event_point_shape') THEN
        ALTER TABLE battle_tickets DROP CONSTRAINT ck_battle_tickets_event_point_shape;
    END IF;
    ALTER TABLE battle_tickets ADD CONSTRAINT ck_battle_tickets_event_point_shape CHECK (
        (event_group_id IS NULL AND event_point_delta = 0) OR
        ((event_group_id BETWEEN 1 AND 5 OR event_group_id BETWEEN 7 AND 93) AND event_point_delta > 0) OR
        (event_group_id = 93 AND stage_id = 5093101 AND event_point_delta = 0));
END;
$$;

-- Keep event snapshot validation and legacy completed/expired tickets, widening
-- only the native follow-up stages. The mainline combat check stays in place.
ALTER TABLE battle_tickets
    DROP CONSTRAINT IF EXISTS ck_battle_tickets_event_combat_snapshot;

ALTER TABLE battle_tickets
    ADD CONSTRAINT ck_battle_tickets_event_combat_snapshot
    CHECK ((CASE
    WHEN event_group_id IS NOT NULL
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

-- Preserve ordinary/event drop shape, revisions, and group/stage identities.
ALTER TABLE battle_tickets
    DROP CONSTRAINT IF EXISTS ck_battle_tickets_drop_snapshot;

ALTER TABLE battle_tickets
    ADD CONSTRAINT ck_battle_tickets_drop_snapshot
    CHECK (
        (
            (drop_revision IS NULL AND drop_snapshot_json IS NULL) OR
            (
                drop_revision IS NOT NULL AND
                drop_snapshot_json IS NOT NULL AND
                jsonb_typeof(drop_snapshot_json) = 'object' AND
                jsonb_typeof(drop_snapshot_json -> 'schema_version') = 'string' AND
                jsonb_typeof(drop_snapshot_json -> 'rule_revision') = 'string' AND
                drop_snapshot_json ->> 'rule_revision' = drop_revision AND
                jsonb_typeof(drop_snapshot_json -> 'master_revision') = 'string' AND
                CASE
                    WHEN jsonb_typeof(drop_snapshot_json -> 'stage_id') = 'number' AND
                         (drop_snapshot_json ->> 'stage_id') ~ '^[0-9]+$'
                    THEN (drop_snapshot_json ->> 'stage_id')::NUMERIC = stage_id
                    ELSE FALSE
                END AND
                jsonb_typeof(drop_snapshot_json -> 'grants') = 'array' AND
                (
                    (
                        drop_revision = 'lostflag-ordinary-drop-local/v1' AND
                        drop_snapshot_json ->> 'schema_version' =
                            'lostflag-ordinary-battle-drop-snapshot/v1' AND
                        drop_snapshot_json ->> 'master_revision' =
                            'ordinary-mainline-drop-master-57601/v1'
                    ) OR
                    (
                        event_group_id IS NOT NULL AND
                        drop_revision = 'lostflag-event-drop-local/v1' AND
                        drop_snapshot_json ->> 'schema_version' =
                            'lostflag-event-battle-drop-snapshot/v1' AND
                        drop_snapshot_json ->> 'master_revision' =
                            'event-drop-master-57601/v1'
                    )
                )
            )
        ) IS TRUE);
