CREATE TABLE IF NOT EXISTS catalog_mission_rewards (
    mission_id INTEGER NOT NULL, point_threshold INTEGER NOT NULL CHECK (point_threshold > 0),
    reward_type INTEGER NOT NULL, reward_id BIGINT NOT NULL, reward_num BIGINT NOT NULL CHECK (reward_num > 0),
    PRIMARY KEY (mission_id, point_threshold, reward_type, reward_id, reward_num)
);
SET LOCAL lock_timeout = '5s';

ALTER TABLE mission_reward_claims
    DROP CONSTRAINT IF EXISTS mission_reward_claims_mission_revision_check;

ALTER TABLE mission_reward_claims
    ADD CONSTRAINT ck_mission_reward_claims_mission_revision
        CHECK (
            mission_revision IN (
                'lostflag-mission-q101-reward-claim/v3',
                'lostflag-mission-q101-event1-point-reward-claim/v4'));

CREATE TABLE IF NOT EXISTS event_mission_reward_claims (
    user_id BIGINT NOT NULL REFERENCES players(user_id) ON DELETE CASCADE,
    mission_id INTEGER NOT NULL,
    event_group_id INTEGER NOT NULL CHECK (event_group_id = 1),
    point_threshold INTEGER NOT NULL,
    reward_type INTEGER NOT NULL,
    reward_id BIGINT NOT NULL,
    reward_num BIGINT NOT NULL,
    mission_revision TEXT NOT NULL CHECK (
        mission_revision = 'lostflag-event1-point-missions-master-57206/v1'),
    request_fingerprint TEXT NOT NULL
        CHECK (length(btrim(request_fingerprint)) BETWEEN 1 AND 128),
    claimed_at TIMESTAMPTZ NOT NULL,
    PRIMARY KEY (user_id, mission_id),
    CONSTRAINT ck_event_mission_reward_claims_mission_tuple
        FOREIGN KEY (mission_id, point_threshold, reward_type, reward_id, reward_num)
        REFERENCES catalog_mission_rewards (mission_id, point_threshold, reward_type, reward_id, reward_num)
);

CREATE INDEX IF NOT EXISTS ix_event_mission_reward_claims_user
    ON event_mission_reward_claims (user_id, claimed_at, mission_id);
