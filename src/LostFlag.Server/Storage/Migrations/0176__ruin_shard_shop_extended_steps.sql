SET LOCAL lock_timeout = '5s';
-- Preserve all IDs, receipts and purchases; later events have six/ten distinct offers.
ALTER TABLE ruin_shard_shop_purchases
    DROP CONSTRAINT ruin_shard_shop_purchases_step_check;
ALTER TABLE ruin_shard_shop_purchases
    ADD CONSTRAINT ruin_shard_shop_purchases_step_check CHECK (step BETWEEN 1 AND 10);
