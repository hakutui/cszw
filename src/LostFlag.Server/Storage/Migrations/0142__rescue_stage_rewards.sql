SET LOCAL lock_timeout = '5s';

ALTER TABLE player_rescue_profiles
    ADD COLUMN accept_point BIGINT NOT NULL DEFAULT 0 CHECK (accept_point >= 0);

-- Wiki: 100 代行武勲 once per stage; no verified month/event reset.
CREATE TABLE player_rescue_rewarded_stages (
    user_id BIGINT NOT NULL REFERENCES players(user_id) ON DELETE CASCADE,
    target_battle_category INTEGER NOT NULL,
    target_battle_id INTEGER NOT NULL,
    target_battle_level INTEGER NOT NULL,
    request_auth_id BIGINT NOT NULL REFERENCES player_rescue_requests(auth_id),
    rewarded_at TIMESTAMPTZ NOT NULL,
    PRIMARY KEY (user_id, target_battle_category, target_battle_id, target_battle_level),
    UNIQUE (request_auth_id)
);
