CREATE INDEX IF NOT EXISTS ix_player_asset_ledger_mission_progress
    ON player_asset_ledger (user_id, assortment_type, asset_id, created_at)
    INCLUDE (delta, source_kind)
    WHERE delta > 0
      AND assortment_type IN (1031, 1032, 1040, 10000);
