SET LOCAL lock_timeout = '5s';

CREATE TABLE player_expedition_batch_accepts (
    user_id BIGINT NOT NULL REFERENCES players(user_id) ON DELETE CASCADE,
    operation_key TEXT NOT NULL CHECK (length(operation_key) BETWEEN 1 AND 512),
    request_json JSONB NOT NULL CHECK (jsonb_typeof(request_json)='object'),
    response_json TEXT NOT NULL CHECK (jsonb_typeof(response_json::jsonb)='object'),
    accepted_at TIMESTAMPTZ NOT NULL,
    PRIMARY KEY (user_id,operation_key)
);
