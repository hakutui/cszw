SET LOCAL lock_timeout = '5s';

CREATE TABLE player_character_mission_claims (
    claim_id UUID PRIMARY KEY,
    user_id BIGINT NOT NULL REFERENCES players(user_id) ON DELETE CASCADE,
    unit_id INTEGER NOT NULL CHECK (unit_id > 0),
    mission_id INTEGER NOT NULL CHECK (mission_id > 0),
    progress BIGINT NOT NULL CHECK (progress >= 0),
    rewards_json JSONB NOT NULL,
    catalog_revision TEXT NOT NULL,
    claimed_at TIMESTAMPTZ NOT NULL,
    UNIQUE (user_id, mission_id)
);

CREATE INDEX ix_player_character_mission_claims_user_unit
    ON player_character_mission_claims (user_id, unit_id);
