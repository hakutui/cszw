ALTER TABLE normal_gacha_alpha_orders
    ALTER COLUMN pool_revision DROP DEFAULT;

DO $migration$
BEGIN
    IF EXISTS (
        SELECT 1
        FROM normal_gacha_alpha_orders
        WHERE settlement_json::jsonb ->> 'poolRevision' IS DISTINCT FROM pool_revision
    ) THEN
        RAISE EXCEPTION 'Normal gacha order revisions disagree with settlement snapshots';
    END IF;
END
$migration$;

ALTER TABLE normal_gacha_alpha_prize_ledger
    ADD COLUMN pool_revision TEXT;

UPDATE normal_gacha_alpha_prize_ledger AS ledger
SET pool_revision = orders.pool_revision
FROM normal_gacha_alpha_orders AS orders
WHERE orders.order_id = ledger.order_id;

ALTER TABLE normal_gacha_alpha_prize_ledger
    ALTER COLUMN pool_revision SET NOT NULL,
    ADD CONSTRAINT ck_normal_gacha_prize_ledger_pool_revision
        CHECK (char_length(pool_revision) BETWEEN 1 AND 120);

ALTER TABLE normal_gacha_alpha_orders
    ADD CONSTRAINT uq_normal_gacha_orders_order_pool_revision
        UNIQUE (order_id, pool_revision);

ALTER TABLE normal_gacha_alpha_prize_ledger
    ADD CONSTRAINT fk_normal_gacha_prize_ledger_order_pool_revision
        FOREIGN KEY (order_id, pool_revision)
        REFERENCES normal_gacha_alpha_orders(order_id, pool_revision)
        ON DELETE RESTRICT;
