-- Mission rewards are credited by battle_finish. This table records the
-- separate client-side claim confirmation without crediting the same assets
-- a second time.
CREATE TABLE IF NOT EXISTS mission_reward_claims (
    user_id BIGINT NOT NULL REFERENCES players(user_id) ON DELETE CASCADE,
    mission_id INTEGER NOT NULL CHECK (mission_id IN (20011, 20012, 20013)),
    stage_id INTEGER NOT NULL CHECK (stage_id = 110110101),
    mission_revision TEXT NOT NULL CHECK (
        mission_revision = 'lostflag-mission-q101-reward-claim/v3'),
    claimed_at TIMESTAMPTZ NOT NULL,
    PRIMARY KEY (user_id, mission_id)
);

CREATE INDEX IF NOT EXISTS ix_mission_reward_claims_user
    ON mission_reward_claims (user_id, claimed_at, mission_id);
