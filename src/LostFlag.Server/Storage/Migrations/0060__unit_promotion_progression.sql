CREATE TABLE player_unit_promotion_operations (
    transaction_id UUID PRIMARY KEY,
    user_id BIGINT NOT NULL REFERENCES players(user_id) ON DELETE CASCADE,
    operation_id TEXT NOT NULL CHECK (length(operation_id) BETWEEN 1 AND 128),
    request_fingerprint TEXT NOT NULL,
    is_legacy_operation BOOLEAN NOT NULL,
    replay_until TIMESTAMPTZ NULL,
    rule_revision TEXT NOT NULL,
    rule_snapshot_json JSONB NOT NULL CHECK (jsonb_typeof(rule_snapshot_json) = 'object'),
    rule_fingerprint TEXT NOT NULL,
    unit_id INTEGER NOT NULL CHECK (unit_id > 0),
    before_promotion_level INTEGER NOT NULL CHECK (before_promotion_level >= 0),
    after_promotion_level INTEGER NOT NULL CHECK (
        after_promotion_level = before_promotion_level + 1),
    response_json TEXT NOT NULL,
    created_at TIMESTAMPTZ NOT NULL,
    UNIQUE (user_id, operation_id),
    CHECK (
        (is_legacy_operation AND replay_until IS NOT NULL) OR
        (NOT is_legacy_operation AND replay_until IS NULL)
    )
);

CREATE INDEX ix_player_unit_promotion_operations_legacy_replay
    ON player_unit_promotion_operations
        (user_id, request_fingerprint, replay_until DESC, created_at DESC)
    WHERE is_legacy_operation;

INSERT INTO player_unit_promotion_operations
    (transaction_id, user_id, operation_id, request_fingerprint,
     is_legacy_operation, replay_until, rule_revision,
     rule_snapshot_json, rule_fingerprint, unit_id,
     before_promotion_level, after_promotion_level, response_json, created_at)
SELECT
    transaction_id,
    user_id,
    'migrated-promotion:' || transaction_id::text,
    request_fingerprint,
    TRUE,
    created_at + INTERVAL '15 seconds',
    'unit-promotion-preview-legacy/v1',
    jsonb_build_object(
        'source_id', 20101,
        'unit_id', unit_id,
        'before_promotion_level', before_promotion_level,
        'after_promotion_level', after_promotion_level,
        'minimum_unit_rank', 0,
        'minimum_unit_level', 1,
        'skill_max_step', 2,
        'additional_max_hp', 900,
        'additional_attack', 60,
        'additional_defense', 0,
        'additional_skill_step_max_level', 0,
        'additional_skill_passive_max_level', 0,
        'materials', jsonb_build_array(
            jsonb_build_object('assortment_type', 2201, 'item_id', 4000201, 'count', 1),
            jsonb_build_object('assortment_type', 2201, 'item_id', 4000301, 'count', 1),
            jsonb_build_object('assortment_type', 2201, 'item_id', 4000601, 'count', 2))),
    request_fingerprint,
    unit_id,
    before_promotion_level,
    after_promotion_level,
    response_json,
    created_at
FROM player_unit_promotion_transactions
WHERE operation = 'unit_promotion:v1'
  AND unit_id = 201
  AND before_promotion_level = 0
  AND after_promotion_level = 1;
