SET LOCAL lock_timeout = '5s';

-- Raid (調伏戦) / Total War (封滅戦) / Kaleidoscope (万華鏡) persistence.
--
-- Both events share the same shape: a per-event status row, a bag of pieces
-- (碎片) the player rolls, one kaleidoscope board per event that the pieces are
-- socketed into, and a jackpot (ジャックポット) ladder. Raid additionally owns a
-- live boss battle; Total War owns per-stage records instead.
--
-- Master data (raids, level zones, piece elements/effects/combinations, drop
-- boxes, jackpot settings) stays in Content/recovered-raid-740.json and
-- Content/recovered-totalwar-740.json and is intentionally not mirrored here.
--
-- Stores these flows deliberately do NOT get:
--   * decks reuse player_specialized_decks / _equipments / _operations — the
--     `mode` column already separates raid from total war from normal;
--   * request idempotency reuses player_operations, like every other flow;
--   * earned points / drops / tickets land in player_asset_balances plus
--     player_asset_ledger, because that is what Master/assortments grants;
--   * kaleidoscope membership is the `is_in_kaleidoscope` flag on the piece
--     row — a piece belongs to at most one board, so a join table would only
--     add a second place for the same fact to be wrong;
--   * no leaderboard table: this build is single-player, so ranking responses
--     are derived from the player's own status/stage rows at read time.
--
-- Total war scores are 36-digit values split by the client into three 12-digit
-- chunks (TotalWarScore.chunk_36_25 / _24_13 / _12_1). They do NOT fit in a
-- 64-bit integer, so every score is stored as three NUMERIC(12,0) columns and
-- never as BIGINT.

-- ---------------------------------------------------------------- raid ----

CREATE TABLE player_raid_statuses (
    user_id BIGINT NOT NULL REFERENCES players(user_id) ON DELETE CASCADE,
    raid_id INTEGER NOT NULL CHECK (raid_id > 0),
    status INTEGER NOT NULL DEFAULT 0 CHECK (status >= 0),
    raid_point BIGINT NOT NULL DEFAULT 0 CHECK (raid_point >= 0),
    total_raid_point BIGINT NOT NULL DEFAULT 0 CHECK (total_raid_point >= 0),
    created_at TIMESTAMPTZ NOT NULL,
    updated_at TIMESTAMPTZ NOT NULL,
    PRIMARY KEY (user_id, raid_id),
    CHECK (updated_at >= created_at),
    CHECK (total_raid_point >= raid_point)
);

CREATE SEQUENCE IF NOT EXISTS player_raid_piece_auth_id_seq AS BIGINT;

ALTER SEQUENCE player_raid_piece_auth_id_seq
    MAXVALUE 2147483647;

SELECT setval('player_raid_piece_auth_id_seq', 1300000000, FALSE);

CREATE TABLE player_raid_pieces (
    auth_id BIGINT NOT NULL DEFAULT nextval('player_raid_piece_auth_id_seq'),
    user_id BIGINT NOT NULL REFERENCES players(user_id) ON DELETE CASCADE,
    raid_id INTEGER NOT NULL CHECK (raid_id > 0),
    status INTEGER NOT NULL DEFAULT 0 CHECK (status >= 0),
    is_locked BOOLEAN NOT NULL DEFAULT FALSE,
    is_in_kaleidoscope BOOLEAN NOT NULL DEFAULT FALSE,
    raid_piece_element_id INTEGER NOT NULL CHECK (raid_piece_element_id > 0),
    rarity INTEGER NOT NULL CHECK (rarity BETWEEN 1 AND 5),
    cost INTEGER NOT NULL CHECK (cost >= 0),
    raid_piece_effect_id INTEGER NOT NULL CHECK (raid_piece_effect_id > 0),
    effect_size BIGINT NOT NULL DEFAULT 0 CHECK (effect_size >= 0),
    effect_value BIGINT NOT NULL DEFAULT 0 CHECK (effect_value >= 0),
    assessment_score INTEGER NOT NULL DEFAULT 0 CHECK (assessment_score >= 0),
    got_at TIMESTAMPTZ NOT NULL,
    updated_at TIMESTAMPTZ NOT NULL,
    disposed_at TIMESTAMPTZ,
    PRIMARY KEY (user_id, auth_id),
    CHECK (auth_id BETWEEN 1 AND 2147483647),
    CHECK (updated_at >= got_at),
    CHECK (disposed_at IS NULL OR disposed_at >= got_at),
    -- A socketed piece can be neither discarded nor silently unlocked away.
    CHECK (NOT is_in_kaleidoscope OR disposed_at IS NULL)
);

