CREATE TABLE IF NOT EXISTS player_present_inbox (
    slot_id INTEGER GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    user_id BIGINT NOT NULL REFERENCES players(user_id) ON DELETE CASCADE,
    delivery_key TEXT NOT NULL CHECK (length(delivery_key) BETWEEN 1 AND 160),
    delivery_fingerprint CHAR(64) NOT NULL CHECK (
        delivery_fingerprint ~ '^[0-9a-f]{64}$'),
    source_kind TEXT NOT NULL CHECK (length(source_kind) BETWEEN 1 AND 64),
    source_id BIGINT NOT NULL,
    assortment_type INTEGER NOT NULL,
    asset_id BIGINT NOT NULL,
    amount BIGINT NOT NULL CHECK (amount > 0),
    message TEXT NOT NULL CHECK (length(message) BETWEEN 1 AND 500),
    posted_at TIMESTAMPTZ NOT NULL,
    expires_at TIMESTAMPTZ NOT NULL,
    state TEXT NOT NULL CHECK (state IN ('pending', 'received', 'expired')),
    received_at TIMESTAMPTZ NULL,
    received_operation_id TEXT NULL CHECK (
        received_operation_id IS NULL OR (
            length(received_operation_id) BETWEEN 1 AND 128 AND
            received_operation_id ~ '^[A-Za-z0-9._:-]+$')),
    source_actor_id UUID NULL,
    created_at TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    UNIQUE (user_id, delivery_key),
    CHECK (expires_at > posted_at),
    CHECK (received_at IS NULL OR received_at >= posted_at),
    CHECK (
        (assortment_type IN (1002, 1101, 3201) AND asset_id = 0) OR
        (assortment_type = 2201 AND asset_id > 0)),
    CHECK (
        (state = 'pending' AND received_at IS NULL AND received_operation_id IS NULL) OR
        (state = 'received' AND received_at IS NOT NULL AND received_operation_id IS NOT NULL) OR
        (state = 'expired' AND received_at IS NULL AND received_operation_id IS NULL))
);

CREATE INDEX IF NOT EXISTS ix_player_present_inbox_pending
    ON player_present_inbox (user_id, posted_at DESC, slot_id DESC)
    WHERE state = 'pending';

CREATE INDEX IF NOT EXISTS ix_player_present_inbox_expiry
    ON player_present_inbox (expires_at, user_id, slot_id)
    WHERE state = 'pending';

CREATE TABLE IF NOT EXISTS player_present_list_snapshots (
    user_id BIGINT NOT NULL REFERENCES players(user_id) ON DELETE CASCADE,
    snapshot_id TEXT NOT NULL CHECK (length(snapshot_id) BETWEEN 1 AND 160),
    is_ascending BOOLEAN NOT NULL,
    slot_ids INTEGER[] NOT NULL,
    created_at TIMESTAMPTZ NOT NULL,
    expires_at TIMESTAMPTZ NOT NULL,
    PRIMARY KEY (user_id, snapshot_id),
    CHECK (expires_at > created_at)
);

CREATE INDEX IF NOT EXISTS ix_player_present_list_snapshots_expiry
    ON player_present_list_snapshots (expires_at, user_id);
