CREATE TABLE IF NOT EXISTS catalog_pool_buttons (
    pool_id INTEGER NOT NULL CHECK (pool_id > 0), button_id INTEGER NOT NULL CHECK (button_id > 0),
    PRIMARY KEY (pool_id, button_id)
);
-- Existing snapshots and applied migrations remain unchanged.
ALTER TABLE normal_gacha_alpha_orders
    DROP CONSTRAINT normal_gacha_alpha_orders_pool_id_check,
    DROP CONSTRAINT normal_gacha_alpha_orders_button_id_check,
    ADD CONSTRAINT ck_launch_gacha_pool_button FOREIGN KEY (pool_id, button_id)
        REFERENCES catalog_pool_buttons (pool_id, button_id),
    ADD COLUMN operation_id TEXT NULL;
CREATE UNIQUE INDEX ux_normal_gacha_order_operation
    ON normal_gacha_alpha_orders(user_id, operation_id) WHERE operation_id IS NOT NULL;
