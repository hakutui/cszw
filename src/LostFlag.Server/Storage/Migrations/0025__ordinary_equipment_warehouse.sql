SET LOCAL lock_timeout = '5s';

ALTER TABLE player_equipments
    ADD COLUMN warehouse_id INTEGER NULL
        CHECK (warehouse_id IS NULL OR warehouse_id = 1);

CREATE INDEX IF NOT EXISTS ix_player_equipments_warehouse
    ON player_equipments (user_id, warehouse_id, auth_id)
    WHERE sold_at IS NULL;

CREATE TABLE equipment_warehouse_transport_replays (
    user_id BIGINT NOT NULL REFERENCES players(user_id) ON DELETE CASCADE,
    route TEXT NOT NULL
        CHECK (route IN ('warehouse/stock', 'warehouse/take_out')),
    request_fingerprint TEXT NOT NULL
        CHECK (char_length(request_fingerprint) BETWEEN 1 AND 128),
    response_json TEXT NOT NULL
        CHECK (char_length(response_json) BETWEEN 1 AND 262144),
    requested_at TIMESTAMPTZ NOT NULL,
    replay_until TIMESTAMPTZ NOT NULL,
    completed_at TIMESTAMPTZ NOT NULL,
    PRIMARY KEY (user_id, route, request_fingerprint),
    CHECK (replay_until >= requested_at)
);

CREATE INDEX IF NOT EXISTS ix_equipment_warehouse_transport_replays_expiry
    ON equipment_warehouse_transport_replays (replay_until, user_id);
