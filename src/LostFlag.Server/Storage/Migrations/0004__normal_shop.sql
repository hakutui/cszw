CREATE TABLE IF NOT EXISTS normal_shop_daily_snapshots (
    user_id BIGINT NOT NULL REFERENCES players(user_id) ON DELETE CASCADE,
    catalog_version TEXT NOT NULL,
    server_date DATE NOT NULL,
    offer_ids INTEGER[] NOT NULL,
    created_at TIMESTAMPTZ NOT NULL,
    PRIMARY KEY (user_id, catalog_version, server_date)
);

CREATE TABLE IF NOT EXISTS normal_shop_purchase_limits (
    user_id BIGINT NOT NULL REFERENCES players(user_id) ON DELETE CASCADE,
    catalog_version TEXT NOT NULL,
    shop_category INTEGER NOT NULL CHECK (shop_category IN (1, 2)),
    scope_date DATE NOT NULL,
    shop_item_id INTEGER NOT NULL,
    purchase_count INTEGER NOT NULL CHECK (purchase_count >= 0),
    last_purchase_at TIMESTAMPTZ NULL,
    updated_at TIMESTAMPTZ NOT NULL,
    PRIMARY KEY (user_id, catalog_version, shop_category, scope_date, shop_item_id)
);

CREATE TABLE IF NOT EXISTS normal_shop_orders (
    order_id UUID PRIMARY KEY,
    user_id BIGINT NOT NULL REFERENCES players(user_id) ON DELETE CASCADE,
    catalog_version TEXT NOT NULL,
    shop_category INTEGER NOT NULL CHECK (shop_category IN (1, 2)),
    scope_date DATE NOT NULL,
    shop_item_id INTEGER NOT NULL,
    purchase_num INTEGER NOT NULL CHECK (purchase_num > 0),
    request_fingerprint TEXT NOT NULL,
    replay_expires_at TIMESTAMPTZ NOT NULL,
    response_json TEXT NOT NULL,
    created_at TIMESTAMPTZ NOT NULL
);

CREATE INDEX IF NOT EXISTS ix_normal_shop_orders_replay
    ON normal_shop_orders
        (user_id, request_fingerprint, replay_expires_at DESC, created_at DESC);
