CREATE TABLE IF NOT EXISTS normal_gacha_recovery_gate_candidates (
    candidate_id UUID PRIMARY KEY,
    pool_id INTEGER NOT NULL CHECK (pool_id > 0),
    button_id INTEGER NOT NULL CHECK (button_id > 0),
    state INTEGER NOT NULL CHECK (state IN (10, 20, 30)),
    protocol_evidence_reference TEXT NULL,
    required_resource_paths TEXT[] NOT NULL,
    missing_resource_paths TEXT[] NOT NULL,
    blocking_reason TEXT NULL,
    created_at TIMESTAMPTZ NOT NULL,
    CONSTRAINT normal_gacha_recovery_gate_candidate_state_check CHECK (
        (state = 10 AND protocol_evidence_reference IS NULL AND
         cardinality(missing_resource_paths) = 0 AND blocking_reason IS NULL) OR
        (state = 20 AND blocking_reason IS NOT NULL) OR
        (state = 30 AND protocol_evidence_reference IS NOT NULL AND
         cardinality(required_resource_paths) > 0 AND
         cardinality(missing_resource_paths) = 0 AND blocking_reason IS NULL)
    )
);

UPDATE normal_gacha_recovery_gate_candidates
SET state = 20,
    blocking_reason = 'At least one required resource path is required.'
WHERE state = 30
  AND cardinality(required_resource_paths) = 0;

ALTER TABLE normal_gacha_recovery_gate_candidates
    DROP CONSTRAINT IF EXISTS normal_gacha_recovery_gate_candidate_state_check;
ALTER TABLE normal_gacha_recovery_gate_candidates
    ADD CONSTRAINT normal_gacha_recovery_gate_candidate_state_check CHECK (
        (state = 10 AND protocol_evidence_reference IS NULL AND
         cardinality(missing_resource_paths) = 0 AND blocking_reason IS NULL) OR
        (state = 20 AND blocking_reason IS NOT NULL) OR
        (state = 30 AND protocol_evidence_reference IS NOT NULL AND
         cardinality(required_resource_paths) > 0 AND
         cardinality(missing_resource_paths) = 0 AND blocking_reason IS NULL)
    );

CREATE INDEX IF NOT EXISTS ix_normal_gacha_recovery_gate_candidates_created_at
    ON normal_gacha_recovery_gate_candidates (created_at DESC, candidate_id DESC);
