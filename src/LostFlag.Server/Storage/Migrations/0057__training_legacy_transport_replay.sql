SET LOCAL lock_timeout = '5s';

ALTER TABLE training_operations
    ADD COLUMN IF NOT EXISTS is_legacy_operation BOOLEAN NOT NULL DEFAULT FALSE,
    ADD COLUMN IF NOT EXISTS replay_until TIMESTAMPTZ NULL;

DO $$
BEGIN
    IF NOT EXISTS (
        SELECT 1
        FROM pg_constraint
        WHERE conname = 'training_operations_legacy_replay_check'
          AND conrelid = 'training_operations'::regclass) THEN
        ALTER TABLE training_operations
            ADD CONSTRAINT training_operations_legacy_replay_check
            CHECK (
                (is_legacy_operation AND replay_until IS NOT NULL) OR
                (NOT is_legacy_operation AND replay_until IS NULL));
    END IF;
END;
$$;

CREATE INDEX IF NOT EXISTS ix_training_operations_legacy_replay
    ON training_operations
        (user_id, route, request_fingerprint, replay_until DESC)
    WHERE is_legacy_operation;
