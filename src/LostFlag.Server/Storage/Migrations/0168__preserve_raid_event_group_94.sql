SET LOCAL lock_timeout = '5s';

-- Migration 0162 widened ordinary events but accidentally removed raid group 94,
-- previously admitted by 0141/0152. Keep the cumulative scope and restore it.
ALTER TABLE player_event_progress
    DROP CONSTRAINT player_event_progress_event_group_id_check,
    ADD CONSTRAINT player_event_progress_event_group_id_check CHECK (
        event_group_id BETWEEN 1 AND 5 OR
        event_group_id BETWEEN 7 AND 94);
