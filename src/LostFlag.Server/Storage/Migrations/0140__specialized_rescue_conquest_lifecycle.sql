SET LOCAL lock_timeout = '5s';

-- Live snapshots for the native specialized battle contracts. Saved decks are
-- configuration; these rows are the immutable input to a running battle.
CREATE TABLE player_totalwar_battles (
    battle_id UUID PRIMARY KEY,
    user_id BIGINT NOT NULL REFERENCES players(user_id) ON DELETE CASCADE,
    totalwar_id INTEGER NOT NULL CHECK (totalwar_id > 0),
    event_phase INTEGER NOT NULL CHECK (event_phase BETWEEN 1 AND 3),
    stage_id INTEGER NOT NULL CHECK (stage_id > 0),
    boss_level INTEGER NOT NULL CHECK (boss_level >= 1),
    deck_json JSONB NOT NULL DEFAULT '[]'::jsonb,
    mercenary_json JSONB,
    started_at TIMESTAMPTZ NOT NULL,
    updated_at TIMESTAMPTZ NOT NULL,
    completed_at TIMESTAMPTZ,
    outcome TEXT CHECK (outcome IN ('finished', 'failed', 'retired')),
    score_36_25 NUMERIC(12,0) NOT NULL DEFAULT 0 CHECK (score_36_25 >= 0),
    score_24_13 NUMERIC(12,0) NOT NULL DEFAULT 0 CHECK (score_24_13 >= 0),
    score_12_1 NUMERIC(12,0) NOT NULL DEFAULT 0 CHECK (score_12_1 >= 0),
    result_json JSONB NOT NULL DEFAULT '{}'::jsonb,
    CHECK (updated_at >= started_at),
    CHECK ((completed_at IS NULL AND outcome IS NULL)
        OR (completed_at IS NOT NULL AND outcome IS NOT NULL AND completed_at >= started_at))
);
CREATE UNIQUE INDEX one_active_totalwar_battle_per_user
    ON player_totalwar_battles(user_id) WHERE completed_at IS NULL;
CREATE INDEX player_totalwar_battles_history
    ON player_totalwar_battles(user_id, totalwar_id, started_at DESC);

CREATE TABLE player_rescue_profiles (
    user_id BIGINT PRIMARY KEY REFERENCES players(user_id) ON DELETE CASCADE,
    rescue_point BIGINT NOT NULL DEFAULT 0 CHECK (rescue_point >= 0),
    total_rescue_count INTEGER NOT NULL DEFAULT 0 CHECK (total_rescue_count >= 0),
    updated_at TIMESTAMPTZ NOT NULL
);

CREATE SEQUENCE player_rescue_auth_id_seq AS BIGINT;
ALTER SEQUENCE player_rescue_auth_id_seq MAXVALUE 2147483647;
SELECT setval('player_rescue_auth_id_seq', 1500000000, FALSE);

CREATE TABLE player_rescue_requests (
    auth_id BIGINT NOT NULL DEFAULT nextval('player_rescue_auth_id_seq'),
    rescue_code TEXT NOT NULL,
    requester_user_id BIGINT NOT NULL REFERENCES players(user_id) ON DELETE CASCADE,
    target_event_id INTEGER NOT NULL DEFAULT 0,
    target_battle_category INTEGER NOT NULL,
    target_battle_id INTEGER NOT NULL,
    target_battle_level INTEGER NOT NULL DEFAULT 1,
    public_type INTEGER NOT NULL DEFAULT 0,
    rescue_battle_type INTEGER NOT NULL DEFAULT 0 CHECK (rescue_battle_type BETWEEN 0 AND 2),
    status INTEGER NOT NULL DEFAULT 0 CHECK (status BETWEEN 0 AND 5),
    accepted_user_id BIGINT REFERENCES players(user_id) ON DELETE SET NULL,
    requester_snapshot JSONB NOT NULL DEFAULT '{}'::jsonb,
    acceptor_snapshot JSONB,
    result_json JSONB,
    reward_committed BOOLEAN NOT NULL DEFAULT FALSE,
    battle_id UUID,
    created_at TIMESTAMPTZ NOT NULL,
    updated_at TIMESTAMPTZ NOT NULL,
    accepted_at TIMESTAMPTZ,
    completed_at TIMESTAMPTZ,
    PRIMARY KEY (auth_id),
    UNIQUE (rescue_code),
    CHECK (updated_at >= created_at),
    CHECK ((accepted_user_id IS NULL AND accepted_at IS NULL)
        OR (accepted_user_id IS NOT NULL AND accepted_at IS NOT NULL)),
    CHECK ((completed_at IS NULL) OR (completed_at >= created_at))
);
CREATE INDEX player_rescue_requests_pending
    ON player_rescue_requests(target_battle_category, target_battle_id, status, created_at);
CREATE INDEX player_rescue_requests_requester
    ON player_rescue_requests(requester_user_id, status, created_at DESC);

CREATE TABLE player_rescue_decks (
    user_id BIGINT NOT NULL REFERENCES players(user_id) ON DELETE CASCADE,
    rescue_battle_type INTEGER NOT NULL CHECK (rescue_battle_type BETWEEN 0 AND 2),
    deck_json JSONB NOT NULL DEFAULT '[]'::jsonb,
    updated_at TIMESTAMPTZ NOT NULL,
    PRIMARY KEY (user_id, rescue_battle_type)
);

CREATE TABLE player_conquest_orders (
    order_id UUID PRIMARY KEY,
    requester_user_id BIGINT NOT NULL REFERENCES players(user_id) ON DELETE CASCADE,
    target_user_id BIGINT,
    target_stage_id INTEGER NOT NULL DEFAULT 0,
    order_type INTEGER NOT NULL DEFAULT 0,
    status INTEGER NOT NULL DEFAULT 0 CHECK (status BETWEEN 0 AND 3),
    payload_json JSONB NOT NULL DEFAULT '{}'::jsonb,
    result_json JSONB,
    operation_id TEXT,
    created_at TIMESTAMPTZ NOT NULL,
    updated_at TIMESTAMPTZ NOT NULL,
    completed_at TIMESTAMPTZ
);
CREATE INDEX player_conquest_orders_requester
    ON player_conquest_orders(requester_user_id, status, created_at DESC);
CREATE INDEX player_conquest_orders_target
    ON player_conquest_orders(target_user_id, status, created_at DESC);