ALTER SEQUENCE player_raid_piece_auth_id_seq
    OWNED BY player_raid_pieces.auth_id;

CREATE UNIQUE INDEX player_raid_pieces_auth_id_key ON player_raid_pieces(auth_id);

CREATE INDEX player_raid_pieces_owned
    ON player_raid_pieces(user_id, raid_id)
    WHERE disposed_at IS NULL;

CREATE INDEX player_raid_pieces_socketed
    ON player_raid_pieces(user_id, raid_id)
    WHERE is_in_kaleidoscope;

CREATE TABLE player_raid_kaleidoscopes (
    user_id BIGINT NOT NULL REFERENCES players(user_id) ON DELETE CASCADE,
    raid_id INTEGER NOT NULL CHECK (raid_id > 0),
    max_cost INTEGER NOT NULL DEFAULT 0 CHECK (max_cost >= 0),
    cost INTEGER NOT NULL DEFAULT 0 CHECK (cost >= 0),
    assessment_score INTEGER NOT NULL DEFAULT 0 CHECK (assessment_score >= 0),
    created_at TIMESTAMPTZ NOT NULL,
    updated_at TIMESTAMPTZ NOT NULL,
    PRIMARY KEY (user_id, raid_id),
    CHECK (cost <= max_cost),
    CHECK (updated_at >= created_at)
);

CREATE TABLE player_raid_boss_battles (
    battle_id UUID PRIMARY KEY,
    user_id BIGINT NOT NULL REFERENCES players(user_id) ON DELETE CASCADE,
    raid_id INTEGER NOT NULL CHECK (raid_id > 0),
    raid_level INTEGER NOT NULL CHECK (raid_level BETWEEN 1 AND 1000),
    level_zone_id INTEGER NOT NULL CHECK (level_zone_id > 0),
    current_phase_no INTEGER NOT NULL CHECK (current_phase_no BETWEEN 1 AND 3),
    max_phase_no INTEGER NOT NULL CHECK (max_phase_no BETWEEN 1 AND 3),
    status INTEGER NOT NULL DEFAULT 0 CHECK (status >= 0),
    remaining_boss_hp BIGINT NOT NULL CHECK (remaining_boss_hp >= 0),
    berserk_level INTEGER NOT NULL DEFAULT 0 CHECK (berserk_level >= 0),
    berserk_gauge BIGINT NOT NULL DEFAULT 0 CHECK (berserk_gauge >= 0),
    remaining_boss_skill_power BIGINT NOT NULL DEFAULT 0 CHECK (remaining_boss_skill_power >= 0),
    temporary_decks_json JSONB NOT NULL DEFAULT '[]'::jsonb,
    sorted_out_decks_info_json JSONB NOT NULL DEFAULT '[]'::jsonb,
    drop_info_json JSONB NOT NULL DEFAULT '[]'::jsonb,
    revision TEXT NOT NULL,
    started_at TIMESTAMPTZ NOT NULL,
    updated_at TIMESTAMPTZ NOT NULL,
    completed_at TIMESTAMPTZ,
    outcome TEXT CHECK (outcome IN ('finished', 'retired')),
    CHECK (current_phase_no <= max_phase_no),
    CHECK (updated_at >= started_at),
    CHECK ((completed_at IS NULL AND outcome IS NULL)
        OR (completed_at IS NOT NULL AND outcome IS NOT NULL AND completed_at >= started_at))
);

CREATE UNIQUE INDEX one_active_raid_boss_battle_per_user
    ON player_raid_boss_battles(user_id)
    WHERE completed_at IS NULL;

CREATE INDEX player_raid_boss_battles_history
    ON player_raid_boss_battles(user_id, raid_id, started_at DESC);

CREATE TABLE player_raid_jackpots (
    user_id BIGINT NOT NULL REFERENCES players(user_id) ON DELETE CASCADE,
    raid_id INTEGER NOT NULL CHECK (raid_id > 0),
    step INTEGER NOT NULL CHECK (step > 0),
    result_type INTEGER NOT NULL DEFAULT 0 CHECK (result_type >= 0),
    friend_user_id BIGINT,
    friend_user_name TEXT,
    is_deleted_friend BOOLEAN NOT NULL DEFAULT FALSE,
    achieved_at TIMESTAMPTZ NOT NULL,
    PRIMARY KEY (user_id, raid_id, step),
    CHECK ((friend_user_id IS NULL AND friend_user_name IS NULL)
        OR (friend_user_id IS NOT NULL AND friend_user_name IS NOT NULL))
);

