-- Mirror warehouse retirement: return every stored instance to the
-- ordinary equipment inventory. The predicate makes a rerun a no-op.
UPDATE player_equipments
SET warehouse_id = NULL
WHERE warehouse_id IS NOT NULL;

-- Retain the row and all equipment identity/progression/timestamp fields.
