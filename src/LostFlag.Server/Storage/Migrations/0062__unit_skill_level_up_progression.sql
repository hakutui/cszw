CREATE TABLE player_unit_skill_level_up_operations (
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
    unit_id INTEGER NOT NULL CHECK (unit_id > 0),
    learning_type INTEGER NOT NULL CHECK (learning_type >= 0),
    skill_slot INTEGER NOT NULL CHECK (skill_slot > 0),
    skill_id INTEGER NOT NULL CHECK (skill_id > 0),
    before_level INTEGER NOT NULL CHECK (before_level BETWEEN 1 AND 14),
    after_level INTEGER NOT NULL CHECK (
        after_level > before_level AND after_level BETWEEN 2 AND 15),
    use_skill_pt INTEGER NOT NULL CHECK (use_skill_pt > 0),
    response_json TEXT NOT NULL CHECK (length(btrim(response_json)) > 0),
    created_at TIMESTAMPTZ NOT NULL,
    UNIQUE (user_id, operation_id),
    CHECK (
        rule_snapshot_json @> jsonb_build_object(
            'revision', rule_revision,
            'unit_id', unit_id,
            'learning_type', learning_type,
            'skill_slot', skill_slot,
            'skill_id', skill_id,
            'before_level', before_level,
            'after_level', after_level,
            'skill_point_cost', use_skill_pt
        )
    ),
    CHECK (
        (is_legacy_operation AND replay_until = created_at + INTERVAL '15 seconds') OR
        (NOT is_legacy_operation AND replay_until IS NULL)
    )
);

CREATE INDEX ix_player_unit_skill_level_up_operations_legacy_replay
    ON player_unit_skill_level_up_operations
        (user_id, request_fingerprint, replay_until DESC, created_at DESC)
    WHERE is_legacy_operation;
