SET LOCAL lock_timeout = '5s';

CREATE TABLE player_ruin_battles (
    battle_sequence BIGSERIAL NOT NULL UNIQUE,
    ticket_id UUID PRIMARY KEY,
    user_id BIGINT NOT NULL REFERENCES players(user_id) ON DELETE CASCADE,
    session_id TEXT NOT NULL,
    ruin_id INTEGER NOT NULL CHECK (ruin_id > 0),
    ruin_level INTEGER NOT NULL CHECK (ruin_level BETWEEN 1 AND 100),
    revision TEXT NOT NULL,
    started_at TIMESTAMPTZ NOT NULL,
    completed_at TIMESTAMPTZ,
    exploration_started_at TIMESTAMPTZ,
    result_type INTEGER,
    start_request TEXT NOT NULL,
    start_response JSONB NOT NULL,
    snapshot JSONB NOT NULL,
    finish_response JSONB,
    CHECK ((completed_at IS NULL AND result_type IS NULL AND finish_response IS NULL) OR
           (completed_at IS NOT NULL AND result_type IS NOT NULL AND finish_response IS NOT NULL))
);

CREATE UNIQUE INDEX one_active_ruin_battle_per_user ON player_ruin_battles(user_id) WHERE completed_at IS NULL;
CREATE INDEX ruin_battles_history ON player_ruin_battles(user_id, started_at DESC);

CREATE TABLE player_ruin_progress (
    user_id BIGINT NOT NULL REFERENCES players(user_id) ON DELETE CASCADE,
    ruin_id INTEGER NOT NULL CHECK (ruin_id > 0),
    max_level INTEGER NOT NULL CHECK (max_level BETWEEN 1 AND 100),
    PRIMARY KEY (user_id, ruin_id)
);

CREATE TABLE player_ruin_explorations (
    user_id BIGINT NOT NULL REFERENCES players(user_id) ON DELETE CASCADE,
    ruin_id INTEGER NOT NULL CHECK (ruin_id > 0),
    run_id UUID NOT NULL UNIQUE,
    source_ticket_id UUID NOT NULL REFERENCES player_ruin_battles(ticket_id),
    ruin_level INTEGER NOT NULL CHECK (ruin_level BETWEEN 1 AND 100),
    zone_id INTEGER NOT NULL,
    revision TEXT NOT NULL,
    started_at TIMESTAMPTZ NOT NULL,
    end_at TIMESTAMPTZ NOT NULL,
    reward_at TIMESTAMPTZ NOT NULL,
    claimed_cycles BIGINT NOT NULL DEFAULT 0 CHECK (claimed_cycles >= 0),
    stopped_at TIMESTAMPTZ,
    deck_json JSONB NOT NULL,
    reward_json JSONB NOT NULL,
    PRIMARY KEY (user_id, ruin_id),
    CHECK (end_at > started_at AND reward_at >= started_at)
);

ALTER TABLE player_asset_balances ADD CONSTRAINT ruin_assets_native_capacity CHECK (
    assortment_type NOT IN (10000, 10101, 10201, 2602) OR
    (amount <= 2147483647 AND ((assortment_type = 10000 AND asset_id = 0) OR
                             (assortment_type <> 10000 AND asset_id > 0)))
);
