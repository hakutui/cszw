CREATE TABLE IF NOT EXISTS player_expeditions (
    user_id BIGINT PRIMARY KEY REFERENCES players(user_id) ON DELETE CASCADE,
    auth_id BIGINT NOT NULL,
    run_id UUID NOT NULL,
    status INTEGER NOT NULL CHECK (status IN (30, 50, 60)),
    position INTEGER NOT NULL CHECK (position = 1),
    event_id INTEGER NOT NULL CHECK (event_id = 0),
    request_id INTEGER NOT NULL CHECK (request_id = 1),
    deck_id INTEGER NOT NULL CHECK (deck_id >= 0),
    strength BIGINT NOT NULL CHECK (strength >= 0),
    order_available_at TIMESTAMPTZ NOT NULL,
    received_at TIMESTAMPTZ NOT NULL,
    end_at TIMESTAMPTZ NOT NULL,
    reduced_time INTEGER NOT NULL DEFAULT 0 CHECK (reduced_time >= 0),
    is_expired BOOLEAN NOT NULL DEFAULT FALSE,
    deck_json TEXT NOT NULL,
    accept_fingerprint TEXT NOT NULL,
    finish_fingerprint TEXT NULL,
    finish_response_json TEXT NULL,
    claimed_at TIMESTAMPTZ NULL,
    updated_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    CHECK ((status = 60 AND finish_fingerprint IS NOT NULL AND finish_response_json IS NOT NULL) OR status <> 60)
);

ALTER TABLE player_expeditions
    ADD COLUMN IF NOT EXISTS run_id UUID NULL;

UPDATE player_expeditions
SET run_id = md5(user_id::text || ':' || received_at::text)::uuid
WHERE run_id IS NULL;

ALTER TABLE player_expeditions
    ALTER COLUMN run_id SET NOT NULL;

CREATE INDEX IF NOT EXISTS ix_player_expeditions_claimable
    ON player_expeditions (user_id, status, end_at);
