-- Widens the stamina recovery journal so the same table serves all three client
-- routes instead of only the single-item one:
--   * user/stamina_recover_item      -- one item, the original shape
--   * user/stamina_recover           -- a list of items and/or N precious-coin charges
--   * user/stamina_recover_precious_coin -- exactly one precious-coin charge
--
-- item_id / item_count become nullable because a pure precious-coin recovery has
-- no item at all. Their original inline CHECK (> 0) stays untouched: a CHECK
-- evaluates to NULL for a NULL input, which Postgres accepts, so the guard still
-- rejects zero and negative values whenever an item IS present.
--
-- Multi-item plans record their first entry in item_id/item_count; the full
-- breakdown is already recoverable from player_asset_ledger, which receives one
-- row per item, so no plan blob is duplicated here.

ALTER TABLE player_stamina_recovery_operations
    ALTER COLUMN item_id DROP NOT NULL;

ALTER TABLE player_stamina_recovery_operations
    ALTER COLUMN item_count DROP NOT NULL;

ALTER TABLE player_stamina_recovery_operations
    ADD COLUMN IF NOT EXISTS precious_coin_count INTEGER NOT NULL DEFAULT 0;

ALTER TABLE player_stamina_recovery_operations
    ADD COLUMN IF NOT EXISTS precious_coin_cost BIGINT NOT NULL DEFAULT 0;

ALTER TABLE player_stamina_recovery_operations
    ADD COLUMN IF NOT EXISTS business_date DATE NULL;

ALTER TABLE player_stamina_recovery_operations
    ADD COLUMN IF NOT EXISTS recovery_route TEXT NOT NULL DEFAULT 'item';

DO $$
BEGIN
    IF NOT EXISTS (
        SELECT 1 FROM pg_constraint
        WHERE conname = 'ck_player_stamina_recovery_operations_plan')
    THEN
        ALTER TABLE player_stamina_recovery_operations
            ADD CONSTRAINT ck_player_stamina_recovery_operations_plan
            CHECK (item_id IS NOT NULL OR precious_coin_count > 0);
    END IF;

    IF NOT EXISTS (
        SELECT 1 FROM pg_constraint
        WHERE conname = 'ck_player_stamina_recovery_operations_coin')
    THEN
        ALTER TABLE player_stamina_recovery_operations
            ADD CONSTRAINT ck_player_stamina_recovery_operations_coin
            CHECK (precious_coin_count >= 0 AND precious_coin_cost >= 0 AND
                   (precious_coin_count > 0 OR precious_coin_cost = 0));
    END IF;

    IF NOT EXISTS (
        SELECT 1 FROM pg_constraint
        WHERE conname = 'ck_player_stamina_recovery_operations_route')
    THEN
        ALTER TABLE player_stamina_recovery_operations
            ADD CONSTRAINT ck_player_stamina_recovery_operations_route
            CHECK (recovery_route IN ('item', 'mixed', 'precious_coin'));
    END IF;
END
$$;

-- Serves the daily precious-coin counter the client renders in preload/home as
-- stamina_recovery_use_precious_coin_num.
CREATE INDEX IF NOT EXISTS ix_player_stamina_recovery_operations_coin_daily
    ON player_stamina_recovery_operations (user_id, business_date)
    WHERE state = 'completed' AND precious_coin_count > 0;
