-- The native mikuji shop reuses the durable normal-shop settlement tables.
-- Expand only category validation; preserve all existing purchases and receipts.
ALTER TABLE normal_shop_purchase_limits
    DROP CONSTRAINT normal_shop_purchase_limits_shop_category_check;
ALTER TABLE normal_shop_purchase_limits
    ADD CONSTRAINT normal_shop_purchase_limits_shop_category_check
    CHECK (shop_category IN (1, 2, 3, 7));

ALTER TABLE normal_shop_orders
    DROP CONSTRAINT normal_shop_orders_shop_category_check;
ALTER TABLE normal_shop_orders
    ADD CONSTRAINT normal_shop_orders_shop_category_check
    CHECK (shop_category IN (1, 2, 3, 7));
