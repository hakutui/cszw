SET LOCAL lock_timeout = '5s';

-- Retain every use and its rewards. Participant transaction locks serialize the
-- runtime daily check when enabled; daily uniqueness must allow the off setting.
DROP INDEX ux_mercenary_gameplay_daily;
CREATE INDEX ix_mercenary_gameplay_daily ON mercenary_gameplay_uses
    (mode, borrower_user_id, owner_user_id, mercenary_id, business_date)
    WHERE mode IN ('raid', 'ruin');

DO $migration$
DECLARE
    daily_constraint TEXT;
BEGIN
    SELECT conname INTO STRICT daily_constraint FROM pg_constraint
    WHERE conrelid = 'mercenary_expedition_uses'::regclass AND contype = 'u'
      AND pg_get_constraintdef(oid) =
          'UNIQUE (borrower_user_id, owner_user_id, mercenary_id, business_date)';
    EXECUTE format('ALTER TABLE mercenary_expedition_uses DROP CONSTRAINT %I', daily_constraint);
END;
$migration$;

CREATE INDEX ix_mercenary_expedition_daily ON mercenary_expedition_uses
    (borrower_user_id, owner_user_id, mercenary_id, business_date);
-- ux_mercenary_expedition_active still forbids overlapping dispatches.
