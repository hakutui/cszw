-- Category 3 is the native Item shop tab. Its offers use the free precious
-- coin asset (1002/0) while retaining the existing normal shop transaction
-- and replay tables.
ALTER TABLE normal_shop_purchase_limits
    DROP CONSTRAINT IF EXISTS normal_shop_purchase_limits_shop_category_check;

ALTER TABLE normal_shop_purchase_limits
    ADD CONSTRAINT normal_shop_purchase_limits_shop_category_check
    CHECK (shop_category IN (1, 2, 3));

ALTER TABLE normal_shop_orders
    DROP CONSTRAINT IF EXISTS normal_shop_orders_shop_category_check;

ALTER TABLE normal_shop_orders
    ADD CONSTRAINT normal_shop_orders_shop_category_check
    CHECK (shop_category IN (1, 2, 3));
