SET LOCAL lock_timeout = '5s';

-- User-approved historical 1:1 assessment compatibility; native currencies
-- remain distinct from piece disposal. No legacy assessment is granted here.
CREATE TABLE player_kaleidoscope_assessments (
    user_id BIGINT NOT NULL REFERENCES players(user_id) ON DELETE CASCADE,
    mode TEXT NOT NULL CHECK (mode IN ('raid','totalwar')),
    event_id INTEGER NOT NULL CHECK (event_id > 0),
    operation_id TEXT NOT NULL CHECK (length(operation_id) > 0),
    assessment_score INTEGER NOT NULL CHECK (assessment_score >= 0),
    reward_assortment_type INTEGER NOT NULL,
    reward_amount BIGINT NOT NULL CHECK (reward_amount = assessment_score),
    disposal_assortment_type INTEGER NOT NULL,
    disposal_reward BIGINT NOT NULL CHECK (disposal_reward >= 0),
    disposed_count INTEGER NOT NULL CHECK (disposed_count >= 0),
    kaleidoscope_json JSONB NOT NULL CHECK (jsonb_typeof(kaleidoscope_json) = 'object'),
    pieces_json JSONB NOT NULL CHECK (jsonb_typeof(pieces_json) = 'array'),
    response_json JSONB NOT NULL CHECK (jsonb_typeof(response_json) = 'object'),
    assessed_at TIMESTAMPTZ NOT NULL,
    PRIMARY KEY(user_id,mode,event_id),
    CHECK ((mode='raid' AND reward_assortment_type=7001 AND disposal_assortment_type=1101)
        OR (mode='totalwar' AND reward_assortment_type=1033 AND disposal_assortment_type=11001))
);
