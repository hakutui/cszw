SET LOCAL lock_timeout = '5s';

ALTER TABLE player_expeditions DROP CONSTRAINT ck_player_expeditions_status;
ALTER TABLE player_expeditions ADD CONSTRAINT ck_player_expeditions_status
    CHECK (status IN (20, 30, 40, 50, 60));
ALTER TABLE player_expeditions ADD CONSTRAINT ck_player_expeditions_discarded
    CHECK (status <> 40 OR (deck_id = 0 AND deck_json::jsonb = '[]'::jsonb
        AND accept_fingerprint IS NULL AND finish_fingerprint IS NULL
        AND finish_response_json IS NULL AND claimed_at IS NULL AND reduced_time = 0 AND NOT is_expired));

CREATE TABLE player_expedition_discard_operations (
    user_id BIGINT NOT NULL REFERENCES players(user_id) ON DELETE CASCADE,
    operation_key TEXT NOT NULL CHECK (length(operation_key) BETWEEN 1 AND 137),
    auth_id BIGINT NOT NULL CHECK (auth_id BETWEEN 1 AND 2147483647),
    run_id UUID NOT NULL,
    response_json TEXT NOT NULL CHECK (jsonb_typeof(response_json::jsonb) = 'object'),
    created_at TIMESTAMPTZ NOT NULL,
    PRIMARY KEY (user_id, operation_key),
    FOREIGN KEY (user_id, auth_id) REFERENCES player_expeditions(user_id, auth_id)
);
CREATE INDEX ix_expedition_discard_run ON player_expedition_discard_operations(user_id, run_id);
