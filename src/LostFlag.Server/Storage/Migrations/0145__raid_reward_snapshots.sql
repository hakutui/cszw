-- Preserve the reward plan and its commitment with the native raid run.
-- Legacy runs have no recoverable pending reward plan and cannot claim it again.
ALTER TABLE player_raid_boss_battles
    ADD COLUMN result_json JSONB NOT NULL DEFAULT '{}'::jsonb;
