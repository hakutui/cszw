CREATE TABLE player_unit_exp_item_operations (
    transaction_id UUID PRIMARY KEY,
    user_id BIGINT NOT NULL REFERENCES players(user_id) ON DELETE CASCADE,
    operation_id TEXT NOT NULL CHECK (length(operation_id) BETWEEN 1 AND 128),
    request_fingerprint TEXT NOT NULL,
    is_legacy_operation BOOLEAN NOT NULL,
    replay_until TIMESTAMPTZ NULL,
    rule_revision TEXT NOT NULL,
    unit_id INTEGER NOT NULL CHECK (unit_id > 0),
    item_lines JSONB NOT NULL CHECK (jsonb_typeof(item_lines) = 'array'),
    credited_exp INTEGER NOT NULL CHECK (credited_exp > 0),
    before_level INTEGER NOT NULL CHECK (before_level > 0),
    before_exp INTEGER NOT NULL CHECK (before_exp >= 0),
    after_level INTEGER NOT NULL CHECK (after_level > 0),
    after_exp INTEGER NOT NULL CHECK (after_exp > before_exp),
    response_json TEXT NOT NULL,
    created_at TIMESTAMPTZ NOT NULL,
    UNIQUE (user_id, operation_id),
    CHECK (
        (is_legacy_operation AND replay_until IS NOT NULL) OR
        (NOT is_legacy_operation AND replay_until IS NULL)
    )
);

CREATE INDEX ix_player_unit_exp_item_operations_legacy_replay
    ON player_unit_exp_item_operations
        (user_id, request_fingerprint, replay_until DESC, created_at DESC)
    WHERE is_legacy_operation;

INSERT INTO player_unit_exp_item_operations
    (transaction_id, user_id, operation_id, request_fingerprint,
     is_legacy_operation, replay_until, rule_revision, unit_id,
     item_lines, credited_exp, before_level, before_exp,
     after_level, after_exp, response_json, created_at)
SELECT
    transaction_id,
    user_id,
    'migrated-preview:' || transaction_id::text,
    request_fingerprint,
    TRUE,
    'infinity'::timestamptz,
    'unit-exp-item-preview-legacy/v1',
    unit_id,
    jsonb_build_array(
        jsonb_build_object('ItemId', item_id, 'ItemCount', item_count)),
    after_exp - before_exp,
    before_level,
    before_exp,
    after_level,
    after_exp,
    response_json,
    created_at
FROM player_unit_exp_item_transactions
WHERE operation = 'unit_use_exp_items_preview_v1'
  AND after_exp > before_exp;