-- ----------------------------------------------------------- total war ----

CREATE TABLE player_totalwar_statuses (
    user_id BIGINT NOT NULL REFERENCES players(user_id) ON DELETE CASCADE,
    totalwar_id INTEGER NOT NULL CHECK (totalwar_id > 0),
    status INTEGER NOT NULL DEFAULT 0 CHECK (status >= 0),
    checked_event_phase INTEGER NOT NULL DEFAULT 0 CHECK (checked_event_phase BETWEEN 0 AND 3),
    total_score_36_25 NUMERIC(12,0) NOT NULL DEFAULT 0 CHECK (total_score_36_25 >= 0),
    total_score_24_13 NUMERIC(12,0) NOT NULL DEFAULT 0 CHECK (total_score_24_13 >= 0),
    total_score_12_1 NUMERIC(12,0) NOT NULL DEFAULT 0 CHECK (total_score_12_1 >= 0),
    total_totalwar_point BIGINT NOT NULL DEFAULT 0 CHECK (total_totalwar_point >= 0),
    totalwar_point BIGINT NOT NULL DEFAULT 0 CHECK (totalwar_point >= 0),
    total_another_point BIGINT NOT NULL DEFAULT 0 CHECK (total_another_point >= 0),
    another_point BIGINT NOT NULL DEFAULT 0 CHECK (another_point >= 0),
    created_at TIMESTAMPTZ NOT NULL,
    updated_at TIMESTAMPTZ NOT NULL,
    PRIMARY KEY (user_id, totalwar_id),
    CHECK (updated_at >= created_at),
    CHECK (total_totalwar_point >= totalwar_point),
    CHECK (total_another_point >= another_point)
);

CREATE SEQUENCE IF NOT EXISTS player_totalwar_piece_auth_id_seq AS BIGINT;

ALTER SEQUENCE player_totalwar_piece_auth_id_seq
    MAXVALUE 2147483647;

SELECT setval('player_totalwar_piece_auth_id_seq', 1400000000, FALSE);

CREATE TABLE player_totalwar_pieces (
    auth_id BIGINT NOT NULL DEFAULT nextval('player_totalwar_piece_auth_id_seq'),
    user_id BIGINT NOT NULL REFERENCES players(user_id) ON DELETE CASCADE,
    totalwar_id INTEGER NOT NULL CHECK (totalwar_id > 0),
    status INTEGER NOT NULL DEFAULT 0 CHECK (status >= 0),
    is_locked BOOLEAN NOT NULL DEFAULT FALSE,
    is_in_kaleidoscope BOOLEAN NOT NULL DEFAULT FALSE,
    totalwar_piece_element_id INTEGER NOT NULL CHECK (totalwar_piece_element_id > 0),
    rarity INTEGER NOT NULL CHECK (rarity BETWEEN 1 AND 5),
    cost INTEGER NOT NULL CHECK (cost >= 0),
    totalwar_piece_effect_id INTEGER NOT NULL CHECK (totalwar_piece_effect_id > 0),
    effect_size BIGINT NOT NULL DEFAULT 0 CHECK (effect_size >= 0),
    effect_value BIGINT NOT NULL DEFAULT 0 CHECK (effect_value >= 0),
    assessment_score INTEGER NOT NULL DEFAULT 0 CHECK (assessment_score >= 0),
    got_at TIMESTAMPTZ NOT NULL,
    updated_at TIMESTAMPTZ NOT NULL,
    disposed_at TIMESTAMPTZ,
    PRIMARY KEY (user_id, auth_id),
    CHECK (auth_id BETWEEN 1 AND 2147483647),
    CHECK (updated_at >= got_at),
    CHECK (disposed_at IS NULL OR disposed_at >= got_at),
    CHECK (NOT is_in_kaleidoscope OR disposed_at IS NULL)
);

ALTER SEQUENCE player_totalwar_piece_auth_id_seq
    OWNED BY player_totalwar_pieces.auth_id;

CREATE UNIQUE INDEX player_totalwar_pieces_auth_id_key ON player_totalwar_pieces(auth_id);

CREATE INDEX player_totalwar_pieces_owned
    ON player_totalwar_pieces(user_id, totalwar_id)
    WHERE disposed_at IS NULL;

CREATE INDEX player_totalwar_pieces_socketed
    ON player_totalwar_pieces(user_id, totalwar_id)
    WHERE is_in_kaleidoscope;

