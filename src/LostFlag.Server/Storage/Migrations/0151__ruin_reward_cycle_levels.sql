SET LOCAL lock_timeout = '5s';

-- Keep legacy cycles whose level cannot be proven. They still count for ordinary
-- lifetime/weekly tasks, but must not manufacture deep-layer mission progress.
ALTER TABLE player_ruin_reward_cycle_history
    ADD COLUMN ruin_level INTEGER CHECK (ruin_level BETWEEN 1 AND 100);

-- A run_id retains one frozen exploration level. Only exact surviving run
-- identities can safely supply the level for older history rows.
UPDATE player_ruin_reward_cycle_history AS history
SET ruin_level = exploration.ruin_level
FROM player_ruin_explorations AS exploration
WHERE history.user_id = exploration.user_id
  AND history.ruin_id = exploration.ruin_id
  AND history.run_id = exploration.run_id;
