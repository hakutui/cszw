SET LOCAL lock_timeout = '5s';

ALTER TABLE player_training_stage_progress
    DROP CONSTRAINT player_training_stage_progress_stage_id_check,
    ADD CONSTRAINT player_training_stage_progress_stage_id_check
        CHECK (stage_id IN (401, 402, 403, 404));

ALTER TABLE training_tickets
    DROP CONSTRAINT training_tickets_stage_id_check,
    ADD CONSTRAINT training_tickets_stage_id_check
        CHECK (stage_id IN (401, 402, 403, 404));

-- Practice404 is deliberately absent from training_reward_ledger: no rewards.
