SET LOCAL lock_timeout = '5s';
CREATE TABLE ruin_shard_shop_purchases (
    user_id BIGINT NOT NULL REFERENCES players(user_id) ON DELETE CASCADE,
    shop_item_id INTEGER NOT NULL CHECK (shop_item_id > 0),
    currency_id INTEGER NOT NULL CHECK (currency_id > 0),
    step INTEGER NOT NULL CHECK (step BETWEEN 1 AND 4),
    operation_id TEXT NOT NULL,
    catalog_revision TEXT NOT NULL,
    purchased_at TIMESTAMPTZ NOT NULL,
    PRIMARY KEY(user_id,shop_item_id),
    UNIQUE(user_id,currency_id,step),
    UNIQUE(user_id,operation_id)
);
