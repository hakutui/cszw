-- Versioned local compatibility rule. No successful original-service lock
-- transaction was captured; the recovered client request uses is_lock bool.
DO $migration$
BEGIN
    IF EXISTS (
        SELECT 1
        FROM player_equipments
        WHERE status NOT IN (0, 1)
    ) THEN
        RAISE EXCEPTION
            'Equipment lock local rule v1 cannot adopt unknown equipment status values';
    END IF;
END
$migration$;

ALTER TABLE player_equipments
    DROP CONSTRAINT IF EXISTS player_equipments_status_check;

ALTER TABLE player_equipments
    ADD CONSTRAINT ck_player_equipments_local_lock_status
    CHECK (status IN (0, 1));
