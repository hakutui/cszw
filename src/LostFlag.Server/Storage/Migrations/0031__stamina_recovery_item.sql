CREATE TABLE IF NOT EXISTS player_stamina_recovery_operations (
    transaction_id UUID PRIMARY KEY,
    user_id BIGINT NOT NULL REFERENCES players(user_id) ON DELETE CASCADE,
    operation_id TEXT NOT NULL CHECK (
        length(operation_id) BETWEEN 1 AND 128 AND
        operation_id ~ '^[A-Za-z0-9._:-]+$'),
    request_fingerprint TEXT NOT NULL CHECK (
        length(request_fingerprint) BETWEEN 1 AND 128),
    item_id INTEGER NOT NULL CHECK (item_id > 0),
    item_count INTEGER NOT NULL CHECK (item_count > 0),
    is_legacy_operation BOOLEAN NOT NULL DEFAULT FALSE,
    policy_revision TEXT NULL CHECK (
        policy_revision IS NULL OR length(policy_revision) BETWEEN 1 AND 120),
    recovery_amount INTEGER NULL CHECK (recovery_amount IS NULL OR recovery_amount > 0),
    restored_stamina INTEGER NULL CHECK (
        restored_stamina IS NULL OR restored_stamina >= 0),
    state TEXT NOT NULL CHECK (state IN ('pending', 'completed', 'failed')),
    error_code TEXT NULL,
    before_max_stamina INTEGER NULL,
    before_stamina INTEGER NULL,
    before_reserved_stamina INTEGER NULL,
    after_max_stamina INTEGER NULL,
    after_stamina INTEGER NULL,
    after_reserved_stamina INTEGER NULL,
    before_assets_json TEXT NULL,
    after_assets_json TEXT NULL,
    response_json TEXT NULL,
    created_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    replay_until TIMESTAMPTZ NULL,
    completed_at TIMESTAMPTZ NULL,
    UNIQUE (user_id, operation_id),
    CHECK (
        (state = 'pending' AND error_code IS NULL AND response_json IS NULL AND
         completed_at IS NULL) OR
        (state = 'completed' AND error_code IS NULL AND response_json IS NOT NULL AND
         before_max_stamina IS NOT NULL AND before_stamina IS NOT NULL AND
         before_reserved_stamina IS NOT NULL AND after_max_stamina IS NOT NULL AND
         after_stamina IS NOT NULL AND after_reserved_stamina IS NOT NULL AND
         before_assets_json IS NOT NULL AND after_assets_json IS NOT NULL AND
         completed_at IS NOT NULL) OR
        (state = 'failed' AND error_code IS NOT NULL AND response_json IS NOT NULL AND
         completed_at IS NOT NULL))
    ,CHECK (
        (state = 'pending' AND replay_until IS NULL) OR
        (state <> 'pending' AND is_legacy_operation AND
         replay_until = created_at + INTERVAL '15 seconds') OR
        (state <> 'pending' AND NOT is_legacy_operation AND replay_until IS NULL))
    ,CHECK (
        state <> 'completed' OR
        policy_revision IS NOT NULL AND recovery_amount IS NOT NULL AND
        restored_stamina IS NOT NULL)
);

CREATE INDEX IF NOT EXISTS ix_player_stamina_recovery_operations_user
    ON player_stamina_recovery_operations (user_id, created_at, transaction_id);

CREATE INDEX IF NOT EXISTS ix_player_stamina_recovery_operations_legacy_replay
    ON player_stamina_recovery_operations
        (user_id, request_fingerprint, replay_until DESC, transaction_id)
    WHERE is_legacy_operation;
