SET LOCAL lock_timeout = '5s';

-- User-approved local rule: an independent rescue request earns 100 once.
-- Preserve historical stage claims and migrate only rewards already paid.
-- This schema migration does not credit currency or replay old results.
CREATE TABLE player_rescue_rewarded_requests (
    user_id BIGINT NOT NULL REFERENCES players(user_id) ON DELETE CASCADE,
    request_auth_id BIGINT NOT NULL REFERENCES player_rescue_requests(auth_id),
    target_battle_category INTEGER NOT NULL,
    target_battle_id INTEGER NOT NULL,
    target_battle_level INTEGER NOT NULL,
    rewarded_at TIMESTAMPTZ NOT NULL,
    PRIMARY KEY (user_id, request_auth_id),
    UNIQUE (request_auth_id)
);

INSERT INTO player_rescue_rewarded_requests
    (user_id,request_auth_id,target_battle_category,target_battle_id,target_battle_level,rewarded_at)
SELECT user_id,request_auth_id,target_battle_category,target_battle_id,target_battle_level,rewarded_at
FROM player_rescue_rewarded_stages;
