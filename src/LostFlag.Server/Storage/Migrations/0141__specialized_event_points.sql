SET LOCAL lock_timeout = '5s';

ALTER TABLE player_event_progress
    DROP CONSTRAINT player_event_progress_event_group_id_check,
    ADD CONSTRAINT player_event_progress_event_group_id_check CHECK (
        event_group_id BETWEEN 1 AND 5 OR
        event_group_id IN (16,20,24,28,32,36,40,44,48,52,56,60,64,68,86,90,94,70,73,76,79,82));
