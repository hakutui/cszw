-- A run must retain the reward component revision selected when it starts.
-- Historical rows remain NULL because their original reward revision cannot be
-- reconstructed from the stored expedition data; settlement fails closed.
ALTER TABLE player_expeditions
    ADD COLUMN IF NOT EXISTS reward_revision TEXT NULL;

CREATE INDEX IF NOT EXISTS ix_player_expeditions_reward_revision
    ON player_expeditions (reward_revision)
    WHERE status IN (30, 50);