CREATE TABLE player_totalwar_kaleidoscopes (
    user_id BIGINT NOT NULL REFERENCES players(user_id) ON DELETE CASCADE,
    totalwar_id INTEGER NOT NULL CHECK (totalwar_id > 0),
    max_cost INTEGER NOT NULL DEFAULT 0 CHECK (max_cost >= 0),
    cost INTEGER NOT NULL DEFAULT 0 CHECK (cost >= 0),
    assessment_score INTEGER NOT NULL DEFAULT 0 CHECK (assessment_score >= 0),
    created_at TIMESTAMPTZ NOT NULL,
    updated_at TIMESTAMPTZ NOT NULL,
    PRIMARY KEY (user_id, totalwar_id),
    CHECK (cost <= max_cost),
    CHECK (updated_at >= created_at)
);

CREATE TABLE player_totalwar_stages (
    user_id BIGINT NOT NULL REFERENCES players(user_id) ON DELETE CASCADE,
    totalwar_id INTEGER NOT NULL CHECK (totalwar_id > 0),
    event_phase INTEGER NOT NULL CHECK (event_phase BETWEEN 1 AND 3),
    stage_id INTEGER NOT NULL CHECK (stage_id > 0),
    status INTEGER NOT NULL DEFAULT 0 CHECK (status >= 0),
    created_at TIMESTAMPTZ NOT NULL,
    updated_at TIMESTAMPTZ NOT NULL,
    PRIMARY KEY (user_id, totalwar_id, event_phase, stage_id),
    CHECK (updated_at >= created_at)
);

-- One row per (stage, deck slot). deck_type separates the parallel decks the
-- client lets the player commit to the same stage.
CREATE TABLE player_totalwar_stage_deck_infos (
    user_id BIGINT NOT NULL REFERENCES players(user_id) ON DELETE CASCADE,
    totalwar_id INTEGER NOT NULL CHECK (totalwar_id > 0),
    event_phase INTEGER NOT NULL CHECK (event_phase BETWEEN 1 AND 3),
    stage_id INTEGER NOT NULL CHECK (stage_id > 0),
    deck_type INTEGER NOT NULL CHECK (deck_type >= 0),
    deck_id INTEGER NOT NULL CHECK (deck_id > 0),
    deck_json JSONB NOT NULL DEFAULT '{}'::jsonb,
    score_36_25 NUMERIC(12,0) NOT NULL DEFAULT 0 CHECK (score_36_25 >= 0),
    score_24_13 NUMERIC(12,0) NOT NULL DEFAULT 0 CHECK (score_24_13 >= 0),
    score_12_1 NUMERIC(12,0) NOT NULL DEFAULT 0 CHECK (score_12_1 >= 0),
    boss_level INTEGER NOT NULL DEFAULT 0 CHECK (boss_level >= 0),
    remaining_time_limit INTEGER NOT NULL DEFAULT 0 CHECK (remaining_time_limit >= 0),
    mvp_unit_id INTEGER NOT NULL DEFAULT 0 CHECK (mvp_unit_id >= 0),
    drop_box_rank INTEGER NOT NULL DEFAULT 0 CHECK (drop_box_rank >= 0),
    drop_box_num INTEGER NOT NULL DEFAULT 0 CHECK (drop_box_num >= 0),
    boost_drop_box_num INTEGER NOT NULL DEFAULT 0 CHECK (boost_drop_box_num >= 0),
    cleared_at TIMESTAMPTZ NOT NULL,
    updated_at TIMESTAMPTZ NOT NULL,
    PRIMARY KEY (user_id, totalwar_id, event_phase, stage_id, deck_type),
    FOREIGN KEY (user_id, totalwar_id, event_phase, stage_id)
        REFERENCES player_totalwar_stages(user_id, totalwar_id, event_phase, stage_id)
        ON DELETE CASCADE,
    CHECK (updated_at >= cleared_at)
);

CREATE TABLE player_totalwar_jackpots (
    user_id BIGINT NOT NULL REFERENCES players(user_id) ON DELETE CASCADE,
    totalwar_id INTEGER NOT NULL CHECK (totalwar_id > 0),
    step INTEGER NOT NULL CHECK (step > 0),
    result_type INTEGER NOT NULL DEFAULT 0 CHECK (result_type >= 0),
    friend_user_id BIGINT,
    friend_user_name TEXT,
    is_deleted_friend BOOLEAN NOT NULL DEFAULT FALSE,
    achieved_at TIMESTAMPTZ NOT NULL,
    PRIMARY KEY (user_id, totalwar_id, step),
    CHECK ((friend_user_id IS NULL AND friend_user_name IS NULL)
        OR (friend_user_id IS NOT NULL AND friend_user_name IS NOT NULL))
);
