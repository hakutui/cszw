SET LOCAL lock_timeout = '5s';

-- Original help18008 permits two independent five-team raid groups.
-- This only widens the preset identity; no player records are rewritten.
ALTER TABLE player_specialized_decks
    DROP CONSTRAINT specialized_decks_identity_v2,
    ADD CONSTRAINT specialized_decks_identity_v3 CHECK (
        (mode = 1 AND deck_group_id IN (1, 2)) OR
        (mode = 2 AND deck_group_id = 0) OR
        (mode = 3 AND deck_group_id > 0));
