-- Native characters can have two additional equipment slots. Keep the database
-- in step with the existing per-character Rank/potential/ownership validators.
ALTER TABLE player_deck_position_equipments
    DROP CONSTRAINT player_deck_position_equipments_slot_check,
    ADD CONSTRAINT player_deck_position_equipments_slot_check CHECK (slot BETWEEN 1 AND 4);

ALTER TABLE player_mercenary_support_equipments
    DROP CONSTRAINT player_mercenary_support_equipments_slot_check,
    ADD CONSTRAINT player_mercenary_support_equipments_slot_check CHECK (slot BETWEEN 1 AND 4);
