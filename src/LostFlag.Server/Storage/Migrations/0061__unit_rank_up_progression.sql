CREATE TABLE player_unit_rank_up_operations (
    transaction_id UUID PRIMARY KEY,
    user_id BIGINT NOT NULL REFERENCES players(user_id) ON DELETE CASCADE,
    operation_id TEXT NOT NULL CHECK (length(btrim(operation_id)) BETWEEN 1 AND 128),
    request_fingerprint TEXT NOT NULL
        CHECK (length(btrim(request_fingerprint)) BETWEEN 1 AND 128),
    is_legacy_operation BOOLEAN NOT NULL,
    replay_until TIMESTAMPTZ NULL,
    rule_revision TEXT NOT NULL CHECK (length(btrim(rule_revision)) BETWEEN 1 AND 160),
    rule_snapshot_json JSONB NOT NULL CHECK (jsonb_typeof(rule_snapshot_json) = 'object'),
    rule_fingerprint TEXT NOT NULL
        CHECK (length(btrim(rule_fingerprint)) BETWEEN 1 AND 128),
    material_debit_json JSONB NOT NULL CHECK (
        jsonb_typeof(material_debit_json) = 'array' AND
        jsonb_array_length(material_debit_json) BETWEEN 1 AND 2),
    unit_id INTEGER NOT NULL CHECK (unit_id > 0),
    before_rank INTEGER NOT NULL CHECK (before_rank BETWEEN 1 AND 4),
    after_rank INTEGER NOT NULL CHECK (
        after_rank = before_rank + 1 AND after_rank BETWEEN 2 AND 5),
    response_json TEXT NOT NULL CHECK (length(btrim(response_json)) > 0),
    created_at TIMESTAMPTZ NOT NULL,
    UNIQUE (user_id, operation_id),
    CHECK (
        (is_legacy_operation AND replay_until = created_at + INTERVAL '15 seconds') OR
        (NOT is_legacy_operation AND replay_until IS NULL)
    )
);

CREATE INDEX ix_player_unit_rank_up_operations_legacy_replay
    ON player_unit_rank_up_operations
        (user_id, request_fingerprint, replay_until DESC, created_at DESC)
    WHERE is_legacy_operation;
