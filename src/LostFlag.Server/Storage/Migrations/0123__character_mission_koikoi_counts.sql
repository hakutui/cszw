SET LOCAL lock_timeout = '5s';

-- Keep mission progress beside the unique match row. Replaying a finish cannot
-- create another win or yaku record for the same match.
ALTER TABLE player_koikoi_matches
    ADD COLUMN mission_yaku_ids INTEGER[] NOT NULL DEFAULT ARRAY[]::INTEGER[]
        CHECK (0 < ALL (mission_yaku_ids)
            AND array_position(mission_yaku_ids, NULL::INTEGER) IS NULL);

CREATE TABLE player_koikoi_fixed_win_skip_counts (
    user_id BIGINT NOT NULL REFERENCES players(user_id) ON DELETE CASCADE,
    minigame_koikoi_unit_id INTEGER NOT NULL CHECK (minigame_koikoi_unit_id > 0),
    win_count BIGINT NOT NULL CHECK (win_count > 0),
    updated_at TIMESTAMPTZ NOT NULL,
    PRIMARY KEY (user_id, minigame_koikoi_unit_id)
);
