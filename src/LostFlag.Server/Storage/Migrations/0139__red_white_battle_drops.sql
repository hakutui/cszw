SET LOCAL lock_timeout = '5s';

-- Admit the recovered red-white battle drop slice; preserve all existing snapshots.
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
                        (
                            (event_group_id = 1 AND stage_id BETWEEN 5001101 AND 5001115) OR
                            (event_group_id = 3 AND stage_id BETWEEN 5003101 AND 5003115) OR
                            (event_group_id = 4 AND stage_id BETWEEN 5004101 AND 5004109) OR
                            (event_group_id = 5 AND stage_id BETWEEN 5005101 AND 5005115)
                        ) AND
                        drop_revision = 'lostflag-event-drop-local/v1' AND
                        drop_snapshot_json ->> 'schema_version' =
                            'lostflag-event-battle-drop-snapshot/v1' AND
                        drop_snapshot_json ->> 'master_revision' =
                            'event-drop-master-57601/v1'
                    )
                )
            )
        ) IS TRUE);

ALTER TABLE player_expeditions DROP CONSTRAINT ck_player_expeditions_drop_source;
ALTER TABLE player_expeditions ADD CONSTRAINT ck_player_expeditions_drop_source CHECK (
    (source_ticket_id IS NULL AND source_drop_ordinal IS NULL AND drawing_item_id IS NULL AND source_mission_claim_id IS NULL AND source_expedition_auth_id IS NULL) OR
    (source_ticket_id IS NOT NULL AND source_drop_ordinal > 0 AND (drawing_item_id IN (13000001,13000002,13000003,13000029) OR (drawing_item_id IN (13000007,13000008,13000009) AND activity_deployment_id IS NOT NULL AND event_id = 42)) AND source_mission_claim_id IS NULL AND source_expedition_auth_id IS NULL) OR
    (source_ticket_id IS NULL AND source_drop_ordinal IS NULL AND drawing_item_id IN (13000003,13000007,13000008,13000009) AND source_mission_claim_id IS NOT NULL AND source_expedition_auth_id IS NULL) OR
    (source_ticket_id IS NULL AND source_drop_ordinal > 0 AND drawing_item_id IN (13000008,13000009) AND source_mission_claim_id IS NULL AND source_expedition_auth_id IS NOT NULL AND activity_deployment_id IS NOT NULL));
