SET LOCAL lock_timeout = '5s';

CREATE TABLE friend_social_settings (
    user_id BIGINT PRIMARY KEY REFERENCES players(user_id) ON DELETE CASCADE,
    profile_settings INTEGER NOT NULL DEFAULT 0 CHECK (profile_settings IN (0, 1)),
    friend_request_settings INTEGER NOT NULL DEFAULT 0 CHECK (friend_request_settings IN (0, 1, 2)),
    updated_at TIMESTAMPTZ NOT NULL DEFAULT NOW()
);

CREATE TABLE friend_relationships (
    low_user_id BIGINT NOT NULL REFERENCES players(user_id) ON DELETE CASCADE,
    high_user_id BIGINT NOT NULL REFERENCES players(user_id) ON DELETE CASCADE,
    requester_user_id BIGINT NULL REFERENCES players(user_id) ON DELETE CASCADE,
    is_friend BOOLEAN NOT NULL DEFAULT FALSE,
    low_user_blocked BOOLEAN NOT NULL DEFAULT FALSE,
    high_user_blocked BOOLEAN NOT NULL DEFAULT FALSE,
    revision TEXT NOT NULL CHECK (revision = 'friend-relationships-local/v1'),
    updated_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    PRIMARY KEY (low_user_id, high_user_id),
    CHECK (low_user_id > 0 AND low_user_id < high_user_id),
    CHECK (requester_user_id IS NULL OR requester_user_id IN (low_user_id, high_user_id)),
    CHECK (NOT (is_friend AND requester_user_id IS NOT NULL)),
    CHECK (NOT ((low_user_blocked OR high_user_blocked) AND
                (is_friend OR requester_user_id IS NOT NULL)))
);

CREATE INDEX ix_friend_relationships_high ON friend_relationships (high_user_id, low_user_id);
CREATE INDEX ix_friend_relationships_requester ON friend_relationships (requester_user_id)
    WHERE requester_user_id IS NOT NULL;
