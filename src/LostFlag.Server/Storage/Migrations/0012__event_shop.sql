CREATE TABLE IF NOT EXISTS event_shop_revisions (
    revision_id UUID PRIMARY KEY,
    event_group_id INTEGER NOT NULL CHECK (event_group_id IN (1, 2, 3, 5)),
    config_version TEXT NOT NULL CHECK (config_version = 'public-beta-v1'),
    state TEXT NOT NULL CHECK (state IN ('Draft', 'Published', 'Retired')),
    created_at TIMESTAMPTZ NOT NULL,
    updated_at TIMESTAMPTZ NOT NULL
);
CREATE UNIQUE INDEX IF NOT EXISTS ux_event_shop_one_published_group
    ON event_shop_revisions (event_group_id)
    WHERE state = 'Published';
CREATE INDEX IF NOT EXISTS ix_event_shop_revisions_created
    ON event_shop_revisions (created_at DESC, revision_id DESC);

CREATE TABLE IF NOT EXISTS event_shop_balances (
    user_id BIGINT NOT NULL REFERENCES players(user_id) ON DELETE CASCADE,
    event_group_id INTEGER NOT NULL CHECK (event_group_id IN (1, 2, 3, 5)),
    currency_type TEXT NOT NULL CHECK (currency_type = 'local_public_beta_event_currency'),
    balance BIGINT NOT NULL CHECK (balance >= 0),
    initialized_at TIMESTAMPTZ NOT NULL,
    updated_at TIMESTAMPTZ NOT NULL,
    PRIMARY KEY (user_id, event_group_id, currency_type)
);
CREATE TABLE IF NOT EXISTS event_shop_purchase_limits (
    user_id BIGINT NOT NULL REFERENCES players(user_id) ON DELETE CASCADE,
    event_group_id INTEGER NOT NULL CHECK (event_group_id IN (1, 2, 3, 5)),
    shop_item_id INTEGER NOT NULL,
    purchase_count INTEGER NOT NULL CHECK (purchase_count >= 0),
    updated_at TIMESTAMPTZ NOT NULL,
    PRIMARY KEY (user_id, event_group_id, shop_item_id)
);
CREATE TABLE IF NOT EXISTS event_shop_orders (
    order_id UUID PRIMARY KEY,
    user_id BIGINT NOT NULL REFERENCES players(user_id) ON DELETE CASCADE,
    revision_id UUID NOT NULL REFERENCES event_shop_revisions(revision_id) ON DELETE RESTRICT,
    event_group_id INTEGER NOT NULL CHECK (event_group_id IN (1, 2, 3, 5)),
    shop_item_id INTEGER NOT NULL,
    request_key TEXT NOT NULL CHECK (length(btrim(request_key)) BETWEEN 1 AND 128),
    purchase_num INTEGER NOT NULL CHECK (purchase_num > 0),
    currency_cost BIGINT NOT NULL CHECK (currency_cost > 0),
    created_at TIMESTAMPTZ NOT NULL,
    UNIQUE (user_id, event_group_id, request_key)
);
CREATE INDEX IF NOT EXISTS ix_event_shop_orders_user_created
    ON event_shop_orders (user_id, created_at DESC, order_id);
CREATE TABLE IF NOT EXISTS event_shop_ledger (
    ledger_id BIGSERIAL PRIMARY KEY,
    order_id UUID NOT NULL REFERENCES event_shop_orders(order_id) ON DELETE RESTRICT,
    user_id BIGINT NOT NULL REFERENCES players(user_id) ON DELETE CASCADE,
    event_group_id INTEGER NOT NULL CHECK (event_group_id IN (1, 2, 3, 5)),
    entry_kind TEXT NOT NULL CHECK (entry_kind IN ('currency_debit', 'reward_credit')),
    assortment_type INTEGER NOT NULL,
    asset_id BIGINT NOT NULL,
    delta BIGINT NOT NULL CHECK (delta <> 0),
    created_at TIMESTAMPTZ NOT NULL,
    UNIQUE (order_id, entry_kind, assortment_type, asset_id)
);
CREATE INDEX IF NOT EXISTS ix_event_shop_ledger_user
    ON event_shop_ledger (user_id, created_at DESC, ledger_id);
