CREATE TABLE IF NOT EXISTS normal_gacha_alpha_orders (
    order_id UUID PRIMARY KEY,
    user_id BIGINT NOT NULL REFERENCES players(user_id) ON DELETE CASCADE,
    pool_id INTEGER NOT NULL CHECK (pool_id = 10001),
    order_key TEXT NOT NULL CHECK (char_length(order_key) BETWEEN 1 AND 96),
    button_id INTEGER NOT NULL CHECK (button_id IN (1000101, 1000102)),
    request_fingerprint TEXT NOT NULL
        CHECK (char_length(request_fingerprint) BETWEEN 1 AND 128),
    requested_at TIMESTAMPTZ NOT NULL,
    replay_until TIMESTAMPTZ NOT NULL,
    draw_unit_ids_json JSONB NOT NULL,
    settlement_json TEXT NOT NULL,
    response_json TEXT NOT NULL,
    created_at TIMESTAMPTZ NOT NULL,
    UNIQUE (user_id, order_key),
    CHECK (replay_until = requested_at + INTERVAL '15 seconds')
);

CREATE TABLE IF NOT EXISTS normal_gacha_alpha_unit_acquisition_ledger (
    ledger_id BIGSERIAL PRIMARY KEY,
    order_id UUID NOT NULL REFERENCES normal_gacha_alpha_orders(order_id)
        ON DELETE RESTRICT,
    user_id BIGINT NOT NULL REFERENCES players(user_id) ON DELETE CASCADE,
    draw_index INTEGER NOT NULL CHECK (draw_index BETWEEN 0 AND 9),
    unit_id INTEGER NOT NULL CHECK (unit_id > 0),
    character_variation_id INTEGER NOT NULL CHECK (character_variation_id > 0),
    acquisition_kind TEXT NOT NULL
        CHECK (acquisition_kind IN ('unit', 'duplicate_segment')),
    award_any_type INTEGER NOT NULL CHECK (award_any_type IN (2102, 2201)),
    award_any_id BIGINT NOT NULL CHECK (award_any_id > 0),
    award_amount INTEGER NOT NULL CHECK (award_amount = 1),
    conversion_policy TEXT NULL,
    created_at TIMESTAMPTZ NOT NULL,
    UNIQUE (order_id, draw_index),
    CHECK (
        (acquisition_kind = 'unit' AND award_any_type = 2102 AND
         conversion_policy IS NULL) OR
        (acquisition_kind = 'duplicate_segment' AND award_any_type = 2201 AND
         conversion_policy = 'local_alpha_v1_non_official'))
);

CREATE INDEX IF NOT EXISTS ix_normal_gacha_alpha_orders_user_created
    ON normal_gacha_alpha_orders (user_id, created_at DESC, order_id DESC);

CREATE INDEX IF NOT EXISTS ix_normal_gacha_alpha_unit_ledger_user_created
    ON normal_gacha_alpha_unit_acquisition_ledger
        (user_id, created_at, ledger_id);
