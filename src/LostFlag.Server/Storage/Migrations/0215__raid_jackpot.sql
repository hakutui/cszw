SET LOCAL lock_timeout = '5s';

-- Local, explicitly configured lottery rules. Freeze each period's settings;
-- existing native result/acknowledgement rows remain the UI source of truth.
CREATE TABLE raid_jackpot_periods (
    raid_id INTEGER PRIMARY KEY CHECK (raid_id > 0),
    enabled_at TIMESTAMPTZ NOT NULL,
    score_per_winner NUMERIC(36,0) NOT NULL CHECK (score_per_winner > 0),
    max_daily_winners INTEGER NOT NULL CHECK (max_daily_winners BETWEEN 1 AND 100),
    spent_score NUMERIC(36,0) NOT NULL DEFAULT 0 CHECK (spent_score >= 0),
    next_step INTEGER NOT NULL CHECK (next_step > 0),
    next_draw_at TIMESTAMPTZ NOT NULL,
    final_draw_at TIMESTAMPTZ NOT NULL,
    updated_at TIMESTAMPTZ NOT NULL,
    CHECK (next_draw_at > enabled_at)
);

CREATE TABLE raid_jackpot_qualifications (
    raid_id INTEGER NOT NULL REFERENCES raid_jackpot_periods(raid_id),
    user_id BIGINT NOT NULL REFERENCES players(user_id) ON DELETE CASCADE,
    qualified_at TIMESTAMPTZ NOT NULL,
    available_at TIMESTAMPTZ NOT NULL,
    PRIMARY KEY (raid_id,user_id,available_at),
    CHECK (available_at > qualified_at)
);
CREATE INDEX ix_raid_jackpot_qualifications_due
    ON raid_jackpot_qualifications(raid_id,available_at,user_id);

CREATE TABLE raid_jackpot_draws (
    raid_id INTEGER NOT NULL REFERENCES raid_jackpot_periods(raid_id),
    draw_at TIMESTAMPTZ NOT NULL,
    step INTEGER NULL CHECK (step > 0),
    alliance_score NUMERIC(36,0) NOT NULL CHECK (alliance_score >= 0),
    participant_count INTEGER NOT NULL CHECK (participant_count >= 0),
    winners_json JSONB NOT NULL CHECK (jsonb_typeof(winners_json)='array'),
    rule_revision TEXT NOT NULL CHECK (rule_revision='raid-jackpot-local/v1'),
    settled_at TIMESTAMPTZ NOT NULL,
    PRIMARY KEY (raid_id,draw_at),
    UNIQUE (raid_id,step)
);

ALTER TABLE player_raid_jackpots
    ADD COLUMN rewards_json JSONB NOT NULL DEFAULT '[]'::jsonb
        CHECK (jsonb_typeof(rewards_json)='array'),
    ADD COLUMN rewards_delivered_at TIMESTAMPTZ NULL;
CREATE INDEX ix_raid_jackpot_pending_rewards ON player_raid_jackpots(user_id,raid_id,step)
    WHERE rewards_delivered_at IS NULL AND rewards_json <> '[]'::jsonb;

CREATE TABLE raid_jackpot_commits (
    battle_id UUID PRIMARY KEY,
    raid_id INTEGER NOT NULL CHECK(raid_id>1),
    user_id BIGINT NOT NULL REFERENCES players(user_id) ON DELETE CASCADE,
    committed_at TIMESTAMPTZ NOT NULL
);
CREATE INDEX ix_raid_jackpot_commits_period_time ON raid_jackpot_commits(raid_id,committed_at);
