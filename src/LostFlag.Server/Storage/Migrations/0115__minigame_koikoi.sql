SET LOCAL lock_timeout = '5s';

-- Koi-Koi (花札) mini-game persistence.
--
-- The match itself (dealing, AI, scoring) runs entirely on the client; the
-- server owns the two xorshift128 seeds, the point ledger and the settings.
-- Card / yaku / tactics master data stays in the client resource packages and
-- is intentionally not mirrored here.
--
-- Three stores the mini-game deliberately does NOT get:
--   * owned customisation items live in player_asset_balances as assortment
--     type 2201, because that is what Master/assortments already grants;
--   * unlocked opponents are not stored — all 245 are published, matching the
--     全开 policy the rest of this build uses;
--   * skip idempotency reuses player_operations, like every other flow.

CREATE TABLE player_koikoi_status (
    user_id BIGINT PRIMARY KEY REFERENCES players(user_id) ON DELETE CASCADE,
    koikoi_tutorial_status INTEGER NOT NULL DEFAULT 0 CHECK (koikoi_tutorial_status >= 0),
    daily_stock_minigame_point BIGINT NOT NULL DEFAULT 0 CHECK (daily_stock_minigame_point >= 0),
    daily_stock_business_date DATE NOT NULL,
    background_id BIGINT NOT NULL CHECK (background_id > 0),
    card_front_pattern_id BIGINT NOT NULL CHECK (card_front_pattern_id > 0),
    card_back_pattern_id BIGINT NOT NULL CHECK (card_back_pattern_id > 0),
    bgm_id BIGINT NOT NULL CHECK (bgm_id > 0),
    is_bgm_change BOOLEAN NOT NULL DEFAULT FALSE,
    created_at TIMESTAMPTZ NOT NULL,
    updated_at TIMESTAMPTZ NOT NULL
);

-- One row per /minigamekoikoi/start. Completed by /minigamekoikoi/finish or
-- discarded by /minigamekoikoi/retire. Also answers "has this account faced
-- this opponent before", which decides whether start reports unlocked lines.
CREATE TABLE player_koikoi_matches (
    match_sequence BIGSERIAL NOT NULL UNIQUE,
    match_id UUID PRIMARY KEY,
    user_id BIGINT NOT NULL REFERENCES players(user_id) ON DELETE CASCADE,
    session_id TEXT NOT NULL,
    minigame_koikoi_unit_id INTEGER NOT NULL CHECK (minigame_koikoi_unit_id > 0),
    difficulty INTEGER NOT NULL CHECK (difficulty BETWEEN 1 AND 3),
    is_skip BOOLEAN NOT NULL,
    is_first BOOLEAN NOT NULL,
    deal_seed_x BIGINT NOT NULL,
    deal_seed_y BIGINT NOT NULL,
    deal_seed_z BIGINT NOT NULL,
    deal_seed_w BIGINT NOT NULL,
    ai_seed_x BIGINT NOT NULL,
    ai_seed_y BIGINT NOT NULL,
    ai_seed_z BIGINT NOT NULL,
    ai_seed_w BIGINT NOT NULL,
    started_at TIMESTAMPTZ NOT NULL,
    completed_at TIMESTAMPTZ,
    outcome TEXT CHECK (outcome IN ('finished', 'retired')),
    point_user INTEGER CHECK (point_user >= 0),
    point_rival INTEGER CHECK (point_rival >= 0),
    granted_minigame_point BIGINT CHECK (granted_minigame_point >= 0),
    round_logs_json TEXT,
    CHECK (
        (completed_at IS NULL AND outcome IS NULL AND granted_minigame_point IS NULL)
        OR (completed_at IS NOT NULL AND outcome IS NOT NULL AND granted_minigame_point IS NOT NULL)
    )
);

CREATE UNIQUE INDEX one_active_koikoi_match_per_user
    ON player_koikoi_matches(user_id) WHERE completed_at IS NULL;

CREATE INDEX player_koikoi_matches_history
    ON player_koikoi_matches(user_id, started_at DESC);

CREATE INDEX player_koikoi_matches_by_opponent
    ON player_koikoi_matches(user_id, minigame_koikoi_unit_id);
