SET LOCAL lock_timeout = '5s';

ALTER TABLE player_expeditions ADD COLUMN activity_deployment_id UUID NULL REFERENCES event_release_deployments(deployment_id);
ALTER TABLE player_expeditions ADD COLUMN source_expedition_auth_id BIGINT NULL;
ALTER TABLE player_expeditions ADD CONSTRAINT fk_expedition_reward_source
    FOREIGN KEY(user_id, source_expedition_auth_id) REFERENCES player_expeditions(user_id, auth_id);
CREATE UNIQUE INDEX unique_expedition_extra_drawing ON player_expeditions(user_id,source_expedition_auth_id,source_drop_ordinal)
    WHERE source_expedition_auth_id IS NOT NULL;
CREATE TABLE expedition_event_point_ledger (
    run_id UUID PRIMARY KEY,
    user_id BIGINT NOT NULL REFERENCES players(user_id),
    auth_id BIGINT NOT NULL,
    deployment_id UUID NOT NULL REFERENCES event_release_deployments(deployment_id),
    event_group_id INTEGER NOT NULL CHECK(event_group_id = 4),
    base_point INTEGER NOT NULL CHECK(base_point > 0),
    awarded_point INTEGER NOT NULL CHECK(awarded_point >= 0 AND awarded_point <= base_point),
    before_point BIGINT NOT NULL CHECK(before_point >= 0),
    after_point BIGINT NOT NULL CHECK(after_point = before_point + awarded_point),
    created_at TIMESTAMPTZ NOT NULL,
    FOREIGN KEY(user_id,auth_id) REFERENCES player_expeditions(user_id,auth_id)
);
CREATE FUNCTION reject_expedition_point_ledger_mutation() RETURNS TRIGGER LANGUAGE plpgsql AS $$
BEGIN
    RAISE EXCEPTION 'expedition point settlement history is immutable';
END;
$$;
CREATE TRIGGER trg_expedition_point_ledger_immutable BEFORE UPDATE OR DELETE
    ON expedition_event_point_ledger FOR EACH ROW EXECUTE FUNCTION reject_expedition_point_ledger_mutation();

ALTER TABLE player_expeditions DROP CONSTRAINT ck_player_expeditions_drop_source;
ALTER TABLE player_expeditions ADD CONSTRAINT ck_player_expeditions_drop_source CHECK (
    (source_ticket_id IS NULL AND source_drop_ordinal IS NULL AND drawing_item_id IS NULL AND source_mission_claim_id IS NULL AND source_expedition_auth_id IS NULL) OR
    (source_ticket_id IS NOT NULL AND source_drop_ordinal > 0 AND drawing_item_id IN (13000001,13000002,13000003,13000029) AND source_mission_claim_id IS NULL AND source_expedition_auth_id IS NULL) OR
    (source_ticket_id IS NULL AND source_drop_ordinal IS NULL AND drawing_item_id IN (13000003,13000007,13000008,13000009) AND source_mission_claim_id IS NOT NULL AND source_expedition_auth_id IS NULL) OR
    (source_ticket_id IS NULL AND source_drop_ordinal > 0 AND drawing_item_id IN (13000008,13000009) AND source_mission_claim_id IS NULL AND source_expedition_auth_id IS NOT NULL AND activity_deployment_id IS NOT NULL));
ALTER TABLE player_expeditions DROP CONSTRAINT ck_player_expeditions_discarded;
ALTER TABLE player_expeditions ADD CONSTRAINT ck_player_expeditions_discarded
    CHECK (status <> 40 OR (deck_id = 0 AND deck_json::jsonb = '[]'::jsonb
        AND accept_fingerprint IS NULL AND finish_fingerprint IS NULL
        AND finish_response_json IS NULL AND claimed_at IS NULL AND reduced_time = 0
        AND (NOT is_expired OR ((source_ticket_id IS NOT NULL OR source_mission_claim_id IS NOT NULL OR source_expedition_auth_id IS NOT NULL)
            AND request_revision = 'expedition-request-local/v2' AND order_available_at <= updated_at))));
