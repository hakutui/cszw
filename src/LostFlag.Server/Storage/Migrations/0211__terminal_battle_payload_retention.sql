-- Finished defeats need the same disposable-payload allowance as victories.
-- Preserve every stage boundary and all active-battle validation from the current check.
SET LOCAL lock_timeout = '5s';
DO $lf$
DECLARE
    definition TEXT;
    needle CONSTANT TEXT := 'ARRAY[''completed''::text, ''expired''::text]';
BEGIN
    SELECT pg_get_constraintdef(oid) INTO STRICT definition
    FROM pg_constraint
    WHERE conrelid = 'battle_tickets'::regclass
      AND conname = 'ck_battle_tickets_event_combat_snapshot' AND contype = 'c';
    IF (length(definition)-length(replace(definition,needle,'')))/length(needle) <> 1 THEN
        RAISE EXCEPTION 'Unexpected terminal battle snapshot constraint';
    END IF;
    ALTER TABLE battle_tickets DROP CONSTRAINT ck_battle_tickets_event_combat_snapshot;
    -- The wider check accepts all existing rows. Avoid an exclusive-lock history scan.
    EXECUTE 'ALTER TABLE battle_tickets ADD CONSTRAINT ck_battle_tickets_event_combat_snapshot ' ||
        replace(replace(definition,' NOT VALID',''),needle,
            'ARRAY[''completed''::text, ''defeated''::text, ''expired''::text]') || ' NOT VALID';
END;
$lf$;
