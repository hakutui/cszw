SET LOCAL lock_timeout = '5s';

ALTER TABLE player_expeditions ADD COLUMN source_specialized_reward_key TEXT NULL;
CREATE UNIQUE INDEX unique_expedition_specialized_reward
    ON player_expeditions(user_id,source_specialized_reward_key,source_drop_ordinal)
    WHERE source_specialized_reward_key IS NOT NULL;

ALTER TABLE player_expeditions DROP CONSTRAINT ck_player_expeditions_drop_source;
ALTER TABLE player_expeditions ADD CONSTRAINT ck_player_expeditions_drop_source CHECK (
    (source_specialized_reward_key IS NULL AND (
        (source_ticket_id IS NULL AND source_drop_ordinal IS NULL AND drawing_item_id IS NULL AND source_mission_claim_id IS NULL AND source_expedition_auth_id IS NULL) OR
        (source_ticket_id IS NOT NULL AND source_drop_ordinal > 0 AND (drawing_item_id IN (13000001,13000002,13000003,13000029) OR (drawing_item_id IN (13000007,13000008,13000009) AND activity_deployment_id IS NOT NULL AND event_id = 42)) AND source_mission_claim_id IS NULL AND source_expedition_auth_id IS NULL) OR
        (source_ticket_id IS NULL AND source_drop_ordinal IS NULL AND drawing_item_id IN (13000003,13000007,13000008,13000009) AND source_mission_claim_id IS NOT NULL AND source_expedition_auth_id IS NULL) OR
        (source_ticket_id IS NULL AND source_drop_ordinal > 0 AND drawing_item_id IN (13000008,13000009) AND source_mission_claim_id IS NULL AND source_expedition_auth_id IS NOT NULL AND activity_deployment_id IS NOT NULL))) OR
    (source_specialized_reward_key IS NOT NULL AND length(source_specialized_reward_key) BETWEEN 1 AND 160
        AND source_ticket_id IS NULL AND source_mission_claim_id IS NULL AND source_expedition_auth_id IS NULL
        AND source_drop_ordinal > 0 AND drawing_item_id IN (13000001,13000002,13000003,13000029)
        AND activity_deployment_id IS NULL AND event_id=0));

ALTER TABLE player_expeditions DROP CONSTRAINT ck_player_expeditions_discarded;
ALTER TABLE player_expeditions ADD CONSTRAINT ck_player_expeditions_discarded
    CHECK (status <> 40 OR (deck_id = 0 AND deck_json::jsonb = '[]'::jsonb
        AND accept_fingerprint IS NULL AND finish_fingerprint IS NULL
        AND finish_response_json IS NULL AND claimed_at IS NULL AND reduced_time = 0
        AND (NOT is_expired OR ((source_ticket_id IS NOT NULL OR source_mission_claim_id IS NOT NULL
            OR source_expedition_auth_id IS NOT NULL OR source_specialized_reward_key IS NOT NULL)
            AND request_revision = 'expedition-request-local/v2' AND order_available_at <= updated_at))));
