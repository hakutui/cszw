SET LOCAL lock_timeout = '5s';

-- Native jackpot result rows already existed in 0116.  The client separately
-- acknowledges the displayed steps; keep that acknowledgement durable and
-- idempotent without inventing the unrecovered lottery thresholds.
ALTER TABLE player_raid_jackpots ADD COLUMN IF NOT EXISTS checked_at TIMESTAMPTZ NULL;
ALTER TABLE player_totalwar_jackpots ADD COLUMN IF NOT EXISTS checked_at TIMESTAMPTZ NULL;

-- Total-war phase advancement is driven by a server-wide accumulated score.
-- The source snapshot does not contain the numeric thresholds, so this table
-- stores only observed score and current phase; a phase may advance only when
-- an explicitly recovered threshold is added by a later evidence-backed change.
CREATE TABLE IF NOT EXISTS specialized_totalwar_global_status (
    totalwar_id INTEGER PRIMARY KEY CHECK (totalwar_id > 0),
    alliance_score NUMERIC(36,0) NOT NULL DEFAULT 0 CHECK (alliance_score >= 0),
    event_phase INTEGER NOT NULL DEFAULT 1 CHECK (event_phase BETWEEN 1 AND 3),
    updated_at TIMESTAMPTZ NOT NULL
);

-- Runtime observations can be persisted without manufacturing a lottery.
-- No result or final-completion flag is backfilled from an empty response.
CREATE TABLE IF NOT EXISTS specialized_jackpot_global_status (
    mode TEXT NOT NULL CHECK (mode IN ('raid','totalwar')),
    event_id INTEGER NOT NULL CHECK (event_id > 0),
    next_lottery_count INTEGER NOT NULL DEFAULT 0 CHECK (next_lottery_count >= 0),
    current_condition_value NUMERIC(36,0) NOT NULL DEFAULT 0 CHECK (current_condition_value >= 0),
    current_progress NUMERIC(36,0) NOT NULL DEFAULT 0 CHECK (current_progress >= 0),
    fixed_step INTEGER NOT NULL DEFAULT 0 CHECK (fixed_step >= 0),
    is_applied_next_lottery BOOLEAN NOT NULL DEFAULT FALSE,
    is_final_lottery_completed BOOLEAN NOT NULL DEFAULT FALSE,
    achieved_step_infos_json JSONB NOT NULL DEFAULT '[]'::jsonb
        CHECK (jsonb_typeof(achieved_step_infos_json) = 'array'),
    updated_at TIMESTAMPTZ NOT NULL,
    PRIMARY KEY(mode,event_id)
);
