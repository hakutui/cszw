SET LOCAL lock_timeout = '5s';

CREATE TABLE launch_event_mission_claims (
    claim_id UUID PRIMARY KEY,
    user_id BIGINT NOT NULL REFERENCES players(user_id) ON DELETE CASCADE,
    mission_id INTEGER NOT NULL,
    event_group_id INTEGER NOT NULL CHECK (event_group_id IN (1,2,3,5)),
    claim_date DATE NOT NULL,
    catalog_revision TEXT NOT NULL CHECK (catalog_revision = 'lostflag-launch-event-missions-master57201/v1'),
    deployment_id UUID NOT NULL REFERENCES event_release_deployments(deployment_id),
    progress BIGINT NOT NULL CHECK (progress > 0),
    rewards_json JSONB NOT NULL,
    claimed_at TIMESTAMPTZ NOT NULL,
    UNIQUE(user_id, mission_id, claim_date)
);
CREATE TABLE launch_event_episode_entitlements (
    user_id BIGINT NOT NULL REFERENCES players(user_id) ON DELETE CASCADE,
    episode_id INTEGER NOT NULL,
    claim_id UUID NOT NULL REFERENCES launch_event_mission_claims(claim_id),
    PRIMARY KEY(user_id, episode_id)
);
ALTER TABLE mission_reward_claims DROP CONSTRAINT ck_mission_reward_claims_mission_revision;
ALTER TABLE mission_reward_claims ADD CONSTRAINT ck_mission_reward_claims_mission_revision
    CHECK (mission_revision IN ('lostflag-mission-q101-reward-claim/v3',
        'lostflag-mission-q101-event1-point-reward-claim/v4','lostflag-mission-launch-events/v5'));

ALTER TABLE player_expeditions ADD COLUMN source_mission_claim_id UUID NULL
    REFERENCES launch_event_mission_claims(claim_id);
CREATE UNIQUE INDEX unique_expedition_mission_reward ON player_expeditions(source_mission_claim_id)
    WHERE source_mission_claim_id IS NOT NULL;
ALTER TABLE player_expeditions DROP CONSTRAINT ck_player_expeditions_drop_source;
ALTER TABLE player_expeditions ADD CONSTRAINT ck_player_expeditions_drop_source CHECK (
    (source_ticket_id IS NULL AND source_drop_ordinal IS NULL AND drawing_item_id IS NULL AND source_mission_claim_id IS NULL) OR
    (source_ticket_id IS NOT NULL AND source_drop_ordinal > 0 AND drawing_item_id IN (13000001,13000002,13000003) AND source_mission_claim_id IS NULL) OR
    (source_ticket_id IS NULL AND source_drop_ordinal IS NULL AND drawing_item_id = 13000003 AND source_mission_claim_id IS NOT NULL));
ALTER TABLE player_expeditions DROP CONSTRAINT ck_player_expeditions_discarded;
ALTER TABLE player_expeditions ADD CONSTRAINT ck_player_expeditions_discarded
    CHECK (status <> 40 OR (deck_id = 0 AND deck_json::jsonb = '[]'::jsonb
        AND accept_fingerprint IS NULL AND finish_fingerprint IS NULL
        AND finish_response_json IS NULL AND claimed_at IS NULL AND reduced_time = 0
        AND (NOT is_expired OR ((source_ticket_id IS NOT NULL OR source_mission_claim_id IS NOT NULL)
            AND request_revision = 'expedition-request-local/v2' AND order_available_at <= updated_at))));
