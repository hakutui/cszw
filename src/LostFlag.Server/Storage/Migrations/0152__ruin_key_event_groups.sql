SET LOCAL lock_timeout = '5s';

-- Preserve every previously supported event group and admit the twenty native
-- event groups with a ruin-specific key. This only widens identity validation;
-- it neither grants currency nor creates player progress or purchase receipts.
ALTER TABLE player_event_progress
    DROP CONSTRAINT player_event_progress_event_group_id_check,
    ADD CONSTRAINT player_event_progress_event_group_id_check CHECK (
        event_group_id BETWEEN 1 AND 5 OR
        event_group_id IN (16,20,24,28,32,36,40,44,48,52,56,60,64,68,86,90,94,70,73,76,79,82,
                          53,57,61,65,66,69,71,72,74,75,77,78,80,81,83,84,87,88,91,92));
