CREATE TABLE IF NOT EXISTS story_exhibition_battles (
    user_id BIGINT NOT NULL REFERENCES players(user_id) ON DELETE CASCADE,
    episode_id INTEGER NOT NULL CHECK (episode_id > 0),
    exhibition_stage_id INTEGER NOT NULL CHECK (exhibition_stage_id > 0),
    state TEXT NOT NULL CHECK (state IN ('pending', 'victory')),
    session_fingerprint TEXT NOT NULL,
    deck_json JSONB NOT NULL,
    start_request_fingerprint TEXT NOT NULL,
    finish_request_fingerprint TEXT NULL,
    stored_response_json TEXT NULL,
    started_at TIMESTAMPTZ NOT NULL,
    finished_at TIMESTAMPTZ NULL,
    has_victory BOOLEAN NOT NULL DEFAULT FALSE,
    first_victory_at TIMESTAMPTZ NULL,
    PRIMARY KEY (user_id, episode_id, exhibition_stage_id),
    CONSTRAINT story_exhibition_battles_attempt_check CHECK (
        (state = 'pending' AND finish_request_fingerprint IS NULL AND stored_response_json IS NULL AND finished_at IS NULL)
        OR (state = 'victory' AND finish_request_fingerprint IS NOT NULL AND stored_response_json IS NOT NULL AND finished_at IS NOT NULL)),
    CONSTRAINT story_exhibition_battles_victory_check CHECK (
        (has_victory AND first_victory_at IS NOT NULL)
        OR (NOT has_victory AND first_victory_at IS NULL))
);

ALTER TABLE story_exhibition_battles
    ADD COLUMN IF NOT EXISTS has_victory BOOLEAN NOT NULL DEFAULT FALSE,
    ADD COLUMN IF NOT EXISTS first_victory_at TIMESTAMPTZ NULL;

UPDATE story_exhibition_battles
SET has_victory = TRUE,
    first_victory_at = COALESCE(first_victory_at, finished_at)
WHERE state = 'victory' AND NOT has_victory;

ALTER TABLE story_exhibition_battles
    DROP CONSTRAINT IF EXISTS story_exhibition_battles_check;

DO $$
BEGIN
    IF NOT EXISTS (
        SELECT 1 FROM pg_constraint
        WHERE conname = 'story_exhibition_battles_attempt_check'
          AND conrelid = 'story_exhibition_battles'::regclass)
    THEN
        ALTER TABLE story_exhibition_battles
        ADD CONSTRAINT story_exhibition_battles_attempt_check CHECK (
            (state = 'pending' AND finish_request_fingerprint IS NULL AND stored_response_json IS NULL AND finished_at IS NULL)
            OR (state = 'victory' AND finish_request_fingerprint IS NOT NULL AND stored_response_json IS NOT NULL AND finished_at IS NOT NULL));
    END IF;

    IF NOT EXISTS (
        SELECT 1 FROM pg_constraint
        WHERE conname = 'story_exhibition_battles_victory_check'
          AND conrelid = 'story_exhibition_battles'::regclass)
    THEN
        ALTER TABLE story_exhibition_battles
        ADD CONSTRAINT story_exhibition_battles_victory_check CHECK (
            (has_victory AND first_victory_at IS NOT NULL)
            OR (NOT has_victory AND first_victory_at IS NULL));
    END IF;
END $$;
