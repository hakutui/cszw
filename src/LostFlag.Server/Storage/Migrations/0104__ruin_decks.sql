SET LOCAL lock_timeout = '5s';

-- Extend the existing mode-isolated store; leave 0103 and old operation snapshots intact.
ALTER TABLE player_specialized_decks
    DROP CONSTRAINT player_specialized_decks_mode_check,
    DROP CONSTRAINT player_specialized_decks_deck_id_check,
    DROP CONSTRAINT player_specialized_decks_check,
    ADD CONSTRAINT specialized_decks_mode_v2 CHECK (mode IN (1, 2, 3)),
    ADD CONSTRAINT specialized_decks_slots_v2 CHECK (
        (mode IN (1, 2) AND deck_id BETWEEN 1 AND 5) OR (mode = 3 AND deck_id BETWEEN 1 AND 7)),
    ADD CONSTRAINT specialized_decks_identity_v2 CHECK (
        (mode = 1 AND deck_group_id = 1) OR (mode = 2 AND deck_group_id = 0) OR
        (mode = 3 AND deck_group_id > 0));

ALTER TABLE player_specialized_deck_operations
    DROP CONSTRAINT player_specialized_deck_operations_mode_check,
    ADD CONSTRAINT specialized_deck_operations_mode_v2 CHECK (mode IN (1, 2, 3));
