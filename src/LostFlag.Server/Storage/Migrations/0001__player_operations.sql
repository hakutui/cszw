CREATE TABLE IF NOT EXISTS player_operations (
    user_id BIGINT NOT NULL CHECK (user_id > 0),
    route TEXT NOT NULL CHECK (length(route) BETWEEN 1 AND 160),
    operation_id TEXT NOT NULL CHECK (
        length(operation_id) BETWEEN 1 AND 128 AND
        operation_id ~ '^[A-Za-z0-9._:-]+$'),
    request_fingerprint TEXT NOT NULL CHECK (
        length(request_fingerprint) BETWEEN 1 AND 128),
    state TEXT NOT NULL CHECK (state IN ('pending', 'completed', 'failed')),
    response_json TEXT NULL,
    error_code TEXT NULL,
    created_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    updated_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    completed_at TIMESTAMPTZ NULL,
    PRIMARY KEY (user_id, route, operation_id),
    CHECK (
        (state = 'pending' AND response_json IS NULL AND error_code IS NULL AND completed_at IS NULL) OR
        (state = 'completed' AND response_json IS NOT NULL AND error_code IS NULL AND completed_at IS NOT NULL) OR
        (state = 'failed' AND response_json IS NOT NULL AND error_code IS NOT NULL AND completed_at IS NOT NULL))
);

CREATE INDEX IF NOT EXISTS ix_player_operations_updated
    ON player_operations (updated_at, user_id);
