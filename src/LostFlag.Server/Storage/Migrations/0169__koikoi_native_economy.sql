SET LOCAL lock_timeout = '5s';

-- Freeze the terms of each new match. Existing matches retain the v1 payout;
-- historical balances, receipts and finished matches are never recalculated.
ALTER TABLE player_koikoi_matches
    ADD COLUMN economy_version INTEGER NOT NULL DEFAULT 1 CHECK (economy_version IN (1, 2)),
    ADD COLUMN point_rate INTEGER NOT NULL DEFAULT 0 CHECK (point_rate >= 0),
    ADD COLUMN entry_fee BIGINT NOT NULL DEFAULT 0 CHECK (entry_fee >= 0),
    ADD COLUMN is_practice BOOLEAN NOT NULL DEFAULT FALSE,
    ADD COLUMN winning_point INTEGER CHECK (winning_point >= 0);

ALTER TABLE player_koikoi_matches ADD CONSTRAINT koikoi_frozen_economy CHECK (
    economy_version = 1 OR
    (point_rate > 0 AND ((is_practice AND entry_fee = 0) OR
                        (NOT is_practice AND entry_fee = 30 * point_rate)))
);

-- Rival debt is needed for the native full winning-score/victory transfer.
-- Retain the original non-negative check for all v1 historical rows.
ALTER TABLE player_koikoi_matches DROP CONSTRAINT player_koikoi_matches_point_rival_check;
ALTER TABLE player_koikoi_matches ADD CONSTRAINT koikoi_rival_point_version CHECK (
    point_rival IS NULL OR point_rival >= 0 OR (economy_version = 2 AND point_rival >= -9999)
);

-- Losses restore allowance even before the first win of the business day.
-- Keep existing values unchanged; the legacy column now holds signed net earnings.
ALTER TABLE player_koikoi_status
    DROP CONSTRAINT player_koikoi_status_daily_stock_minigame_point_check;
