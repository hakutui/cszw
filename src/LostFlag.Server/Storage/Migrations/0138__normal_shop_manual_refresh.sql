ALTER TABLE normal_shop_daily_snapshots
    ADD COLUMN IF NOT EXISTS refresh_count INTEGER NOT NULL DEFAULT 0;

ALTER TABLE normal_shop_daily_snapshots
    DROP CONSTRAINT IF EXISTS normal_shop_daily_snapshots_refresh_count_check;

ALTER TABLE normal_shop_daily_snapshots
    ADD CONSTRAINT normal_shop_daily_snapshots_refresh_count_check
    CHECK (refresh_count >= 0);
