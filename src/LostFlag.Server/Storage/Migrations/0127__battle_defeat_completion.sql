ALTER TABLE battle_tickets
    DROP CONSTRAINT IF EXISTS battle_tickets_state_check,
    DROP CONSTRAINT IF EXISTS battle_tickets_check;

ALTER TABLE battle_tickets
    ADD CONSTRAINT ck_battle_tickets_state
        CHECK (state IN ('active', 'completed', 'defeated', 'expired')),
    ADD CONSTRAINT ck_battle_tickets_completion_fields
        CHECK (
            (state = 'active' AND completed_request_fingerprint IS NULL AND
             completed_response_json IS NULL AND completed_at IS NULL) OR
            (state IN ('completed', 'defeated') AND
             completed_request_fingerprint IS NOT NULL AND
             completed_response_json IS NOT NULL AND completed_at IS NOT NULL) OR
            state = 'expired');
