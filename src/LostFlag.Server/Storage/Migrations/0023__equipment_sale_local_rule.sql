-- Versioned local compatibility rule. The recovered equipment Master supplies
-- sale prices, while the original service transaction has not been captured.
CREATE TABLE equipment_sale_orders (
    sale_id UUID PRIMARY KEY,
    user_id BIGINT NOT NULL REFERENCES players(user_id) ON DELETE CASCADE,
    operation_id TEXT NULL CHECK (
        operation_id IS NULL OR
        (char_length(operation_id) BETWEEN 1 AND 128 AND
         operation_id ~ '^[A-Za-z0-9._:-]+$')),
    request_fingerprint TEXT NOT NULL
        CHECK (char_length(request_fingerprint) BETWEEN 1 AND 128),
    rule_revision TEXT NOT NULL
        CHECK (char_length(rule_revision) BETWEEN 1 AND 120),
    auth_ids_json JSONB NOT NULL
        CHECK (
            jsonb_typeof(auth_ids_json) = 'array' AND
            jsonb_array_length(auth_ids_json) BETWEEN 1 AND 100),
    total_ordinary_coin BIGINT NOT NULL CHECK (total_ordinary_coin > 0),
    asset_operation_key TEXT NOT NULL
        CHECK (char_length(asset_operation_key) BETWEEN 1 AND 128),
    response_json TEXT NOT NULL,
    requested_at TIMESTAMPTZ NOT NULL,
    replay_until TIMESTAMPTZ NOT NULL,
    completed_at TIMESTAMPTZ NOT NULL,
    UNIQUE (sale_id, user_id),
    UNIQUE (user_id, asset_operation_key),
    FOREIGN KEY (user_id, asset_operation_key)
        REFERENCES player_asset_transactions(user_id, operation_key)
        ON DELETE RESTRICT,
    CHECK (replay_until = requested_at + INTERVAL '15 seconds'),
    CHECK (completed_at >= requested_at)
);

CREATE UNIQUE INDEX ux_equipment_sale_orders_user_operation
    ON equipment_sale_orders (user_id, operation_id)
    WHERE operation_id IS NOT NULL;

CREATE INDEX ix_equipment_sale_orders_transport_replay
    ON equipment_sale_orders (user_id, request_fingerprint, replay_until DESC)
    WHERE operation_id IS NULL;

ALTER TABLE player_equipments
    ADD COLUMN sold_at TIMESTAMPTZ NULL,
    ADD COLUMN sale_id UUID NULL,
    ADD COLUMN sold_ordinary_coin BIGINT NULL;

ALTER TABLE player_equipments
    ADD CONSTRAINT ck_player_equipments_sale_pair
    CHECK (
        (sold_at IS NULL AND sale_id IS NULL AND sold_ordinary_coin IS NULL) OR
        (sold_at IS NOT NULL AND sale_id IS NOT NULL AND sold_ordinary_coin > 0)),
    ADD CONSTRAINT ck_player_equipments_sale_time
    CHECK (sold_at IS NULL OR sold_at >= got_at),
    ADD CONSTRAINT fk_player_equipments_sale
    FOREIGN KEY (sale_id, user_id)
        REFERENCES equipment_sale_orders(sale_id, user_id)
        ON DELETE RESTRICT;

CREATE INDEX ix_player_equipments_active_user_auth
    ON player_equipments (user_id, auth_id)
    WHERE sold_at IS NULL;
